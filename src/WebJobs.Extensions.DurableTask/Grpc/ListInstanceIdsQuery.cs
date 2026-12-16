// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using DurableTask.Core;
using DurableTask.Core.Common;
using DurableTask.Core.Query;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Grpc
{
    internal static class ListInstanceIdsQuery
    {
        private static readonly OrchestrationStatus[] TerminalStatuses =
        {
            OrchestrationStatus.Completed,
            OrchestrationStatus.Failed,
            OrchestrationStatus.Canceled,
            OrchestrationStatus.Terminated,
        };

        internal static async Task<P.ListInstanceIdsResponse> ExecuteAsync(
            DurabilityProvider provider, P.ListInstanceIdsRequest request, DateTime scanStartUtc, CancellationToken cancellationToken)
        {
            if (request.PageSize is < 0 or > 1000)
            {
                throw InvalidArgument("pageSize must be between 1 and 1000, or 0 for the default of 100.");
            }

            if (request.RuntimeStatus.Any(s => !TerminalStatuses.Contains((OrchestrationStatus)s)))
            {
                throw InvalidArgument("runtimeStatus must contain only terminal orchestration statuses.");
            }

            int pageSize = request.PageSize == 0 ? 100 : request.PageSize;
            OrchestrationStatus[] statuses = request.RuntimeStatus.Count == 0
                ? TerminalStatuses
                : request.RuntimeStatus.Select(s => (OrchestrationStatus)s).Distinct().ToArray();
            CompletionKey after = CompletionKey.Decode(request.LastInstanceKey);
            (long from, long to) = GetTimeRange(request.CompletedTimeFrom, request.CompletedTimeTo);

            // A later partition can finish during the scan, after we have already passed
            // other partitions. Defer the current millisecond and later to the next poll.
            long fence = scanStartUtc.Ticks - (scanStartUtc.Ticks % TimeSpan.TicksPerMillisecond);
            var page = new SortedSet<CompletionKey>();
            string? continuation = null;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                OrchestrationQueryResult result = await provider.GetInstanceCompletionPageAsync(statuses, continuation, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                foreach (OrchestrationState state in result.OrchestrationState)
                {
                    if (!statuses.Contains(state.OrchestrationStatus))
                    {
                        continue;
                    }

                    if (state.CompletedTime == default || state.CompletedTime >= Utils.DateTimeSafeMaxValue ||
                        string.IsNullOrEmpty(state.OrchestrationInstance?.InstanceId))
                    {
                        throw new RpcException(new Status(StatusCode.FailedPrecondition, "A terminal instance is missing its ID or completion time."));
                    }

                    long ticks = state.CompletedTime.Ticks;
                    if (ticks < from || ticks > to || ticks >= fence)
                    {
                        continue;
                    }

                    // Storage pages are in partition-key order. Scan all of them, retaining
                    // only the earliest pageSize distinct keys strictly after the bookmark.
                    var key = new CompletionKey(ticks, state.OrchestrationInstance.InstanceId);
                    if (key.CompareTo(after) <= 0 || (page.Count == pageSize && key.CompareTo(page.Max) >= 0))
                    {
                        continue;
                    }

                    page.Add(key);
                    if (page.Count > pageSize)
                    {
                        page.Remove(page.Max);
                    }
                }

                continuation = result.ContinuationToken;
            }
            while (!string.IsNullOrEmpty(continuation));

            // Exporters checkpoint even a short, nonempty page. Only an empty page signals exhaustion.
            return new P.ListInstanceIdsResponse
            {
                InstanceIds = { page.Select(key => key.InstanceId) },
                LastInstanceKey = page.Count == 0 ? null : page.Max.Encode(),
            };
        }

        private static (long From, long To) GetTimeRange(Timestamp? from, Timestamp? to)
        {
            if (from != null && to != null && from.CompareTo(to) > 0)
            {
                throw InvalidArgument("completedTimeFrom must not be later than completedTimeTo.");
            }

            try
            {
                // ToDateTime truncates nanoseconds. Round the inclusive lower bound up to the next tick.
                long first = from?.ToDateTime().Ticks ?? DateTime.MinValue.Ticks;
                return (from?.Nanos % 100 > 0 ? first + 1 : first, to?.ToDateTime().Ticks ?? DateTime.MaxValue.Ticks);
            }
            catch (InvalidOperationException)
            {
                throw InvalidArgument("Completion times must be valid protobuf timestamps.");
            }
        }

        private static RpcException InvalidArgument(string message) => new RpcException(new Status(StatusCode.InvalidArgument, message));

        private readonly struct CompletionKey : IComparable<CompletionKey>
        {
            [JsonConstructor]
            public CompletionKey(long completedTicks, string instanceId)
            {
                this.CompletedTicks = completedTicks;
                this.InstanceId = instanceId;
            }

            public long CompletedTicks { get; }

            public string InstanceId { get; }

            public int CompareTo(CompletionKey other)
            {
                int timeOrder = this.CompletedTicks.CompareTo(other.CompletedTicks);
                return timeOrder != 0 ? timeOrder : string.CompareOrdinal(this.InstanceId, other.InstanceId);
            }

            public string Encode() => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this));

            public static CompletionKey Decode(string? token)
            {
                if (string.IsNullOrEmpty(token))
                {
                    return default;
                }

                try
                {
                    CompletionKey key = JsonSerializer.Deserialize<CompletionKey>(Convert.FromBase64String(token));
                    if (key.CompletedTicks <= 0 || key.CompletedTicks >= Utils.DateTimeSafeMaxValue.Ticks ||
                        string.IsNullOrEmpty(key.InstanceId))
                    {
                        throw new FormatException();
                    }

                    return key;
                }
                catch (Exception ex) when (ex is FormatException or JsonException)
                {
                    throw InvalidArgument("lastInstanceKey is not a valid instance completion bookmark.");
                }
            }
        }
    }
}
