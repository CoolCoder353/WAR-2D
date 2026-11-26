using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Expansion packages (v0.21 part 2 §7.2): a claimed expansion is built as a base, not as Miners alone. v0.21.3 §6.4:
    /// the Take region methods plan the package now; this keeps when each expansion was claimed and when its first turret
    /// stood, for the readouts (<see cref="Track"/>, <see cref="Readout"/>).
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
