using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// The planner's strategy (v0.21 part 2 §5): what the AI is about now, checked every <c>StrategySeconds</c> from what it
    /// knows, in this order. <b>Open</b> until its first producer and its style's Miners stand (or <c>OpenSeconds</c>
    /// pass; leaving it ends the opening, <see cref="AiState.OpeningDone"/>). <b>Recover</b> when it lost <c>RecoverLoss</c>
    /// of its buildings' worth within <c>RecoverSeconds</c>. <b>Hold</b> when a rush is expected or the enemy army it knows
    /// near its bases outweighs its own by <c>HoldRatio</c>. <b>Push</b> while it attacks. <b>Tech</b> when its income per
    /// producer passes <c>TechIncome</c>, nothing threatens it, and a producer type its style wants is missing. Else
    /// <b>Grow</b>. A strategy is kept at least <c>MinStrategySeconds</c>, except that Hold and Recover come at once. Each
    /// change is logged with its reason. The timeline weighs what it builds by the strategy (<c>CategoryWeights</c>).
    /// </summary>
    public sealed class PlannerManager : IAiManager
    {
        private static readonly BuildingType[] Producers = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };
        private double nextCheck;
        private readonly Queue<(double time, float worth)> worth = new Queue<(double, float)>(64);

        /// <summary>Strategy changes so far (dev reads).</summary>
        public int Changes { get; private set; }

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) return;
            AiPlannerConfig cfg = ai.Config.Planner;

            // Its buildings' worth, sampled every think, for Recover.
            float now = 0f;
            foreach (AiBuilding b in view.Buildings)
                if (b.OwnerId == ai.Owner && !b.Ghost && b.Progress >= 100) now += state.CostOf(b.Type);
            worth.Enqueue((ai.Now, now));
            while (worth.Count > 0 && ai.Now - worth.Peek().time > cfg.RecoverSeconds) worth.Dequeue();

            if (ai.Now < nextCheck) return;
            nextCheck = ai.Now + cfg.StrategySeconds;
            AiStrategy next = Choose(ai, view, state, cfg, now, out string why);
            if (next == state.Strategy) return;
            bool urgent = next == AiStrategy.Hold || next == AiStrategy.Recover;
            if (!urgent && state.Strategy != AiStrategy.Open && ai.Now - state.StrategySince < cfg.MinStrategySeconds) return;
            AiStrategy was = state.Strategy;
            state.Strategy = next;
            state.StrategySince = ai.Now;
            state.StrategyReason = why;
            Changes++;
            ai.Log.Add(ai.Now, AiLogKind.Strategy, "Planner", 0, (int2)math.floor(state.Home), () => $"{was} → {next}: {why}");
        }

        /// <summary>The strategy for now and why (pure but for the opening flag it sets once).</summary>
        internal AiStrategy Choose(AiContext ai, TeamView view, AiState state, AiPlannerConfig cfg, float worthNow, out string why)
        {
            if (!state.OpeningDone)
            {
                int producers = 0;
                foreach (BuildingType t in Producers) producers += state.CompleteCount[(int)t];
                // Its Miners anywhere (as the build orders counted them): home gems short of the style's count kept it in Open,
                // and so out of army production, for the whole OpenSeconds (a PlayMode test caught it: 10,000 banked, 5 units).
                int miners = state.CompleteCount[(int)BuildingType.Miner];
                bool timeUp = state.PlayingSeconds >= cfg.OpenSeconds;
                if ((producers == 0 || miners < ai.Style.Miners) && !timeUp)
                {
                    why = $"opening: {producers} producer(s), {miners}/{ai.Style.Miners} home Miners";
                    return AiStrategy.Open;
                }
                state.OpeningDone = true;
                ai.Log.Add(ai.Now, AiLogKind.Strategy, "Planner", 0, (int2)math.floor(state.Home), () => timeUp ? "opening over (time)" : "opening done");
            }

            float peak = worthNow;
            foreach (var w in worth) peak = math.max(peak, w.worth);
            if (peak > 0f && worthNow < peak * (1f - cfg.RecoverLoss))
            {
                why = $"lost {(1f - worthNow / peak) * 100f:0}% of its buildings' worth";
                return AiStrategy.Recover;
            }

            if (state.RushExpected) { why = "rush expected"; return AiStrategy.Hold; }
            Force theirs = EnemyNearBases(ai, view, state);
            if (!theirs.Empty)
            {
                Force ours = AiForces.Own(ai);
                float adv = ours.Empty ? 0f : AiForces.Advantage(ai, ours, theirs);
                if (adv < 1f / cfg.HoldRatio) { why = $"enemy army near its bases ({adv:0.00} advantage)"; return AiStrategy.Hold; }
            }

            if (state.Attacking) { why = "attacking"; return AiStrategy.Push; }

            int have = 0;
            bool missing = false;
            foreach (BuildingType t in Producers)
            {
                have += state.BuildingCount[(int)t];
                if (ai.Style.Producers.TryGetValue(t, out int w) && w > 0 && state.BuildingCount[(int)t] == 0) missing = true;
            }
            if (missing && theirs.Empty && have > 0 && state.Income >= cfg.TechIncome * have)
            {
                why = "income to spare and a producer type missing";
                return AiStrategy.Tech;
            }
            why = "nothing pressing";
            return AiStrategy.Grow;
        }

        /// <summary>The enemy armies it saw lately near any of its bases (its HQ and its forward bases).</summary>
        private static Force EnemyNearBases(AiContext ai, TeamView view, AiState state)
        {
            var f = new Force();
            float r = ai.Config.Play.BaseRadius * 2f;
            double recent = ai.Config.Brain.EventMemorySeconds;
            foreach (ArmySighting s in ai.Board.Armies.Values)
            {
                if (!view.IsEnemy(s.OwnerId) || ai.Now - s.Time > recent) continue;
                bool near = math.distance(s.Centre, state.Home) <= r;
                foreach (int region in state.ForwardRegions)
                    if (region >= 0 && region < view.Regions.Length && math.distance(s.Centre, (float2)view.Regions[region].Centre) <= r) near = true;
                if (!near || s.ByType == null) continue;
                for (int t = 0; t < s.ByType.Length; t++)
                    for (int k = 0; k < s.ByType[t]; k++) FightModel.AddUnit(ref f, ai.Game, (UnitType)t, 1f, ai.Policy);
            }
            return f;
        }
    }
}
