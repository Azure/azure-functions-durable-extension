// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DurableTask.Core;
using DurableTask.Core.Exceptions;
using DurableTask.Core.History;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Tests
{
    public class HttpApiHandlerTests
    {
        private const string EmptyEntityKeySymbol = "$";

        [Theory]
        [InlineData(null)]
        [InlineData(true)]
        [InlineData(false)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ExcludeManagementKeyFromUrls_PreservesContractAndRequiresOptIn(bool? excludeKey)
        {
            var notificationUri = new Uri(
                TestConstants.NotificationUrlBase + "?site=value%2Bone&CoDe=synthetic%2Bkey%2F%3D&%63ode=duplicate&flag");
            var options = new DurableTaskOptions
            {
                HubName = "DurableFunctionsHub",
                WebhookUriProviderOverride = () => notificationUri,
            };
            Assert.False(options.HttpSettings.ExcludeManagementKeyFromUrls);
            if (excludeKey.HasValue)
            {
                options.HttpSettings.ExcludeManagementKeyFromUrls = excludeKey.Value;
            }

            using var handler = new HttpApiHandler(GetTestExtension(options), null);
            string expectedQuery = excludeKey == true ? "site=value%2Bone&flag" : notificationUri.Query.TrimStart('?');
            Assert.Equal(expectedQuery, handler.GetUniversalQueryStrings());
            HttpManagementPayload management = handler.CreateHttpManagementPayload(TestConstants.InstanceId, null, null);
            HttpCreationPayload creation = handler.GetInstanceCreationLinks();
            foreach (JObject payload in new[] { JObject.FromObject(management), JObject.FromObject(creation) })
            {
                Assert.Null(payload["requiredHeaders"]);
                Assert.All(payload.Properties(), property => Assert.Equal(JTokenType.String, property.Value.Type));
                foreach (JProperty property in payload.Properties().Where(p => p.Name.EndsWith("Uri", StringComparison.Ordinal)))
                {
                    string url = (string)property.Value;
                    Assert.Contains(expectedQuery, url);
                    if (excludeKey == true)
                    {
                        Assert.DoesNotContain("synthetic", url);
                        Assert.DoesNotContain("duplicate", url);
                    }
                }
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, TestConstants.RequestUri);
            using HttpResponseMessage response = handler.CreateCheckStatusResponse(request, TestConstants.InstanceId, null);
            JObject body = JObject.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal((string)body["statusQueryGetUri"], response.Headers.Location.OriginalString);
            Assert.Null(body["requiredHeaders"]);
            Assert.All(body.Properties(), property => Assert.Equal(JTokenType.String, property.Value.Type));
            Assert.Contains(expectedQuery, response.Headers.Location.Query);
        }

        [Theory]
        [InlineData("")]
        [InlineData("?code=synthetic-key")]
        [InlineData("?CODE&code=synthetic-key&%63ode=duplicate")]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void ExcludeManagementKeyFromUrls_OptInHandlesMissingAndRepeatedKeys(string query)
        {
            var options = new DurableTaskOptions
            {
                HubName = "DurableFunctionsHub",
                WebhookUriProviderOverride = () => new Uri(TestConstants.NotificationUrlBase + query),
                HttpSettings = new HttpOptions { ExcludeManagementKeyFromUrls = true },
            };
            using var handler = new HttpApiHandler(GetTestExtension(options), null);
            Assert.Empty(handler.GetUniversalQueryStrings());
            Assert.EndsWith(
                "?taskHub=DurableFunctionsHub&connection=Storage",
                handler.CreateHttpManagementPayload(TestConstants.InstanceId, null, null).StatusQueryGetUri);
            Assert.DoesNotContain("synthetic", handler.GetInstanceCreationLinks().CreateNewInstancePostUri);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(true)]
        [InlineData(false)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ExcludeManagementKeyFromUrls_PollingLocationPreservesDefault(bool? excludeKey)
        {
            var client = new Mock<IDurableClient>();
            client.Setup(c => c.GetStatusAsync(TestConstants.InstanceId, false, false, true))
                .ReturnsAsync(new DurableOrchestrationStatus { RuntimeStatus = OrchestrationRuntimeStatus.Running });
            using var handler = new ExtendedHttpApiHandler(client.Object, excludeKey);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                TestConstants.NotificationUrlBase + "/instances/" + TestConstants.InstanceId
                    + "?CoDe=synthetic-key&showInput=true&site=value%2Bone");
            using HttpResponseMessage response = await handler.HandleRequestAsync(request, CancellationToken.None);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            if (excludeKey == true)
            {
                Assert.Equal("?showInput=true&site=value%2Bone", response.Headers.Location.Query);
            }
            else
            {
                Assert.Equal(request.RequestUri, response.Headers.Location);
            }
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void CreateCheckStatusResponse_Throws_Exception_When_NotificationUrl_Missing()
        {
            var options = new DurableTaskOptions()
            {
                Notifications = new NotificationOptions(),
            };

            // With a null override, and the production code path returning null webhook path,
            // this simulates a non-configured webhook url.
            options.WebhookUriProviderOverride = null;
            options.HubName = "DurableTaskHub";

            var httpApiHandler = new HttpApiHandler(GetTestExtension(options), null);
            var ex = Assert.Throws<InvalidOperationException>(() => httpApiHandler.CreateCheckStatusResponse(new HttpRequestMessage(), string.Empty, null));
            string errorMessage = "Webhooks are not configured. This may occur if the environment variable `WEBSITE_HOSTNAME` is not set (should be automatically set for Azure Functions). " +
            "Try setting it to the appropiate URI to reach your app. For example: the DNS name of the app, or a value of the form <ip-address>:<port>.";
            Assert.Equal(errorMessage, ex.Message);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task WaitForCompletionOrCreateCheckStatusResponseAsync_Throws_Exception_When_Bad_Timeout_Request()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => httpApiHandler.WaitForCompletionOrCreateCheckStatusResponseAsync(
                new HttpRequestMessage
                {
                    RequestUri = new Uri(TestConstants.RequestUri),
                },
                TestConstants.InstanceId,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                },
                TimeSpan.FromSeconds(0),
                TimeSpan.FromSeconds(100)));
            Assert.Equal($"Total timeout 0 should be bigger than retry timeout 100", ex.Message);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void OutOfProcEndpoints_UpdateWithNewWebhookUri()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            var webhookProvider = new ChangingWebhookProvider() { WebhookUri = new Uri(TestConstants.NotificationUrl) };
            httpApiHandler.RegisterWebhookProvider(() => webhookProvider.WebhookUri);

            AssertApisUsingCorrectWebhookUri(httpApiHandler, TestConstants.NotificationUrlBase);

            string newWebhookUri = TestConstants.NotificationUrl.Replace("localhost:7071", "localhost:5050");
            string newBaseUri = TestConstants.NotificationUrlBase.Replace("localhost:7071", "localhost:5050");
            webhookProvider.WebhookUri = new Uri(newWebhookUri);

            AssertApisUsingCorrectWebhookUri(httpApiHandler, newBaseUri);
        }

        // Validate the expected uris are used for CreateHttpManagementPayload(), GetBaseUrl(), and GetInstanceCreationLinks()
        private static void AssertApisUsingCorrectWebhookUri(HttpApiHandler httpApiHandler, string expectedBaseUri)
        {
            HttpManagementPayload managementPayload = httpApiHandler.CreateHttpManagementPayload(
                 TestConstants.InstanceId,
                 null,
                 null);

            Assert.StartsWith(expectedBaseUri, managementPayload.StatusQueryGetUri);
            Assert.StartsWith(expectedBaseUri, managementPayload.SendEventPostUri);
            Assert.StartsWith(expectedBaseUri, managementPayload.PurgeHistoryDeleteUri);
            Assert.StartsWith(expectedBaseUri, managementPayload.RestartPostUri);
            Assert.StartsWith(expectedBaseUri, managementPayload.TerminatePostUri);
            Assert.StartsWith(expectedBaseUri, managementPayload.SuspendPostUri);
            Assert.StartsWith(expectedBaseUri, managementPayload.ResumePostUri);

            string baseUri = httpApiHandler.GetBaseUrl();
            Assert.Equal(expectedBaseUri, baseUri);

            HttpCreationPayload creationPayload = httpApiHandler.GetInstanceCreationLinks();
            Assert.StartsWith(expectedBaseUri, creationPayload.CreateNewInstancePostUri);
            Assert.StartsWith(expectedBaseUri, creationPayload.CreateAndWaitOnNewInstancePostUri);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task CreateCheckStatusResponse_Returns_Correct_HTTP_202_Response()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            var httpResponseMessage = httpApiHandler.CreateCheckStatusResponse(
                new HttpRequestMessage
                {
                    RequestUri = new Uri(TestConstants.RequestUri),
                },
                TestConstants.InstanceId,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                });

            Assert.Equal(HttpStatusCode.Accepted, httpResponseMessage.StatusCode);
            var content = await httpResponseMessage.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(TestConstants.InstanceId, (string)status["id"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["statusQueryGetUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["sendEventPostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/terminate?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["terminatePostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["purgeHistoryDeleteUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/restart?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["restartPostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/suspend?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["suspendPostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/resume?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["resumePostUri"]);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void CreateCheckStatus_Returns_Correct_HttpManagementPayload_based_on_default_values()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            HttpManagementPayload httpManagementPayload = httpApiHandler.CreateHttpManagementPayload(TestConstants.InstanceId, null, null);
            Assert.NotNull(httpManagementPayload);
            Assert.Equal(TestConstants.InstanceId, httpManagementPayload.Id);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=DurableFunctionsHub&connection=Storage&code=mykey",
                httpManagementPayload.StatusQueryGetUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/raiseEvent/{{eventName}}?taskHub=DurableFunctionsHub&connection=Storage&code=mykey",
                httpManagementPayload.SendEventPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/terminate?reason={{text}}&taskHub=DurableFunctionsHub&connection=Storage&code=mykey",
                httpManagementPayload.TerminatePostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=DurableFunctionsHub&connection=Storage&code=mykey",
                httpManagementPayload.PurgeHistoryDeleteUri);
            Assert.Equal(
               $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/restart?taskHub=DurableFunctionsHub&connection=Storage&code=mykey",
               httpManagementPayload.RestartPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/suspend?reason={{text}}&taskHub=DurableFunctionsHub&connection=Storage&code=mykey",
                httpManagementPayload.SuspendPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/resume?reason={{text}}&taskHub=DurableFunctionsHub&connection=Storage&code=mykey",
                httpManagementPayload.ResumePostUri);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void CreateCheckStatus_Returns_Correct_HttpManagementPayload_based_on_custom_taskhub_value()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            HttpManagementPayload httpManagementPayload = httpApiHandler.CreateHttpManagementPayload(TestConstants.InstanceId, TestConstants.TaskHub, null);
            Assert.NotNull(httpManagementPayload);
            Assert.Equal(TestConstants.InstanceId, httpManagementPayload.Id);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=SampleHubVS&connection=Storage&code=mykey",
                httpManagementPayload.StatusQueryGetUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=Storage&code=mykey",
                httpManagementPayload.SendEventPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/terminate?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                httpManagementPayload.TerminatePostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=SampleHubVS&connection=Storage&code=mykey",
                httpManagementPayload.PurgeHistoryDeleteUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/restart?taskHub=SampleHubVS&connection=Storage&code=mykey",
                httpManagementPayload.RestartPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/suspend?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                httpManagementPayload.SuspendPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/resume?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                httpManagementPayload.ResumePostUri);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void CreateCheckStatus_Returns_Correct_HttpManagementPayload_based_on_custom_connection_value()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            HttpManagementPayload httpManagementPayload = httpApiHandler.CreateHttpManagementPayload(TestConstants.InstanceId, null, TestConstants.CustomConnectionName);
            Assert.NotNull(httpManagementPayload);
            Assert.Equal(TestConstants.InstanceId, httpManagementPayload.Id);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=DurableFunctionsHub&connection=TestConnection&code=mykey",
                httpManagementPayload.StatusQueryGetUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/raiseEvent/{{eventName}}?taskHub=DurableFunctionsHub&connection=TestConnection&code=mykey",
                httpManagementPayload.SendEventPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/terminate?reason={{text}}&taskHub=DurableFunctionsHub&connection=TestConnection&code=mykey",
                httpManagementPayload.TerminatePostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=DurableFunctionsHub&connection=TestConnection&code=mykey",
                httpManagementPayload.PurgeHistoryDeleteUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/restart?taskHub=DurableFunctionsHub&connection=TestConnection&code=mykey",
                httpManagementPayload.RestartPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/suspend?reason={{text}}&taskHub=DurableFunctionsHub&connection=TestConnection&code=mykey",
                httpManagementPayload.SuspendPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/resume?reason={{text}}&taskHub=DurableFunctionsHub&connection=TestConnection&code=mykey",
                httpManagementPayload.ResumePostUri);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void CreateCheckStatus_Returns_Correct_HttpManagementPayload_based_on_custom_values()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            HttpManagementPayload httpManagementPayload = httpApiHandler.CreateHttpManagementPayload(TestConstants.InstanceId, TestConstants.TaskHub, TestConstants.CustomConnectionName, returnInternalServerErrorOnFailure: true);
            Assert.NotNull(httpManagementPayload);
            Assert.Equal(TestConstants.InstanceId, httpManagementPayload.Id);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=SampleHubVS&connection=TestConnection&code=mykey&returnInternalServerErrorOnFailure=true",
                httpManagementPayload.StatusQueryGetUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=TestConnection&code=mykey",
                httpManagementPayload.SendEventPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/terminate?reason={{text}}&taskHub=SampleHubVS&connection=TestConnection&code=mykey",
                httpManagementPayload.TerminatePostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742?taskHub=SampleHubVS&connection=TestConnection&code=mykey",
                httpManagementPayload.PurgeHistoryDeleteUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/restart?taskHub=SampleHubVS&connection=TestConnection&code=mykey",
                httpManagementPayload.RestartPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/suspend?reason={{text}}&taskHub=SampleHubVS&connection=TestConnection&code=mykey",
                httpManagementPayload.SuspendPostUri);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/7b59154ae666471993659902ed0ba742/resume?reason={{text}}&taskHub=SampleHubVS&connection=TestConnection&code=mykey",
                httpManagementPayload.ResumePostUri);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task WaitForCompletionOrCreateCheckStatusResponseAsync_Returns_Custom_HttpManagementPayload_After_Timeout()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            var stopWatch = Stopwatch.StartNew();
            var httpResponseMessage = await httpApiHandler.WaitForCompletionOrCreateCheckStatusResponseAsync(
                new HttpRequestMessage
                {
                    RequestUri = new Uri(TestConstants.RequestUri),
                },
                TestConstants.RandomInstanceId,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                },
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(1),
                true);
            stopWatch.Stop();
            Assert.Equal(HttpStatusCode.Accepted, httpResponseMessage.StatusCode);
            var content = await httpResponseMessage.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(status["id"], TestConstants.RandomInstanceId);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749?taskHub=SampleHubVS&connection=Storage&code=mykey&returnInternalServerErrorOnFailure=true",
                (string)status["statusQueryGetUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["sendEventPostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/terminate?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["terminatePostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["purgeHistoryDeleteUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/suspend?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["suspendPostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/resume?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["resumePostUri"]);
            Assert.True(stopWatch.Elapsed > TimeSpan.FromSeconds(2));
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task WaitForCompletionOrCreateCheckStatusResponseAsync_Returns_HTTP_202_Response_After_Timeout()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            var stopWatch = Stopwatch.StartNew();
            var httpResponseMessage = await httpApiHandler.WaitForCompletionOrCreateCheckStatusResponseAsync(
                new HttpRequestMessage
                {
                    RequestUri = new Uri(TestConstants.RequestUri),
                },
                TestConstants.RandomInstanceId,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                },
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(1));
            stopWatch.Stop();
            Assert.Equal(HttpStatusCode.Accepted, httpResponseMessage.StatusCode);
            var content = await httpResponseMessage.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(status["id"], TestConstants.RandomInstanceId);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["statusQueryGetUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["sendEventPostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/terminate?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["terminatePostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["purgeHistoryDeleteUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/restart?taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["restartPostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/suspend?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["suspendPostUri"]);
            Assert.Equal(
                $"{TestConstants.NotificationUrlBase}/instances/9b59154ae666471993659902ed0ba749/resume?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey",
                (string)status["resumePostUri"]);
            Assert.True(stopWatch.Elapsed > TimeSpan.FromSeconds(2));
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task WaitForCompletionOrCreateCheckStatusResponseAsync_Returns_HTTP_200_Response()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            var httpResponseMessage = await httpApiHandler.WaitForCompletionOrCreateCheckStatusResponseAsync(
                new HttpRequestMessage
                {
                    RequestUri = new Uri(TestConstants.RequestUri),
                },
                TestConstants.IntanceIdFactComplete,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                },
                TimeSpan.FromSeconds(100),
                TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.OK, httpResponseMessage.StatusCode);
            var content = await httpResponseMessage.Content.ReadAsStringAsync();
            var value = JsonConvert.DeserializeObject<string>(content);
            Assert.Equal("Hello Tokyo!", value);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task WaitForCompletionOrCreateCheckStatusResponseAsync_Returns_HTTP_200_Response_After_Few_Iterations()
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            var stopwatch = Stopwatch.StartNew();
            var httpResponseMessage = await httpApiHandler.WaitForCompletionOrCreateCheckStatusResponseAsync(
                new HttpRequestMessage
                {
                    RequestUri = new Uri(TestConstants.RequestUri),
                },
                TestConstants.InstanceIdIterations,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                },
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(1));
            stopwatch.Stop();
            Assert.Equal(HttpStatusCode.OK, httpResponseMessage.StatusCode);
            var content = await httpResponseMessage.Content.ReadAsStringAsync();
            var value = JsonConvert.DeserializeObject<string>(content);
            Assert.Equal("Hello Tokyo!", value);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task WaitForCompletionOrCreateCheckStatusResponseAsync_Returns_Defaults_When_Runtime_Status_is_Terminated()
        {
            await this.CheckRuntimeStatus(TestConstants.InstanceIdTerminated, OrchestrationRuntimeStatus.Terminated);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task WaitForCompletionOrCreateCheckStatusResponseAsync_Returns_Defaults_When_Runtime_Status_is_Canceled()
        {
            await this.CheckRuntimeStatus(TestConstants.InstanceIdCanceled, OrchestrationRuntimeStatus.Canceled);
        }

        private async Task CheckRuntimeStatus(string instanceId, OrchestrationRuntimeStatus expectedRuntimeStatus, HttpStatusCode expectedStatusCode = HttpStatusCode.OK)
        {
            var httpApiHandler = new HttpApiHandler(GetTestExtension(), null);
            var httpResponseMessage = await httpApiHandler.WaitForCompletionOrCreateCheckStatusResponseAsync(
                new HttpRequestMessage
                {
                    RequestUri = new Uri(TestConstants.RequestUri),
                },
                instanceId,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                },
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(8));
            Assert.Equal(expectedStatusCode, httpResponseMessage.StatusCode);
            var content = await httpResponseMessage.Content.ReadAsStringAsync();
            var response = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(expectedRuntimeStatus.ToString(), (string)response["runtimeStatus"]);
        }

        [Theory]
        [InlineData(true, HttpStatusCode.InternalServerError)]
        [InlineData(false, HttpStatusCode.OK)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task HandleGetStatusRequestAsync_Failed_Orchestration_Config_Response_Code(bool returnInternalServerErrorOnFailure, HttpStatusCode statusCode)
        {
            var list = (IList<DurableOrchestrationStatus>)new List<DurableOrchestrationStatus>
            {
                new DurableOrchestrationStatus
                {
                    Name = "DoThis",
                    InstanceId = "01",
                    RuntimeStatus = OrchestrationRuntimeStatus.Failed,
                },
            };

            var instanceId = Guid.NewGuid().ToString();
            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.GetStatusAsync(instanceId, false, false, true))
                .Returns(Task.FromResult(list.First()));
            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);

            var getStatusRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            getStatusRequestUriBuilder.Path += $"/Instances/" + instanceId;
            getStatusRequestUriBuilder.Query = $"returnInternalServerErrorOnFailure={returnInternalServerErrorOnFailure}";

            var responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = getStatusRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(statusCode, responseMessage.StatusCode);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetAllStatus_is_Success()
        {
            var result = new OrchestrationStatusQueryResult
            {
                DurableOrchestrationState = new List<DurableOrchestrationStatus>
                {
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThis",
                        Version = "1.0",
                        InstanceId = "01",
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    },
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThat",
                        Version = "2.0",
                        InstanceId = "02",
                        RuntimeStatus = OrchestrationRuntimeStatus.Completed,
                    },
                    new DurableOrchestrationStatus
                    {
                        Name = "DoOther",
                        InstanceId = "03",
                        RuntimeStatus = OrchestrationRuntimeStatus.Pending,
                    },
                },
            };

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(result));
            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);

            var getStatusRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            getStatusRequestUriBuilder.Path += $"/Instances/";

            var responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = getStatusRequestUriBuilder.Uri,
                },
                CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            Assert.Equal(string.Empty, responseMessage.Headers.GetValues("x-ms-continuation-token").FirstOrDefault());
            string responseContent = await responseMessage.Content.ReadAsStringAsync();
            var actual = JsonConvert.DeserializeObject<IList<StatusResponsePayload>>(responseContent);
            JArray responsePayload = JArray.Parse(responseContent);

            Assert.Equal("DoThis", actual[0].Name);
            Assert.Equal("1.0", actual[0].Version);
            Assert.Equal("01", actual[0].InstanceId);
            Assert.Equal("Running", actual[0].RuntimeStatus);
            Assert.Equal("DoThat", actual[1].Name);
            Assert.Equal("2.0", actual[1].Version);
            Assert.Equal("02", actual[1].InstanceId);
            Assert.Equal("Completed", actual[1].RuntimeStatus);
            Assert.Null(((JObject)responsePayload[2]).Property("version"));
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetAllStatus_IncludesParentInstanceId()
        {
            const string ParentInstanceId = "parent-instance";
            DurableOrchestrationStatus childStatus = DurableClient.ConvertOrchestrationStateToStatus(
                new OrchestrationState
                {
                    Name = "ChildOrchestration",
                    OrchestrationInstance = new OrchestrationInstance
                    {
                        InstanceId = "child-instance",
                    },
                    ParentInstance = new ParentInstance
                    {
                        OrchestrationInstance = new OrchestrationInstance
                        {
                            InstanceId = ParentInstanceId,
                        },
                    },
                    OrchestrationStatus = OrchestrationStatus.Running,
                });
            var result = new OrchestrationStatusQueryResult
            {
                DurableOrchestrationState = new List<DurableOrchestrationStatus> { childStatus },
            };
            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(result));
            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var getStatusRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            getStatusRequestUriBuilder.Path += "/Instances/";

            HttpResponseMessage responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = getStatusRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            JArray responsePayload = JArray.Parse(await responseMessage.Content.ReadAsStringAsync());
            Assert.Equal(ParentInstanceId, (string)responsePayload[0]["parentInstanceId"]);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetQueryStatus_is_Success()
        {
            // Build mock
            var result = new OrchestrationStatusQueryResult
            {
                DurableOrchestrationState = new List<DurableOrchestrationStatus>
                {
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThis",
                        InstanceId = "01",
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    },
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThat",
                        InstanceId = "02",
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    },
                },

                ContinuationToken = "YYYY-YYYYYYYY-YYYYYYYYYYYY",
            };

            var createdTimeFrom = new DateTime(2018, 3, 10, 10, 1, 0);
            var createdTimeTo = new DateTime(2018, 3, 10, 10, 23, 59);
            var runtimeStatus = new List<OrchestrationRuntimeStatus>();
            runtimeStatus.Add(OrchestrationRuntimeStatus.Running);
            var runtimeStatusString = OrchestrationRuntimeStatus.Running.ToString();
            var instanceIdPrefix = "Do";

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(result));

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);

            // Build uri
            var getStatusRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            getStatusRequestUriBuilder.Path += $"/Instances/";
            getStatusRequestUriBuilder.Query = $"createdTimeFrom={WebUtility.UrlEncode(createdTimeFrom.ToString())}&createdTimeTo={WebUtility.UrlEncode(createdTimeTo.ToString())}&runtimeStatus={runtimeStatusString}&instanceIdPrefix={instanceIdPrefix}";

            // Test HttpApiHandler response
            var responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = getStatusRequestUriBuilder.Uri,
                },
                CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            var actual = JsonConvert.DeserializeObject<IList<StatusResponsePayload>>(await responseMessage.Content.ReadAsStringAsync());
            clientMock.Verify(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()));
            Assert.Equal("DoThis", actual[0].Name);
            Assert.Equal("01", actual[0].InstanceId);
            Assert.Equal("Running", actual[0].RuntimeStatus);
            Assert.Equal("DoThat", actual[1].Name);
            Assert.Equal("02", actual[1].InstanceId);
            Assert.Equal("Running", actual[1].RuntimeStatus);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetQueryStatusWithPaging_is_Success()
        {
            // Build mock
            var result = new OrchestrationStatusQueryResult
            {
                DurableOrchestrationState = new List<DurableOrchestrationStatus>
                {
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThis",
                        InstanceId = "01",
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    },
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThat",
                        InstanceId = "02",
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    },
                },

                ContinuationToken = "YYYY-YYYYYYYY-YYYYYYYYYYYY",
            };

            var createdTimeFrom = new DateTime(2018, 3, 10, 10, 1, 0, DateTimeKind.Utc);
            var createdTimeTo = new DateTime(2018, 3, 10, 10, 23, 59, DateTimeKind.Utc);
            var runtimeStatus = new List<OrchestrationRuntimeStatus>();
            runtimeStatus.Add(OrchestrationRuntimeStatus.Running);
            var runtimeStatusString = OrchestrationRuntimeStatus.Running.ToString();
            var pageSize = 100;
            var continuationToken = "XXXX-XXXXXXXX-XXXXXXXXXXXX";
            var instanceIdPrefix = "Do";

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(result))
                .Callback<OrchestrationStatusQueryCondition, CancellationToken>((condition, cancellationToken) =>
                {
                    Assert.Equal(createdTimeFrom, condition.CreatedTimeFrom);
                    Assert.Equal(createdTimeTo, condition.CreatedTimeTo);
                    Assert.Equal(OrchestrationRuntimeStatus.Running, condition.RuntimeStatus.FirstOrDefault());
                    Assert.Equal(pageSize, condition.PageSize);
                    Assert.Equal(continuationToken, condition.ContinuationToken);
                    Assert.Equal(instanceIdPrefix, condition.InstanceIdPrefix);
                });

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);

            // Build uri
            var getStatusRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            getStatusRequestUriBuilder.Path += $"/Instances/";
            getStatusRequestUriBuilder.Query = $"createdTimeFrom={WebUtility.UrlEncode(createdTimeFrom.ToString())}&createdTimeTo={WebUtility.UrlEncode(createdTimeTo.ToString())}&runtimeStatus={runtimeStatusString}&top=100&instanceIdPrefix={instanceIdPrefix}";

            // Test HttpApiHandler response
            var requestMessage = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = getStatusRequestUriBuilder.Uri,
            };
            requestMessage.Headers.Add("x-ms-continuation-token", "XXXX-XXXXXXXX-XXXXXXXXXXXX");

            var responseMessage = await httpApiHandler.HandleRequestAsync(requestMessage, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            Assert.Equal("YYYY-YYYYYYYY-YYYYYYYYYYYY", responseMessage.Headers.GetValues("x-ms-continuation-token").FirstOrDefault());
            var actual = JsonConvert.DeserializeObject<IList<StatusResponsePayload>>(await responseMessage.Content.ReadAsStringAsync());
            clientMock.Verify(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()));
            Assert.Equal("DoThis", actual[0].Name);
            Assert.Equal("01", actual[0].InstanceId);
            Assert.Equal("Running", actual[0].RuntimeStatus);
            Assert.Equal("DoThat", actual[1].Name);
            Assert.Equal("02", actual[1].InstanceId);
            Assert.Equal("Running", actual[1].RuntimeStatus);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetQueryMultipleRuntimeStatus_is_Success()
        {
            // Build Mock
            var result = new OrchestrationStatusQueryResult
            {
                DurableOrchestrationState = new List<DurableOrchestrationStatus>
                {
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThis",
                        InstanceId = "01",
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    },
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThat",
                        InstanceId = "02",
                        RuntimeStatus = OrchestrationRuntimeStatus.Completed,
                    },
                },

                ContinuationToken = "YYYY-YYYYYYYY-YYYYYYYYYYYY",
            };

            var createdTimeFrom = new DateTime(2018, 3, 10, 10, 1, 0);
            var createdTimeTo = new DateTime(2018, 3, 10, 10, 23, 59);
            var runtimeStatus = new List<OrchestrationRuntimeStatus>();
            runtimeStatus.Add(OrchestrationRuntimeStatus.Running);
            runtimeStatus.Add(OrchestrationRuntimeStatus.Completed);

            var runtimeStatusRunningString = OrchestrationRuntimeStatus.Running.ToString();
            var runtimeStatusCompletedString = OrchestrationRuntimeStatus.Completed.ToString();

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(result));

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);

            // Build uri
            var getStatusRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            getStatusRequestUriBuilder.Path += $"/Instances/";
            getStatusRequestUriBuilder.Query = $"createdTimeFrom={WebUtility.UrlEncode(createdTimeFrom.ToString())}&createdTimeTo={WebUtility.UrlEncode(createdTimeTo.ToString())}&runtimeStatus={runtimeStatusRunningString},{runtimeStatusCompletedString}";

            // Test HttpApiHandler response
            var responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = getStatusRequestUriBuilder.Uri,
                },
                CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            var actual = JsonConvert.DeserializeObject<IList<StatusResponsePayload>>(await responseMessage.Content.ReadAsStringAsync());
            clientMock.Verify(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()));
            Assert.Equal("DoThis", actual[0].Name);
            Assert.Equal("01", actual[0].InstanceId);
            Assert.Equal("Running", actual[0].RuntimeStatus);
            Assert.Equal("DoThat", actual[1].Name);
            Assert.Equal("02", actual[1].InstanceId);
            Assert.Equal("Completed", actual[1].RuntimeStatus);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetQueryWithoutRuntimeStatus_is_Success()
        {
            // Build mock
            var result = new OrchestrationStatusQueryResult
            {
                DurableOrchestrationState = new List<DurableOrchestrationStatus>
                {
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThis",
                        InstanceId = "01",
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    },
                    new DurableOrchestrationStatus
                    {
                        Name = "DoThat",
                        InstanceId = "02",
                        RuntimeStatus = OrchestrationRuntimeStatus.Completed,
                    },
                },

                ContinuationToken = "YYYY-YYYYYYYY-YYYYYYYYYYYY",
            };

            var createdTimeFrom = new DateTime(2018, 3, 10, 10, 1, 0);

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(result));

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);

            // Build uri
            var getStatusRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            getStatusRequestUriBuilder.Path += $"/Instances/";
            getStatusRequestUriBuilder.Query = $"createdTimeFrom={WebUtility.UrlEncode(createdTimeFrom.ToString())}";

            // Test HttpApiHandler response
            var responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = getStatusRequestUriBuilder.Uri,
                },
                CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            var actual = JsonConvert.DeserializeObject<IList<StatusResponsePayload>>(await responseMessage.Content.ReadAsStringAsync());
            clientMock.Verify(x => x.ListInstancesAsync(It.IsAny<OrchestrationStatusQueryCondition>(), It.IsAny<CancellationToken>()));
            Assert.Equal("DoThis", actual[0].Name);
            Assert.Equal("01", actual[0].InstanceId);
            Assert.Equal("Running", actual[0].RuntimeStatus);
            Assert.Equal("DoThat", actual[1].Name);
            Assert.Equal("02", actual[1].InstanceId);
            Assert.Equal("Completed", actual[1].RuntimeStatus);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task HandleGetStatusRequestAsync_Correctly_Parses_InstanceId_With_Spaces()
        {
            var instanceId = "test instance id with spaces";
            var list = new List<DurableOrchestrationStatus>
            {
                new DurableOrchestrationStatus
                {
                    Name = "DoThis",
                    Version = "2.0",
                    InstanceId = instanceId,
                    RuntimeStatus = OrchestrationRuntimeStatus.Completed,
                },
            };

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.GetStatusAsync(instanceId, false, false, true))
                .Returns(Task.FromResult(list.First()));
            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);

            var getStatusRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            getStatusRequestUriBuilder.Path += $"/Instances/" + WebUtility.UrlEncode(instanceId);

            var responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = getStatusRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            var actual = JsonConvert.DeserializeObject<StatusResponsePayload>(await responseMessage.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            Assert.Equal(instanceId, actual.InstanceId);
            Assert.Equal("2.0", actual.Version);
        }

        [Theory]
        [InlineData("1-01-01T00:00:00.000000Z", 1)]
        [InlineData("12-01-01T00:00:00.000000Z", 12)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task PurgeHistoryWithShortYearDate_Succeeds(string createdTimeFrom, int expectedYear)
        {
            DateTime actualCreatedTimeFrom = default;
            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.PurgeInstanceHistoryAsync(
                    It.IsAny<DateTime>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<IEnumerable<OrchestrationStatus>>()))
                .Callback((DateTime createdTimeFrom, DateTime? createdTimeTo, IEnumerable<OrchestrationStatus> runtimeStatus) =>
                {
                    actualCreatedTimeFrom = createdTimeFrom;
                })
                .Returns(Task.FromResult(new PurgeHistoryResult(1)));

            var purgeRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            purgeRequestUriBuilder.Path += "/Instances/";
            purgeRequestUriBuilder.Query = $"createdTimeFrom={WebUtility.UrlEncode(createdTimeFrom)}";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            HttpResponseMessage responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Delete,
                    RequestUri = purgeRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            Assert.Equal(new DateTime(expectedYear, 1, 1), actualCreatedTimeFrom);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task PurgeHistoryWithoutCreatedTimeFrom_ReturnsBadRequest()
        {
            var clientMock = new Mock<IDurableClient>(MockBehavior.Strict);
            var purgeRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            purgeRequestUriBuilder.Path += "/Instances/";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            HttpResponseMessage responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Delete,
                    RequestUri = purgeRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, responseMessage.StatusCode);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task PurgeHistoryWithInvalidCreatedTimeFrom_ReturnsBadRequest()
        {
            var clientMock = new Mock<IDurableClient>(MockBehavior.Strict);
            var purgeRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            purgeRequestUriBuilder.Path += "/Instances/";
            purgeRequestUriBuilder.Query = "createdTimeFrom=invalid";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            HttpResponseMessage responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Delete,
                    RequestUri = purgeRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, responseMessage.StatusCode);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task PurgeHistoryWithBareCreatedTimeFrom_ReturnsBadRequest()
        {
            var clientMock = new Mock<IDurableClient>(MockBehavior.Strict);
            var purgeRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            purgeRequestUriBuilder.Path += "/Instances/";
            purgeRequestUriBuilder.Query = "createdTimeFrom";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            HttpResponseMessage responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Delete,
                    RequestUri = purgeRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, responseMessage.StatusCode);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task PurgeHistoryWithLegacyShortDate_PreservesExistingParsing()
        {
            DateTime actualCreatedTimeFrom = default;
            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.PurgeInstanceHistoryAsync(
                    It.IsAny<DateTime>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<IEnumerable<OrchestrationStatus>>()))
                .Callback((DateTime createdTimeFrom, DateTime? createdTimeTo, IEnumerable<OrchestrationStatus> runtimeStatus) =>
                {
                    actualCreatedTimeFrom = createdTimeFrom;
                })
                .Returns(Task.FromResult(new PurgeHistoryResult(1)));

            var purgeRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            purgeRequestUriBuilder.Path += "/Instances/";
            purgeRequestUriBuilder.Query = "createdTimeFrom=12-11-10";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            HttpResponseMessage responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Delete,
                    RequestUri = purgeRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            Assert.Equal(DateTime.Parse("12-11-10"), actualCreatedTimeFrom);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task PurgeHistoryWithPreviouslyAcceptedThreeDigitYear_PreservesExistingParsing()
        {
            const string createdTimeFrom = "100-01-01T00:00:00.000000Z";
            DateTime actualCreatedTimeFrom = default;
            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.PurgeInstanceHistoryAsync(
                    It.IsAny<DateTime>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<IEnumerable<OrchestrationStatus>>()))
                .Callback((DateTime parsedCreatedTimeFrom, DateTime? createdTimeTo, IEnumerable<OrchestrationStatus> runtimeStatus) =>
                {
                    actualCreatedTimeFrom = parsedCreatedTimeFrom;
                })
                .Returns(Task.FromResult(new PurgeHistoryResult(1)));

            var purgeRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            purgeRequestUriBuilder.Path += "/Instances/";
            purgeRequestUriBuilder.Query = $"createdTimeFrom={WebUtility.UrlEncode(createdTimeFrom)}";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            HttpResponseMessage responseMessage = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Delete,
                    RequestUri = purgeRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            Assert.Equal(DateTime.Parse(createdTimeFrom), actualCreatedTimeFrom);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task TerminateInstanceWebhook()
        {
            string testInstanceId = Guid.NewGuid().ToString("N");
            string testReason = "TerminationReason" + Guid.NewGuid();

            string actualInstanceId = null;
            string actualReason = null;

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.TerminateAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.CompletedTask)
                .Callback((string instanceId, string reason) =>
                {
                    actualInstanceId = instanceId;
                    actualReason = reason;
                });

            clientMock
                .Setup(x => x.GetStatusAsync(It.IsAny<string>(), false, false, true))
                .Returns(Task.FromResult(
                    new DurableOrchestrationStatus
                    {
                        InstanceId = testInstanceId,
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    }));

            var terminateRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            terminateRequestUriBuilder.Path += $"/Instances/{testInstanceId}/terminate";
            terminateRequestUriBuilder.Query = $"reason={testReason}&{terminateRequestUriBuilder.Query.TrimStart('?')}";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Post,
                    RequestUri = terminateRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(testInstanceId, actualInstanceId);
            Assert.Equal(testReason, actualReason);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task SuspendInstanceWebhook()
        {
            string testInstanceId = Guid.NewGuid().ToString("N");
            string testReason = "SuspensionReason" + Guid.NewGuid();

            string actualInstanceId = null;
            string actualReason = null;

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.SuspendAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.CompletedTask)
                .Callback((string instanceId, string reason) =>
                {
                    actualInstanceId = instanceId;
                    actualReason = reason;
                });

            clientMock
                .Setup(x => x.GetStatusAsync(It.IsAny<string>(), false, false, true))
                .Returns(Task.FromResult(
                    new DurableOrchestrationStatus
                    {
                        InstanceId = testInstanceId,
                        RuntimeStatus = OrchestrationRuntimeStatus.Suspended,
                    }));

            var suspendRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            suspendRequestUriBuilder.Path += $"/Instances/{testInstanceId}/suspend";
            suspendRequestUriBuilder.Query = $"reason={testReason}&{suspendRequestUriBuilder.Query.TrimStart('?')}";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Post,
                    RequestUri = suspendRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(testInstanceId, actualInstanceId);
            Assert.Equal(testReason, actualReason);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ResumeInstanceWebhook()
        {
            string testInstanceId = Guid.NewGuid().ToString("N");
            string testReason = "ResumptionReason" + Guid.NewGuid();

            string actualInstanceId = null;
            string actualReason = null;

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.ResumeAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Returns(Task.CompletedTask)
                .Callback((string instanceId, string reason) =>
                {
                    actualInstanceId = instanceId;
                    actualReason = reason;
                });

            clientMock
                .Setup(x => x.GetStatusAsync(It.IsAny<string>(), false, false, true))
                .Returns(Task.FromResult(
                    new DurableOrchestrationStatus
                    {
                        InstanceId = testInstanceId,
                        RuntimeStatus = OrchestrationRuntimeStatus.Running,
                    }));

            var resumeRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            resumeRequestUriBuilder.Path += $"/Instances/{testInstanceId}/resume";
            resumeRequestUriBuilder.Query = $"reason={testReason}&{resumeRequestUriBuilder.Query.TrimStart('?')}";

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage
                {
                    Method = HttpMethod.Post,
                    RequestUri = resumeRequestUriBuilder.Uri,
                },
                CancellationToken.None);

            Assert.Equal(testInstanceId, actualInstanceId);
            Assert.Equal(testReason, actualReason);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RestartInstance_Is_Success(bool restartWithNewInstanceId)
        {
            string testInstanceId = Guid.NewGuid().ToString();
            string restartedInstanceId = restartWithNewInstanceId ? Guid.NewGuid().ToString() : testInstanceId;

            var restartUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            restartUriBuilder.Path += $"/Instances/{testInstanceId}/restart";
            restartUriBuilder.Query = $"restartWithNewInstanceId={restartWithNewInstanceId}&{restartUriBuilder.Query.TrimStart('?')}";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = restartUriBuilder.Uri,
            };

            var testStatusQueryGetUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}?taskhub=SampleHubVS&connection=Storage&code=mykey";
            var testSendEventPostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testTerminatePostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/terminate?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testRewindPostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/rewind?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testRestartPostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/restart?taskHub=SampleHubVS&connection=Storage&code=mykey&restartWithNewInstanceId={restartWithNewInstanceId}";
            var testSuspendPostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/suspend?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testResumePostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/resume?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testResponse = testRequest.CreateResponse(
                HttpStatusCode.Accepted,
                new
                {
                    id = restartedInstanceId,
                    statusQueryGetUri = testStatusQueryGetUri,
                    sendEventPostUri = testSendEventPostUri,
                    terminatePostUri = testTerminatePostUri,
                    rewindPostUri = testRewindPostUri,
                    restartPostUri = testRestartPostUri,
                    suspendPostUri = testSuspendPostUri,
                    resumePostUri = testResumePostUri,
                });

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.RestartAsync(testInstanceId, restartWithNewInstanceId))
                .Returns(Task.FromResult(restartedInstanceId));

            clientMock
                .Setup(x => x.CreateCheckStatusResponse(It.IsAny<HttpRequestMessage>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Returns(testResponse);

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.Accepted, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(status["id"], restartedInstanceId);
            Assert.Equal(status["statusQueryGetUri"], testStatusQueryGetUri);
            Assert.Equal(status["sendEventPostUri"], testSendEventPostUri);
            Assert.Equal(status["terminatePostUri"], testTerminatePostUri);
            Assert.Equal(status["rewindPostUri"], testRewindPostUri);
            Assert.Equal(status["restartPostUri"], testRestartPostUri);
            Assert.Equal(status["suspendPostUri"], testSuspendPostUri);
            Assert.Equal(status["resumePostUri"], testResumePostUri);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RestartInstanceAndWaitToComplete_Is_Success(bool restartWithNewInstanceId)
        {
            string testInstanceId = Guid.NewGuid().ToString();
            string restartedInstanceId = restartWithNewInstanceId ? Guid.NewGuid().ToString() : testInstanceId;

            var restartUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            restartUriBuilder.Path += $"/Instances/{testInstanceId}/restart";
            restartUriBuilder.Query = $"timeout=90&pollingInterval=10&restartWithNewInstanceId={restartWithNewInstanceId}&{restartUriBuilder.Query.TrimStart('?')}";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = restartUriBuilder.Uri,
            };

            var testStatusQueryGetUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}?taskhub=SampleHubVS&connection=Storage&code=mykey";
            var testSendEventPostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testTerminatePostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/terminate?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testRewindPostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/rewind?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testRestartPostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/restart?taskHub=SampleHubVS&connection=Storage&code=mykey&restartWithNewInstanceId={restartWithNewInstanceId}";
            var testSuspendPostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/suspend?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testResumePostUri = $"{TestConstants.NotificationUrlBase}/instances/{restartedInstanceId}/resume?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testResponse = testRequest.CreateResponse(
                HttpStatusCode.Accepted,
                new
                {
                    id = restartedInstanceId,
                    statusQueryGetUri = testStatusQueryGetUri,
                    sendEventPostUri = testSendEventPostUri,
                    terminatePostUri = testTerminatePostUri,
                    rewindPostUri = testRewindPostUri,
                    restartPostUri = testRestartPostUri,
                    suspendPostUri = testSuspendPostUri,
                    resumePostUri = testResumePostUri,
                });

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.RestartAsync(testInstanceId, restartWithNewInstanceId))
                .Returns(Task.FromResult(restartedInstanceId));

            clientMock
                .Setup(x => x.WaitForCompletionOrCreateCheckStatusResponseAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<bool>()))
                .Returns(Task.FromResult(testResponse));

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.Accepted, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(status["id"], restartedInstanceId);
            Assert.Equal(status["statusQueryGetUri"], testStatusQueryGetUri);
            Assert.Equal(status["sendEventPostUri"], testSendEventPostUri);
            Assert.Equal(status["terminatePostUri"], testTerminatePostUri);
            Assert.Equal(status["rewindPostUri"], testRewindPostUri);
            Assert.Equal(status["restartPostUri"], testRestartPostUri);
            Assert.Equal(status["suspendPostUri"], testSuspendPostUri);
            Assert.Equal(status["resumePostUri"], testResumePostUri);
        }

        [Theory]
        [InlineData("2.0", "2.0")]
        [InlineData("", "")] // An explicit empty version represents a non-versioned orchestration.
        [InlineData(null, "default-version")]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RestartInstanceWithOptions_Is_Success(string version, string expectedVersion)
        {
            const string SourceInstanceId = "source-instance";
            const string NewInstanceId = "new-instance";
            const string FunctionName = "RestartedOrchestrator";
            const string Input = "{\"value\":42}";
            var tags = new Dictionary<string, string> { ["source"] = "restart-test" };
            string versionQuery = version == null ? string.Empty : $"&version={Uri.EscapeDataString(version)}";
            var requestUri = new Uri(
                $"http://localhost/runtime/webhooks/durabletask/instances/{SourceInstanceId}/restartWithOptions?newInstanceId={NewInstanceId}{versionQuery}");
            ExecutionStartedEvent capturedEvent = null;
            var orchestrationService = new Mock<IOrchestrationService>(MockBehavior.Strict);
            var orchestrationServiceClient = new Mock<IOrchestrationServiceClient>();
            orchestrationServiceClient
                .Setup(client => client.GetOrchestrationStateAsync(SourceInstanceId, false))
                .ReturnsAsync(
                    new List<OrchestrationState>
                    {
                        new OrchestrationState
                        {
                            Name = FunctionName,
                            Input = Input,
                            Tags = tags,
                            OrchestrationInstance = new OrchestrationInstance { InstanceId = SourceInstanceId },
                            OrchestrationStatus = OrchestrationStatus.Completed,
                        },
                    });
            orchestrationServiceClient
                .Setup(client => client.CreateTaskOrchestrationAsync(
                    It.IsAny<TaskMessage>(),
                    It.IsAny<OrchestrationStatus[]>()))
                .Callback<TaskMessage, OrchestrationStatus[]>((message, _) =>
                {
                    capturedEvent = message.Event as ExecutionStartedEvent;
                })
                .Returns(Task.CompletedTask);
            var durabilityProvider = new DurabilityProvider(
                "storageProviderName",
                orchestrationService.Object,
                orchestrationServiceClient.Object,
                TestConstants.ConnectionName);
            var options = new DurableTaskOptions
            {
                WebhookUriProviderOverride = () => new Uri("http://localhost/runtime/webhooks/durabletask"),
                HubName = TestConstants.TaskHub,
                DefaultVersion = "default-version",
            };
            var extension = TestDurableTaskExtension.CreateWithProvider(options, durabilityProvider);
            extension.RegisterOrchestrator(
                new FunctionName(FunctionName),
                new RegisteredFunctionInfo(executor: null, isOutOfProc: true));
            var httpApiHandler = new HttpApiHandler(extension, NullLogger.Instance);

            HttpResponseMessage response = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage(HttpMethod.Post, requestUri),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            string content = await response.Content.ReadAsStringAsync();
            var payload = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(NewInstanceId, payload["id"]);
            Assert.NotNull(capturedEvent);
            Assert.Equal(FunctionName, capturedEvent.Name);
            Assert.Equal(NewInstanceId, capturedEvent.OrchestrationInstance.InstanceId);
            Assert.Equal(expectedVersion, capturedEvent.Version);
            Assert.True(JToken.DeepEquals(JToken.Parse(Input), JToken.Parse(capturedEvent.Input)));
            Assert.Equal("restart-test", capturedEvent.Tags["source"]);
            Assert.Equal(SourceInstanceId, capturedEvent.Tags[DurableClient.SourceInstanceIdTag]);
            Assert.DoesNotContain(DurableClient.SourceInstanceIdTag, tags);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData("\u00A0")]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RestartInstanceWithOptions_Returns_HTTP_400_On_Missing_Empty_Or_Whitespace_NewInstanceId(string newInstanceId)
        {
            const string SourceInstanceId = "source-instance";
            var requestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            requestUriBuilder.Path += $"/Instances/{SourceInstanceId}/restartWithOptions";
            if (newInstanceId != null)
            {
                requestUriBuilder.Query =
                    $"newInstanceId={Uri.EscapeDataString(newInstanceId)}&{requestUriBuilder.Query.TrimStart('?')}";
            }

            var clientMock = new Mock<IDurableClient>(MockBehavior.Strict);
            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);

            HttpResponseMessage response = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage(HttpMethod.Post, requestUriBuilder.Uri),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            string content = await response.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal("A new orchestration instance ID must be provided.", error["Message"].ToString());
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RestartInstanceWithOptions_Returns_HTTP_400_On_Invalid_NewInstanceId()
        {
            const string SourceInstanceId = "source-instance";
            const string NewInstanceId = "@invalid";
            var requestUri = new Uri(
                $"http://localhost/runtime/webhooks/durabletask/instances/{SourceInstanceId}/restartWithOptions?newInstanceId={Uri.EscapeDataString(NewInstanceId)}");
            var options = new DurableTaskOptions
            {
                WebhookUriProviderOverride = () => new Uri("http://localhost/runtime/webhooks/durabletask"),
                HubName = TestConstants.TaskHub,
            };
            var extension = TestDurableTaskExtension.CreateWithMockProvider(options);
            var httpApiHandler = new HttpApiHandler(extension, NullLogger.Instance);

            HttpResponseMessage response = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage(HttpMethod.Post, requestUri),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            string content = await response.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.StartsWith(
                "Orchestration instance IDs must not start with @.",
                error["Message"].ToString());
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RestartInstance_Returns_HTTP_400_On_Invalid_InstanceId()
        {
            string testBadInstanceId = Guid.NewGuid().ToString("N");

            var startRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            startRequestUriBuilder.Path += $"/Instances/{testBadInstanceId}/restart";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = startRequestUriBuilder.Uri,
            };

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.RestartAsync(It.IsAny<string>(), It.IsAny<bool>()))
                .Throws(new ArgumentException());

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal("InstanceId does not match a valid orchestration instance.", error["Message"].ToString());
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RestartInstance_Returns_HTTP_400_On_Disabled_Function()
        {
            const string InstanceId = "completed-instance";
            const string FunctionName = "DisabledOrchestrator";
            var requestUri = new Uri(
                $"http://localhost/runtime/webhooks/durabletask/instances/{InstanceId}/restart");
            var orchestrationServiceMock = new Mock<IOrchestrationService>(MockBehavior.Strict);
            var orchestrationServiceClientMock = new Mock<IOrchestrationServiceClient>();
            orchestrationServiceClientMock
                .Setup(client => client.GetOrchestrationStateAsync(InstanceId, false))
                .ReturnsAsync(
                    new List<OrchestrationState>
                    {
                        new OrchestrationState
                        {
                            Name = FunctionName,
                            Input = "null",
                            OrchestrationInstance = new OrchestrationInstance { InstanceId = InstanceId },
                            OrchestrationStatus = OrchestrationStatus.Completed,
                        },
                    });
            orchestrationServiceClientMock
                .Setup(client => client.CreateTaskOrchestrationAsync(
                    It.IsAny<TaskMessage>(),
                    It.IsAny<OrchestrationStatus[]>()))
                .Returns(Task.CompletedTask);
            var durabilityProvider = new DurabilityProvider(
                "storageProviderName",
                orchestrationServiceMock.Object,
                orchestrationServiceClientMock.Object,
                TestConstants.ConnectionName);
            var options = new DurableTaskOptions
            {
                WebhookUriProviderOverride = () => new Uri("http://localhost/runtime/webhooks/durabletask"),
                HubName = TestConstants.TaskHub,
            };
            var extension = TestDurableTaskExtension.CreateWithProvider(options, durabilityProvider);
            extension.RegisterOrchestrator(new FunctionName(FunctionName), orchestratorInfo: null);
            var httpApiHandler = new HttpApiHandler(extension, NullLogger.Instance);

            HttpResponseMessage response = await httpApiHandler.HandleRequestAsync(
                new HttpRequestMessage(HttpMethod.Post, requestUri),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            string content = await response.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Contains("doesn't exist, is disabled, or is not an orchestrator function", error["Message"].ToString());
            orchestrationServiceClientMock.Verify(
                client => client.CreateTaskOrchestrationAsync(
                    It.IsAny<TaskMessage>(),
                    It.IsAny<OrchestrationStatus[]>()),
                Times.Never);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RestartInstance_Returns_HTTP_409_On_Invalid_Existing_Instance()
        {
            string testBadInstanceId = Guid.NewGuid().ToString("N");

            var startRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            startRequestUriBuilder.Path += $"/Instances/{testBadInstanceId}/restart";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = startRequestUriBuilder.Uri,
            };

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.RestartAsync(It.IsAny<string>(), It.IsAny<bool>()))
                .Throws(new OrchestrationAlreadyExistsException());

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.Conflict, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal("A non-terminal instance with this instance ID already exists.", error["Message"].ToString());
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData(TestConstants.RandomInstanceId, false)]
        [InlineData(TestConstants.RandomInstanceId, true)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StartNewInstance_Is_Success(string instanceId, bool hasContentHeader)
        {
            string testInstanceId = string.IsNullOrEmpty(instanceId) ? Guid.NewGuid().ToString("N") : instanceId;
            string testFunctionName = "TestOrchestrator";

            var startRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            startRequestUriBuilder.Path += $"/Orchestrators/{testFunctionName}";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = startRequestUriBuilder.Uri,
                Content = hasContentHeader
                    ? new StringContent("\"TestContent\"", Encoding.UTF8, "application/json")
                    : new StringContent("\"TestContent\""),
            };

            var testStatusQueryGetUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}?taskhub=SampleHubVS&connection=Storage&code=mykey";
            var testSendEventPostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testTerminatePostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/terminate?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testRewindPostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/rewind?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testRestartPostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/restart?taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testSuspendPostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/suspend?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testResumePostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/resume?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testResponse = testRequest.CreateResponse(
                HttpStatusCode.Accepted,
                new
                {
                    id = testInstanceId,
                    statusQueryGetUri = testStatusQueryGetUri,
                    sendEventPostUri = testSendEventPostUri,
                    terminatePostUri = testTerminatePostUri,
                    rewindPostUri = testRewindPostUri,
                    restartPostUri = testRestartPostUri,
                    suspendPostUri = testSuspendPostUri,
                    resumePostUri = testResumePostUri,
                });

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.StartNewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>()))
                .Returns(Task.FromResult(testInstanceId));

            clientMock
                .Setup(x => x.CreateCheckStatusResponse(It.IsAny<HttpRequestMessage>(), It.IsAny<string>(), false))
                .Returns(testResponse);

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.Accepted, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(status["id"], testInstanceId);
            Assert.Equal(status["statusQueryGetUri"], testStatusQueryGetUri);
            Assert.Equal(status["sendEventPostUri"], testSendEventPostUri);
            Assert.Equal(status["terminatePostUri"], testTerminatePostUri);
            Assert.Equal(status["rewindPostUri"], testRewindPostUri);
            Assert.Equal(status["restartPostUri"], testRestartPostUri);
            Assert.Equal(status["suspendPostUri"], testSuspendPostUri);
            Assert.Equal(status["resumePostUri"], testResumePostUri);
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData(TestConstants.RandomInstanceId, false)]
        [InlineData(TestConstants.RandomInstanceId, true)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StartNewInstanceAndWaitToComplete_Is_Success(string instanceId, bool hasContentHeader)
        {
            string testInstanceId = string.IsNullOrEmpty(instanceId) ? Guid.NewGuid().ToString("N") : instanceId;
            string testFunctionName = "TestOrchestrator";

            var startRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            startRequestUriBuilder.Path += $"/Orchestrators/{testFunctionName}";
            startRequestUriBuilder.Query = $"timeout=90&pollingInterval=10&{startRequestUriBuilder.Query.TrimStart('?')}";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = startRequestUriBuilder.Uri,
                Content = hasContentHeader
                    ? new StringContent("\"TestContent\"", Encoding.UTF8, "application/json")
                    : new StringContent("\"TestContent\""),
            };

            var testStatusQueryGetUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}?taskhub=SampleHubVS&connection=Storage&code=mykey";
            var testSendEventPostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/raiseEvent/{{eventName}}?taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testTerminatePostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/terminate?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testRewindPostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/rewind?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testRestartPostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/restart?taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testSuspendPostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/suspend?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testResumePostUri = $"{TestConstants.NotificationUrlBase}/instances/{testInstanceId}/resume?reason={{text}}&taskHub=SampleHubVS&connection=Storage&code=mykey";
            var testResponse = testRequest.CreateResponse(
                HttpStatusCode.Accepted,
                new
                {
                    id = testInstanceId,
                    statusQueryGetUri = testStatusQueryGetUri,
                    sendEventPostUri = testSendEventPostUri,
                    terminatePostUri = testTerminatePostUri,
                    rewindPostUri = testRewindPostUri,
                    restartPostUri = testRestartPostUri,
                    suspendPostUri = testSuspendPostUri,
                    resumePostUri = testResumePostUri,
                });

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.StartNewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>()))
                .Returns(Task.FromResult(testInstanceId));

            clientMock
                .Setup(x => x.WaitForCompletionOrCreateCheckStatusResponseAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<bool>()))
                .Returns(Task.FromResult(testResponse));

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.Accepted, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(status["id"], testInstanceId);
            Assert.Equal(status["statusQueryGetUri"], testStatusQueryGetUri);
            Assert.Equal(status["sendEventPostUri"], testSendEventPostUri);
            Assert.Equal(status["terminatePostUri"], testTerminatePostUri);
            Assert.Equal(status["rewindPostUri"], testRewindPostUri);
            Assert.Equal(status["restartPostUri"], testRestartPostUri);
            Assert.Equal(status["suspendPostUri"], testSuspendPostUri);
            Assert.Equal(status["resumePostUri"], testResumePostUri);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StartNewInstance_Returns_HTTP_400_On_Bad_JSON()
        {
            string testInstanceId = Guid.NewGuid().ToString("N");
            string testFunctionName = "TestOrchestrator";

            var startRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            startRequestUriBuilder.Path += $"/Orchestrators/{testFunctionName}";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = startRequestUriBuilder.Uri,
                Content = new StringContent("badly formatted JSON string", Encoding.UTF8, "application/json"),
            };

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.StartNewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>()))
                .Returns(Task.FromResult(testInstanceId));

            clientMock
                .Setup(x => x.CreateCheckStatusResponse(It.IsAny<HttpRequestMessage>(), It.IsAny<string>(), false))
                .Throws(new JsonReaderException());

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal("Invalid JSON content", error["Message"].ToString());
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StartNewInstance_Returns_HTTP_400_On_Missing_Function()
        {
            string testInstanceId = Guid.NewGuid().ToString("N");
            string testFunctionName = "NonexistentFunction";
            string exceptionMessage = $"The function '{testFunctionName}' doesn't exist, is disabled, or is not an orchestrator function. Additional info: ";

            var startRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            startRequestUriBuilder.Path += $"/Orchestrators/{testFunctionName}";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = startRequestUriBuilder.Uri,
                Content = new StringContent("\"TestContent\"", Encoding.UTF8, "application/json"),
            };

            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.StartNewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>()))
                .Throws(new ArgumentException(exceptionMessage));

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(exceptionMessage, error["Message"].ToString());
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StartNewInstance_Returns_HTTP_409_On_Existing_Orchestration()
        {
            string testInstanceId = Guid.NewGuid().ToString("N");
            string testFunctionName = "TestOrchestrator";

            var startRequestUriBuilder = new UriBuilder(TestConstants.NotificationUrl);
            startRequestUriBuilder.Path += $"/Orchestrators/{testFunctionName}";

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = startRequestUriBuilder.Uri,
                Content = new StringContent("\"TestContent\"", Encoding.UTF8, "application/json"),
            };

            string exceptionMessage = $"An orchestration with instance ID '{testInstanceId}' and status " +
                            $"'{OrchestrationStatus.Running}' already exists";
            var clientMock = new Mock<IDurableClient>();
            clientMock
                .Setup(x => x.StartNewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>()))
                .Throws(new OrchestrationAlreadyExistsException(exceptionMessage));

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.Conflict, actualResponse.StatusCode);
            var content = await actualResponse.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(exceptionMessage, error["Message"].ToString());
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetEntity_Returns_State_Or_HTTP_404(bool hasKey, bool exists)
        {
            string entity = "SomeEntity";
            string key = hasKey ? Guid.NewGuid().ToString("N") : "$";
            var uriBuilder = new UriBuilder(TestConstants.NotificationUrl);

            uriBuilder.Path += $"/entities/{entity}/{key}";

            if (key.Equals(EmptyEntityKeySymbol))
            {
                key = "";
            }

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = uriBuilder.Uri,
            };

            var entityId = new EntityId(entity, key);
            var result = new EntityStateResponse<JToken>() { EntityExists = exists, EntityState = exists ? new JObject() : null };
            var clientMock = new Mock<IDurableClient>(MockBehavior.Strict);

            clientMock
                    .Setup(x => x.ReadEntityStateAsync<JToken>(entityId, null, null))
                    .Returns(Task.FromResult(result));

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            if (exists)
            {
                Assert.Equal(HttpStatusCode.OK, actualResponse.StatusCode);

                var content = await actualResponse.Content.ReadAsStringAsync();
                Assert.Equal("{}", content);
            }
            else
            {
                Assert.Equal(HttpStatusCode.NotFound, actualResponse.StatusCode);
            }
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, false)]
        [InlineData(false, true, true)]
        [InlineData(true, false, false)]
        [InlineData(true, false, true)]
        [InlineData(true, true, false)]
        [InlineData(true, true, true)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task Entities_Query_Calls_ListEntitiesAsync(bool useNameFilter, bool fetchState, bool useContinuationToken)
        {
            // Build mock
            string entityName = Guid.NewGuid().ToString("N");

            var mockList = new List<DurableEntityStatus>
            {
                new DurableEntityStatus
                {
                    EntityId = new EntityId(entityName, "one"),
                    LastOperationTime = new DateTime(2018, 3, 10, 10, 10, 10, DateTimeKind.Utc),
                    State = 1,
                },
                new DurableEntityStatus
                {
                    EntityId = new EntityId(entityName, "two"),
                    LastOperationTime = new DateTime(2018, 3, 10, 10, 6, 10, DateTimeKind.Utc),
                    State = 2,
                },
            };

            if (!fetchState)
            {
                mockList.ForEach(status => status.State = null);
            }

            var lastOperationTimeFrom = new DateTime(2018, 3, 10, 10, 1, 0, DateTimeKind.Utc);
            var lastOperationTimeTo = new DateTime(2018, 3, 10, 10, 23, 59, DateTimeKind.Utc);
            var continuationToken = useContinuationToken ? Guid.NewGuid().ToString("N") : null;
            var pageSize = 2;

            var mockResult = new EntityQueryResult() { Entities = mockList, ContinuationToken = continuationToken };
            var clientMock = new Mock<IDurableClient>(MockBehavior.Strict);

            clientMock
                .Setup(x => x.ListEntitiesAsync(It.IsAny<EntityQuery>(), It.IsAny<CancellationToken>()))
                .Callback<EntityQuery, CancellationToken>((query, cancellationToken) =>
                {
                    // Ensure all query string parameters were correctly parsed
                    Assert.Equal(lastOperationTimeFrom, query.LastOperationFrom);
                    Assert.Equal(lastOperationTimeTo, query.LastOperationTo);
                    Assert.Equal(useNameFilter ? entityName : null, query.EntityName);
                    Assert.Equal(fetchState, query.FetchState);
                    Assert.Equal(continuationToken, query.ContinuationToken);
                    Assert.Equal(useContinuationToken ? continuationToken : null, query.ContinuationToken);
                    Assert.Equal(pageSize, query.PageSize);
                })
                .Returns(Task.FromResult(mockResult));

            // Build Uri
            var uriBuilder = new UriBuilder(TestConstants.NotificationUrl);

            if (useNameFilter)
            {
                uriBuilder.Path += $"/entities/{entityName}";
            }
            else
            {
                uriBuilder.Path += $"/entities/";
            }

            uriBuilder.Query += $"&lastOperationTimeFrom={WebUtility.UrlEncode(lastOperationTimeFrom.ToString("s"))}";
            uriBuilder.Query += $"&lastOperationTimeTo={WebUtility.UrlEncode(lastOperationTimeTo.ToString("s"))}";
            uriBuilder.Query += $"&fetchState={fetchState}";
            uriBuilder.Query += $"&top={pageSize}";

            var requestMessage = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = uriBuilder.Uri,
            };

            if (useContinuationToken)
            {
                requestMessage.Headers.Add("x-ms-continuation-token", continuationToken);
            }

            // Test HttpApiHandler response
            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            HttpResponseMessage responseMessage = await httpApiHandler.HandleRequestAsync(requestMessage, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode);
            clientMock.Verify(x => x.ListEntitiesAsync(It.IsAny<EntityQuery>(), It.IsAny<CancellationToken>()));

            var actual = JsonConvert.DeserializeObject<IList<DurableEntityStatus>>(await responseMessage.Content.ReadAsStringAsync());
            Assert.Equal(mockList.Count, actual.Count);

            Assert.Equal(entityName, actual[0].EntityId.EntityName);
            Assert.Equal("one", actual[0].EntityId.EntityKey);

            Assert.Equal(entityName, actual[1].EntityId.EntityName);
            Assert.Equal("two", actual[1].EntityId.EntityKey);

            if (fetchState)
            {
                Assert.Equal(1, (int)actual[0].State);
                Assert.Equal(2, (int)actual[1].State);
            }
            else
            {
                Assert.Equal(JTokenType.Null, actual[0].State.Type);
                Assert.Equal(JTokenType.Null, actual[1].State.Type);
            }
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, false, true, true)]
        [InlineData(false, false, true, false)]
        [InlineData(false, true, false)]
        [InlineData(false, true, true, true)]
        [InlineData(false, true, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, false, true, true)]
        [InlineData(true, false, true, false)]
        [InlineData(true, true, false)]
        [InlineData(true, true, true, true)]
        [InlineData(true, true, true, false)]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task SignalEntity_Is_Success(bool hasKey, bool hasOp, bool hasContent, bool hasJsonContent = false)
        {
            string entity = "SomeEntity";
            string key = hasKey ? Guid.NewGuid().ToString("N") : "";
            string operation = hasOp ? (hasJsonContent ? "jsonOp" : "stringOp") : "";
            string content = hasContent ? (hasJsonContent ? "{ \"someProperty\" : \"someValue\" }" : "text content") : "";

            var uriBuilder = new UriBuilder(TestConstants.NotificationUrl);

            uriBuilder.Path += $"/entities/{entity}";

            if (!string.IsNullOrEmpty(key))
            {
                uriBuilder.Path += $"/{key}";
            }

            if (!string.IsNullOrEmpty(operation))
            {
                uriBuilder.Query = $"op={operation}";
            }

            var testRequest = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = uriBuilder.Uri,
            };

            if (hasContent)
            {
                if (hasJsonContent)
                {
                    testRequest.Content = new StringContent(content, Encoding.UTF8, "application/json");
                }
                else
                {
                    testRequest.Content = new StringContent(content);
                }
            }

            var entityId = new EntityId(entity, key);

            var clientMock = new Mock<IDurableClient>(MockBehavior.Strict);

            if (hasContent)
            {
                if (hasJsonContent)
                {
                    clientMock
                       .Setup(x => x.SignalEntityAsync(entityId, operation, It.IsAny<JToken>(), null, null))
                       .Returns(Task.CompletedTask);
                }
                else
                {
                    clientMock
                        .Setup(x => x.SignalEntityAsync(entityId, operation, content, null, null))
                        .Returns(Task.CompletedTask);
                }
            }
            else
            {
                clientMock
                    .Setup(x => x.SignalEntityAsync(entityId, operation, null, null, null))
                    .Returns(Task.CompletedTask);
            }

            var httpApiHandler = new ExtendedHttpApiHandler(clientMock.Object);
            var actualResponse = await httpApiHandler.HandleRequestAsync(testRequest, CancellationToken.None);

            Assert.Equal(HttpStatusCode.Accepted, actualResponse.StatusCode);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetClientResponseLinks_Uses_Forwarded_Headers_When_Enabled()
        {
            // Arrange
            var options = new DurableTaskOptions
            {
                HttpSettings = new HttpOptions { UseForwardedHost = true },
                WebhookUriProviderOverride = () => new Uri(TestConstants.NotificationUrl),
            };

            var httpApiHandler = new HttpApiHandler(GetTestExtension(options), null);
            var request = new HttpRequestMessage
            {
                RequestUri = new Uri(TestConstants.RequestUri),
            };

            // Add headers that should be used
            string forwardedHost = "example.com";
            string forwardedProto = "https";
            request.Headers.Add("X-Forwarded-Host", forwardedHost);
            request.Headers.Add("X-Forwarded-Proto", forwardedProto);

            // Act
            var httpResponseMessage = httpApiHandler.CreateCheckStatusResponse(
                request,
                TestConstants.InstanceId,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                });

            // Assert
            var content = await httpResponseMessage.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.StartsWith($"{forwardedProto}://{forwardedHost}", (string)status["statusQueryGetUri"]);
            Assert.StartsWith($"{forwardedProto}://{forwardedHost}", (string)status["sendEventPostUri"]);
            Assert.StartsWith($"{forwardedProto}://{forwardedHost}", (string)status["terminatePostUri"]);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task GetClientResponseLinks_Ignores_Forwarded_Headers_When_Disabled()
        {
            // Arrange
            var options = new DurableTaskOptions
            {
                HttpSettings = new HttpOptions { UseForwardedHost = false },
                WebhookUriProviderOverride = () => new Uri(TestConstants.NotificationUrl),
            };

            var httpApiHandler = new HttpApiHandler(GetTestExtension(options), null);
            var request = new HttpRequestMessage
            {
                RequestUri = new Uri(TestConstants.RequestUri),
            };

            // Add headers that should be ignored
            request.Headers.Add("X-Forwarded-Host", "example.com");
            request.Headers.Add("X-Forwarded-Proto", "https");

            // Act
            var httpResponseMessage = httpApiHandler.CreateCheckStatusResponse(
                request,
                TestConstants.InstanceId,
                new DurableClientAttribute
                {
                    TaskHub = TestConstants.TaskHub,
                    ConnectionName = TestConstants.ConnectionName,
                });

            // Assert
            var content = await httpResponseMessage.Content.ReadAsStringAsync();
            var status = JsonConvert.DeserializeObject<JObject>(content);
            Assert.StartsWith("http://localhost:7071", (string)status["statusQueryGetUri"]);
            Assert.StartsWith("http://localhost:7071", (string)status["sendEventPostUri"]);
            Assert.StartsWith("http://localhost:7071", (string)status["terminatePostUri"]);
        }

        [Theory]
        [InlineData(null, null, null)] // No default, no query parameter
        [InlineData("4.0", null, "4.0")] // Default version used when no query parameter
        [InlineData("4.0", "5.2", "5.2")] // Query parameter overrides default
        [InlineData("4.0", "", "")] // Empty query parameter overrides default
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StartNewInstance_Calls_CreateTaskOrchestrationAsync_With_Correct_Version(
            string defaultVersion, string queryParameterVersion, string expectedVersion)
        {
            var functionName = "TestOrchestrator";
            var instanceId = Guid.NewGuid().ToString("N");
            var baseUri = $"http://localhost/runtime/webhooks/durabletask/orchestrators/{functionName}/{instanceId}";
            var requestUri = queryParameterVersion != null
                ? new Uri($"{baseUri}?version={queryParameterVersion}")
                : new Uri(baseUri);

            ExecutionStartedEvent capturedEvent = null;

            var orchestrationServiceMock = new Mock<IOrchestrationService>(MockBehavior.Strict);
            var orchestrationServiceClientMock = new Mock<IOrchestrationServiceClient>();

            orchestrationServiceClientMock
                .Setup(p => p.CreateTaskOrchestrationAsync(It.IsAny<TaskMessage>(), It.IsAny<OrchestrationStatus[]>()))
                .Callback<TaskMessage, OrchestrationStatus[]>((msg, _) =>
                {
                    capturedEvent = msg.Event as ExecutionStartedEvent;
                })
                .Returns(Task.CompletedTask);

            orchestrationServiceClientMock
                .Setup(p => p.GetOrchestrationStateAsync(instanceId, false))
                .ReturnsAsync(new List<OrchestrationState>());

            var durabilityProvider = new DurabilityProvider(
                "storageProviderName",
                orchestrationServiceMock.Object,
                orchestrationServiceClientMock.Object,
                TestConstants.ConnectionName);

            var options = new DurableTaskOptions
            {
                WebhookUriProviderOverride = () => new Uri("http://localhost/runtime/webhooks/durabletask"),
                HubName = TestConstants.TaskHub,
                DefaultVersion = defaultVersion,
            };

            var customExtension = TestDurableTaskExtension.CreateWithProvider(options, durabilityProvider);
            customExtension.RegisterOrchestrator(
                new FunctionName(functionName),
                new RegisteredFunctionInfo(executor: null, isOutOfProc: true));
            var handler = new HttpApiHandler(customExtension, NullLogger.Instance);
            var request = new HttpRequestMessage(HttpMethod.Post, requestUri);

            var response = await handler.HandleRequestAsync(request, CancellationToken.None);

            // Verify mock interactions
            orchestrationServiceClientMock.Verify(
                p => p.CreateTaskOrchestrationAsync(It.IsAny<TaskMessage>(), It.IsAny<OrchestrationStatus[]>()),
                Times.Once);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.NotNull(capturedEvent);
            Assert.Equal(expectedVersion, capturedEvent.Version);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StartNewInstance_Returns_HTTP_400_On_Disabled_Function()
        {
            const string FunctionName = "DisabledOrchestrator";
            var requestUri = new Uri(
                $"http://localhost/runtime/webhooks/durabletask/orchestrators/{FunctionName}");
            var orchestrationServiceMock = new Mock<IOrchestrationService>(MockBehavior.Strict);
            var orchestrationServiceClientMock = new Mock<IOrchestrationServiceClient>();
            orchestrationServiceClientMock
                .Setup(p => p.CreateTaskOrchestrationAsync(
                    It.IsAny<TaskMessage>(),
                    It.IsAny<OrchestrationStatus[]>()))
                .Returns(Task.CompletedTask);
            var durabilityProvider = new DurabilityProvider(
                "storageProviderName",
                orchestrationServiceMock.Object,
                orchestrationServiceClientMock.Object,
                TestConstants.ConnectionName);
            var options = new DurableTaskOptions
            {
                WebhookUriProviderOverride = () => new Uri("http://localhost/runtime/webhooks/durabletask"),
                HubName = TestConstants.TaskHub,
            };
            var extension = TestDurableTaskExtension.CreateWithProvider(options, durabilityProvider);
            extension.RegisterOrchestrator(new FunctionName(FunctionName), orchestratorInfo: null);
            var handler = new HttpApiHandler(extension, NullLogger.Instance);

            HttpResponseMessage response = await handler.HandleRequestAsync(
                new HttpRequestMessage(HttpMethod.Post, requestUri),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            string content = await response.Content.ReadAsStringAsync();
            Assert.Contains("doesn't exist, is disabled, or is not an orchestrator function", content);
            orchestrationServiceClientMock.Verify(
                p => p.CreateTaskOrchestrationAsync(
                    It.IsAny<TaskMessage>(),
                    It.IsAny<OrchestrationStatus[]>()),
                Times.Never);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StartNewInstance_CaseVariantTaskHub_DoesNotRejectLocallyDisabledFunction()
        {
            const string FunctionName = "DisabledOrchestrator";
            var requestUri = new Uri(
                $"http://localhost/runtime/webhooks/durabletask/orchestrators/{FunctionName}?taskHub=testhubname");
            var orchestrationServiceMock = new Mock<IOrchestrationService>(MockBehavior.Strict);
            var orchestrationServiceClientMock = new Mock<IOrchestrationServiceClient>();
            orchestrationServiceClientMock
                .Setup(p => p.CreateTaskOrchestrationAsync(
                    It.IsAny<TaskMessage>(),
                    It.IsAny<OrchestrationStatus[]>()))
                .Returns(Task.CompletedTask);
            var durabilityProvider = new DurabilityProvider(
                "storageProviderName",
                orchestrationServiceMock.Object,
                orchestrationServiceClientMock.Object,
                TestConstants.ConnectionName);
            var options = new DurableTaskOptions
            {
                WebhookUriProviderOverride = () => new Uri("http://localhost/runtime/webhooks/durabletask"),
                HubName = TestConstants.TaskHub,
            };
            var extension = TestDurableTaskExtension.CreateWithProvider(options, durabilityProvider);
            extension.RegisterOrchestrator(new FunctionName(FunctionName), orchestratorInfo: null);
            var handler = new HttpApiHandler(extension, NullLogger.Instance);

            HttpResponseMessage response = await handler.HandleRequestAsync(
                new HttpRequestMessage(HttpMethod.Post, requestUri),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            orchestrationServiceClientMock.Verify(
                p => p.CreateTaskOrchestrationAsync(
                    It.IsAny<TaskMessage>(),
                    It.IsAny<OrchestrationStatus[]>()),
                Times.Once);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task MakePrimary_Returns_HTTP_400_When_AppLease_Is_Disabled()
        {
            (HttpApiHandler handler, Mock<DurabilityProvider> provider) =
                CreateMakePrimaryHandler(useAppLease: false);
            provider
                .Setup(p => p.MakeCurrentAppPrimaryAsync())
                .Returns(Task.CompletedTask);

            HttpResponseMessage response = await handler.HandleRequestAsync(
                new HttpRequestMessage(
                    HttpMethod.Post,
                    "http://localhost/runtime/webhooks/durabletask/makeprimary"),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            string content = await response.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal(
                "Cannot make current app primary. This app is not using the AppLease feature.",
                error["Message"].ToString());
            provider.Verify(p => p.MakeCurrentAppPrimaryAsync(), Times.Never);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task MakePrimary_Returns_HTTP_200_When_AppLease_Is_Enabled()
        {
            (HttpApiHandler handler, Mock<DurabilityProvider> provider) =
                CreateMakePrimaryHandler(useAppLease: true);
            provider
                .Setup(p => p.MakeCurrentAppPrimaryAsync())
                .Returns(Task.CompletedTask);

            HttpResponseMessage response = await handler.HandleRequestAsync(
                new HttpRequestMessage(
                    HttpMethod.Post,
                    "http://localhost/runtime/webhooks/durabletask/makeprimary"),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            provider.Verify(p => p.MakeCurrentAppPrimaryAsync(), Times.Once);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task MakePrimary_Returns_HTTP_500_When_Provider_Fails()
        {
            (HttpApiHandler handler, Mock<DurabilityProvider> provider) =
                CreateMakePrimaryHandler(useAppLease: true);
            provider
                .Setup(p => p.MakeCurrentAppPrimaryAsync())
                .ThrowsAsync(new InvalidOperationException("Provider failure."));

            HttpResponseMessage response = await handler.HandleRequestAsync(
                new HttpRequestMessage(
                    HttpMethod.Post,
                    "http://localhost/runtime/webhooks/durabletask/makeprimary"),
                CancellationToken.None);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            string content = await response.Content.ReadAsStringAsync();
            var error = JsonConvert.DeserializeObject<JObject>(content);
            Assert.Equal("Something went wrong while processing your request", error["Message"].ToString());
            provider.Verify(p => p.MakeCurrentAppPrimaryAsync(), Times.Once);
        }

        [Theory]
        [InlineData("a b")]
        [InlineData("a+b")]
        [InlineData("a%20b")]
        [InlineData("a%2Bb")]
        [InlineData("a%2Fb")]
        [InlineData("%2E%2E")]
        [InlineData("100%")]
        [InlineData("guid:0")]
        [InlineData("a/b")]
        [InlineData("x/raiseEvent")]
        [InlineData("caf\u00e9")]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StrictLocalRpc_DecodesEachPathSegmentOnce(string value)
        {
            string encoded = Uri.EscapeDataString(value);
            var client = new Mock<IDurableClient>();
            client
                .Setup(x => x.GetStatusAsync(value, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .ReturnsAsync(new DurableOrchestrationStatus { InstanceId = value, RuntimeStatus = OrchestrationRuntimeStatus.Running });
            using var handler = new ExtendedHttpApiHandler(client.Object);
            using var httpClient = new HttpClient();
            await handler.StartLocalHttpServerAsync();
            try
            {
                Assert.True(handler.TryGetStrictRpcBaseUrl(out Uri baseUri));

                var statusUri = new Uri(baseUri, $"instances/{encoded}?showInput=false");
                using HttpResponseMessage status = await httpClient.GetAsync(statusUri);
                Assert.Equal(HttpStatusCode.Accepted, status.StatusCode);
                Assert.Equal(statusUri.AbsoluteUri, status.Headers.Location.AbsoluteUri);

                await httpClient.PostAsync(new Uri(baseUri, $"instances/{encoded}/terminate?reason=r"), null);
                client.Verify(x => x.TerminateAsync(value, "r"), Times.Once);

                await httpClient.PostAsync(
                    new Uri(baseUri, $"instances/{encoded}/raiseEvent/{encoded}"),
                    new StringContent("{}", Encoding.UTF8, "application/json"));
                client.Verify(x => x.RaiseEventAsync(value, value, It.IsAny<object>()), Times.Once);

                await httpClient.GetAsync(new Uri(baseUri, $"entities/counter/{encoded}"));
                client.Verify(
                    x => x.ReadEntityStateAsync<JToken>(new EntityId("counter", value), It.IsAny<string>(), It.IsAny<string>()),
                    Times.Once);
            }
            finally
            {
                await handler.StopLocalHttpServerAsync();
            }
        }

        [Theory]
        [InlineData("a%2520b", "a b")]
        [InlineData("a%2Bb", "a b")]
        [InlineData("a+b", "a b")]
        [InlineData("guid%25253A0", "guid:0")]
        [InlineData("a%25252Bb", "a+b")]
        [InlineData("a%25252520b", "a%20b")]
        [InlineData("a%252Bb", "a+b")]
        [InlineData("a%25252520b%252B", "a%20b+")]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task LegacyLocalRpc_PreservesDecodingThatReleasedSdksRelyOn(string encoded, string expected)
        {
            var client = new Mock<IDurableClient>();
            client
                .Setup(x => x.GetStatusAsync(expected, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .ReturnsAsync(new DurableOrchestrationStatus { InstanceId = expected, RuntimeStatus = OrchestrationRuntimeStatus.Running });
            using var handler = new ExtendedHttpApiHandler(client.Object);
            using var httpClient = new HttpClient();
            await handler.StartLocalHttpServerAsync();
            try
            {
                Assert.True(handler.TryGetRpcBaseUrl(out Uri baseUri));
                await httpClient.PostAsync(new Uri(baseUri, $"instances/{encoded}/terminate?reason=r"), null);
                client.Verify(x => x.TerminateAsync(expected, "r"), Times.Once);
            }
            finally
            {
                await handler.StopLocalHttpServerAsync();
            }
        }

        [Theory]
        [InlineData("GET", "instances//terminate")]
        [InlineData("POST", "instances/a/terminate/extra")]
        [InlineData("POST", "instances/a/raiseEvent")]
        [InlineData("POST", "orchestrators")]
        [InlineData("GET", "unknown/a")]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task StrictLocalRpc_RejectsUnmatchedRoutes(string method, string path)
        {
            var client = new Mock<IDurableClient>();
            using var handler = new ExtendedHttpApiHandler(client.Object);
            using var httpClient = new HttpClient();
            await handler.StartLocalHttpServerAsync();
            try
            {
                Assert.True(handler.TryGetStrictRpcBaseUrl(out Uri baseUri));
                using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(baseUri, path));
                using HttpResponseMessage response = await httpClient.SendAsync(request);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.Empty(client.Invocations);
            }
            finally
            {
                await handler.StopLocalHttpServerAsync();
            }
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ClientPayload_AdvertisesStrictRpcOnlyWhileListening()
        {
            using DurableTaskExtension extension = GetTestExtension();
            var client = new Mock<IDurableOrchestrationClient>();
            JObject GetPayload() => JObject.Parse(
                new BindingHelper(extension).DurableOrchestrationClientToString(client.Object, new DurableClientAttribute()));

            Assert.False(GetPayload().ContainsKey("strictRpcBaseUrl"));

            await extension.HttpApiHandler.StartLocalHttpServerAsync();
            try
            {
                JObject payload = GetPayload();
                Assert.Equal(
                    new Uri(new Uri((string)payload["rpcBaseUrl"]), "/durabletask-strict/").AbsoluteUri,
                    (string)payload["strictRpcBaseUrl"]);
            }
            finally
            {
                await extension.HttpApiHandler.StopLocalHttpServerAsync();
            }

            Assert.False(GetPayload().ContainsKey("strictRpcBaseUrl"));
        }

        private static (HttpApiHandler Handler, Mock<DurabilityProvider> Provider) CreateMakePrimaryHandler(
            bool useAppLease)
        {
            var orchestrationService = new Mock<IOrchestrationService>();
            var orchestrationServiceClient = new Mock<IOrchestrationServiceClient>();
            var provider = new Mock<DurabilityProvider>(
                "storageProviderName",
                orchestrationService.Object,
                orchestrationServiceClient.Object,
                TestConstants.ConnectionName);
            var options = new DurableTaskOptions
            {
                UseAppLease = useAppLease,
                WebhookUriProviderOverride = () =>
                    new Uri("http://localhost/runtime/webhooks/durabletask"),
                HubName = TestConstants.TaskHub,
            };
            var extension = TestDurableTaskExtension.CreateWithProvider(options, provider.Object);

            return (new HttpApiHandler(extension, NullLogger.Instance), provider);
        }

        private static DurableTaskExtension GetTestExtension()
        {
            var options = new DurableTaskOptions();
            options.WebhookUriProviderOverride = () => new Uri(TestConstants.NotificationUrl);
            options.HubName = "DurableFunctionsHub";

            return GetTestExtension(options);
        }

        private static DurableTaskExtension GetTestExtension(DurableTaskOptions options)
        {
            return TestDurableTaskExtension.CreateWithMockProvider(options, assertAttributeValues: true);
        }

        // Same as regular HTTP Api handler except you can specify a custom client object.
        internal class ExtendedHttpApiHandler : HttpApiHandler
        {
            public ExtendedHttpApiHandler(IDurableClient client, bool? excludeManagementKeyFromUrls = null)
                : base(CreateExtension(excludeManagementKeyFromUrls), null /* traceWriter */)
            {
                this.InnerClient = client;
            }

            internal IDurableClient InnerClient { get; set; }

            private static DurableTaskExtension CreateExtension(bool? excludeManagementKeyFromUrls)
            {
                var options = new DurableTaskOptions
                {
                    HubName = "DurableFunctionsHub",
                    WebhookUriProviderOverride = () => new Uri(TestConstants.NotificationUrl),
                };
                if (excludeManagementKeyFromUrls.HasValue)
                {
                    options.HttpSettings.ExcludeManagementKeyFromUrls = excludeManagementKeyFromUrls.Value;
                }

                return GetTestExtension(options);
            }

            protected override IDurableClient GetClient(DurableClientAttribute attribute)
            {
                return this.InnerClient;
            }
        }

        private class ChangingWebhookProvider
        {
            public Uri WebhookUri { get; set; }
        }

        private class TestDurableTaskExtension : DurableTaskExtension
        {
            private readonly DurabilityProvider durabilityProvider;
            private readonly bool assertAttributeValues;
            private readonly string expectedTaskHub;
            private readonly string expectedConnectionName;

            public TestDurableTaskExtension(
                DurableTaskOptions options,
                DurabilityProvider durabilityProvider,
                bool assertAttributeValues = false,
                string expectedTaskHub = null,
                string expectedConnectionName = null)
                : base(
                    new OptionsWrapper<DurableTaskOptions>(options),
                    new LoggerFactory(),
                    TestHelpers.GetTestNameResolver(),
                    new[]
                    {
                        new AzureStorageDurabilityProviderFactory(
                            new OptionsWrapper<DurableTaskOptions>(options),
                            new TestStorageServiceClientProviderFactory(),
                            TestHelpers.GetTestNameResolver(),
                            NullLoggerFactory.Instance,
                            TestHelpers.GetMockPlatformInformationService()),
                    },
                    new TestHostShutdownNotificationService(),
                    new DurableHttpMessageHandlerFactory(),
                    platformInformationService: TestHelpers.GetMockPlatformInformationService())
            {
                this.durabilityProvider = durabilityProvider;
                this.assertAttributeValues = assertAttributeValues;
                this.expectedTaskHub = expectedTaskHub;
                this.expectedConnectionName = expectedConnectionName;
            }

            protected internal override IDurableClient GetClient(DurableClientAttribute attribute)
            {
                if (this.assertAttributeValues)
                {
                    Assert.Equal(this.expectedTaskHub, attribute.TaskHub);
                    Assert.Equal(this.expectedConnectionName, attribute.ConnectionName);
                }

                return new DurableClientMock(this.durabilityProvider, this, attribute);
            }

            public static TestDurableTaskExtension CreateWithMockProvider(DurableTaskOptions options, bool assertAttributeValues = false)
            {
                var orchestrationServiceClientMock = new Mock<IOrchestrationServiceClient>();
                var orchestrationServiceMock = new Mock<IOrchestrationService>();
                var provider = new DurabilityProvider("Mock", orchestrationServiceMock.Object, orchestrationServiceClientMock.Object, "mock");
                return new TestDurableTaskExtension(
                    options,
                    provider,
                    assertAttributeValues,
                    TestConstants.TaskHub,
                    TestConstants.ConnectionName);
            }

            public static TestDurableTaskExtension CreateWithProvider(DurableTaskOptions options, DurabilityProvider provider)
            {
                return new TestDurableTaskExtension(options, provider);
            }
        }
    }
}
