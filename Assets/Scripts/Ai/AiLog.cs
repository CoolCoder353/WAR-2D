using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>
    /// One brain's decision log (v0.21 part 2 §3.1): a ring buffer of its last decisions with their reasons. It keeps
    /// nothing and builds no text while <see cref="Enabled"/> is false (the overlay, <c>ailog</c> or the bench turn it on).
    /// </summary>
    public sealed class AiLog
    {
        private readonly AiLogLine[] lines;
        private int next, count;

        public AiLog(int size) { lines = new AiLogLine[Math.Max(1, size)]; }

        /// <summary>True while something reads the log.</summary>
        public bool Enabled { get; set; }

        /// <summary>Lines kept.</summary>
        public int Count => count;

        /// <summary>Adds a line (nothing while the log is off).</summary>
        public void Add(double time, AiLogKind kind, string manager, int key, int2 tile, string text)
        {
            if (!Enabled) return;
            lines[next] = new AiLogLine { Time = time, Kind = kind, Manager = manager, Key = key, Tile = tile, Text = text };
            next = (next + 1) % lines.Length;
            if (count < lines.Length) count++;
        }

        /// <summary>As above, with the text built only while the log is on.</summary>
        public void Add(double time, AiLogKind kind, string manager, int key, int2 tile, Func<string> text)
        {
            if (Enabled) Add(time, kind, manager, key, tile, text());
        }

        /// <summary>Lines from <paramref name="since"/> on, of <paramref name="kind"/> if given, the newest <paramref name="limit"/>, oldest first.</summary>
        public void Read(double since, AiLogKind? kind, int limit, List<AiLogLine> into)
        {
            int start = into.Count;
            for (int k = 0; k < count && into.Count - start < limit; k++)
            {
                AiLogLine l = lines[(next - 1 - k + lines.Length) % lines.Length]; // newest first
                if (l.Time < since) break;
                if (kind.HasValue && l.Kind != kind.Value) continue;
                into.Add(l);
            }
            into.Reverse(start, into.Count - start);
        }
    }
}
