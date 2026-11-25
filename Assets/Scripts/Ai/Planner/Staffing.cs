using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21 part 3 §5: how many Builders its work needs. The build seconds of everything it wants and every unfinished
    /// blueprint, plus the walk to each from its HQ, plus its damaged buildings' repair, over the planning horizon times
    /// <c>BuilderUse</c> (the share of a Builder's time spent building); plus the Builders its running Expand goals claim.
    /// At least its difficulty's <c>Builders</c>, at most its <c>MaxBuilders</c>. Part 2's <c>ExtraBuilders</c> (one more
    /// after a backlog waited) is gone: a backlog now shows up as work.
    /// </summary>
    public static class Staffing
    {
        /// <summary>The Builder target and the parts it came from (for the panel).</summary>
        public static int Target(AiContext ai, out float work, out float repair, out int claimed)
        {
            AiState state = ai.State;
            TeamView view = ai.View;
            float speed = ai.Game.Units.TryGetValue(UnitType.Builder, out UnitConfig bc) ? math.max(0.5f, bc.MoveSpeed) : 4f;
            float2 home = state.Home;
            work = 0f;
            repair = 0f;
            // What it wants built (each want once: managers may state one several times).
            keys.Clear();
            foreach (Want w in state.Wants)
            {
                if (!keys.Add(w.Key)) continue;
                BuildingConfig c = state.BuildingOf(w.Type);
                if (c == null) continue;
                work += c.BuildSeconds + math.distance(home, (float2)w.Near + 0.5f) / speed;
            }
            foreach (int i in state.Blueprints)
            {
                AiBuilding b = view.Buildings[i];
                BuildingConfig c = state.BuildingOf(b.Type);
                if (c != null) work += c.BuildSeconds * (1f - b.Progress / 100f);
            }
            // Wall tiles its wanted lines still miss (each a wall's health over a Builder's build power).
            float wallSeconds = ai.Game.Siege.BuildPower > 0f ? ai.Game.Siege.WallHealth / ai.Game.Siege.BuildPower : 0f;
            work += (ai.Brain?.Manager<BuilderManager>()?.WallTilesMissing ?? 0) * wallSeconds;
            // Repairs: the missing share of each damaged building's build time.
            foreach (AiBuilding b in view.Buildings)
            {
                if (b.OwnerId != ai.Owner || b.Ghost || b.Progress < 100 || b.MaxHealth <= 0 || b.Health >= b.MaxHealth) continue;
                BuildingConfig c = state.BuildingOf(b.Type);
                if (c != null) repair += c.BuildSeconds * (1f - b.Health / (float)b.MaxHealth);
            }
            claimed = 0;
            foreach (Goal g in ai.Goals.All) if (g.Running && g.Kind == GoalKind.Expand) claimed += ai.Difficulty.ExpansionBuilders;
            float horizon = math.max(10f, ai.Difficulty.GoalHorizonSeconds) * ai.Config.Commander.BuilderUse;
            int target = (int)math.ceil((work + repair) / horizon) + claimed;
            return math.clamp(target, ai.Difficulty.Builders, math.max(ai.Difficulty.Builders, ai.Difficulty.MaxBuilders));
        }

        private static readonly System.Collections.Generic.HashSet<int> keys = new System.Collections.Generic.HashSet<int>();
    }
}
