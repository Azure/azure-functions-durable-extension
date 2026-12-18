// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Queues;
using DurableTask.AzureStorage;
using DurableTask.Core;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Azure.WebJobs.Extensions.DurableTask.Grpc;
using Microsoft.Azure.WebJobs.Extensions.DurableTask.Storage;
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
        private readonly Dictionary<string, DurableStatusQueryResult> pages = new Dictionary<string, DurableStatusQueryResult>();
        private readonly IndexStorage storage = new IndexStorage();
        private readonly HttpClient http;
        private int pageReads;
        private int rowReads;
        private Action onPageRead;

        public ListInstanceIdsTests()
        {
            var service = Mock.Of<IOrchestrationService>();
            var client = Mock.Of<IOrchestrationServiceClient>();
            this.provider = new Mock<DurabilityProvider>("Test", service, client, "OtherConnection") { CallBase = true };
            this.http = new HttpClient(this.storage);
            var options = new BlobClientOptions { Transport = new HttpClientTransport(this.http) };
            var blob = new BlockBlobClient(new Uri("https://storage.example/hub-applease/index"), options);

            // Recreate the index on every RPC. Only the caller's bookmark and the
            // conditional Blob requests can carry state across hosts.
            this.provider.Setup(p => p.ListInstanceIdsAsync(It.IsAny<ListInstanceIdsQuery>(), It.IsAny<CancellationToken>()))
                .Returns((ListInstanceIdsQuery query, CancellationToken token) =>
                    new AzureStorageCompletionIndex(blob, this.ReadPageAsync).ListAsync(query, token));
            var factory = new Mock<IDurabilityProviderFactory>();
            factory.SetupGet(f => f.Name).Returns(AzureStorageDurabilityProviderFactory.ProviderName);
            factory.Setup(f => f.GetDurabilityProvider()).Returns(new DurabilityProvider("Default", service, client, "DefaultConnection"));
            factory.Setup(f => f.GetDurabilityProvider(It.Is<DurableClientAttribute>(
                a => a.TaskHub == "OtherHub" && a.ConnectionName == "OtherConnection"))).Returns(this.provider.Object);
            this.extension = CreateExtension(new DurableTaskOptions { HubName = "DefaultHub" }, factory.Object);
            this.server = new TaskHubGrpcServer(this.extension);
            this.context.Protected().SetupGet<Metadata>("RequestHeadersCore").Returns(
                new Metadata { { "Durable-TaskHub", "OtherHub" }, { "Durable-ConnectionName", "OtherConnection" } });
        }

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(false, false, "storage.example")]
        [InlineData(true, false, "otherconnection.example")]
        [InlineData(false, true, "tracking.example")]
        [InlineData(true, true, "tracking.example")]
        public async Task FactoryRoutesIndexAndTerminalQueryToTheSameStore(bool external, bool tracking, string account)
        {
            var storage = new HubStorage { InnerHandler = new IndexStorage() };
            using var http = new HttpClient(storage);
            var transport = new HttpClientTransport(http);
            static string Connection(string name) => $"UseDevelopmentStorage=true;DevelopmentStorageProxyUri=https://{name}.example";
            var clients = new Mock<IStorageServiceClientProviderFactory>();
            clients.Setup(c => c.GetBlobClientProvider(It.IsAny<string>())).Returns((string name) =>
                StorageServiceClientProvider.ForBlob(Connection(name), new BlobClientOptions { Transport = transport }));
            clients.Setup(c => c.GetQueueClientProvider(It.IsAny<string>())).Returns((string name) =>
                StorageServiceClientProvider.ForQueue(Connection(name), new QueueClientOptions { Transport = transport }));
            clients.Setup(c => c.GetTableClientProvider(It.IsAny<string>())).Returns((string name) =>
                StorageServiceClientProvider.ForTable(Connection(name), new TableClientOptions { Transport = transport }));
            var options = new DurableTaskOptions { HubName = "DefaultHub" };
            if (tracking)
            {
                options.StorageProvider["trackingStoreConnectionName"] = "Tracking";
                options.StorageProvider["trackingStoreNamePrefix"] = "Shared";
            }

            var factory = new AzureStorageDurabilityProviderFactory(
                new OptionsWrapper<DurableTaskOptions>(options),
                clients.Object,
                TestHelpers.GetTestNameResolver(),
                NullLoggerFactory.Instance,
                TestHelpers.GetMockPlatformInformationService());
            using var extension = CreateExtension(options, factory);
            if (!external)
            {
                this.context.Protected().SetupGet<Metadata>("RequestHeadersCore").Returns(new Metadata());
            }

            var request = new P.ListInstanceIdsRequest { RuntimeStatus = { P.OrchestrationStatus.Failed } };
            var page = await new TaskHubGrpcServer(extension).ListInstanceIds(request, this.context.Object);

            Assert.Equal(new[] { "result" }, page.InstanceIds);
            string hub = external ? "OtherHub" : "DefaultHub";
            string prefix = tracking ? "Shared" : hub;
            Assert.Equal(account, storage.Index.Host);
            Assert.EndsWith($"/{hub.ToLowerInvariant()}-applease/list-instance-ids/v1/{prefix}", storage.Index.AbsolutePath);
            Assert.Equal(account, storage.Table.Host);
            Assert.EndsWith($"/{prefix}Instances()", storage.Table.AbsolutePath);
            var parameters = HttpUtility.ParseQueryString(storage.Table.Query);
            Assert.Equal(
                "(RuntimeStatus eq 'Completed' or RuntimeStatus eq 'Failed' or RuntimeStatus eq 'Canceled' or RuntimeStatus eq 'Terminated')" +
                (tracking ? $" and (TaskHubName eq '{hub}')" : string.Empty) +
                " and (PartitionKey lt '@' or PartitionKey ge 'A')",
                parameters["$filter"]);
            string[] columns = parameters["$select"].Split(',');
            Assert.Contains("CompletedTime", columns);
            Assert.DoesNotContain("Input", columns);
            Assert.DoesNotContain("Output", columns);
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
            Assert.Equal(3, this.pageReads);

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
        public async Task ReconcilesEarlierCompletionsThatBecomeVisibleAfterTheBookmark()
        {
            var request = new P.ListInstanceIdsRequest();
            this.SetPage(null, "empty");
            this.SetPage("empty", "last");
            this.SetPage("last", null, State("z", Completion.AddSeconds(2)));
            P.ListInstanceIdsResponse first = await this.ListAsync(request);
            Assert.Equal(new[] { "z" }, first.InstanceIds);
            request.LastInstanceKey = first.LastInstanceKey;

            // Both times precede both scans. DTFx only now commits the earlier row.
            this.SetPage(null, "empty", State("a", Completion.AddSeconds(1)));
            P.ListInstanceIdsResponse next = await this.ListAsync(request);
            Assert.Equal(new[] { "a" }, next.InstanceIds);
            Assert.Equal(next, await this.ListAsync(request));
            Assert.Equal(new[] { "a", "z" }, (await this.ListAsync(new P.ListInstanceIdsRequest())).InstanceIds);

            request.LastInstanceKey = next.LastInstanceKey;
            Assert.Empty((await this.ListAsync(request)).InstanceIds);
            this.SetPage(null, "empty", State("a", Completion.AddSeconds(1)), State("b", Completion.AddSeconds(2)));
            Assert.Equal(new[] { "b" }, (await this.ListAsync(request)).InstanceIds);
            request.LastInstanceKey = first.LastInstanceKey;
            Assert.Equal(next, await this.ListAsync(request));
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task RetryingATailPageAfterAnUnrelatedRefreshReturnsTheSameBookmark()
        {
            var request = new P.ListInstanceIdsRequest { RuntimeStatus = { P.OrchestrationStatus.Completed } };
            this.SetPage(null, null, State("z", Completion));
            request.LastInstanceKey = (await this.ListAsync(request)).LastInstanceKey;
            this.SetPage(null, "next", State("a", Completion));
            this.SetPage("next", null, State("z", Completion));
            P.ListInstanceIdsResponse result = await this.ListAsync(request);
            Assert.Equal(new[] { "a" }, result.InstanceIds);

            this.SetPage("next", null, State("failed", Completion, OrchestrationStatus.Failed), State("z", Completion));
            await this.ListAsync(new P.ListInstanceIdsRequest { RuntimeStatus = { P.OrchestrationStatus.Failed } });
            Assert.Equal(result, await this.ListAsync(request));
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task BoundedWindowIncludesVisibleSubMillisecondCompletionRegardlessOfHostClock()
        {
            // The request ends in the same millisecond as the visible row. The
            // caller's upper bound, not the reading host's clock, defines the window.
            DateTime second = Completion.AddYears(100);
            this.SetPage(null, null, State("x", second.AddTicks(2000)), State("late", second.AddTicks(5001)));
            var request = new P.ListInstanceIdsRequest { CompletedTimeTo = second.AddTicks(5000).ToTimestamp() };
            Assert.Equal(new[] { "x" }, (await this.ListAsync(request)).InstanceIds);
            Assert.Equal(new[] { "x" }, (await this.ListAsync(request)).InstanceIds);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task BoundedDrainFinishesReconciliationBeforeSignalingExhaustion()
        {
            this.SetPage(null, "2", State("z", Completion));
            this.SetPage("2", "3");
            this.SetPage("3", "4");
            this.SetPage("4", "5");
            this.SetPage("5", null);
            var request = new P.ListInstanceIdsRequest { CompletedTimeTo = Completion.ToTimestamp() };
            request.LastInstanceKey = (await this.ListAsync(request)).LastInstanceKey;
            this.SetPage("5", null, State("a", Completion.AddTicks(-1)));
            Assert.Equal(new[] { "a" }, (await this.ListAsync(request)).InstanceIds);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task IndependentReadersResumeAfterARefreshMovesThePageAndCompactsAPurge()
        {
            OrchestrationState[] rows = Enumerable.Range(0, 1000).Select(i => State($"id{i:D4}", Completion)).ToArray();
            this.SetPage(null, null, rows);
            var completed = new P.ListInstanceIdsRequest { RuntimeStatus = { P.OrchestrationStatus.Completed }, PageSize = 500 };
            P.ListInstanceIdsResponse first = await this.ListAsync(completed);
            Assert.Equal("id0499", first.InstanceIds.Last());
            completed.LastInstanceKey = first.LastInstanceKey;

            this.SetPage(null, "rows", State("aaa", Completion), State("failure", Completion, OrchestrationStatus.Failed));
            this.SetPage("rows", null, rows.Where(r => r.OrchestrationInstance.InstanceId != "id0500").ToArray());
            var failed = new P.ListInstanceIdsRequest { RuntimeStatus = { P.OrchestrationStatus.Failed } };
            P.ListInstanceIdsResponse other = await this.ListAsync(failed);
            Assert.Equal(new[] { "failure" }, other.InstanceIds);

            P.ListInstanceIdsResponse second = await this.ListAsync(completed);
            Assert.Equal(rows.Skip(501).Select(r => r.OrchestrationInstance.InstanceId), second.InstanceIds);
            Assert.Equal(second, await this.ListAsync(completed));
            completed.LastInstanceKey = second.LastInstanceKey;
            Assert.Equal(new[] { "aaa" }, (await this.ListAsync(completed)).InstanceIds);
            failed.LastInstanceKey = other.LastInstanceKey;
            Assert.Empty((await this.ListAsync(failed)).InstanceIds);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ConcurrentPublisherRetriesOriginalBookmarkWithoutOverwritingTheWinner()
        {
            this.SetPage(null, null, State("z", Completion));
            var request = new P.ListInstanceIdsRequest();
            request.LastInstanceKey = (await this.ListAsync(request)).LastInstanceKey;
            this.SetPage(null, null, State("a", Completion), State("z", Completion));
            P.ListInstanceIdsResponse winner = null;
            this.storage.BeforeWrite = async () =>
            {
                this.SetPage(null, null, State("a", Completion), State("b", Completion), State("z", Completion));
                winner = await this.ListAsync(request);
            };

            P.ListInstanceIdsResponse retried = await this.ListAsync(request);
            Assert.Equal(new[] { "a", "b" }, retried.InstanceIds);
            Assert.Equal(winner, retried);
            Assert.Equal(2, this.storage.Uploads);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task BookmarkRejectsChangedFiltersAndMissingOrRecreatedIndex()
        {
            this.SetPage(null, null, State("z", Completion));
            var request = new P.ListInstanceIdsRequest();
            request.LastInstanceKey = (await this.ListAsync(request)).LastInstanceKey;
            request.CompletedTimeFrom = Completion.ToTimestamp();
            Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(() => this.ListAsync(request))).StatusCode);
            request.CompletedTimeFrom = null;
            request.RuntimeStatus.Add(P.OrchestrationStatus.Completed);
            Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(() => this.ListAsync(request))).StatusCode);
            request.RuntimeStatus.Clear();

            this.storage.CorruptMetadata();
            Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => this.ListAsync(request))).StatusCode);
            this.storage.Delete();
            Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => this.ListAsync(request))).StatusCode);
            Assert.Equal(1, this.pageReads);
            await this.ListAsync(new P.ListInstanceIdsRequest());
            Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => this.ListAsync(request))).StatusCode);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task PagesUseRangesAndAnIdleSweepOnlyUpdatesMetadata()
        {
            const int count = 10000;
            this.SetHistory(count);
            var request = new P.ListInstanceIdsRequest { PageSize = 100 };
            for (int skip = 0; skip < count; skip += request.PageSize)
            {
                P.ListInstanceIdsResponse page = await this.ListAsync(request);
                Assert.Equal(Enumerable.Range(skip, request.PageSize).Select(i => $"id{count - i - 1:D6}"), page.InstanceIds);
                request.LastInstanceKey = page.LastInstanceKey;
            }

            Assert.Equal(count, this.rowReads);
            Assert.Equal(1, this.storage.Uploads);
            Assert.InRange(this.storage.BytesRead, this.storage.Size, 3L * this.storage.Size);
            int ranges = this.storage.RangeReads;
            Assert.InRange(ranges, count / request.PageSize, 2 * count / request.PageSize);
            Assert.True(this.storage.Requests <= (4 * count / request.PageSize) + 1);

            int reads = this.rowReads;
            do
            {
                int before = this.pageReads;
                int blobRequests = this.storage.Requests;
                P.ListInstanceIdsResponse idle = await this.ListAsync(request);
                Assert.Empty(idle.InstanceIds);
                Assert.Null(idle.LastInstanceKey);
                Assert.InRange(this.pageReads - before, 1, 4);
                Assert.InRange(this.storage.Requests - blobRequests, 1, 2);
            }
            while (this.rowReads - reads < count);

            Assert.Equal(2 * count, this.rowReads);
            Assert.Equal(ranges, this.storage.RangeReads);
            Assert.Equal(1, this.storage.Uploads);
            Assert.True(this.storage.MetadataWrites > 0);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task EmptyTailAdvancesSharedScanWithoutACallerBookmark()
        {
            this.SetHistory(5000);
            var request = new P.ListInstanceIdsRequest { CompletedTimeFrom = Completion.AddMinutes(1).ToTimestamp() };
            Assert.Empty((await this.ListAsync(request)).InstanceIds);
            Assert.Equal(5, this.pageReads);
            Assert.Empty((await this.ListAsync(request)).InstanceIds);
            Assert.InRange(this.pageReads, 6, 9);
            Assert.Equal(0, this.storage.RangeReads);
            Assert.Equal(1, this.storage.Uploads);

            this.SetPage("4000", null, State("new", Completion.AddMinutes(2)));
            Assert.Equal(new[] { "new" }, (await this.ListAsync(request)).InstanceIds);
            Assert.Equal(2, this.storage.Uploads);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task UnchangedFullRefreshDuringAnIdleSweepReadsWithTheUpdatedETag()
        {
            this.SetHistory(5000);
            var tail = new P.ListInstanceIdsRequest { CompletedTimeFrom = Completion.AddMinutes(1).ToTimestamp() };
            Assert.Empty((await this.ListAsync(tail)).InstanceIds);
            Assert.Empty((await this.ListAsync(tail)).InstanceIds);
            Assert.Equal(9, this.pageReads);

            var request = new P.ListInstanceIdsRequest { PageSize = 1 };
            Assert.Equal(new[] { "id004999" }, (await this.ListAsync(request)).InstanceIds);
            Assert.Equal(14, this.pageReads);
            Assert.Equal(1, this.storage.Uploads);
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task IdleFiltersSkipAnOlderBatchWithoutRereadingTheIndex()
        {
            var seen = State("seen", Completion.AddSeconds(2));
            this.SetPage(null, null, seen);
            var readers = Enumerable.Range(0, 10).Select(i => new P.ListInstanceIdsRequest
            {
                CompletedTimeFrom = Completion.AddTicks(i).ToTimestamp(),
                RuntimeStatus = { P.OrchestrationStatus.Completed },
            }).ToArray();
            foreach (var reader in readers)
            {
                reader.LastInstanceKey = (await this.ListAsync(reader)).LastInstanceKey;
            }

            this.SetPage(null, "older", seen, State("other", Completion.AddSeconds(3), OrchestrationStatus.Failed));
            this.SetPage("older", null, Enumerable.Range(0, 1000).Select(i => State($"old{i}", Completion.AddTicks(-1))).ToArray());
            await this.ListAsync(new P.ListInstanceIdsRequest());

            long bytes = this.storage.BytesRead;
            int writes = this.storage.MetadataWrites;
            for (int round = 0; round < 2; round++)
            {
                foreach (var reader in readers)
                {
                    Assert.Empty((await this.ListAsync(reader)).InstanceIds);
                }
            }

            Assert.Equal(bytes, this.storage.BytesRead);
            Assert.Equal(writes, this.storage.MetadataWrites);

            this.SetPage(null, "older", seen, State("new", Completion.AddSeconds(1)));
            foreach (var reader in readers)
            {
                P.ListInstanceIdsResponse next = await this.ListAsync(reader);
                Assert.Equal(new[] { "new" }, next.InstanceIds);
                Assert.Equal(next, await this.ListAsync(reader));
                reader.LastInstanceKey = next.LastInstanceKey;
                Assert.Empty((await this.ListAsync(reader)).InstanceIds);
            }
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public async Task ManySuccessivelyEarlierBatchesCannotHideAMatchFromAnOldBookmark()
        {
            var rows = new List<OrchestrationState> { State("seen", Completion.AddSeconds(20)) };
            this.SetPage(null, null, rows.ToArray());
            var reader = new P.ListInstanceIdsRequest { CompletedTimeFrom = Completion.AddSeconds(19).ToTimestamp() };
            reader.LastInstanceKey = (await this.ListAsync(reader)).LastInstanceKey;

            for (int i = 19; i > 0; i--)
            {
                rows.Add(State($"late{i}", Completion.AddSeconds(i)));
                this.SetPage(null, null, rows.ToArray());
                await this.ListAsync(new P.ListInstanceIdsRequest());
            }

            P.ListInstanceIdsResponse next = await this.ListAsync(reader);
            Assert.Equal(new[] { "late19" }, next.InstanceIds);
            reader.LastInstanceKey = next.LastInstanceKey;
            Assert.Empty((await this.ListAsync(reader)).InstanceIds);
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

            Assert.Equal(0, this.pageReads);
            Assert.Equal(0, this.storage.Requests);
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
            this.provider.Setup(p => p.ListInstanceIdsAsync(It.IsAny<ListInstanceIdsQuery>(), It.IsAny<CancellationToken>())).CallBase();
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
            this.onPageRead = cancellation.Cancel;
            this.SetPage(null, "more");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this.ListAsync(new P.ListInstanceIdsRequest()));
            Assert.Equal(1, this.pageReads);
            Assert.Equal(0, this.storage.Uploads);
        }

        public void Dispose()
        {
            this.http.Dispose();
            this.extension.Dispose();
        }

        private static DurableTaskExtension CreateExtension(DurableTaskOptions options, IDurabilityProviderFactory factory) =>
            new DurableTaskExtension(
                new OptionsWrapper<DurableTaskOptions>(options),
                NullLoggerFactory.Instance,
                TestHelpers.GetTestNameResolver(),
                new[] { factory },
                new TestHostShutdownNotificationService(),
                platformInformationService: TestHelpers.GetMockPlatformInformationService(language: WorkerRuntimeType.DotNet));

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
            this.pages[token ?? string.Empty] = new DurableStatusQueryResult { OrchestrationState = states, ContinuationToken = nextToken };
        }

        private void SetHistory(int count)
        {
            for (int start = 0; start < count; start += 1000)
            {
                this.SetPage(
                    start == 0 ? null : start.ToString(),
                    start + 1000 == count ? null : (start + 1000).ToString(),
                    Enumerable.Range(start, 1000).Select(i => State($"id{i:D6}", Completion.AddTicks(count - i))).ToArray());
            }
        }

        private Task<DurableStatusQueryResult> ReadPageAsync(string continuation, CancellationToken cancellation)
        {
            this.onPageRead?.Invoke();
            DurableStatusQueryResult page = this.pages[continuation ?? string.Empty];
            this.pageReads++;
            this.rowReads += page.OrchestrationState.Count();
            return Task.FromResult(page);
        }

        private Task<P.ListInstanceIdsResponse> ListAsync(P.ListInstanceIdsRequest request) => this.server.ListInstanceIds(request, this.context.Object);

        private sealed class HubStorage : DelegatingHandler
        {
            public Uri Index { get; private set; }

            public Uri Table { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri.AbsolutePath.Contains("/list-instance-ids/"))
                {
                    this.Index = request.RequestUri;
                    return base.SendAsync(request, cancellationToken);
                }

                if (request.Method == HttpMethod.Get)
                {
                    this.Table = request.RequestUri;
                    const string Response = "{\"value\":[{\"PartitionKey\":\"result\",\"RowKey\":\"\",\"RuntimeStatus\":\"Failed\"," +
                        "\"CompletedTime@odata.type\":\"Edm.DateTime\",\"CompletedTime\":\"2024-01-01T00:00:00Z\"}]}";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(Response, Encoding.UTF8, "application/json"),
                    });
                }

                // DTFx initializes the hub's queues, tables and lease container before querying.
                Assert.True(request.Method == HttpMethod.Post || request.Method == HttpMethod.Put);
                return Task.FromResult(new HttpResponseMessage(request.Method == HttpMethod.Post ? HttpStatusCode.NoContent : HttpStatusCode.Created));
            }
        }

        // Exercise the real SDK's conditional requests and range buffering without
        // sockets, timers, credentials or a shared emulator.
        private sealed class IndexStorage : HttpMessageHandler
        {
            private byte[] content;
            private string metadata;
            private int version;

            public int Requests { get; private set; }

            public int Uploads { get; private set; }

            public int MetadataWrites { get; private set; }

            public long BytesRead { get; private set; }

            public int RangeReads { get; private set; }

            public int Size => this.content.Length;

            public Func<Task> BeforeWrite { get; set; }

            public void Delete() => this.content = null;

            public void CorruptMetadata() => this.metadata = "invalid!";

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                this.Requests++;
                if (request.Method == HttpMethod.Put && this.BeforeWrite != null)
                {
                    Func<Task> callback = this.BeforeWrite;
                    this.BeforeWrite = null;
                    await callback();
                }

                string etag = $"\"{this.version}\"";
                if ((this.content != null && request.Headers.IfNoneMatch.Any()) ||
                    (request.Headers.IfMatch.Any() && request.Headers.IfMatch.Single().Tag != etag))
                {
                    return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                }

                var response = new HttpResponseMessage(HttpStatusCode.OK);
                if (request.Method == HttpMethod.Put)
                {
                    if (this.content == null)
                    {
                        Assert.Equal("*", request.Headers.IfNoneMatch.Single().Tag);
                    }
                    else
                    {
                        Assert.Equal(etag, request.Headers.IfMatch.Single().Tag);
                    }

                    if (request.RequestUri.Query.Contains("comp=metadata"))
                    {
                        this.MetadataWrites++;
                    }
                    else
                    {
                        this.content = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                        this.Uploads++;
                        response.StatusCode = HttpStatusCode.Created;
                    }

                    this.metadata = request.Headers.GetValues("x-ms-meta-index").Single();
                    this.version++;
                }
                else if (this.content == null)
                {
                    response.StatusCode = HttpStatusCode.NotFound;
                    return response;
                }
                else if (request.Method == HttpMethod.Head)
                {
                    response.Content.Headers.ContentLength = this.content.Length;
                }
                else
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.Equal(etag, request.Headers.IfMatch.Single().Tag);
                    var range = RangeHeaderValue.Parse(request.Headers.GetValues("x-ms-range").Single()).Ranges.Single();
                    int from = (int)range.From.Value;
                    int to = (int)Math.Min(range.To.Value, this.content.Length - 1);
                    response.StatusCode = HttpStatusCode.PartialContent;
                    response.Content = new ByteArrayContent(this.content, from, to - from + 1);
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, this.content.Length);
                    this.BytesRead += to - from + 1;
                    this.RangeReads++;
                }

                response.Headers.ETag = new EntityTagHeaderValue($"\"{this.version}\"");
                response.Headers.Add("x-ms-meta-index", this.metadata);
                response.Headers.Add("x-ms-blob-type", "BlockBlob");
                return response;
            }
        }
    }
}
