using System.Collections.Generic;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>
    /// Raids (AI overhaul §3.5, v0.21 §6.3), v0.21.3 §6.4: it no longer starts raids of its own. A raid is a Strike
    /// objective's Raid method, its force a <see cref="ForceKind.Raid"/> force of the force commander (fast units, the
    /// commander's FormForce, Move and Attack steps). What is left here are its readouts, read from those forces; Task 6.1
    /// removes the manager.
    /// </summary>
    public sealed class RaidManager : IAiManager
    {
        private ForceCommander forces;

        /// <summary>True while a raid force is out; the first one's target; raid forces formed so far.</summary>
        public bool Active => Out > 0;
        public int TargetId => First()?.TargetId ?? 0;
        public int2 Target => First()?.Target ?? default;
        public int Raids => forces != null && forces.Formed.TryGetValue(ForceKind.Raid, out int n) ? n : 0;

        /// <summary>Every raid force's target (dev reads).</summary>
        internal void Targets(List<int2> into)
        {
            if (forces == null) return;
            foreach (ForceGroup f in forces.Groups) if (f.Kind == ForceKind.Raid && f.Objective != 0) into.Add(f.Target);
        }

        /// <summary>Raid forces out now (dev reads).</summary>
        public int Out
        {
            get
            {
                int n = 0;
                if (forces != null) foreach (ForceGroup f in forces.Groups) if (f.Kind == ForceKind.Raid && f.Objective != 0) n++;
                return n;
            }
        }

        private ForceGroup First()
        {
            if (forces == null) return null;
            foreach (ForceGroup f in forces.Groups) if (f.Kind == ForceKind.Raid && f.Objective != 0) return f;
            return null;
        }

        /// <summary>Nothing of its own: raiders are in the force commander's forces (<see cref="AiState.Tasked"/>).</summary>
        public void Think(AiContext ai)
        {
            ai.State.Raiders.Clear();
            forces ??= ai.Brain?.Manager<ForceCommander>();
        }
    }
}
