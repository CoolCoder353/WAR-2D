using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// How good a region is to take (v0.17, v0.21 §7.3; v0.21.3 §4.1 Prosper): its gem worth over its distance from home,
    /// less where enemies are. Shared by the Economy manager's expansions and the Prosper ambition until phase 6 retires
    /// the former.
    /// </summary>
    public static class RegionScore
    {
        /// <summary>
        /// Region <paramref name="index"/>'s score as an expansion: 0 when it isn't expandable, it believes an enemy building
        /// there, or its last Take region was dropped (deadline, no method) within <c>AvoidSeconds</c>; else its gem worth over distance (<see cref="Gems"/>) over 1 + <c>SafetyWeight</c> × the enemy
        /// pressure on it (a style that holds its chokes cares twice as much). Claims (its own, its allies') are the
        /// caller's to filter.
        /// </summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="index">The region's index in the view.</param>
        public static float Of(AiContext ai, int index)
        {
            AiRegion[] regions = ai.View.Regions;
            if (index < 0 || index >= regions.Length) return 0f;
            AiRegion region = regions[index];
            if (!region.Expandable) return 0f;
            // Stall fix 3 (F6): a region whose Take region was dropped at its deadline or for want of a method, for AvoidSeconds.
            if (ai.State.AvoidRegions.TryGetValue(index, out double until) && ai.Now < until) return 0f;
            if (EnemyBuildingNear(ai, region.Centre, region.Radius)) return 0f;
            float score = Gems(region, math.distance(region.Centre, ai.State.Home), ai.Game.Resources.RichGemMultiplier, ai.Config.Play.ExpansionDistanceScale);
            // v0.21 §7.3: less where enemies are (a Turtle cares twice as much).
            return score / (1f + ai.Config.Warpath.SafetyWeight * (ai.Style.HoldsChokes ? 2f : 1f) * Pressure(ai, region));
        }

        /// <summary>
        /// An expansion candidate's gem score (v0.17): its gem worth in ordinary-gem units (a rich tile counts
        /// <paramref name="richMultiplier"/>) over (1 + distance / <paramref name="distanceScale"/>). 0 for a region with no gems.
        /// </summary>
        public static float Gems(AiRegion region, float distance, float richMultiplier, float distanceScale) =>
            region.Worth(richMultiplier) / (1f + distance / math.max(1f, distanceScale));

        /// <summary>
        /// v0.21 §7.3: how much enemy is near a region, as it believes it: each known enemy base counts e^(-distance /
        /// <c>ExpansionDistanceScale</c>), and each enemy army it believes in there twice as much.
        /// </summary>
        public static float Pressure(AiContext ai, in AiRegion region)
        {
            float scale = math.max(1f, ai.Config.Play.ExpansionDistanceScale);
            float p = 0f;
            foreach (EnemyBase b in ai.Board.EnemyBases.Values)
                if (ai.View.IsEnemy(b.OwnerId)) p += math.exp(-math.distance((float2)b.Anchor, (float2)region.Centre) / scale);
            foreach (ArmySighting a in ai.Beliefs.Armies)
                if (ai.View.IsEnemy(a.OwnerId)) p += 2f * math.exp(-math.distance(a.Centre, (float2)region.Centre) / scale);
            return p;
        }

        /// <summary>True when it believes an enemy building stands within <paramref name="radius"/> + 4 tiles of <paramref name="at"/>.</summary>
        public static bool EnemyBuildingNear(AiContext ai, int2 at, float radius)
        {
            float r2 = (radius + 4f) * (radius + 4f);
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
                if (math.distancesq((float2)b.Anchor, at) <= r2) return true;
            return false;
        }
    }
}
