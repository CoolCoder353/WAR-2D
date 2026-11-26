using System.Collections.Generic;
using Config;

namespace WAR2D.Ai
{
    /// <summary>
    /// One brain's random stream, seeded per seat (v0.21.3 §3.2): mistakes, noise and the per-match variation. A kind fires
    /// with chance <c>1 − e^(−rate × Mistakes)</c>: none at 0, never above 1 at any Mistakes. Seed 0 (tests) still rolls
    /// from a fixed stream but <see cref="Varies"/> is false.
    /// </summary>
    public sealed class AiDice
    {
        private Unity.Mathematics.Random random;
        private readonly float mistakes, slipSeconds;
        private readonly IReadOnlyDictionary<AiMistake, AiMistakeConfig> kinds;
        private readonly Dictionary<AiMistake, double> nextRoll = new Dictionary<AiMistake, double>();
        private static readonly int KindCount = System.Enum.GetValues(typeof(AiMistake)).Length;
        private readonly int[] counts = new int[KindCount];
        /// <summary>Mistakes per kind per second of the last minute: 60 slots a kind, slot = second mod 60.</summary>
        private readonly int[] recent = new int[60 * KindCount];
        private long recentSecond = long.MinValue;

        /// <param name="seed">The seat's variation seed (0: no variation).</param>
        /// <param name="mistakes">The difficulty's open Mistakes dial (any number from 0).</param>
        /// <param name="slipSeconds">A windowed mistake of one kind is rolled at most once this often.</param>
        /// <param name="kinds">The per-kind rates (<c>&lt;Policy&gt;&lt;Mistakes&gt;</c>).</param>
        public AiDice(uint seed, float mistakes, float slipSeconds, IReadOnlyDictionary<AiMistake, AiMistakeConfig> kinds)
        {
            Seed = seed;
            random = new Unity.Mathematics.Random(seed == 0 ? 1u : seed);
            this.mistakes = mistakes < 0f ? 0f : mistakes;
            this.slipSeconds = slipSeconds;
            this.kinds = kinds;
        }

        public uint Seed { get; }

        /// <summary>True when the brain's style numbers are varied (a non-zero seed).</summary>
        public bool Varies => Seed != 0;

        /// <summary>Mistakes made so far, all kinds (dev reads).</summary>
        public int Total { get; private set; }

        /// <summary>Mistakes of one kind made so far (dev reads).</summary>
        public int Mistakes(AiMistake kind) => counts[(int)kind];

        /// <summary>Mistakes of one kind in the last 60 s up to <paramref name="now"/> (dev reads; same counters as <see cref="Mistakes"/>).</summary>
        public int MistakesThisMinute(AiMistake kind, double now)
        {
            Advance(now);
            int sum = 0, o = (int)kind * 60;
            for (int i = 0; i < 60; i++) sum += recent[o + i];
            return sum;
        }

        private void Advance(double now)
        {
            long sec = (long)System.Math.Floor(now);
            if (sec <= recentSecond) return;
            long from = recentSecond == long.MinValue || sec - recentSecond >= 60 ? sec - 59 : recentSecond + 1;
            for (long t = from; t <= sec; t++)
                for (int k = 0; k < KindCount; k++) recent[k * 60 + (int)(((t % 60) + 60) % 60)] = 0;
            recentSecond = sec;
        }

        /// <summary>A number in [0, 1).</summary>
        public float Next() => random.NextFloat();

        /// <summary>A number in [<paramref name="min"/>, <paramref name="max"/>).</summary>
        public float Range(float min, float max) => random.NextFloat(min, max);

        /// <summary>An index in [0, <paramref name="count"/>).</summary>
        public int Index(int count) => count <= 1 ? 0 : random.NextInt(count);

        /// <summary>The chance this kind fires at this brain's Mistakes: <c>1 − e^(−Rate × Mistakes)</c>.</summary>
        public float Chance(AiMistake kind)
        {
            if (mistakes <= 0f || kinds == null || !kinds.TryGetValue(kind, out AiMistakeConfig k) || k.Rate <= 0f) return 0f;
            return 1f - (float)System.Math.Exp(-k.Rate * (double)mistakes);
        }

        /// <summary>How far off a noisy estimate of this kind may be (a share): <c>MaxSpread × Chance</c>.</summary>
        public float Spread(AiMistake kind) => kinds != null && kinds.TryGetValue(kind, out AiMistakeConfig k) ? k.MaxSpread * Chance(kind) : 0f;

        /// <summary>How long a lasting mistake of this kind lasts (Stale, Commit, Late, Idle): <c>Seconds × Chance</c>.</summary>
        public float Seconds(AiMistake kind) => kinds != null && kinds.TryGetValue(kind, out AiMistakeConfig k) ? k.Seconds * Chance(kind) : 0f;

        /// <summary>
        /// True when this kind fires now: when <paramref name="windowed"/>, rolled at most once per <c>SlipSeconds</c> per kind
        /// (the first ask in a window rolls; later asks in it are false). Windowless asks roll every time.
        /// </summary>
        public bool Roll(AiMistake kind, double now, bool windowed = true)
        {
            float p = Chance(kind);
            if (p <= 0f) return false;
            if (windowed)
            {
                if (nextRoll.TryGetValue(kind, out double next) && now < next) return false;
                nextRoll[kind] = now + slipSeconds;
            }
            bool hit = Next() < p;
            if (hit) { counts[(int)kind]++; Total++; Advance(now); recent[(int)kind * 60 + (int)(recentSecond % 60)]++; }
            return hit;
        }

        /// <summary>A factor in 1 ± <see cref="Spread"/>(kind): how far off an estimate is.</summary>
        public float Noise(AiMistake kind)
        {
            float spread = Spread(kind);
            return spread <= 0f ? 1f : 1f + Range(-spread, spread);
        }
    }
}
