// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DurableTask.Core;
using DurableTask.Core.Query;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Azure.WebJobs.Extensions.DurableTask.Grpc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Xunit;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Tests
{
    public class ListInstanceIdsTests : IDisposable
    {
        private static readonly DateTime Completion = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly Mock<DurabilityProvider> provider;
        private readonly Mock<ServerCallContext> context = new Mock<ServerCallContext>();
        private readonly DurableTaskExtension extension;
        private readonly TaskHubGrpcServer server;

        public ListInstanceIdsTests()
        {
            var service = Mock.Of<IOrchestrationService>();
            var client = Mock.Of<IOrchestrationServiceClient>();
            this.provider = new Mock<DurabilityProvider>("Test", service, client, "OtherConnection") { CallBase = true };
            var factory = new Mock<IDurabilityProviderFactory>();
            factory.SetupGet(f => f.Name).Returns(AzureStorageDurabilityProviderFactory.ProviderName);
            factory.Setup(f => f.GetDurabilityProvider()).Returns(new DurabilityProvider("Default", service, client, "DefaultConnection"));
            factory.Setup(f => f.GetDurabilityProvider(It.Is<DurableClientAttribute>(
                a => a.TaskHub == "OtherHub" && a.ConnectionName == "OtherConnection"))).Returns(this.provider.Object);
            this.extension = new DurableTaskExtension(
                new OptionsWrapper<DurableTaskOptions>(new DurableTaskOptions { HubName = "DefaultHub" }),
                NullLoggerFactory.Instance,
                TestHelpers.GetTestNameResolver(),
                new[] { factory.Object },
                new TestHostShutdownNotificationService(),
                platformInformationService: TestHelpers.GetMockPlatformInformationService(language: WorkerRuntimeType.DotNet));
            this.server = new TaskHubGrpcServer(this.extension);
            this.context.Protected().SetupGet<Metadata>("RequestHeadersCore").Returns(
                new Metadata { { "Durable-TaskHub", "OtherHub" }, { "Durable-ConnectionName", "OtherConnection" } });
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task OrdersAcrossStoragePagesAndResumesWithinATimestamp()
        {
            this.SetPage(null, "empty", State("0", Completion.AddTicks(2)), State("a", Completion.AddTicks(1)));
            this.SetPage("empty", "more");
            this.SetPage("more", null, State("z", Completion), State("Z:\u96ea", Completion.AddTicks(1)));
            var request = new P.ListInstanceIdsRequest { PageSize = 2, LastInstanceKey = string.Empty };

            P.ListInstanceIdsResponse first = await this.ListAsync(request);
            Assert.Equal(new[] { "z", "Z:\u96ea" }, first.InstanceIds);
            Assert.False(string.IsNullOrEmpty(first.LastInstanceKey));

            request.LastInstanceKey = first.LastInstanceKey;
            P.ListInstanceIdsResponse second = await this.ListAsync(request);
            Assert.Equal(new[] { "a", "0" }, second.InstanceIds);

            request.LastInstanceKey = second.LastInstanceKey;
            P.ListInstanceIdsResponse end = await this.ListAsync(request);
            Assert.Empty(end.InstanceIds);
            Assert.Null(end.LastInstanceKey);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ShortPageBookmarkFindsEarlierStartedLowerIdAfterAnIdlePoll()
        {
            var earlierStart = State("a", default, OrchestrationStatus.Running);
            earlierStart.CreatedTime = Completion.AddDays(-10);
            this.SetPage(null, null, earlierStart, State("z", Completion));
            var request = new P.ListInstanceIdsRequest { CompletedTimeFrom = Completion.ToTimestamp() };

            P.ListInstanceIdsResponse first = await this.ListAsync(request);
            Assert.Equal(new[] { "z" }, first.InstanceIds);
            request.LastInstanceKey = first.LastInstanceKey;
            Assert.Empty((await this.ListAsync(request)).InstanceIds);

            earlierStart.OrchestrationStatus = OrchestrationStatus.Terminated;
            earlierStart.CompletedTime = Completion.AddSeconds(1);
            Assert.Equal(new[] { "a" }, (await this.ListAsync(request)).InstanceIds);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task DefersCompletionsDuringTheScanUntilBothPartitionsCanBeReadAgain()
        {
            var request = new P.ListInstanceIdsRequest();
            this.SetPage(null, "next", State("previous", Completion.AddSeconds(-1)));
            this.SetPage("next", null, State("z", Completion.AddMilliseconds(1)));
            P.ListInstanceIdsResponse first = await ListInstanceIdsQuery.ExecuteAsync(this.provider.Object, request, Completion, default);
            Assert.Equal(new[] { "previous" }, first.InstanceIds);

            // The first partition changed after it was scanned but before the second one completed.
            this.SetPage(null, "next", State("a", Completion), State("previous", Completion.AddSeconds(-1)));
            request.LastInstanceKey = first.LastInstanceKey;
            P.ListInstanceIdsResponse next = await ListInstanceIdsQuery.ExecuteAsync(this.provider.Object, request, Completion.AddSeconds(1), default);
            Assert.Equal(new[] { "a", "z" }, next.InstanceIds);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task FiltersByTerminalStatusAndInclusiveCompletionBounds()
        {
            this.SetPage(
                null,
                null,
                State("before", Completion.AddTicks(-1), OrchestrationStatus.Failed),
                State("lower", Completion, OrchestrationStatus.Failed),
                State("other-status", Completion),
                State("upper", Completion.AddTicks(1), OrchestrationStatus.Failed),
                State("after", Completion.AddTicks(2), OrchestrationStatus.Failed));
            var request = new P.ListInstanceIdsRequest
            {
                RuntimeStatus = { P.OrchestrationStatus.Failed },
                CompletedTimeFrom = Completion.ToTimestamp(),
                CompletedTimeTo = Completion.AddTicks(1).ToTimestamp(),
            };

            P.ListInstanceIdsResponse page = await this.ListAsync(request);
            Assert.Equal(new[] { "lower", "upper" }, page.InstanceIds);
            this.provider.Verify(p => p.GetInstanceCompletionPageAsync(
                It.Is<IEnumerable<OrchestrationStatus>>(s => s.Single() == OrchestrationStatus.Failed), null, default));
            request.LastInstanceKey = page.LastInstanceKey;
            Assert.Empty((await this.ListAsync(request)).InstanceIds);

            request.LastInstanceKey = null;
            request.CompletedTimeFrom.Nanos++;
            Assert.Equal(new[] { "upper" }, (await this.ListAsync(request)).InstanceIds);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task InvalidArgumentsFailBeforeQueryingStorage()
        {
            var invalidRequests = new[]
            {
                new P.ListInstanceIdsRequest { PageSize = -1 },
                new P.ListInstanceIdsRequest { PageSize = 1001 },
                new P.ListInstanceIdsRequest { LastInstanceKey = "not a bookmark" },
                new P.ListInstanceIdsRequest { LastInstanceKey = "e30=" }, // Base64 for an empty JSON object.
                new P.ListInstanceIdsRequest { RuntimeStatus = { P.OrchestrationStatus.ContinuedAsNew } },
                new P.ListInstanceIdsRequest { RuntimeStatus = { (P.OrchestrationStatus)99 } },
                new P.ListInstanceIdsRequest { CompletedTimeFrom = new Timestamp { Nanos = -1 } },
                new P.ListInstanceIdsRequest { CompletedTimeFrom = Completion.ToTimestamp(), CompletedTimeTo = Completion.AddTicks(-1).ToTimestamp() },
            };
            foreach (P.ListInstanceIdsRequest request in invalidRequests)
            {
                RpcException error = await Assert.ThrowsAsync<RpcException>(() => this.ListAsync(request));
                Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
            }

            this.provider.VerifyNoOtherCalls();
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task MissingCompletionTimeDoesNotAdvanceTheBookmark()
        {
            this.SetPage(null, "more", State("good", Completion));
            this.SetPage("more", null, State("missing", default));
            RpcException error = await Assert.ThrowsAsync<RpcException>(() => this.ListAsync(new P.ListInstanceIdsRequest { PageSize = 1 }));
            Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ProviderWithoutCompletionQueriesReturnsUnimplemented()
        {
            RpcException error = await Assert.ThrowsAsync<RpcException>(() => this.ListAsync(new P.ListInstanceIdsRequest()));
            Assert.Equal(StatusCode.Unimplemented, error.StatusCode);
            Assert.Contains("ListInstanceIds", error.Status.Detail);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task CancellationStopsTheScanBeforeReadingTheNextPage()
        {
            using var cancellation = new CancellationTokenSource();
            this.context.Protected().SetupGet<CancellationToken>("CancellationTokenCore").Returns(cancellation.Token);
            this.provider.Setup(p => p.GetInstanceCompletionPageAsync(It.IsAny<IEnumerable<OrchestrationStatus>>(), null, cancellation.Token))
                .Callback(cancellation.Cancel)
                .ReturnsAsync(new OrchestrationQueryResult(Array.Empty<OrchestrationState>(), "more"));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this.ListAsync(new P.ListInstanceIdsRequest()));
            Assert.Single(this.provider.Invocations);
        }

        public void Dispose() => this.extension.Dispose();

        private static OrchestrationState State(string id, DateTime completed, OrchestrationStatus status = OrchestrationStatus.Completed) =>
            new OrchestrationState
            {
                OrchestrationInstance = new OrchestrationInstance { InstanceId = id },
                OrchestrationStatus = status,
                CreatedTime = Completion.AddDays(-1),
                LastUpdatedTime = Completion.AddDays(1),
                CompletedTime = completed,
            };

        private void SetPage(string token, string nextToken, params OrchestrationState[] states)
        {
            this.provider.Setup(p => p.GetInstanceCompletionPageAsync(It.IsAny<IEnumerable<OrchestrationStatus>>(), token, default))
                .ReturnsAsync(new OrchestrationQueryResult(states, nextToken));
        }

        private Task<P.ListInstanceIdsResponse> ListAsync(P.ListInstanceIdsRequest request) => this.server.ListInstanceIds(request, this.context.Object);
    }
}
