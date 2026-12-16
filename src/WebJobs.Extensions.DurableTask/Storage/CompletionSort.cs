// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using DurableTask.Core;

namespace Microsoft.Azure.WebJobs.Extensions.DurableTask.Storage
{
    // A scan is in Table partition order, not completion order. Spill sorted runs rather
    // than holding the hub in memory. No bookmark depends on the temporary files.
    internal sealed class CompletionSort : IDisposable
    {
        private const int RunSize = 8192;
        private readonly List<Entry> buffer = new List<Entry>();
        private readonly List<StreamReader> runs = new List<StreamReader>();
        private readonly CancellationToken cancellation;

        internal CompletionSort(CancellationToken cancellation)
        {
            this.cancellation = cancellation;
        }

        internal bool HasRuns => this.runs.Count > 0;

        public void Dispose()
        {
            foreach (StreamReader run in this.runs)
            {
                run.Dispose();
            }
        }

        internal static FileStream CreateScratchFile() => new FileStream(
            Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            65536,
            FileOptions.DeleteOnClose);

        internal void Add(Entry entry)
        {
            this.buffer.Add(entry);
            if (this.buffer.Count == RunSize)
            {
                this.Spill();
            }
        }

        internal IEnumerable<Entry> Ordered()
        {
            if (this.runs.Count == 0)
            {
                this.buffer.Sort();
                return this.buffer;
            }

            if (this.buffer.Count > 0)
            {
                this.Spill();
            }

            return this.Merge(this.runs);
        }

        private void Spill()
        {
            this.buffer.Sort();
            this.WriteRun(this.buffer);
            this.buffer.Clear();

            // Bound the number of open runs even on a very large hub.
            if (this.runs.Count == 32)
            {
                StreamReader[] inputs = this.runs.ToArray();
                this.WriteRun(this.Merge(inputs));
                foreach (StreamReader input in inputs)
                {
                    input.Dispose();
                }

                this.runs.RemoveRange(0, inputs.Length);
            }
        }

        private void WriteRun(IEnumerable<Entry> entries)
        {
            FileStream file = CreateScratchFile();
            this.runs.Add(new StreamReader(file));
            foreach (Entry entry in entries)
            {
                this.cancellation.ThrowIfCancellationRequested();
                entry.Write(file);
            }

            file.Position = 0;
        }

        private IEnumerable<Entry> Merge(IEnumerable<StreamReader> inputs)
        {
            var heap = new PriorityQueue<StreamReader, Entry>();
            foreach (StreamReader run in inputs)
            {
                Advance(run);
            }

            while (heap.TryDequeue(out StreamReader? run, out Entry? entry))
            {
                this.cancellation.ThrowIfCancellationRequested();
                yield return entry;
                Advance(run);
            }

            void Advance(StreamReader run)
            {
                if (run.ReadLine() is string line)
                {
                    heap.Enqueue(run, Entry.Parse(line));
                }
            }
        }

        internal sealed class Entry : IComparable<Entry>
        {
            public Entry(long ticks, string id, OrchestrationStatus status)
            {
                this.Ticks = ticks;
                this.Id = id;
                this.Status = status;
            }

            public long Ticks { get; }

            public string Id { get; }

            public OrchestrationStatus Status { get; }

            public long Batch { get; set; }

            public int CompareTo(Entry? other)
            {
                if (other == null)
                {
                    return 1;
                }

                int batch = this.Batch.CompareTo(other.Batch);
                return batch != 0 ? batch : this.CompareKey(other);
            }

            internal int CompareKey(Entry other)
            {
                int time = this.Ticks.CompareTo(other.Ticks);
                return time != 0 ? time : string.CompareOrdinal(this.Id, other.Id);
            }

            internal void Write(Stream stream)
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(this));
                stream.WriteByte((byte)'\n');
            }

            internal static Entry Parse(string line) => JsonSerializer.Deserialize<Entry>(line)
                ?? throw new InvalidDataException("Invalid instance completion index entry.");
        }
    }
}
