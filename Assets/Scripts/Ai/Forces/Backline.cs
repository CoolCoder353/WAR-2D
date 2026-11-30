using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.4 §4: long-range units kept back. A unit type is backline when <c>&lt;Commander&gt;&lt;Backline&gt;&lt;Units&gt;</c>
    /// gives it a share (and the policy keeps the backline back). Per type, a group's backline stands where the enemy units
    /// it sees within reach of the front are at <c>share × range</c> (on the line from their centre through the front), or
    /// <c>TrailTiles</c> behind the front, away from where the group heads, when none are. Units more than <c>Slack</c> from
    /// their spot are reordered, at most every <c>Seconds</c> per group and type: an attack-move when the spot is ahead of
    /// them, a move when it is behind.
    /// </summary>
    public static class Backline
    {
        private static readonly List<int> forward = new List<int>(32), back = new List<int>(32), lost = new List<int>(16);
        private static readonly List<UnitType> types = new List<UnitType>(4);
        private static readonly HashSet<int> alive = new HashSet<int>();

        /// <summary>The share of its range a type stands off at (0: not backline).</summary>
        public static float ShareOf(AiContext ai, UnitType t) => ai.Config.Commander.Backline.Units.TryGetValue(t, out float s) ? s : 0f;

        /// <summary>True when the type is backline and the policy keeps the backline back.</summary>
        public static bool Is(AiContext ai, UnitType t) => ai.Difficulty.KeepsBacklineBack && ShareOf(ai, t) > 0f;

        /// <summary>
        /// The spot: with an enemy, <paramref name="standOff"/> from <paramref name="enemy"/> on its line through
        /// <paramref name="front"/>; without, <paramref name="trail"/> behind <paramref name="front"/>, away from
        /// <paramref name="towards"/> (the front itself when they coincide).
        /// </summary>
        public static float2 Spot(float2 front, float2 towards, bool hasEnemy, float2 enemy, float standOff, float trail)
        {
            if (hasEnemy)
            {
                float2 away = math.normalizesafe(front - enemy, math.normalizesafe(front - towards, new float2(1f, 0f)));
                return enemy + away * standOff;
            }
            return front + math.normalizesafe(front - towards) * trail;
        }

        /// <summary>The centre of the enemy units it sees within <paramref name="reach"/> of <paramref name="front"/> (false: none).</summary>
        public static bool EnemyCentre(AiContext ai, float2 front, float reach, out float2 centre)
        {
            float2 sum = 0f;
            int n = 0;
            float r2 = reach * reach;
            foreach (AiUnit u in ai.View.OtherUnits)
                if (ai.View.IsEnemy(u.OwnerId) && math.distancesq(u.Position, front) <= r2) { sum += u.Position; n++; }
            centre = n > 0 ? sum / n : front;
            return n > 0;
        }

        /// <summary>The centre of the group's units that aren't backline (<paramref name="fallback"/> when there are none).</summary>
        public static float2 FrontCentre(AiContext ai, ICollection<int> group, float2 fallback)
        {
            float2 sum = 0f;
            int n = 0;
            foreach (AiUnit u in ai.View.OwnUnits)
                if (group.Contains(u.Id) && !Is(ai, u.Type)) { sum += u.Position; n++; }
            return n > 0 ? sum / n : fallback;
        }

        /// <summary>Fills <paramref name="into"/> with the group's backline units (empty when the policy doesn't keep them back, and
        /// when the group has no front unit: a group of only long-range units has no backline, they are its front).</summary>
        public static void Collect(AiContext ai, ICollection<int> group, HashSet<int> into)
        {
            into.Clear();
            bool front = false;
            foreach (AiUnit u in ai.View.OwnUnits)
            {
                if (!group.Contains(u.Id)) continue;
                if (Is(ai, u.Type)) into.Add(u.Id); else front = true;
            }
            if (!front) into.Clear();
        }

        /// <summary>Keeps a group's backline at its spots (see the class summary); returns the orders proposed.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="group">The group's unit ids.</param>
        /// <param name="front">Its front (the centre of its units that aren't backline).</param>
        /// <param name="towards">Where it heads (its target, goal or the way out of its post).</param>
        /// <param name="key">The group's key (its force id), for the order keys and the rate limit.</param>
        public static int Keep(AiContext ai, ICollection<int> group, float2 front, float2 towards, int key)
        {
            if (!ai.Difficulty.KeepsBacklineBack) return 0;
            AiBacklineConfig cfg = ai.Config.Commander.Backline;
            TeamView view = ai.View;
            AiState state = ai.State;
            types.Clear();
            foreach (AiUnit u in view.OwnUnits)
                if (group.Contains(u.Id) && ShareOf(ai, u.Type) > 0f && !types.Contains(u.Type)) types.Add(u.Type);
            int orders = 0;
            long brain = (long)ai.Owner << 40;
            float armyR = ai.Config.Play.ArmyRadius;
            foreach (UnitType t in types)
            {
                UnitConfig c = state.UnitOf(t);
                if (c == null || c.Range <= 0f) continue;
                float standOff = ShareOf(ai, t) * c.Range;
                bool hasEnemy = EnemyCentre(ai, front, standOff + armyR, out float2 enemy);
                float2 spot = Spot(front, towards, hasEnemy, enemy, standOff, cfg.TrailTiles);
                long k = brain ^ ((long)key << 8) ^ (long)t;
                if (state.BacklineOrderedAt.TryGetValue(k, out double at) && ai.Now - at < cfg.Seconds) continue;
                // The gap readout is sampled at the same rate as the orders (final review M6: units × enemies, not every think).
                if (hasEnemy) Sample(ai, group, t, c.Range);
                forward.Clear();
                back.Clear();
                float2 from = hasEnemy ? enemy : towards;
                float spotD = math.distance(spot, from);
                foreach (AiUnit u in view.OwnUnits)
                {
                    if (u.Type != t || !group.Contains(u.Id)) continue;
                    if (math.distancesq(u.Position, spot) <= cfg.Slack * cfg.Slack) continue;
                    (math.distance(u.Position, from) > spotD ? forward : back).Add(u.Id);
                }
                if (forward.Count + back.Count == 0) continue;
                int2 tile = state.GroundNear(spot, 3);
                if (forward.Count > 0) { ai.Propose(AiPriority.Normal + 3f, AiAction.OrderUnits(forward, OrderKind.AttackMove, tile), AiKeys.Of(AiKeys.Backline, key, 20 + 2 * (int)t)); orders++; }
                if (back.Count > 0) { ai.Propose(AiPriority.Normal + 5f, AiAction.OrderUnits(back, OrderKind.Move, tile), AiKeys.Of(AiKeys.Backline, key, 21 + 2 * (int)t)); orders++; }
                state.BacklineOrderedAt[k] = ai.Now;
            }
            if (state.BacklineOrderedAt.Count > 4096) state.BacklineOrderedAt.Clear();
            state.BacklineOrders += orders;
            return orders;
        }

        /// <summary>Adds each of the group's units of a type, over its distance to the nearest enemy unit it sees over its range, to the gap readout.</summary>
        private static void Sample(AiContext ai, ICollection<int> group, UnitType t, float range)
        {
            foreach (AiUnit u in ai.View.OwnUnits)
            {
                if (u.Type != t || !group.Contains(u.Id)) continue;
                float best = float.MaxValue;
                foreach (AiUnit e in ai.View.OtherUnits)
                    if (ai.View.IsEnemy(e.OwnerId)) best = math.min(best, math.distancesq(u.Position, e.Position));
                if (best == float.MaxValue) continue;
                ai.State.BacklineGapSum += math.sqrt(best) / math.max(0.1f, range);
                ai.State.BacklineGapCount++;
            }
        }

        /// <summary>Counts backline units that appeared since the last call (made) and those gone (lost).</summary>
        public static void Track(AiContext ai)
        {
            AiState s = ai.State;
            alive.Clear();
            foreach (AiUnit u in ai.View.OwnUnits)
                if (ShareOf(ai, u.Type) > 0f) { alive.Add(u.Id); if (s.BacklineSeen.Add(u.Id)) s.BacklineMade++; }
            lost.Clear();
            foreach (int id in s.BacklineSeen) if (!alive.Contains(id)) lost.Add(id);
            foreach (int id in lost) { s.BacklineSeen.Remove(id); s.BacklineLost++; }
        }
    }
}
