using System.Collections.Generic;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>
    /// Posts (v0.21 §6.2), v0.21.3 §6.4: it no longer takes posts of its own. A post is a Strike objective's Post method,
    /// its force a <see cref="ForceKind.Post"/> force of the force commander, which holds the spot and denies it between the
    /// steps (attack-moving onto the enemy Builders, blueprints and Miners it sees within <c>PostRadius</c>, falling back
    /// from a fight it is losing). What is left here are its readouts, read from those forces; Task 6.1 removes the manager.
    /// </summary>
    public sealed class PostManager : IAiManager
    {
        private ForceCommander forces;
        private readonly HashSet<int> seen = new HashSet<int>();

        /// <summary>Posts held now, and post forces that reached their spot so far (dev reads).</summary>
        public int Held
        {
            get
            {
                int n = 0;
                if (forces != null) foreach (ForceGroup f in forces.Groups) if (IsPost(f)) n++;
                return n;
            }
        }
        public int Taken => History.Count;

        /// <summary>Every post spot a post force reached, oldest first (dev and test reads), at most 64.</summary>
        public readonly List<int2> History = new List<int2>(8);

        /// <summary>Where its posts stand now, and how many units each holds (dev reads).</summary>
        internal void Positions(List<(int2 site, int units)> into)
        {
            if (forces == null) return;
            foreach (ForceGroup f in forces.Groups) if (IsPost(f)) into.Add((f.Station, f.Units.Count));
        }

        /// <summary>Where its posts stand (dev reads).</summary>
        public string Sites
        {
            get
            {
                var sb = new System.Text.StringBuilder();
                if (forces != null)
                    foreach (ForceGroup f in forces.Groups)
                    {
                        if (!IsPost(f)) continue;
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(f.Station.x).Append(',').Append(f.Station.y).Append('(').Append(f.Units.Count).Append(')');
                    }
                return sb.ToString();
            }
        }

        private static bool IsPost(ForceGroup f) => f.Kind == ForceKind.Post && f.Objective != 0 && f.HasStation;

        /// <summary>Nothing of its own but its readouts: posted units are in the force commander's forces (<see cref="AiState.Tasked"/>).</summary>
        public void Think(AiContext ai)
        {
            ai.State.Posted.Clear();
            forces ??= ai.Brain?.Manager<ForceCommander>();
            if (forces == null) return;
            foreach (ForceGroup f in forces.Groups)
                if (IsPost(f) && seen.Add(f.Id) && History.Count < 64) History.Add(f.Station);
        }
    }
}
