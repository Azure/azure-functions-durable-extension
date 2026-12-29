// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DurableTask.Core;
using DurableTask.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.WebJobs.Host.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Tests
{
    public class TaskHttpActivityShimTests
    {
        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(null, true)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void BuiltInHandlerHonorsHostCookieSetting(bool? disableAutomaticCookies, bool useCookies)
        {
            var configuration = new Dictionary<string, string>();
            if (disableAutomaticCookies.HasValue)
            {
                configuration["AzureWebJobs:extensions:durableTask:httpSettings:disableAutomaticCookies"] =
                    disableAutomaticCookies.Value.ToString();
            }

            using IHost host = new HostBuilder()
                .ConfigureAppConfiguration(config => config.AddInMemoryCollection(configuration))
                .ConfigureWebJobs(webJobs => webJobs.AddDurableTask())
                .Build();
            var handlerFactory = host.Services.GetRequiredService<IDurableHttpMessageHandlerFactory>();
            using var handler = Assert.IsType<HttpClientHandler>(handlerFactory.CreateHttpMessageHandler());

            Assert.Equal(useCookies, handler.UseCookies);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task DisablingAutomaticCookiesPreservesExplicitCookiesAndResponseHeaders()
        {
            const string explicitCookie = "caller=explicit";
            const string responseCookie = "server=response; Path=/";
            var durableOptions = new DurableTaskOptions
            {
                HttpSettings = new HttpOptions { DisableAutomaticCookies = true },
            };
            var handlerFactory = new DurableHttpMessageHandlerFactory(new OptionsWrapper<DurableTaskOptions>(durableOptions));
            var handler = Assert.IsType<HttpClientHandler>(handlerFactory.CreateHttpMessageHandler());
            handler.UseProxy = false;
            using HttpClient client = new DurableHttpClientFactory().GetClient(handlerFactory);

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            await using var app = builder.Build();
            app.Run(context =>
            {
                if (context.Request.Path == "/start")
                {
                    context.Response.StatusCode = StatusCodes.Status202Accepted;
                    context.Response.Headers.SetCookie = responseCookie;
                    context.Response.Headers.Location = "/status";
                }

                return context.Response.WriteAsync(context.Request.Headers.Cookie.ToString());
            });
            using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StartAsync(startupTimeout.Token);

            var request = new DurableHttpRequest(
                HttpMethod.Get,
                new Uri(new Uri(app.Urls.Single()), "/start"),
                headers: new Dictionary<string, StringValues> { ["Cookie"] = explicitCookie },
                timeout: TimeSpan.FromSeconds(10));
            string initialResult = await RunActivityAsync(client, null, request: request);
            DurableHttpResponse initialResponse = JsonConvert.DeserializeObject<DurableHttpResponse>(initialResult);
            Assert.Equal(explicitCookie, initialResponse.Content);
            Assert.Equal(responseCookie, Assert.Single(initialResponse.Headers["Set-Cookie"]));

            DurableHttpRequest poll = DurableOrchestrationContext.CreateLocationPollRequest(request, initialResponse.Headers["Location"]);
            string pollResult = await RunActivityAsync(client, null, request: poll);
            DurableHttpResponse pollResponse = JsonConvert.DeserializeObject<DurableHttpResponse>(pollResult);
            Assert.Equal(explicitCookie, pollResponse.Content);
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(false, false, HttpStatusCode.Found)]
        [InlineData(false, true, HttpStatusCode.Found)]
        [InlineData(null, false, HttpStatusCode.Found)]
        [InlineData(true, false, HttpStatusCode.Found)]
        [InlineData(null, true, HttpStatusCode.NotModified)]
        [InlineData(true, true, HttpStatusCode.NotModified)]
        [InlineData(false, true, HttpStatusCode.NotModified)]
        public async Task BuiltInHandlerHonorsHostRedirectSetting(
            bool? allowAutoRedirect,
            bool useDefaultRetryPolicy,
            HttpStatusCode startStatus)
        {
            const string startPath = "/start";
            const string destinationPath = "/destination";
            var configuration = new Dictionary<string, string>
            {
                ["AzureWebJobs:extensions:durableTask:storageProvider:type"] = "Emulator",
            };
            if (allowAutoRedirect.HasValue)
            {
                configuration["AzureWebJobs:extensions:durableTask:httpSettings:allowAutoRedirect"] = allowAutoRedirect.Value.ToString();
            }

            using IHost host = new HostBuilder()
                .ConfigureAppConfiguration(config => config.AddInMemoryCollection(configuration))
                .ConfigureWebJobs(webJobs => webJobs.AddDurableTask())
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IDurabilityProviderFactory, EmulatorDurabilityProviderFactory>();
                    services.AddSingleton(TestHelpers.GetMockPlatformInformationService());
                })
                .Build();
            var handlerFactory = host.Services.GetRequiredService<IDurableHttpMessageHandlerFactory>();
            using var handler = Assert.IsType<HttpClientHandler>(handlerFactory.CreateHttpMessageHandler());
            handler.UseProxy = false;
            var extension = host.Services.GetServices<IExtensionConfigProvider>().OfType<DurableTaskExtension>().Single();

            var requests = new ConcurrentQueue<string>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            await using var app = builder.Build();
            app.Run(context =>
            {
                string path = context.Request.Path.Value;
                requests.Enqueue(path);
                context.Response.StatusCode = path switch
                {
                    startPath => (int)startStatus,
                    destinationPath => StatusCodes.Status200OK,
                    _ => StatusCodes.Status404NotFound,
                };
                if (path == startPath && startStatus == HttpStatusCode.Found)
                {
                    context.Response.Headers.Location = destinationPath;
                }

                return Task.CompletedTask;
            });
            using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StartAsync(startupTimeout.Token);

            var startUri = new Uri(new Uri(app.Urls.Single()), startPath);
            Assert.True(startUri.IsLoopback);
            var request = new DurableHttpRequest(
                HttpMethod.Get,
                startUri,
                timeout: TimeSpan.FromSeconds(10),
                httpRetryOptions: useDefaultRetryPolicy ? new HttpRetryOptions(TimeSpan.FromSeconds(1), 2) : null);
            var manager = (INameVersionObjectManager<TaskActivity>)extension;
            TaskActivity activity = manager.GetObject(HttpOptions.HttpTaskActivityReservedName, string.Empty);
            string input = extension.MessageDataConverter.Serialize(new[] { request });
            if (startStatus == HttpStatusCode.NotModified && allowAutoRedirect != false)
            {
                TaskFailureException failure = await Assert.ThrowsAsync<TaskFailureException>(() => activity.RunAsync(null, input));
                Assert.Equal(startStatus, Assert.IsType<HttpRequestException>(failure.InnerException).StatusCode);
                Assert.Equal(new[] { startPath }, requests.ToArray());
                return;
            }

            string result = await activity.RunAsync(null, input);
            DurableHttpResponse response = JsonConvert.DeserializeObject<DurableHttpResponse>(result);
            if (allowAutoRedirect == false)
            {
                Assert.Equal(new[] { startPath }, requests.ToArray());
                Assert.Equal(startStatus, response.StatusCode);
                if (startStatus == HttpStatusCode.Found)
                {
                    Assert.Equal(destinationPath, Assert.Single(response.Headers["Location"]));
                }
            }
            else
            {
                Assert.Equal(new[] { startPath, destinationPath }, requests.ToArray());
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(HttpStatusCode.OK, false)]
        [InlineData(HttpStatusCode.BadRequest, false)]
        [InlineData(HttpStatusCode.InternalServerError, false)]
        [InlineData(HttpStatusCode.Found, true)]
        public async Task ActivityDisposesResponseAfterSuccessOrRetryFailure(HttpStatusCode statusCode, bool explicitlyListStatusCode)
        {
            var retryOptions = new HttpRetryOptions(TimeSpan.FromSeconds(1), 2);
            if (explicitlyListStatusCode)
            {
                retryOptions.StatusCodesToRetry.Add(statusCode);
            }

            var request = new DurableHttpRequest(HttpMethod.Get, new Uri("http://localhost/request"), httpRetryOptions: retryOptions);
            using var response = new HttpResponseMessage(statusCode) { Content = new StringContent("response body") };
            HttpContent content = response.Content;
            using var handler = new CallbackHandler((_, _) => Task.FromResult(response));
            using HttpClient client = CreateClient(handler);

            if (statusCode == HttpStatusCode.OK)
            {
                string result = await RunActivityAsync(client, null, request: request);
                var durableResponse = JsonConvert.DeserializeObject<DurableHttpResponse>(result);
                Assert.Equal(statusCode, durableResponse.StatusCode);
                Assert.Equal("response body", durableResponse.Content);
            }
            else
            {
                TaskFailureException failure = await Assert.ThrowsAsync<TaskFailureException>(
                    () => RunActivityAsync(client, null, request: request));
                Assert.IsType<HttpRequestException>(failure.InnerException);
            }

            await Assert.ThrowsAsync<ObjectDisposedException>(() => content.ReadAsStringAsync());
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(false, false, false)]
        [InlineData(false, true, true)]
        [InlineData(true, false, true)]
        [InlineData(true, true, false)]
        [InlineData(true, true, true)]
        public async Task PollingUsesConfiguredTransport(bool filteringEnabled, bool configured, bool customFactory)
        {
            bool sent = false;
            using var handler = new CallbackHandler((request, _) =>
            {
                sent = true;
                Assert.Equal(!filteringEnabled || configured, request.Headers.Contains("X-Selected"));
                Assert.Equal(!filteringEnabled, request.Headers.Contains("X-Other"));
                return Task.FromResult(CreateResponse());
            });
            IDurableHttpMessageHandlerFactory handlerFactory = customFactory
                ? new CustomHandlerFactory(handler)
                : new DurableHttpMessageHandlerFactory(handler);
            using HttpClient client = new DurableHttpClientFactory().GetClient(handlerFactory);
            var original = new DurableHttpRequest(
                HttpMethod.Get,
                new Uri("https://start.example/start"),
                new System.Collections.Generic.Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
                {
                    { "X-Selected", "value" },
                    { "X-Other", "other" },
                })
            {
                EnableCrossOriginHeaderFiltering = filteringEnabled,
            };
            if (configured)
            {
                original.CrossOriginPollingHeaders = new System.Collections.Generic.Dictionary<string, string[]>
                {
                    { "https://poll.example", new[] { "X-Selected" } },
                };
            }

            DurableHttpRequest poll = DurableOrchestrationContext.CreateLocationPollRequest(original, "https://poll.example/status");
            string result = await RunActivityAsync(
                client,
                null,
                request: poll);

            Assert.True(sent);
            Assert.Equal(HttpStatusCode.OK, JsonConvert.DeserializeObject<DurableHttpResponse>(result).StatusCode);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void FactoryCachesClientWithoutTimeout()
        {
            var factory = new DurableHttpClientFactory();
            var handlerFactory = new DurableHttpMessageHandlerFactory();
            using HttpClient client = factory.GetClient(handlerFactory);

            Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
            Assert.Same(client, factory.GetClient(handlerFactory));
            Assert.NotEmpty(client.DefaultRequestHeaders.UserAgent);
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(null)]
        [InlineData(-1)]
        [InlineData(600000)]
        public async Task RequestCompletesWithoutChangingSharedClientTimeout(int? timeoutMilliseconds)
        {
            using var handler = new CallbackHandler((_, token) =>
            {
                Assert.True(token.CanBeCanceled);
                Assert.False(token.IsCancellationRequested);
                return Task.FromResult(CreateResponse());
            });
            using HttpClient client = CreateClient(handler);
            TimeSpan? timeout = timeoutMilliseconds.HasValue ? TimeSpan.FromMilliseconds(timeoutMilliseconds.Value) : null;

            string result = await RunActivityAsync(client, timeout);

            Assert.Equal(HttpStatusCode.OK, JsonConvert.DeserializeObject<DurableHttpResponse>(result).StatusCode);
            Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(0)]
        [InlineData(100)]
        public async Task ExpiredExplicitTimeoutPreservesCancellationCause(int timeoutMilliseconds)
        {
            using var handler = new CallbackHandler(async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return CreateResponse();
            });
            using HttpClient client = CreateClient(handler);
            TimeSpan timeout = TimeSpan.FromMilliseconds(timeoutMilliseconds);

            TaskFailureException failure = await Assert.ThrowsAsync<TaskFailureException>(
                () => RunActivityAsync(client, timeout).WaitAsync(TimeSpan.FromSeconds(10)));

            var timeoutException = Assert.IsType<TimeoutException>(failure.InnerException);
            var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(timeoutException.InnerException);
            Assert.True(cancellation.CancellationToken.IsCancellationRequested);
            Assert.Contains($"Reached user specified timeout: {timeout}.", timeoutException.Message);
            JObject cause = JObject.Parse(failure.Details);
            Assert.Equal(typeof(TimeoutException).FullName, cause["ClassName"]);
            Assert.NotEqual(JTokenType.Null, cause["InnerException"].Type);
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(null)]
        [InlineData(-1)]
        [InlineData(600000)]
        public async Task UnrelatedCancellationIsNotReportedAsTimeout(int? timeoutMilliseconds)
        {
            using var cancellationSource = new CancellationTokenSource();
            cancellationSource.Cancel();
            var cancellation = new OperationCanceledException("Unrelated handler cancellation", cancellationSource.Token);
            using var handler = new CallbackHandler((_, _) => Task.FromException<HttpResponseMessage>(cancellation));
            using HttpClient client = CreateClient(handler);
            TimeSpan? timeout = timeoutMilliseconds.HasValue ? TimeSpan.FromMilliseconds(timeoutMilliseconds.Value) : null;

            OperationCanceledException actual = await Assert.ThrowsAsync<OperationCanceledException>(
                () => RunActivityAsync(client, timeout));

            Assert.Same(cancellation, actual);
            Assert.DoesNotContain("Reached user specified timeout", actual.Message);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ConcurrentRequestTimeoutsAreIndependent()
        {
            var longRequestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLongRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken longRequestToken = default;
            using var handler = new CallbackHandler(async (request, token) =>
            {
                if (request.RequestUri.AbsolutePath == "/long")
                {
                    longRequestToken = token;
                    longRequestStarted.SetResult(true);
                    await releaseLongRequest.Task.WaitAsync(token);
                    return CreateResponse();
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return CreateResponse();
            });
            using HttpClient client = CreateClient(handler);
            Task<string> longRequest = RunActivityAsync(client, TimeSpan.FromMinutes(10), "long");
            try
            {
                await longRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                TaskFailureException failure = await Assert.ThrowsAsync<TaskFailureException>(
                    () => RunActivityAsync(client, TimeSpan.FromMilliseconds(100), "short").WaitAsync(TimeSpan.FromSeconds(10)));

                Assert.IsType<TimeoutException>(failure.InnerException);
                Assert.False(longRequest.IsCompleted);
                Assert.False(longRequestToken.IsCancellationRequested);
                Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
            }
            finally
            {
                releaseLongRequest.TrySetResult(true);
                await longRequest.WaitAsync(TimeSpan.FromSeconds(10));
            }

            Assert.Equal(HttpStatusCode.OK, JsonConvert.DeserializeObject<DurableHttpResponse>(await longRequest).StatusCode);
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(-2)]
        [InlineData(4294967295)]
        public async Task InvalidRequestTimeoutIsRejectedBeforeSending(long timeoutMilliseconds)
        {
            bool sent = false;
            using var handler = new CallbackHandler((_, _) =>
            {
                sent = true;
                return Task.FromResult(CreateResponse());
            });
            using HttpClient client = CreateClient(handler);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => RunActivityAsync(client, TimeSpan.FromMilliseconds(timeoutMilliseconds)));

            Assert.False(sent);
        }

        private static HttpClient CreateClient(HttpMessageHandler handler)
        {
            return new DurableHttpClientFactory().GetClient(new DurableHttpMessageHandlerFactory(handler));
        }

        private static HttpResponseMessage CreateResponse()
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        }

        private static async Task<string> RunActivityAsync(
            HttpClient client,
            TimeSpan? timeout,
            string path = "request",
            DurableHttpRequest request = null)
        {
            var options = new DurableTaskOptions();
            options.StorageProvider["type"] = "Emulator";
            using var extension = new DurableTaskExtension(
                new OptionsWrapper<DurableTaskOptions>(options),
                NullLoggerFactory.Instance,
                TestHelpers.GetTestNameResolver(),
                new[] { new EmulatorDurabilityProviderFactory() },
                new TestHostShutdownNotificationService(),
                platformInformationService: TestHelpers.GetMockPlatformInformationService());
            request ??= new DurableHttpRequest(
                HttpMethod.Get,
                new Uri("http://localhost/" + path),
                timeout: timeout);
            var activity = new TaskHttpActivityShim(extension, client);
            return await activity.RunAsync(null, extension.MessageDataConverter.Serialize(new[] { request }));
        }

        private sealed class CustomHandlerFactory : IDurableHttpMessageHandlerFactory
        {
            private readonly HttpMessageHandler handler;

            public CustomHandlerFactory(HttpMessageHandler handler)
            {
                this.handler = handler;
            }

            public HttpMessageHandler CreateHttpMessageHandler()
            {
                return this.handler;
            }
        }

        private sealed class CallbackHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback;

            public CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback)
            {
                this.callback = callback;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return this.callback(request, cancellationToken);
            }
        }
    }
}
