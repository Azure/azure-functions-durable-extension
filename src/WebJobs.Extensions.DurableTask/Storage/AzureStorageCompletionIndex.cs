// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using DurableTask.AzureStorage;
using DurableTask.Core;
using DurableTask.Core.Common;
using Grpc.Core;
using Microsoft.Azure.WebJobs.Extensions.DurableTask.Grpc;
using Entry = Microsoft.Azure.WebJobs.Extensions.DurableTask.Storage.CompletionSort.Entry;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Storage
{
    // CompletedTime is assigned before DTFx commits the instance row. It orders a set
    // of visible records, but is not a safe watermark for subsequent observations.
    internal sealed class AzureStorageCompletionIndex
    {
        private const int PollPages = 4;
        private const int ReadBufferSize = 16 * 1024;
        private readonly BlockBlobClient blob;
        private readonly Func<string?, CancellationToken, Task<DurableStatusQueryResult>> readPage;

        internal AzureStorageCompletionIndex(BlockBlobClient blob, Func<string?, CancellationToken, Task<DurableStatusQueryResult>> readPage)
        {
            this.blob = blob;
            this.readPage = readPage;
        }

        internal async Task<(IReadOnlyList<string> InstanceIds, string? LastInstanceKey)> ListAsync(
            ListInstanceIdsQuery query, CancellationToken cancellation)
        {
            Bookmark? bookmark = Bookmark.Decode(query);
            for (int attempt = 0; ; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    return await this.ListOnceAsync(query, bookmark, cancellation);
                }
                catch (RequestFailedException ex) when (ex.Status == 412 || ex.ErrorCode == BlobErrorCode.BlobAlreadyExists)
                {
                    // A competing reader published first. Re-evaluate the original
                    // bookmark against its index, never mix ranges from two versions.
                    if (attempt == 2)
                    {
                        throw new RpcException(new Status(StatusCode.Aborted, "The completion index changed. Retry the same bookmark."));
                    }
                }
            }
        }

        private async Task<(IReadOnlyList<string>, string?)> ListOnceAsync(
            ListInstanceIdsQuery query, Bookmark? bookmark, CancellationToken cancellation)
        {
            Snapshot? index = await this.LoadAsync(cancellation);
            Cursor cursor;
            if (bookmark == null)
            {
                // Exporters discard tokens on empty pages. A tail starting after all
                // known matches must still advance the shared sweep, not restart it.
                bool scan = query.IsBounded || index == null || index.State.MayMatch(query, 0);
                index = await this.RefreshAsync(index, fullScan: scan, cancellation);
                if (!index.State.MayMatch(query, 0))
                {
                    return (Array.Empty<string>(), null);
                }

                cursor = new Cursor(index.State.Version, index.State.Version, 0, null);
            }
            else
            {
                if (index == null || !bookmark.IsValid(index.State))
                {
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, "The bookmark does not belong to the current completion index."));
                }

                cursor = bookmark.Position;
            }

            bool refreshed = bookmark == null;
            while (true)
            {
                if (cursor.Snapshot != 0 || cursor.After != null || index.State.MayMatch(query, cursor.Version))
                {
                    var (ids, next) = await this.ReadPageAsync(index, query, cursor, cancellation);
                    if (ids.Count != 0)
                    {
                        return (ids, Bookmark.Encode(query, next, index.State));
                    }

                    cursor = next;
                    continue;
                }

                if (refreshed)
                {
                    return (Array.Empty<string>(), null);
                }

                // A bounded exporter stops on its first empty page. Only a continuous
                // poller can finish an incremental sweep over several requests.
                index = await this.RefreshAsync(index, fullScan: query.IsBounded, cancellation);
                refreshed = true;
            }
        }

        private async Task<Snapshot?> LoadAsync(CancellationToken cancellation)
        {
            BlobProperties properties;
            try
            {
                properties = (await this.blob.GetPropertiesAsync(cancellationToken: cancellation)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }

            try
            {
                if (properties.Metadata.TryGetValue("index", out string? value) &&
                    JsonSerializer.Deserialize<IndexState>(Convert.FromBase64String(value)) is IndexState state &&
                    state.IsValid(properties.ContentLength))
                {
                    return new Snapshot(state, properties.ETag, properties.ContentLength);
                }

                throw new FormatException();
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Invalid instance completion index."));
            }
        }

        private async Task<Snapshot> RefreshAsync(Snapshot? previous, bool fullScan, CancellationToken cancellation)
        {
            string? start = fullScan ? null : previous?.State.Continuation;
            string? continuation = start;
            byte[] digest = start == null ? Array.Empty<byte>() : previous?.State.PartialDigest
                ?? throw new InvalidDataException("Missing completion scan digest.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var entries = new CompletionSort(cancellation);
            int pages = 0;
            do
            {
                cancellation.ThrowIfCancellationRequested();
                DurableStatusQueryResult page = await this.readPage(continuation, cancellation);
                cancellation.ThrowIfCancellationRequested();
                foreach (OrchestrationState row in page.OrchestrationState)
                {
                    if (!ListInstanceIdsQuery.TerminalStatuses.Contains(row.OrchestrationStatus))
                    {
                        continue;
                    }

                    if (row.CompletedTime == default || row.CompletedTime >= Utils.DateTimeSafeMaxValue ||
                        string.IsNullOrEmpty(row.OrchestrationInstance?.InstanceId))
                    {
                        throw new RpcException(new Status(StatusCode.FailedPrecondition, "A terminal instance is missing its ID or completion time."));
                    }

                    var entry = new Entry(row.CompletedTime.Ticks, row.OrchestrationInstance.InstanceId, row.OrchestrationStatus);

                    // Chain records, not pages: empty pages and changes in page boundaries
                    // must not force a rebuild of an otherwise unchanged index.
                    hash.AppendData(digest);
                    hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(entry));
                    digest = hash.GetHashAndReset();
                    if (start == null)
                    {
                        entries.Add(entry);
                    }
                }

                continuation = string.IsNullOrEmpty(page.ContinuationToken) ? null : page.ContinuationToken;
                pages++;
            }
            while (!string.IsNullOrEmpty(continuation) && (fullScan || pages < PollPages));

            if (previous != null && (continuation != null || digest.SequenceEqual(previous.State.Digest)))
            {
                if (continuation != null || previous.State.Continuation != null)
                {
                    previous.State.Continuation = continuation;
                    previous.State.PartialDigest = continuation == null ? Array.Empty<byte>() : digest;
                    var updated = await this.blob.SetMetadataAsync(
                        previous.State.Metadata(), new BlobRequestConditions { IfMatch = previous.ETag }, cancellation);
                    return new Snapshot(previous.State, updated.Value.ETag, previous.Length);
                }

                return previous;
            }

            // A multi-poll sweep stores only its digest and continuation. Rebuild once
            // on change, not once per result page or per poll.
            if (start != null)
            {
                return await this.RefreshAsync(previous, fullScan: true, cancellation);
            }

            return await this.PublishAsync(previous, entries, digest, cancellation);
        }

        private async Task<Snapshot> PublishAsync(Snapshot? previous, CompletionSort entries, byte[] digest, CancellationToken cancellation)
        {
            long version = (previous?.State.Version ?? 0) + 1;
            var state = new IndexState(previous?.State.Key ?? RandomNumberGenerator.GetBytes(32), version, digest);
            using Stream output = entries.HasRuns ? CompletionSort.CreateScratchFile() : new MemoryStream();
            using var tail = new CompletionSort(cancellation);
            await using var old = this.ReadEntriesAsync(previous, null, cancellation).GetAsyncEnumerator();
            bool hasOld = await old.MoveNextAsync();
            Entry? last = null;
            foreach (Entry entry in entries.Ordered())
            {
                cancellation.ThrowIfCancellationRequested();
                if (last != null && entry.CompareKey(last) == 0)
                {
                    continue;
                }

                // Merge with the previous sorted view to retain first observation
                // across refreshes. Keys no longer present are dropped from both views.
                while (hasOld && old.Current.Entry.CompareKey(entry) < 0)
                {
                    hasOld = await old.MoveNextAsync();
                }

                entry.Batch = hasOld && old.Current.Entry.CompareKey(entry) == 0 && old.Current.Entry.Status == entry.Status
                    ? old.Current.Entry.Batch
                    : version;
                state.Observe(entry);
                entry.Write(output);
                last = entry;
                if (entry.Batch > 1)
                {
                    tail.Add(entry);
                }
            }

            // One conditional blob replacement publishes the completion-ordered view
            // and the later batches (ordered by first observation, then completion).
            state.TailStart = output.Position;
            foreach (Entry entry in tail.Ordered())
            {
                cancellation.ThrowIfCancellationRequested();
                entry.Write(output);
            }

            // The SDK stages larger uploads with offset-derived block IDs. Two
            // publishers can mix those blocks before the conditional commit. Use
            // a single streaming Put Blob, or fail without touching the index.
            long limit = this.blob.BlockBlobMaxUploadBlobLongBytes;
            if (output.Length >= limit)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "The completion index exceeds the single Blob upload limit."));
            }

            var options = new BlobUploadOptions
            {
                Metadata = state.Metadata(),
                TransferOptions = new StorageTransferOptions { InitialTransferSize = limit },
                Conditions = previous == null
                    ? new BlobRequestConditions { IfNoneMatch = ETag.All }
                    : new BlobRequestConditions { IfMatch = previous.ETag },
            };
            output.Position = 0;
            var uploaded = await this.blob.UploadAsync(output, options, cancellation);
            return new Snapshot(state, uploaded.Value.ETag, output.Length);
        }

        private async Task<(List<string>, Cursor)> ReadPageAsync(
            Snapshot index, ListInstanceIdsQuery query, Cursor cursor, CancellationToken cancellation)
        {
            var ids = new List<string>(query.PageSize);
            bool tail = cursor.Snapshot == 0;
            Entry? last = null;
            long offset = 0;
            await foreach (var (entry, next) in this.ReadEntriesAsync(index, cursor, cancellation))
            {
                if ((!tail && entry.Ticks > query.To) || (tail && last != null && last.Batch != entry.Batch))
                {
                    break;
                }

                if ((!tail && entry.Batch > cursor.Snapshot) || !query.Matches(entry.Ticks, entry.Status))
                {
                    continue;
                }

                if (ids.Count == query.PageSize)
                {
                    return (ids, new Cursor(cursor.Snapshot, index.State.Version, offset, last));
                }

                ids.Add(entry.Id);
                last = entry;
                offset = next;
            }

            return (ids, Cursor.CaughtUp(tail ? last?.Batch ?? index.State.Version : cursor.Snapshot));
        }

        private async IAsyncEnumerable<(Entry Entry, long Next)> ReadEntriesAsync(
            Snapshot? index, Cursor? cursor, [EnumeratorCancellation] CancellationToken cancellation)
        {
            if (index == null)
            {
                yield break;
            }

            bool tail = cursor?.Snapshot == 0;
            long position = tail ? index.State.TailStart : 0;
            long end = tail ? index.Length : index.State.TailStart;
            Cursor? seek = cursor?.Version != index.State.Version ? cursor : null;
            if (seek == null && cursor != null)
            {
                position = cursor.Offset;
            }

            if (position >= end)
            {
                yield break;
            }

            var options = new BlobOpenReadOptions(allowModifications: false)
            {
                Position = position,
                BufferSize = cursor == null ? 256 * 1024 : ReadBufferSize,
                Conditions = new BlobRequestConditions { IfMatch = index.ETag },
            };
            using Stream stream = await this.blob.OpenReadAsync(options, cancellation);
            using var reader = new StreamReader(stream);
            if (seek != null)
            {
                // A concurrent refresh can move byte offsets. Seek by the durable key
                // rather than replaying the whole prefix or trusting an obsolete offset.
                long high = end;
                while (high - position > ReadBufferSize)
                {
                    long middle = position + ((high - position) / 2);
                    reader.DiscardBufferedData();
                    stream.Position = middle;
                    string partial = await reader.ReadLineAsync(cancellation) ?? throw new InvalidDataException();
                    long aligned = middle + Encoding.UTF8.GetByteCount(partial) + 1;
                    if (aligned < end && await reader.ReadLineAsync(cancellation) is string line &&
                        seek.HasPassed(Entry.Parse(line)))
                    {
                        position = aligned + Encoding.UTF8.GetByteCount(line) + 1;
                    }
                    else
                    {
                        high = middle;
                    }
                }

                reader.DiscardBufferedData();
                stream.Position = position;
            }

            while (position < end)
            {
                cancellation.ThrowIfCancellationRequested();
                string line = await reader.ReadLineAsync(cancellation) ?? throw new InvalidDataException();
                position += Encoding.UTF8.GetByteCount(line) + 1;
                Entry entry = Entry.Parse(line);
                if (seek == null || !seek.HasPassed(entry))
                {
                    yield return (entry, position);
                }
            }
        }

        private readonly struct BatchBound
        {
            public long Batch { get; init; }

            public long Ticks { get; init; }
        }

        private sealed class IndexState
        {
            public IndexState(byte[] key, long version, byte[] digest)
            {
                this.Key = key;
                this.Version = version;
                this.Digest = digest;
            }

            public byte[] Key { get; }

            public long Version { get; }

            public long TailStart { get; set; }

            public byte[] Digest { get; }

            public Dictionary<OrchestrationStatus, StatusSummary> Statuses { get; set; } = new Dictionary<OrchestrationStatus, StatusSummary>();

            public string? Continuation { get; set; }

            public byte[] PartialDigest { get; set; } = Array.Empty<byte>();

            public bool IsValid(long length) =>
                this.Version > 0 && this.Key?.Length == 32 && this.Digest?.Length == (length == 0 ? 0 : 32) &&
                this.PartialDigest?.Length is 0 or 32 &&
                this.TailStart >= 0 && this.TailStart <= length && (this.TailStart == 0) == (length == 0) &&
                this.Statuses != null && this.Statuses.Any() == (length > 0) &&
                this.Statuses.All(pair => ListInstanceIdsQuery.TerminalStatuses.Contains(pair.Key) &&
                    pair.Value?.IsValid(this.Version) == true);

            public void Observe(Entry entry)
            {
                if (!this.Statuses.TryGetValue(entry.Status, out StatusSummary? summary))
                {
                    summary = this.Statuses[entry.Status] = new StatusSummary();
                }

                summary.Observe(entry);
            }

            public bool MayMatch(ListInstanceIdsQuery query, long since) => this.Statuses.Any(pair =>
                (query.StatusMask & (1 << (int)pair.Key)) != 0 && pair.Value.MayMatch(since, query.From));

            public IDictionary<string, string> Metadata() => new Dictionary<string, string>
            {
                ["index"] = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this)),
            };
        }

        private sealed class StatusSummary
        {
            // Keep room for the Table continuation in the blob's 8 KiB of metadata.
            private const int MaxBounds = 8;

            public long LastBatch { get; set; }

            public long Latest { get; set; }

            public List<BatchBound> Bounds { get; set; } = new List<BatchBound>();

            public bool IsValid(long version) =>
                this.LastBatch > 0 && this.LastBatch <= version && this.Latest > 0 && this.Bounds?.Count <= MaxBounds &&
                (this.Bounds.Count == 0 || (this.Bounds[0].Batch == this.LastBatch && this.Bounds[^1].Ticks == this.Latest &&
                    this.Bounds.All(b => b.Batch > 0 && b.Batch <= this.LastBatch && b.Ticks > 0 && b.Ticks <= this.Latest)));

            // Older indexes have only the two independent maxima. Treat those
            // as a conservative bound until the next publication supplies pairs.
            public bool MayMatch(long since, long from) =>
                this.LastBatch > since && this.Latest >= from &&
                (this.Bounds.Count == 0 || this.Bounds.Any(b => b.Batch > since && b.Ticks >= from));

            public void Observe(Entry entry)
            {
                this.LastBatch = Math.Max(this.LastBatch, entry.Batch);
                this.Latest = entry.Ticks;

                // Entries arrive in completion order. A later completion from an equal
                // or newer batch satisfies every lower bound the earlier entry could.
                while (this.Bounds.Count > 0 && this.Bounds[^1].Batch <= entry.Batch)
                {
                    this.Bounds.RemoveAt(this.Bounds.Count - 1);
                }

                if (this.Bounds.Count > 0 && this.Bounds[^1].Ticks == entry.Ticks)
                {
                    return;
                }

                if (this.Bounds.Count == MaxBounds)
                {
                    // Keep the newest batch and the latest completion exact. Combining
                    // two interior upper bounds can add reads but cannot hide a match.
                    this.Bounds[^2] = new BatchBound { Batch = this.Bounds[^2].Batch, Ticks = this.Bounds[^1].Ticks };
                    this.Bounds.RemoveAt(this.Bounds.Count - 1);
                }

                this.Bounds.Add(new BatchBound { Batch = entry.Batch, Ticks = entry.Ticks });
            }
        }

        private sealed class Snapshot
        {
            public Snapshot(IndexState state, ETag etag, long length)
            {
                this.State = state;
                this.ETag = etag;
                this.Length = length;
            }

            public IndexState State { get; }

            public ETag ETag { get; }

            public long Length { get; }
        }

        // Snapshot > 0 pins a fresh reader's observed set. Once drained, it follows
        // later batches. An offset is only a fast path within one immutable version.
        private sealed class Cursor
        {
            public Cursor(long snapshot, long version, long offset, Entry? after)
            {
                this.Snapshot = snapshot;
                this.Version = version;
                this.Offset = offset;
                this.After = after;
            }

            public long Snapshot { get; }

            public long Version { get; }

            public long Offset { get; }

            public Entry? After { get; }

            public static Cursor CaughtUp(long version) => new Cursor(0, version, 0, null);

            public bool HasPassed(Entry entry) => this.After == null
                ? entry.Batch <= this.Version
                : (this.Snapshot == 0 ? entry.CompareTo(this.After) : entry.CompareKey(this.After)) <= 0;
        }

        private sealed class Bookmark
        {
            public Bookmark(int mask, long from, long to, Cursor position)
            {
                this.Mask = mask;
                this.From = from;
                this.To = to;
                this.Position = position;
            }

            public int Mask { get; }

            public long From { get; }

            public long To { get; }

            public Cursor Position { get; }

            public byte[] Signature { get; set; } = Array.Empty<byte>();

            public static string Encode(ListInstanceIdsQuery query, Cursor cursor, IndexState state)
            {
                var bookmark = new Bookmark(query.StatusMask, query.From, query.To, cursor);
                bookmark.Signature = bookmark.Sign(state);
                return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(bookmark));
            }

            public static Bookmark? Decode(ListInstanceIdsQuery query)
            {
                string? key = query.LastInstanceKey;
                if (string.IsNullOrEmpty(key))
                {
                    return null;
                }

                try
                {
                    if (key.Length <= 8192 && JsonSerializer.Deserialize<Bookmark>(Convert.FromBase64String(key)) is Bookmark bookmark &&
                        bookmark.Position != null && bookmark.Signature?.Length == 32 &&
                        bookmark.Mask == query.StatusMask && bookmark.From == query.From && bookmark.To == query.To)
                    {
                        return bookmark;
                    }

                    throw new FormatException();
                }
                catch (Exception ex) when (ex is FormatException or JsonException)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "lastInstanceKey is not valid for this query."));
                }
            }

            public bool IsValid(IndexState state) =>
                this.Position.Version <= state.Version && CryptographicOperations.FixedTimeEquals(this.Signature, this.Sign(state));

            private byte[] Sign(IndexState state) =>
                HMACSHA256.HashData(state.Key, JsonSerializer.SerializeToUtf8Bytes(new { this.Mask, this.From, this.To, this.Position }));
        }
    }
}
