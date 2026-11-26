using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §5: how many Builders and Miners it wants, from its plans' work over the next minutes.</summary>
    public static class BuilderNeed
    {
        /// <summary>
        /// Builders: (Builder-seconds reserved over <c>BuilderHorizonSeconds</c> + <paramref name="travelSeconds"/> +
        /// <c>RepairShare</c> × <paramref name="ownBuildings"/>) ÷ (<c>BuilderHorizonSeconds</c> × <c>BuilderWorkShare</c>), rounded
        /// up, between the policy's Builders and Commander.MaxBuilders. The projection already holds a ClaimBuilders step's walk
        /// as Builder work (its Needs.BuilderSeconds), so the commander passes only travel it does not hold (none today).
        /// </summary>
        public static int Builders(AiContext ai, Projection p, float travelSeconds, int ownBuildings)
        {
            Config.AiCommanderConfig c = ai.Config.Commander;
            float horizon = c.BuilderHorizonSeconds;
            float work = (p != null ? p.BuilderWork(horizon) : 0f) + travelSeconds + c.RepairShare * ownBuildings;
            int want = (int)math.ceil(work / math.max(1e-3f, horizon * c.BuilderWorkShare));
            int floor = ai.Difficulty.Builders;
            int ceiling = math.max(floor, ai.Difficulty.MaxBuilders);
            return math.clamp(want, floor, ceiling);
        }

        /// <summary>
        /// Miners: every workable gem tile in the regions it holds (its base's region and its held expansions). The Miners
        /// themselves are placements: the Economy manager wants them and the Builder's Miner reflex places them.
        /// </summary>
        public static int Miners(AiContext ai)
        {
            TeamView view = ai.View;
            AiState s = ai.State;
            if (view == null || view.Regions.Length == 0 || !s.HasHq) return 0;
            int home = -1;
            float best = float.MaxValue;
            for (int i = 0; i < view.Regions.Length; i++)
            {
                float d = math.distancesq((float2)view.Regions[i].Centre, s.Home);
                if (d < best) { best = d; home = i; }
            }
            int total = 0;
            if (home >= 0) total += view.Regions[home].GemTiles + view.Regions[home].RichTiles;
            foreach (int r in s.HeldExpansions)
                if (r != home && r >= 0 && r < view.Regions.Length) total += view.Regions[r].GemTiles + view.Regions[r].RichTiles;
            return total;
        }
    }
}
