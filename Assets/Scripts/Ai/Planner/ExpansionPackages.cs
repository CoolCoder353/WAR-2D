using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Expansion packages (v0.21 part 2 §7.2): a claimed expansion is built as a base, not as Miners alone. v0.21.3 §6.4:
    /// the Take region methods plan the package now; this keeps when each expansion was claimed and when its first turret
    /// stood, for the readouts (<see cref="Track"/>). Its old wants (<see cref="Want"/>) stay until Task 6.1.
    /// </summary>
    public static class ExpansionPackages
    {
        /// <summary>When it first saw each claimed region, and when its first turret there stood (dev reads).</summary>
        internal sealed class Record { public double Claimed, Turret = double.NaN; }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AiState, Dictionary<int, Record>> records =
            new System.Runtime.CompilerServices.ConditionalWeakTable<AiState, Dictionary<int, Record>>();

        internal static Dictionary<int, Record> Records(AiState state) => records.GetOrCreateValue(state);

        /// <summary>
        /// v0.21.3 §6.4: the readouts only (no wants): when each claimed region was first seen claimed, and when the first
        /// turret of each held expansion stood. The Builder manager calls it every think.
        /// </summary>
        public static void Track(AiContext ai, AiState state)
        {
            TeamView view = ai.View;
            Dictionary<int, Record> seen = Records(state);
            foreach (int r in state.Claimed) if (!seen.ContainsKey(r)) seen[r] = new Record { Claimed = ai.Now };
            foreach (int r in state.HeldExpansions)
            {
                if (r < 0 || r >= view.Regions.Length || !seen.TryGetValue(r, out Record rec) || !double.IsNaN(rec.Turret)) continue;
                AiRegion region = view.Regions[r];
                if (state.FinishedNear(BuildingType.GunTurret, (float2)region.Centre, region.Radius + 4f) > 0) rec.Turret = ai.Now;
            }
        }

        /// <summary>
        /// Part 2's package wants (a turret, the top lane's wall, a Radar per held expansion). v0.21.3 §6.4: no longer called
        /// by the game (the Take region methods plan the package); kept for PlannerTests until Task 6.1 deletes it.
        /// </summary>
        public static void Want(AiContext ai, BuilderManager builder, TeamView view, AiState state)
        {
            Track(ai, state);
            Dictionary<int, Record> seen = Records(state);
            if (!state.OpeningDone) return;
            AiPlayConfig play = ai.Config.Play;
            bool walls = ai.Style.Walls || ai.Difficulty.Breaches;
            foreach (int r in state.HeldExpansions)
            {
                if (r < 0 || r >= view.Regions.Length) continue;
                AiRegion region = view.Regions[r];
                float radius = region.Radius + 4f;
                // A Miner of its own finished there.
                bool mining = false;
                foreach (AiBuilding b in view.Buildings)
                    if (b.OwnerId == ai.Owner && !b.Ghost && b.Type == BuildingType.Miner && b.Progress >= 100
                        && math.cmax(math.abs((float2)b.Anchor - (float2)region.Centre)) <= radius) { mining = true; break; }
                if (!mining) continue;
                BaseLayout layout = ai.Layouts.Of(r);
                int2 at = region.Centre;
                float2 dir = new float2(1f, 0f);
                if (layout != null && layout.LaneDirs.Count > 0)
                {
                    dir = layout.LaneDirs[0];
                    at = layout.DefencePoints.Count > 0 ? layout.DefencePoints[0] : at;
                    foreach (Plot p in layout.Plots) if (p.Kind == PlotKind.Defence && p.Lane == 0 && !p.Dropped && !state.Placement.IsUsed(p.Anchor)) { at = p.Anchor; break; }
                }
                int turrets = state.CountNear(BuildingType.GunTurret, (float2)region.Centre, radius);
                // 2026-11-24: the turret counts as standing (its claim time, the wall after it) once finished, not as a blueprint.
                if (state.FinishedNear(BuildingType.GunTurret, (float2)region.Centre, radius) > 0)
                {
                    if (seen.TryGetValue(r, out Record rec) && double.IsNaN(rec.Turret)) rec.Turret = ai.Now;
                    // The wall across its top lane (walling styles), once the turret stands.
                    // v0.21 part 3 §13: the expansion layout's top lane wall line (rock to rock), once the turret stands.
                    if (walls && ai.Style.WallLanes > 0 && layout != null && layout.Walls.Count > 0 && layout.Walls[0] != null) builder.WantWall(ai, layout, layout.Walls[0]);
                }
                else if (turrets == 0)
                    state.Want(WantCategory.Expansion, BuildingType.GunTurret, at, play.DefenceSpread, 1f, AiKeys.Of(AiKeys.Forward, r, 900), lane: 0, urgency: 0.5f, goal: ai.Goals.Find(GoalKind.Expand, r)?.Id ?? 0);
                if (state.Overflowing && state.CountNear(BuildingType.Radar, (float2)region.Centre, radius) == 0)
                    state.Want(WantCategory.Intel, BuildingType.Radar, region.Centre, radius, 0.5f, AiKeys.Of(AiKeys.Forward, r, 901), play.BuildingGap);
            }
        }

        /// <summary>Held expansions with a turret standing, and the mean seconds from a claim to its first turret (NaN with none).</summary>
        public static (int turreted, int held, double claimToTurret) Readout(AiContext ai)
        {
            AiState state = ai.State;
            TeamView view = ai.View;
            int turreted = 0, held = 0;
            if (view != null)
                foreach (int r in state.HeldExpansions)
                {
                    if (r < 0 || r >= view.Regions.Length) continue;
                    held++;
                    if (state.FinishedNear(BuildingType.GunTurret, (float2)view.Regions[r].Centre, view.Regions[r].Radius + 4f) > 0) turreted++;
                }
            double sum = 0;
            int n = 0;
            foreach (Record rec in Records(state).Values) if (!double.IsNaN(rec.Turret)) { sum += rec.Turret - rec.Claimed; n++; }
            return (turreted, held, n > 0 ? sum / n : double.NaN);
        }
    }
}
