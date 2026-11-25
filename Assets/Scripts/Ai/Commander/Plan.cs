using System.Collections.Generic;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.3: the chosen method's steps.</summary>
    public sealed class Plan
    {
        /// <summary>The method this plan came from.</summary>
        public readonly IMethod Method;
        /// <summary>The steps, in order.</summary>
        public readonly List<Step> Steps = new List<Step>(8);

        /// <summary>Creates a plan for a method.</summary>
        /// <param name="method">The method the plan belongs to.</param>
        public Plan(IMethod method) { Method = method; }

        /// <summary>Appends a step and returns it.</summary>
        /// <param name="s">The step to add.</param>
        public Step Add(Step s) { Steps.Add(s); return s; }

        /// <summary>True when every step is done.</summary>
        public bool Complete { get { foreach (Step s in Steps) if (!s.Done) return false; return Steps.Count > 0; } }

        /// <summary>True when a step's predecessor is done (or it has none).</summary>
        /// <param name="s">The step to check.</param>
        public bool Ready(Step s) => s.After < 0 || Steps[s.After].Done;

        /// <summary>Marks done every step of this plan whose ShareKey a done step of <paramref name="old"/> has (a method switch keeps work done).</summary>
        /// <param name="old">The plan being switched away from, or null.</param>
        public void KeepDone(Plan old)
        {
            if (old == null) return;
            foreach (Step o in old.Steps)
                if (o.Done && o.ShareKey != 0)
                    foreach (Step s in Steps)
                        if (s.ShareKey == o.ShareKey && !s.Done) { s.State = StepState.Done; s.Handle = o.Handle; break; }
        }
    }
}
