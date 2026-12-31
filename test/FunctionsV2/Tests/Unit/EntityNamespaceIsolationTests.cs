// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DurableTask.Core;
using DurableTask.Core.History;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Azure.WebJobs.Extensions.DurableTask.Grpc;
using Microsoft.Azure.WebJobs.Host.TestCommon;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Tests
{
    public class EntityNamespaceIsolationTests
    {
        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData("orchestrators/HelloCities/@counter@key", "must not start with @")]
        [InlineData("orchestrators/HelloCities/%40counter%40key", "must not start with @")]
        [InlineData("orchestrators/@counter/valid-id", "must not start with @")]
        [InlineData("orchestrators/%40counter/valid-id", "must not start with @")]
        [InlineData("orchestrators/HelloCities/bad%23id", "must not contain")]
        [InlineData("orchestrators/HelloCities/bad%3Fid", "must not contain")]
        [InlineData("instances/@counter@key/raiseEvent/op", "must not start with @")]
        [InlineData("instances/%40counter%40key/raiseEvent/release", "must not start with @")]
        [InlineData("instances/@counter@key/restart", "must not start with @")]
        [InlineData("instances/%40counter%40key/restart", "must not start with @")]
        public async Task HttpApiHandler_RejectsReservedPrefixAndInvalidInstanceIds(string relativePath, string expectedError)
        {
            var serviceClient = new Mock<IOrchestrationServiceClient>(MockBehavior.Strict);
            using DurableTaskExtension extension = CreateExtension(serviceClient.Object);
            using var handler = new HttpApiHandler(extension, NullLogger.Instance);

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{TestConstants.NotificationUrlBase}/{relativePath}")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };

            using HttpResponseMessage response = await handler.HandleRequestAsync(request, CancellationToken.None);
            string body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains(expectedError, body, StringComparison.OrdinalIgnoreCase);
            serviceClient.VerifyNoOtherCalls();
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task HttpApiHandler_StartNew_RejectsOverlongInstanceId_AndAcceptsNonLeadingAt()
        {
            var serviceClient = new Mock<IOrchestrationServiceClient>();
            serviceClient
                .Setup(c => c.CreateTaskOrchestrationAsync(It.IsAny<TaskMessage>(), It.IsAny<OrchestrationStatus[]>()))
                .Returns(Task.CompletedTask);
            using DurableTaskExtension extension = CreateExtension(serviceClient.Object);
            extension.RegisterOrchestrator(new FunctionName("HelloCities"), new RegisteredFunctionInfo(executor: null, isOutOfProc: true));
            using var handler = new HttpApiHandler(extension, NullLogger.Instance);

            string tooLong = new string('a', 257);
            using var longRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{TestConstants.NotificationUrlBase}/orchestrators/HelloCities/{tooLong}");
            using HttpResponseMessage longResponse = await handler.HandleRequestAsync(longRequest, CancellationToken.None);
            Assert.Equal(HttpStatusCode.BadRequest, longResponse.StatusCode);
            Assert.Contains("256", await longResponse.Content.ReadAsStringAsync());

            using var validRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{TestConstants.NotificationUrlBase}/orchestrators/HelloCities/order@42");
            using HttpResponseMessage validResponse = await handler.HandleRequestAsync(validRequest, CancellationToken.None);
            Assert.Equal(HttpStatusCode.Accepted, validResponse.StatusCode);
            serviceClient.Verify(
                c => c.CreateTaskOrchestrationAsync(
                    It.Is<TaskMessage>(m => m.OrchestrationInstance.InstanceId == "order@42"),
                    It.IsAny<OrchestrationStatus[]>()),
                Times.Once());
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task DurableClient_RejectsReservedTargetsAcrossStartRaiseEventAndRestart()
        {
            var serviceClient = new Mock<IOrchestrationServiceClient>(MockBehavior.Strict);
            using DurableTaskExtension extension = CreateExtension(serviceClient.Object);
            var provider = new DurabilityProvider("test", new Mock<IOrchestrationService>().Object, serviceClient.Object, TestConstants.ConnectionName);

            var localClient = (IDurableOrchestrationClient)new DurableClient(
                provider,
                extension,
                extension.HttpApiHandler,
                new DurableClientAttribute { TaskHub = TestConstants.TaskHub, ConnectionName = TestConstants.ConnectionName });
            var externalClient = (IDurableOrchestrationClient)new DurableClient(
                provider,
                extension,
                extension.HttpApiHandler,
                new DurableClientAttribute { TaskHub = "ExternalHub", ConnectionName = TestConstants.ConnectionName, ExternalClient = true });

            ArgumentException extNameEx = await Assert.ThrowsAsync<ArgumentException>(
                () => externalClient.StartNewAsync("@counter", "valid-id", new { }));
            Assert.Equal("orchestratorFunctionName", extNameEx.ParamName);
            Assert.Contains("must not start with @", extNameEx.Message);

            ArgumentException localIdEx = await Assert.ThrowsAsync<ArgumentException>(
                () => externalClient.StartNewAsync("HelloCities", "@counter@key", new { }));
            Assert.Equal("instanceId", localIdEx.ParamName);
            Assert.Contains("must not start with @", localIdEx.Message);

            ArgumentException invalidCharEx = await Assert.ThrowsAsync<ArgumentException>(
                () => externalClient.StartNewAsync("HelloCities", "bad#id", new { }));
            Assert.Equal("instanceId", invalidCharEx.ParamName);
            Assert.Contains("must not contain", invalidCharEx.Message);

            ArgumentException raiseEx1 = await Assert.ThrowsAsync<ArgumentException>(
                () => localClient.RaiseEventAsync("@counter@key", "op", new { }));
            Assert.Equal("instanceId", raiseEx1.ParamName);

            ArgumentException raiseEx2 = await Assert.ThrowsAsync<ArgumentException>(
                () => localClient.RaiseEventAsync(TestConstants.TaskHub, "@counter@key", "release", new { }));
            Assert.Equal("instanceId", raiseEx2.ParamName);

            await Assert.ThrowsAsync<ArgumentException>(() => localClient.RestartAsync("@counter@key", restartWithNewInstanceId: false));
            await Assert.ThrowsAsync<ArgumentException>(() => localClient.RestartAsync("@counter@key", restartWithNewInstanceId: true));

            serviceClient.VerifyNoOtherCalls();
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task DurableClient_CleanEntityStorageLegacy_CanStillReleaseOrphanedLocks()
        {
            var serviceClient = new Mock<IOrchestrationServiceClient>();
            serviceClient
                .Setup(c => c.SendTaskOrchestrationMessageAsync(It.IsAny<TaskMessage>()))
                .Returns(Task.CompletedTask);

            var entityState = new DurableOrchestrationStatus
            {
                InstanceId = "@counter@key",
                Name = "@counter",
                RuntimeStatus = OrchestrationRuntimeStatus.Running,
                CustomStatus = JObject.FromObject(new EntityStatus { EntityExists = true, LockedBy = "dead-orch" }),
            };

            var providerMock = new Mock<DurabilityProvider>(
                "test",
                new Mock<IOrchestrationService>().Object,
                serviceClient.Object,
                TestConstants.ConnectionName);
            providerMock
                .Setup(p => p.GetOrchestrationStateWithPagination(It.Is<OrchestrationStatusQueryCondition>(q => q.InstanceIdPrefix == "@"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrchestrationStatusQueryResult { DurableOrchestrationState = new[] { entityState } });
            providerMock
                .Setup(p => p.GetOrchestrationStateWithPagination(It.Is<OrchestrationStatusQueryCondition>(q => q.InstanceIdPrefix == "dead-orch"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrchestrationStatusQueryResult { DurableOrchestrationState = Array.Empty<DurableOrchestrationStatus>() });

            using DurableTaskExtension extension = CreateExtension(serviceClient.Object, providerMock.Object);
            var client = (IDurableEntityClient)new DurableClient(
                providerMock.Object,
                extension,
                extension.HttpApiHandler,
                new DurableClientAttribute { TaskHub = TestConstants.TaskHub, ConnectionName = TestConstants.ConnectionName });

            CleanEntityStorageResult result = await client.CleanEntityStorageAsync(removeEmptyEntities: false, releaseOrphanedLocks: true, CancellationToken.None);

            Assert.Equal(1, result.NumberOfOrphanedLocksRemoved);
            serviceClient.Verify(
                c => c.SendTaskOrchestrationMessageAsync(It.Is<TaskMessage>(
                    m => m.OrchestrationInstance.InstanceId == "@counter@key"
                        && m.Event is EventRaisedEvent
                        && ((EventRaisedEvent)m.Event).Name == EntityMessageEventNames.ReleaseMessageEventName)),
                Times.Once());
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TaskHubGrpcServer_RejectsReservedPrefixAndInvalidInstanceIds(bool throwStatusExceptionsOnRaiseEvent)
        {
            var serviceClient = new Mock<IOrchestrationServiceClient>(MockBehavior.Strict);
            using DurableTaskExtension extension = CreateExtension(
                serviceClient.Object,
                throwStatusExceptionsOnRaiseEvent: throwStatusExceptionsOnRaiseEvent);

            ILocalGrpcListener listener = LocalGrpcListener.Create(extension, LocalGrpcListenerMode.AspNetCore);
            try
            {
                await listener.StartAsync(CancellationToken.None);
                using GrpcChannel channel = GrpcChannel.ForAddress(listener.ListenAddress);
                var grpcClient = new P.TaskHubSidecarService.TaskHubSidecarServiceClient(channel);

                RpcException startReservedId = await Assert.ThrowsAsync<RpcException>(
                    () => grpcClient.StartInstanceAsync(new P.CreateInstanceRequest
                    {
                        Name = "HelloCities",
                        InstanceId = "@counter@key",
                    }).ResponseAsync);
                Assert.Equal(StatusCode.InvalidArgument, startReservedId.StatusCode);

                RpcException startReservedName = await Assert.ThrowsAsync<RpcException>(
                    () => grpcClient.StartInstanceAsync(new P.CreateInstanceRequest
                    {
                        Name = "@counter",
                        InstanceId = "valid-id",
                    }).ResponseAsync);
                Assert.Equal(StatusCode.InvalidArgument, startReservedName.StatusCode);

                RpcException startInvalidChar = await Assert.ThrowsAsync<RpcException>(
                    () => grpcClient.StartInstanceAsync(new P.CreateInstanceRequest
                    {
                        Name = "HelloCities",
                        InstanceId = "bad/id",
                    }).ResponseAsync);
                Assert.Equal(StatusCode.InvalidArgument, startInvalidChar.StatusCode);

                RpcException startTooLong = await Assert.ThrowsAsync<RpcException>(
                    () => grpcClient.StartInstanceAsync(new P.CreateInstanceRequest
                    {
                        Name = "HelloCities",
                        InstanceId = new string('x', 257),
                    }).ResponseAsync);
                Assert.Equal(StatusCode.InvalidArgument, startTooLong.StatusCode);

                RpcException raiseReserved = await Assert.ThrowsAsync<RpcException>(
                    () => grpcClient.RaiseEventAsync(new P.RaiseEventRequest
                    {
                        InstanceId = "@counter@key",
                        Name = "op",
                        Input = "{}",
                    }).ResponseAsync);
                Assert.Equal(StatusCode.InvalidArgument, raiseReserved.StatusCode);

                RpcException restartReserved = await Assert.ThrowsAsync<RpcException>(
                    () => grpcClient.RestartInstanceAsync(new P.RestartInstanceRequest
                    {
                        InstanceId = "@counter@key",
                        RestartWithNewInstanceId = false,
                    }).ResponseAsync);
                Assert.Equal(StatusCode.InvalidArgument, restartReserved.StatusCode);

                serviceClient.VerifyNoOtherCalls();
            }
            finally
            {
                await listener.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task TaskHubGrpcServer_RestartInstance_PersistedReservedName_ReturnsInvalidArgument()
        {
            const string InstanceId = "existing-valid-id";
            var serviceClient = new Mock<IOrchestrationServiceClient>(MockBehavior.Strict);
            serviceClient
                .Setup(c => c.GetOrchestrationStateAsync(InstanceId, false))
                .ReturnsAsync(new List<OrchestrationState>
                {
                    new OrchestrationState
                    {
                        OrchestrationInstance = new OrchestrationInstance { InstanceId = InstanceId, ExecutionId = "exec-1" },
                        Name = "@counter",
                        OrchestrationStatus = OrchestrationStatus.Completed,
                    },
                });

            using DurableTaskExtension extension = CreateExtension(serviceClient.Object);
            ILocalGrpcListener listener = LocalGrpcListener.Create(extension, LocalGrpcListenerMode.AspNetCore);
            try
            {
                await listener.StartAsync(CancellationToken.None);
                using GrpcChannel channel = GrpcChannel.ForAddress(listener.ListenAddress);
                var grpcClient = new P.TaskHubSidecarService.TaskHubSidecarServiceClient(channel);

                RpcException ex = await Assert.ThrowsAsync<RpcException>(
                    () => grpcClient.RestartInstanceAsync(new P.RestartInstanceRequest
                    {
                        InstanceId = InstanceId,
                        RestartWithNewInstanceId = true,
                    }).ResponseAsync);

                Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
                Assert.Contains("must not start with @", ex.Status.Detail);
                serviceClient.Verify(c => c.GetOrchestrationStateAsync(InstanceId, false), Times.Once());
                serviceClient.VerifyNoOtherCalls();
            }
            finally
            {
                await listener.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void DurableEntityContext_StartNewOrchestration_RejectsReservedNameAndInstanceId()
        {
            var serviceClient = new Mock<IOrchestrationServiceClient>(MockBehavior.Strict);
            var provider = new DurabilityProvider("test", new Mock<IOrchestrationService>().Object, serviceClient.Object, TestConstants.ConnectionName);
            using DurableTaskExtension extension = CreateExtension(serviceClient.Object, provider);
            var context = new DurableEntityContext(extension, provider, new EntityId("counter", "key"), shim: null)
            {
                InstanceId = "@counter@key",
                CurrentOperation = new RequestMessage { Operation = "add" },
            };

            IDurableEntityContext entityContext = context;

            ArgumentException nameEx = Assert.Throws<ArgumentException>(
                () => entityContext.StartNewOrchestration("@counter", null, "valid-id"));
            Assert.Equal("functionName", nameEx.ParamName);

            ArgumentException idEx = Assert.Throws<ArgumentException>(
                () => entityContext.StartNewOrchestration("HelloCities", null, "@counter@other"));
            Assert.Equal("instanceId", idEx.ParamName);

            string validId = entityContext.StartNewOrchestration("HelloCities", null, "order@42");
            Assert.Equal("order@42", validId);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void ResponseMessage_GetResult_DoesNotConstructNonExceptionType_AndPreservesCustomException()
        {
            var messageConverter = new MessagePayloadDataConverter(new JsonSerializerSettings(), isDefault: true);
            var errorConverter = new MessagePayloadDataConverter(new ErrorSerializerSettingsFactory().CreateJsonSerializerSettings(), isDefault: true);

            NonExceptionSentinel.Reset();
            var forged = new ResponseMessage
            {
                ExceptionType = typeof(NonExceptionSentinel).AssemblyQualifiedName,
                Result = "{\"Value\":\"forged\"}",
            };

            FunctionFailedException wrapped = Assert.Throws<FunctionFailedException>(
                () => forged.GetResult<int>(messageConverter, errorConverter));
            Assert.Equal(0, NonExceptionSentinel.ConstructedCount);
            Assert.Contains(typeof(NonExceptionSentinel).FullName, wrapped.Message);

            var validResponse = new ResponseMessage();
            validResponse.SetExceptionResult(new CustomEntityTestException("expected entity failure"), "op", errorConverter);

            CustomEntityTestException roundTripped = Assert.Throws<CustomEntityTestException>(
                () => validResponse.GetResult<int>(messageConverter, errorConverter));
            Assert.Equal("expected entity failure", roundTripped.Message);
        }

        private static DurableTaskExtension CreateExtension(
            IOrchestrationServiceClient serviceClient,
            DurabilityProvider providerOverride = null,
            bool? throwStatusExceptionsOnRaiseEvent = null)
        {
            var options = new DurableTaskOptions
            {
                HubName = TestConstants.TaskHub,
                ThrowStatusExceptionsOnRaiseEvent = throwStatusExceptionsOnRaiseEvent,
                WebhookUriProviderOverride = () => new Uri(TestConstants.NotificationUrlBase),
            };
            DurabilityProvider provider = providerOverride ?? new DurabilityProvider(
                "test",
                new Mock<IOrchestrationService>().Object,
                serviceClient,
                TestConstants.ConnectionName);
            var serviceFactory = new Mock<IDurabilityProviderFactory>();
            serviceFactory.SetupGet(factory => factory.Name).Returns(AzureStorageDurabilityProviderFactory.ProviderName);
            serviceFactory.Setup(factory => factory.GetDurabilityProvider()).Returns(provider);
            serviceFactory.Setup(factory => factory.GetDurabilityProvider(It.IsAny<DurableClientAttribute>())).Returns(provider);

            return new DurableTaskExtension(
                new OptionsWrapper<DurableTaskOptions>(options),
                NullLoggerFactory.Instance,
                TestHelpers.GetTestNameResolver(),
                new[] { serviceFactory.Object },
                new TestHostShutdownNotificationService(),
                new DurableHttpMessageHandlerFactory(),
                platformInformationService: TestHelpers.GetMockPlatformInformationService(language: WorkerRuntimeType.DotNetIsolated));
        }

        private sealed class NonExceptionSentinel
        {
            private static int constructedCount;

            public NonExceptionSentinel()
            {
                OnConstructed();
            }

            public static int ConstructedCount => Volatile.Read(ref constructedCount);

            public string Value { get; set; }

            public static void Reset() => Interlocked.Exchange(ref constructedCount, 0);

            private static void OnConstructed() => Interlocked.Increment(ref constructedCount);
        }

        private sealed class CustomEntityTestException : Exception
        {
            public CustomEntityTestException(string message)
                : base(message)
            {
            }
        }
    }
}
