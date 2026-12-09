// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using DurableTask.Core;
using DurableTask.Core.Common;
using DurableTask.Core.History;
using DurableTask.Emulator;
using Microsoft.Azure.WebJobs.Host;
using Microsoft.Azure.WebJobs.Host.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Tests
{
    public class RestrictedExceptionDeserializationTests
    {
        private static readonly MessagePayloadDataConverter LegacyConverter =
            new MessagePayloadDataConverter(new ErrorSerializerSettingsFactory().CreateJsonSerializerSettings(), isDefault: true);

        private readonly ITestOutputHelper output;

        public RestrictedExceptionDeserializationTests(ITestOutputHelper output)
        {
            this.output = output;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HostSettingRestrictsReadsWithoutChangingPersistedFailures(bool useCustomWriter)
        {
            string[] omitted = await this.RunFailureReplayAsync(setting: null, useCustomWriter);
            foreach (string setting in new[] { "false", "true" })
            {
                string[] persisted = await this.RunFailureReplayAsync(setting, useCustomWriter);
                Assert.Equal(omitted.Select(WithoutStackTrace), persisted.Select(WithoutStackTrace));
            }

            var activityDetails = JObject.Parse(omitted[0]);
            var subOrchestrationDetails = JObject.Parse(omitted[1]);
            Assert.Equal(useCustomWriter ? "redacted activity failure" : "activity failure", (string)activityDetails["Message"]);
            Assert.Equal(useCustomWriter ? "redacted sub-orchestration failure" : "sub-orchestration failure", (string)subOrchestrationDetails["Message"]);
            Assert.Equal(useCustomWriter ? null : "Core writer marker", (string)subOrchestrationDetails["Data"]?["writer probe"]?["TargetSite"]);
            Assert.Equal(useCustomWriter ? "redacted entity failure" : "entity failure", (string)JObject.Parse(omitted[2])["Message"]);

            static string WithoutStackTrace(string json)
            {
                // Generated invocation method names vary between test hosts.
                var details = JObject.Parse(json);
                details.Remove("StackTraceString");
                return details.ToString(Formatting.None);
            }
        }

        private async Task<string[]> RunFailureReplayAsync(string setting, bool useCustomWriter)
        {
            var customFactory = new Mock<IErrorSerializerSettingsFactory>();
            var settings = new ErrorSerializerSettingsFactory().CreateJsonSerializerSettings();
            settings.Converters.Add(new RedactingExceptionWriter());
            customFactory.Setup(factory => factory.CreateJsonSerializerSettings()).Returns(settings);
            var typeLocator = new Mock<ITypeLocator>();
            typeLocator.Setup(locator => locator.GetTypes()).Returns(new[] { typeof(Functions) });
            var service = new FailureHistoryEmulator();
            var provider = new DurabilityProvider("Emulator", service, service, "emulator");
            var providerFactory = new Mock<IDurabilityProviderFactory>();
            providerFactory.Setup(factory => factory.Name).Returns("Emulator");
            providerFactory.Setup(factory => factory.GetDurabilityProvider()).Returns(provider);
            providerFactory.Setup(factory => factory.GetDurabilityProvider(It.IsAny<DurableClientAttribute>())).Returns(provider);

            var configuration = new Dictionary<string, string>
            {
                ["AzureWebJobs:extensions:durableTask:hubName"] = "ExceptionSerializationTest",
                ["AzureWebJobs:extensions:durableTask:storageProvider:type"] = "Emulator",
            };
            if (setting != null)
            {
                configuration["AzureWebJobs:extensions:durableTask:useRestrictedExceptionDeserialization"] = setting;
            }

            using IHost host = new HostBuilder()
                .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(configuration))
                .ConfigureWebJobs(builder => builder.AddDurableTask())
                .ConfigureServices(services =>
                {
                    services.AddSingleton(providerFactory.Object);
                    if (useCustomWriter)
                    {
                        services.AddSingleton(customFactory.Object);
                    }

                    services.AddSingleton(typeLocator.Object);
                    services.AddSingleton(TestHelpers.GetMockPlatformInformationService());
                })
                .Build();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host.StartAsync(timeout.Token);
            try
            {
                DurableTaskExtension extension = host.Services.GetServices<IExtensionConfigProvider>().OfType<DurableTaskExtension>().Single();
                IDurableClient client = extension.GetClient(new DurableClientAttribute());
                const string Orchestrator = nameof(Functions.ObserveFailures);
                DateTime startedAt = DateTime.UtcNow;
                string instanceId = await client.StartNewAsync(Orchestrator);
                var testClient = new TestDurableClient(client, Orchestrator, instanceId, startedAt);
                DurableOrchestrationStatus status = await testClient.WaitForCompletionAsync(this.output, timeout: TimeSpan.FromSeconds(30));

                Assert.Equal(OrchestrationRuntimeStatus.Completed, status.RuntimeStatus);
                const string ActivityFailure = "activity failure";
                const string SubOrchestrationFailure = "sub-orchestration failure";
                string prefix = useCustomWriter ? "redacted " : string.Empty;
                Assert.Equal(
                    new[]
                    {
                        $"{nameof(InvalidOperationException)}: {prefix}{ActivityFailure}",
                        $"{(setting == "true" ? nameof(FunctionFailedException) : nameof(CustomException))}: {prefix}{SubOrchestrationFailure}",
                    },
                    status.Output.ToObject<string[]>());
                customFactory.Verify(factory => factory.CreateJsonSerializerSettings(), useCustomWriter ? Times.Once() : Times.Never());
                var entityResponse = new ResponseMessage();
                entityResponse.SetExceptionResult(new InvalidOperationException("entity failure"), "TestOperation", extension.ErrorDataConverter);
                return new[]
                {
                    service.FailureDetails[(instanceId, EventType.TaskFailed)],
                    service.FailureDetails[(instanceId, EventType.SubOrchestrationInstanceFailed)],
                    entityResponse.Result,
                };
            }
            finally
            {
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await host.StopAsync(stopTimeout.Token);
            }
        }

        [Fact]
        public void ReadsPriorHistoryWithoutRestoringNestedObjectData()
        {
            int callbacks = DeserializationSentinel.CallbackCount;
            JsonConvert.DeserializeObject<DeserializationSentinel>("{}");
            Assert.Equal(++callbacks, DeserializationSentinel.CallbackCount);

            var original = new ArgumentNullException("input", "legacy message");
            original.Data["detail"] = new DeserializationSentinel();
            var outer = new InvalidOperationException("outer failure", new CustomException("nested failure", original));
            JObject history = JObject.Parse(Utils.SerializeCause(outer, LegacyConverter));
            history["$type"] = "System.InvalidOperationException, mscorlib";
            string sentinelType = (string)history["InnerException"]?["InnerException"]?["Data"]?["detail"]?["$type"];
            Assert.StartsWith(typeof(DeserializationSentinel).FullName + ",", sentinelType);

            var replayed = Assert.IsType<InvalidOperationException>(
                Utils.RetrieveCause(history.ToString(Formatting.None), new RestrictedExceptionDataConverter(LegacyConverter)));
            Assert.Equal(outer.Message, replayed.Message);
            var nested = Assert.IsType<FunctionFailedException>(replayed.InnerException);
            Assert.Equal("nested failure", nested.Message);
            var argument = Assert.IsType<ArgumentNullException>(nested.InnerException);
            Assert.Equal(original.Message, argument.Message);
            Assert.Equal("input", argument.ParamName);
            Assert.Empty(argument.Data);
            Assert.Equal(callbacks, DeserializationSentinel.CallbackCount);
        }

        [Fact]
        public void ReadsSharedInnerExceptionFirstWrittenInData()
        {
            int callbacks = DeserializationSentinel.CallbackCount;
            var cause = new InvalidOperationException("shared failure", new TimeoutException("nested failure"));
            var original = new TimeoutException("outer failure", cause);
            original.Data["causes"] = new[] { cause };
            cause.Data["detail"] = new DeserializationSentinel();
            var settings = new ErrorSerializerSettingsFactory().CreateJsonSerializerSettings();
            settings.TypeNameHandling = TypeNameHandling.All;
            settings.PreserveReferencesHandling = PreserveReferencesHandling.All;
            var writer = new MessagePayloadDataConverter(settings, isDefault: false);
            string history = Utils.SerializeCause(original, writer);
            var stored = JObject.Parse(history);
            string id = (string)stored["Data"]?["causes"]?["$values"]?[0]?["$id"];
            Assert.NotNull(id);
            Assert.Equal(id, (string)stored["InnerException"]?["$ref"]);

            var replayed = Assert.IsType<TimeoutException>(Utils.RetrieveCause(history, new RestrictedExceptionDataConverter(writer)));
            var inner = Assert.IsType<InvalidOperationException>(replayed.InnerException);
            Assert.Equal(cause.Message, inner.Message);
            Assert.Equal("nested failure", Assert.IsType<TimeoutException>(inner.InnerException).Message);
            Assert.Empty(replayed.Data);
            Assert.Empty(inner.Data);
            Assert.Equal(callbacks, DeserializationSentinel.CallbackCount);
        }

        [Fact]
        public void PreservesStoredStackTraceAsText()
        {
            Exception original = Record.Exception(() => Functions.FailActivity("activity failure"));
            string history = Utils.SerializeCause(new TimeoutException("outer failure", original), LegacyConverter);

            var replayed = Assert.IsType<TimeoutException>(Utils.RetrieveCause(history, new RestrictedExceptionDataConverter(LegacyConverter)));
            var cause = Assert.IsType<InvalidOperationException>(replayed.InnerException);
            Assert.Contains(nameof(Functions.FailActivity), original.StackTrace);
            Assert.Contains(original.StackTrace, cause.StackTrace);
            Assert.Null(replayed.StackTrace);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void EntityResponsesUseTheConfiguredExceptionReader(bool restricted, bool supported)
        {
            var response = new ResponseMessage();
            Exception exception = supported ? new OperationErrorException("entity failure") : new CustomException("entity failure");
            response.SetExceptionResult(exception, "TestOperation", LegacyConverter);
            var reader = restricted ? new RestrictedExceptionDataConverter(LegacyConverter) : LegacyConverter;

            Exception actual = Record.Exception(() => response.GetResult<string>(null, reader));
            Assert.Equal(restricted && !supported ? typeof(FunctionFailedException) : exception.GetType(), actual.GetType());
            Assert.Equal(exception.Message, actual.Message);
        }

        [Fact]
        public void EntityResponseWithConflictingTypeMetadataPreservesMessageAsGenericFailure()
        {
            var response = new ResponseMessage
            {
                Result = LegacyConverter.Serialize(new InvalidOperationException("entity failure")),
                ExceptionType = typeof(TimeoutException).AssemblyQualifiedName,
            };

            var actual = Assert.Throws<FunctionFailedException>(() => response.GetResult<string>(null, new RestrictedExceptionDataConverter(LegacyConverter)));
            Assert.Equal("entity failure", actual.Message);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void ReadsAllAggregateCausesFromPriorHistory(bool customFormat, bool unsupportedOuter)
        {
            var first = new InvalidOperationException("first failure");
            Exception[] causes =
            {
                first,
                new AggregateException("nested aggregate", new CustomException("nested custom failure")),
                new TimeoutException("another failure"),
                first,
            };
            AggregateException original = unsupportedOuter ? new CustomAggregateException("aggregate failure", causes) : new AggregateException("aggregate failure", causes);
            var settings = new ErrorSerializerSettingsFactory().CreateJsonSerializerSettings();
            if (customFormat)
            {
                settings.TypeNameHandling = TypeNameHandling.All;
                settings.PreserveReferencesHandling = PreserveReferencesHandling.All;
            }

            var writer = new MessagePayloadDataConverter(settings, isDefault: false);
            string history = Utils.SerializeCause(original, writer);
            if (customFormat)
            {
                var stored = JObject.Parse(history);
                Assert.NotNull(stored["InnerExceptions"]?["$values"]?[0]?["$ref"]);
            }

            Exception replayed = Utils.RetrieveCause(history, new RestrictedExceptionDataConverter(writer));
            var aggregate = unsupportedOuter
                ? Assert.IsType<AggregateException>(Assert.IsType<FunctionFailedException>(replayed).InnerException)
                : Assert.IsType<AggregateException>(replayed);
            Assert.Equal(unsupportedOuter ? "aggregate failure" : original.Message, replayed.Message);
            Assert.Collection(
                aggregate.InnerExceptions,
                cause => Assert.Equal("first failure", Assert.IsType<InvalidOperationException>(cause).Message),
                cause =>
                {
                    var aggregate = Assert.IsType<AggregateException>(cause);
                    Assert.Equal("nested custom failure", Assert.IsType<FunctionFailedException>(Assert.Single(aggregate.InnerExceptions)).Message);
                },
                cause => Assert.Equal("another failure", Assert.IsType<TimeoutException>(cause).Message),
                cause => Assert.Equal("first failure", Assert.IsType<InvalidOperationException>(cause).Message));
        }

        [Theory]
        [InlineData("Timeout value of 00:05:00 was exceeded.")]
        [InlineData("{\"error\":\"quota reached\"}")]
        [InlineData("{\"message\":\"quota reached\"}")]
        public void ReadsPlainTextOutOfProcessEntityFailure(string message)
        {
            var response = new ResponseMessage { Result = message, ExceptionType = ResponseMessage.OutOfProcErrorType };

            var actual = Assert.Throws<FunctionFailedException>(() => response.GetResult<string>(null, new RestrictedExceptionDataConverter(LegacyConverter)));
            Assert.Equal(message, actual.Message);
        }

        [Fact]
        public void MalformedClrEntityDetailsAreNotTreatedAsPlainText()
        {
            var response = new ResponseMessage { Result = "{\"Message\":", ExceptionType = typeof(TimeoutException).AssemblyQualifiedName };
            var actual = Assert.Throws<FunctionFailedException>(() => response.GetResult<string>(null, new RestrictedExceptionDataConverter(LegacyConverter)));
            Assert.Equal("Durable Task exception details could not be read.", actual.Message);
        }

        [Theory]
        [InlineData("\"inner message\"", "inner message")]
        [InlineData("{\"$ref\":\"missing\",\"Message\":\"missing target\"}", "missing target")]
        [InlineData("{\"$ref\":\"root\",\"Message\":\"cyclic target\"}", "cyclic target")]
        [InlineData("{\"$ref\":\"root\"}", "outer message")]
        public void KeepsAvailableMessagesForStringOrUnresolvableInnerFailures(string inner, string message)
        {
            string history = $"{{\"$id\":\"root\",\"Message\":\"outer message\",\"InnerException\":{inner}}}";
            var actual = Assert.IsType<FunctionFailedException>(Utils.RetrieveCause(history, new RestrictedExceptionDataConverter(LegacyConverter)));
            var cause = Assert.IsType<FunctionFailedException>(actual.InnerException);
            Assert.Equal(message, cause.Message);
            Assert.Null(cause.InnerException);
        }

        [Fact]
        public void SkipsDeepUnrelatedDataAndBoundsExceptionTraversal()
        {
            string data = new string('[', 100) + "null" + new string(']', 100);
            string causes = string.Concat(Enumerable.Repeat("{\"message\":\"nested\",\"InnerException\":", 80))
                + "{\"message\":\"end of chain\"}" + new string('}', 80);
            string history = $"{{\"Data\":{data},\"InnerException\":{causes},\"Message\":\"outer failure\"}}";

            var replayed = Assert.IsType<FunctionFailedException>(Utils.RetrieveCause(history, new RestrictedExceptionDataConverter(LegacyConverter)));
            Assert.Equal("outer failure", replayed.Message);
            int traversed = 0;
            for (Exception cause = replayed.InnerException; cause != null; cause = cause.InnerException)
            {
                Assert.Equal("nested", cause.Message);
                traversed++;
            }

            Assert.InRange(traversed, 1, 63);
        }

        [Fact]
        public void RestrictedReaderDoesNotInvokeCustomReaderForUnsupportedFormats()
        {
            var customReader = new Mock<JsonConverter>();
            customReader.SetupGet(converter => converter.CanRead).Returns(true);
            customReader.Setup(converter => converter.CanConvert(typeof(Exception))).Returns(true);
            var writer = new MessagePayloadDataConverter(new JsonSerializerSettings { Converters = { customReader.Object } }, isDefault: false);

            var actual = Assert.IsType<FunctionFailedException>(
                Utils.RetrieveCause("{\"Format\":\"Custom\",\"PrivateDetails\":\"not a message\"}", new RestrictedExceptionDataConverter(writer)));
            Assert.Equal("Durable Task failed without an exception message.", actual.Message);
            customReader.Verify(
                converter => converter.ReadJson(It.IsAny<JsonReader>(), It.IsAny<Type>(), It.IsAny<object>(), It.IsAny<JsonSerializer>()),
                Times.Never());
        }

        [Theory]
        [InlineData("{\"message\":\"prior error\"}", "prior error")]
        [InlineData("\"prior error\"", "prior error")]
        [InlineData("{\"Message\":", "Durable Task exception details could not be read.")]
        public void HistoryWithoutRecognizedExceptionDetailsReturnsGenericFailure(string details, string message)
        {
            var actual = Assert.IsType<FunctionFailedException>(Utils.RetrieveCause(details, new RestrictedExceptionDataConverter(LegacyConverter)));
            Assert.Equal(message, actual.Message);
        }

        public static class Functions
        {
            [FunctionName(nameof(ObserveFailures))]
            public static async Task<string[]> ObserveFailures([OrchestrationTrigger] IDurableOrchestrationContext context)
            {
                string[] details = new string[2];
                try
                {
                    await context.CallActivityAsync(nameof(FailActivity), "activity failure");
                }
                catch (FunctionFailedException e)
                {
                    details[0] = $"{e.InnerException.GetType().Name}: {e.InnerException.Message}";
                }

                try
                {
                    await context.CallSubOrchestratorAsync(nameof(FailOrchestration), "sub-orchestration failure");
                }
                catch (FunctionFailedException e)
                {
                    details[1] = $"{e.InnerException.GetType().Name}: {e.InnerException.Message}";
                }

                return details;
            }

            [FunctionName(nameof(FailActivity))]
            public static void FailActivity([ActivityTrigger] string message) => throw new InvalidOperationException(message);

            [FunctionName(nameof(FailOrchestration))]
            public static void FailOrchestration([OrchestrationTrigger] IDurableOrchestrationContext context)
            {
                var failure = new CustomException(context.GetInput<string>());
                failure.Data["writer probe"] = new CoreWriterProbeException();
                throw failure;
            }
        }

        [Serializable]
        private sealed class CustomException : Exception
        {
            public CustomException(string message, Exception inner = null)
                : base(message, inner)
            {
            }

#pragma warning disable SYSLIB0051 // Legacy exception serialization is used to create historical test data.
            private CustomException(SerializationInfo info, StreamingContext context)
                : base(info, context)
            {
            }
#pragma warning restore SYSLIB0051
        }

        [Serializable]
        private sealed class CustomAggregateException : AggregateException
        {
            internal CustomAggregateException(string message, Exception[] causes)
                : base(message, causes)
            {
            }
        }

        private sealed class CoreWriterProbeException : Exception
        {
            [JsonProperty("TargetSite")]
            public string WriterMarker => "Core writer marker";
        }

        private sealed class FailureHistoryEmulator : LocalOrchestrationService, IOrchestrationService
        {
            public ConcurrentDictionary<(string InstanceId, EventType EventType), string> FailureDetails { get; } =
                new ConcurrentDictionary<(string InstanceId, EventType EventType), string>();

            Task IOrchestrationService.CompleteTaskOrchestrationWorkItemAsync(
                TaskOrchestrationWorkItem workItem,
                OrchestrationRuntimeState newOrchestrationRuntimeState,
                IList<TaskMessage> outboundMessages,
                IList<TaskMessage> orchestratorMessages,
                IList<TaskMessage> timerMessages,
                TaskMessage continuedAsNewMessage,
                OrchestrationState orchestrationState)
            {
                // The emulator cannot query history; capture the actual event details at its persistence boundary.
                foreach (HistoryEvent historyEvent in newOrchestrationRuntimeState.NewEvents)
                {
                    switch (historyEvent)
                    {
                        case TaskFailedEvent activity:
                            this.FailureDetails[(workItem.InstanceId, activity.EventType)] = activity.Details;
                            break;
                        case SubOrchestrationInstanceFailedEvent subOrchestration:
                            this.FailureDetails[(workItem.InstanceId, subOrchestration.EventType)] = subOrchestration.Details;
                            break;
                    }
                }

                return this.CompleteTaskOrchestrationWorkItemAsync(
                    workItem, newOrchestrationRuntimeState, outboundMessages, orchestratorMessages, timerMessages, continuedAsNewMessage, orchestrationState);
            }
        }

        private sealed class RedactingExceptionWriter : JsonConverter
        {
            public override bool CanRead => false;

            public override bool CanConvert(Type objectType) => objectType == typeof(InvalidOperationException) || objectType == typeof(CustomException);

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                JObject details = JObject.Parse(LegacyConverter.Serialize(value));
                details["Message"] = "redacted " + (string)details["Message"];
                details.WriteTo(writer);
            }

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer) =>
                throw new NotSupportedException();
        }

        private sealed class DeserializationSentinel
        {
            public static int CallbackCount { get; private set; }

            [OnDeserialized]
            private void CountDeserialization(StreamingContext context) => CallbackCount++;
        }
    }
}
