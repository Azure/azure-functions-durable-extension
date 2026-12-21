// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DurableTask.Core;
using Microsoft.Azure.WebJobs.Extensions.DurableTask.Storage;
using Xunit;
using Entry = Microsoft.Azure.WebJobs.Extensions.DurableTask.Storage.CompletionSort.Entry;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Tests
{
    public class CompletionSortTests
    {
        private readonly List<MemoryStream> runs = new List<MemoryStream>();
        private int peakOpen;

        [Theory]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        [InlineData(1221)]
        [InlineData(2441)]
        public void Ordered_ManySpills_BoundsRewritesAndPreservesBatchTimeAndIdOrder(int count)
        {
            // Two rows per run exercise as many spills as 5M and 10M rows in production.
            var entries = Enumerable.Range(0, count).Select(i =>
                new Entry(i % 7, $"id{count - i:D4}", OrchestrationStatus.Completed) { Batch = i % 3 }).ToArray();
            using (var sort = new CompletionSort(CancellationToken.None, 2, this.CreateRun))
            {
                foreach (Entry entry in entries)
                {
                    sort.Add(entry);
                }

                var expected = entries.OrderBy(e => e.Batch).ThenBy(e => e.Ticks).ThenBy(e => e.Id, StringComparer.Ordinal);
                Assert.Equal(expected.Select(e => e.Id), sort.Ordered().Select(e => e.Id));
            }

            // Each line is one record written, including initial spills and all intermediate merges.
            int writes = this.runs.Sum(run => run.ToArray().Count(b => b == '\n'));
            Assert.InRange(writes, count, 3 * count);
            Assert.InRange(this.peakOpen, 2, 33);
            Assert.All(this.runs, run => Assert.False(run.CanRead));
        }

        [Fact]
        [Trait("Category", PlatformSpecificHelpers.TestCategory)]
        public void Dispose_CanceledCompaction_ClosesInputsAndUnfinishedOutput()
        {
            using var cancellation = new CancellationTokenSource();
            using (var sort = new CompletionSort(cancellation.Token, 1, () =>
            {
                if (this.runs.Count == 32)
                {
                    cancellation.Cancel();
                }

                return this.CreateRun();
            }))
            {
                var entry = new Entry(1, "id", OrchestrationStatus.Completed);
                for (int i = 0; i < 31; i++)
                {
                    sort.Add(entry);
                }

                Assert.Throws<OperationCanceledException>(() => sort.Add(entry));
            }

            Assert.All(this.runs, run => Assert.False(run.CanRead));
        }

        private Stream CreateRun()
        {
            var file = new MemoryStream();
            this.runs.Add(file);
            this.peakOpen = Math.Max(this.peakOpen, this.runs.Count(r => r.CanRead));
            return file;
        }
    }
}
