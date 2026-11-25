using System.Collections.Generic;
using Config;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>v0.21 part 3 §11: what stopped an attack.</summary>
    public enum AttackCause : byte { None, Turrets, Army, Walls, Unreached }

    /// <summary>One entry of an attack memory, as allies share it: a target region and the side it was attacked from.</summary>
    public struct AttackLesson
    {
        public int Region, Sector, Failures, Successes;
        public AttackCause Cause;
        public double LastFailure;
    }

    /// <summary>
    /// The attack memory (v0.21 part 3 §11; one match, nothing saved): per target region and the side it was attacked from
    /// (one of eight sectors round it), the failed and good attacks and what stopped the last failure. A failure raises the
    /// advantage it wants there by <c>FailedRaise</c> each, a good attack lowers it; after <c>GiveUpAttempts</c> failures at
    /// a region it gives up on it for <c>AvoidSeconds</c>; another side it hasn't failed from is preferred (its staging point
    /// moves round). Allied AIs' lessons count as its own.
    /// </summary>
    public sealed class AttackMemory
    {
        private readonly Dictionary<long, AttackLesson> own = new Dictionary<long, AttackLesson>();
        private readonly Dictionary<long, AttackLesson> allies = new Dictionary<long, AttackLesson>();

        private static long Key(int region, int sector) => ((long)region << 8) | (uint)(sector & 0xFF);

        /// <summary>The side of a target an attack comes from (0..7, by the direction from the target to where it comes from).</summary>
        public static int Sector(float2 from, float2 target)
        {
            float2 d = from - target;
            if (math.lengthsq(d) < 1e-4f) return 0;
            float a = math.atan2(d.y, d.x);
            return ((int)math.round(a / (math.PI / 4f)) % 8 + 8) % 8;
        }

        /// <summary>The unit direction of a sector (from the target outwards).</summary>
        public static float2 Direction(int sector)
        {
            float a = sector * math.PI / 4f;
            return new float2(math.cos(a), math.sin(a));
        }

        /// <summary>Records how an attack at a region from a side went.</summary>
        public void Record(int region, int sector, bool failed, AttackCause cause, double now)
        {
            if (region < 0) return;
            long k = Key(region, sector);
            own.TryGetValue(k, out AttackLesson l);
            l.Region = region;
            l.Sector = sector;
            if (failed) { l.Failures++; l.Cause = cause; l.LastFailure = now; }
            else l.Successes++;
            own[k] = l;
        }

        /// <summary>The factor on the advantage it wants at a region from a side (1: nothing learned).</summary>
        public float Need(int region, int sector, AiCommanderConfig cfg)
        {
            Get(region, sector, out int fails, out int ok);
            return math.max(0.8f, math.pow(cfg.FailedRaise, fails) * math.pow(0.9f, ok));
        }

        /// <summary>True when it failed at a region <c>GiveUpAttempts</c> times, the last within <c>AvoidSeconds</c>.</summary>
        public bool GivenUp(int region, double now, AiCommanderConfig cfg, float avoidSeconds)
        {
            int fails = 0;
            double last = double.NegativeInfinity;
            foreach (AiLessonView l in All(region)) { fails += l.Failures; last = System.Math.Max(last, l.LastFailure); }
            return fails >= cfg.GiveUpAttempts && now - last < avoidSeconds;
        }

        /// <summary>A side of a region it hasn't failed from when it failed from <paramref name="sector"/> (-1: keep it).</summary>
        public int PreferredSector(int region, int sector)
        {
            Get(region, sector, out int fails, out _);
            if (fails == 0) return -1;
            int best = -1, bestFails = fails;
            for (int s = 0; s < 8; s++)
            {
                if (s == sector) continue;
                Get(region, s, out int f, out _);
                // The nearest side round from the failed one with fewer failures.
                int turn = math.min((s - sector + 8) % 8, (sector - s + 8) % 8);
                if (f < bestFails || (f == bestFails && best >= 0 && turn < math.min((best - sector + 8) % 8, (sector - best + 8) % 8))) { bestFails = f; best = s; }
            }
            return best;
        }

        /// <summary>True when turrets stopped its last failure at a region.</summary>
        public bool TurretsStopped(int region)
        {
            double last = double.NegativeInfinity;
            AttackCause cause = AttackCause.None;
            foreach (AiLessonView l in All(region)) if (l.Failures > 0 && l.LastFailure > last) { last = l.LastFailure; cause = l.Cause; }
            return cause == AttackCause.Turrets;
        }

        /// <summary>
        /// v0.21.3 §6.3: a region's failures (its own and its allies' lessons, every side), when the latest was and what stopped
        /// it (None and negative infinity when it never failed there), in one pass without allocating.
        /// </summary>
        public void Summary(int region, out int failures, out double lastFailure, out AttackCause lastCause)
        {
            failures = 0;
            lastFailure = double.NegativeInfinity;
            lastCause = AttackCause.None;
            for (int s = 0; s < 8; s++)
            {
                long k = Key(region, s);
                if (own.TryGetValue(k, out AttackLesson a)) Add(a, ref failures, ref lastFailure, ref lastCause);
                if (allies.TryGetValue(k, out AttackLesson b)) Add(b, ref failures, ref lastFailure, ref lastCause);
            }
        }

        private static void Add(in AttackLesson l, ref int failures, ref double last, ref AttackCause cause)
        {
            if (l.Failures <= 0) return;
            failures += l.Failures;
            if (l.LastFailure > last) { last = l.LastFailure; cause = l.Cause; }
        }

        /// <summary>Its own entries, for its allies.</summary>
        public void Export(List<AttackLesson> into)
        {
            foreach (AttackLesson l in own.Values) into.Add(l);
        }

        /// <summary>An ally's entries: kept beside its own (the most failures of each place counts).</summary>
        public void Import(IReadOnlyList<AttackLesson> lessons)
        {
            foreach (AttackLesson l in lessons)
            {
                long k = Key(l.Region, l.Sector);
                if (!allies.TryGetValue(k, out AttackLesson had) || l.Failures > had.Failures || l.Successes > had.Successes) allies[k] = l;
            }
        }

        public int Entries => own.Count;

        /// <summary>Lines for the panel.</summary>
        public void Describe(List<string> into)
        {
            foreach (AttackLesson l in own.Values)
                into.Add($"region {l.Region} from side {l.Sector}: {l.Failures} failed, {l.Successes} good{(l.Failures > 0 ? $", last stopped by {l.Cause}" : "")}");
            if (allies.Count > 0) into.Add($"{allies.Count} lesson(s) from allies");
        }

        private void Get(int region, int sector, out int fails, out int ok)
        {
            long k = Key(region, sector);
            own.TryGetValue(k, out AttackLesson a);
            allies.TryGetValue(k, out AttackLesson b);
            fails = a.Failures + b.Failures;
            ok = a.Successes + b.Successes;
        }

        private struct AiLessonView { public int Failures; public double LastFailure; public AttackCause Cause; }

        private IEnumerable<AiLessonView> All(int region)
        {
            for (int s = 0; s < 8; s++)
            {
                long k = Key(region, s);
                if (own.TryGetValue(k, out AttackLesson a)) yield return new AiLessonView { Failures = a.Failures, LastFailure = a.LastFailure, Cause = a.Cause };
                if (allies.TryGetValue(k, out AttackLesson b)) yield return new AiLessonView { Failures = b.Failures, LastFailure = b.LastFailure, Cause = b.Cause };
            }
        }
    }
}
