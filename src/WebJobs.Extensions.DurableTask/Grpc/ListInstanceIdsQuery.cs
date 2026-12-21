// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

#nullable enable
using System;
using System.Linq;
using DurableTask.Core;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Grpc
{
    internal sealed class ListInstanceIdsQuery
    {
        internal static readonly OrchestrationStatus[] TerminalStatuses =
        {
            OrchestrationStatus.Completed,
            OrchestrationStatus.Failed,
            OrchestrationStatus.Canceled,
            OrchestrationStatus.Terminated,
        };

        internal ListInstanceIdsQuery(P.ListInstanceIdsRequest request)
        {
            if (request.PageSize is < 0 or > 1000)
            {
                throw InvalidArgument("pageSize must be between 1 and 1000, or 0 for the default of 100.");
            }

            if (request.RuntimeStatus.Any(s => !TerminalStatuses.Contains((OrchestrationStatus)s)))
            {
                throw InvalidArgument("runtimeStatus must contain only terminal orchestration statuses.");
            }

            this.PageSize = request.PageSize == 0 ? 100 : request.PageSize;
            this.StatusMask = TerminalStatuses
                .Where(s => request.RuntimeStatus.Count == 0 || request.RuntimeStatus.Contains((P.OrchestrationStatus)s))
                .Aggregate(0, (mask, status) => mask | (1 << (int)status));
            (this.From, this.To) = GetTimeRange(request.CompletedTimeFrom, request.CompletedTimeTo);
            this.IsBounded = request.CompletedTimeTo != null;
            this.LastInstanceKey = request.LastInstanceKey;
        }

        internal int PageSize { get; }

        internal int StatusMask { get; }

        internal long From { get; }

        internal long To { get; }

        internal bool IsBounded { get; }

        internal string? LastInstanceKey { get; }

        internal bool Matches(long ticks, OrchestrationStatus status) =>
            ticks >= this.From && ticks <= this.To && (this.StatusMask & (1 << (int)status)) != 0;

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
    }
}
