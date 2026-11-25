using System.Collections.Generic;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.3: a check on beliefs a running plan depends on.</summary>
    public interface IAssumption
    {
        /// <summary>The assumption's name, for the log.</summary>
        string Name { get; }
        /// <summary>True while the belief still holds for this objective.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective the plan is for.</param>
        bool Holds(AiContext ai, Objective o);
    }

    /// <summary>v0.21.3 §4.3: a hand-written recipe for an objective.</summary>
    public interface IMethod
    {
        /// <summary>Its name, as in &lt;Commander&gt;&lt;Methods&gt; and the log.</summary>
        string Name { get; }
        /// <summary>The objective kind it is a recipe for.</summary>
        ObjectiveKind For { get; }
        /// <summary>True when it can be used for this objective now.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective.</param>
        bool Applies(AiContext ai, Objective o);
        /// <summary>Its weight now: the config weight × the style's leaning × the situation.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective.</param>
        float Weight(AiContext ai, Objective o);
        /// <summary>Its plan for this objective.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective.</param>
        Plan Build(AiContext ai, Objective o);
        /// <summary>The beliefs a plan from this method depends on.</summary>
        IReadOnlyList<IAssumption> Assumptions { get; }
    }

    /// <summary>
    /// v0.21.3 §6.3: the assumptions methods share, one instance each (stateless; a method lists the ones its plans depend
    /// on). Each reads beliefs only, so a hallucination can break it.
    /// </summary>
    public static class Assumptions
    {
        /// <summary>
        /// Region free / ours: no enemy building is believed in <c>o.Region</c> (within its radius + 4), no other owner's
        /// building it sees stands there, and no ally claims it (an allied AI's post claims it and that ally is the lower
        /// owner: the lower owner keeps a region both claim). Holds for an objective without a region.
        /// </summary>
        public static readonly IAssumption RegionFree = new Check("region free", (ai, o) =>
        {
            TeamView view = ai.View;
            if (o.Region < 0 || o.Region >= view.Regions.Length) return true;
            AiRegion region = view.Regions[o.Region];
            if (RegionScore.EnemyBuildingNear(ai, region.Centre, region.Radius)) return false;
            float r2 = (region.Radius + 4f) * (region.Radius + 4f);
            foreach (AiBuilding b in view.Buildings)
                if (b.OwnerId != ai.Owner && !b.Ghost && math.distancesq((float2)b.Anchor, (float2)region.Centre) <= r2) return false;
            foreach (AiPlayer p in view.Players)
            {
                if (p.OwnerId == ai.Owner || p.OwnerId > ai.Owner || p.Eliminated || view.IsEnemy(p.OwnerId)) continue;
                TeamPost post = TeamBoard.Read(p.OwnerId, ai.Now);
                if (post != null && post.Claims.Contains(o.Region)) return false;
            }
            return true;
        });

        /// <summary>
        /// Our force beats theirs by the margin: the enemy forces it believes in (seen within <c>EventMemorySeconds</c>) within
        /// the objective's region (its radius + 4 of the centre; else <c>DefendRadius</c> of <c>o.At</c>) are no threat (at
        /// most <c>Survive ThreatMin</c>), or its own army's strength is at least theirs × <c>AttackAdvantage</c>.
        /// </summary>
        public static readonly IAssumption StrongerThere = new Check("stronger there", (ai, o) => Stronger(ai, o, projected: false));

        /// <summary>
        /// Our force will beat theirs by the margin (a plan that raises its army first: Destroy base): as
        /// <see cref="StrongerThere"/>, with its own strength the larger of its army now and the strength the plan forms
        /// (its <c>FormForce</c> under <c>ShareKeys.Force(o.Id)</c>) or the running Army objective it asked for. It breaks
        /// when the enemy believed there outgrows what the plan was sized for (the plan is rebuilt for the new size).
        /// </summary>
        public static readonly IAssumption StrongerProjected = new Check("stronger there (projected)", (ai, o) => Stronger(ai, o, projected: true));

        private static bool Stronger(AiContext ai, Objective o, bool projected)
        {
            TeamView view = ai.View;
            bool region = o.Region >= 0 && o.Region < view.Regions.Length;
            float2 at = region ? (float2)view.Regions[o.Region].Centre : (float2)o.At;
            float radius = region ? view.Regions[o.Region].Radius + 4f : ai.Config.Play.DefendRadius;
            float enemy = 0f;
            double memory = ai.Board.EventMemorySeconds;
            IReadOnlyList<BelievedForce> forces = ai.Beliefs.Forces;
            for (int i = 0; i < forces.Count; i++)
            {
                BelievedForce f = forces[i];
                if (view.IsEnemy(f.Owner) && ai.Now - f.LastSeen <= memory && math.distancesq(f.Centre, at) <= radius * radius) enemy += f.Strength;
            }
            if (enemy <= ai.Config.Commander.Ambitions.Survive.ThreatMin) return true;
            float own = StrengthEstimate.Own(ai.Game, view, float2.zero, 0f);
            if (projected) own = math.max(own, PlannedStrength(ai, o));
            return own >= enemy * math.max(1f, ai.Policy.AttackAdvantage);
        }

        /// <summary>
        /// The strength a plan is raising for its objective: its FormForce under <c>ShareKeys.Force(o.Id)</c>, or the running
        /// Army objective whose parent it is, whichever is more (0: neither).
        /// </summary>
        public static float PlannedStrength(AiContext ai, Objective o)
        {
            float planned = 0f;
            if (o.Plan != null)
            {
                long key = ShareKeys.Force(o.Id);
                foreach (Step s in o.Plan.Steps)
                    if (s.Kind == StepKind.FormForce && s.ShareKey == key) planned = math.max(planned, s.Needs.Strength);
            }
            IReadOnlyList<Objective> all = ai.Commander?.All;
            if (all != null && o.Id != 0)
                for (int i = 0; i < all.Count; i++)
                {
                    Objective c = all[i];
                    if (c.Running && c.Kind == ObjectiveKind.Army && c.Parent == o.Id) planned = math.max(planned, c.Strength);
                }
            return planned;
        }

        /// <summary>
        /// Target where we believe: <c>o.Target</c> is still among the enemy buildings it believes in (Stale and Forget act
        /// here); without a target, some building of <c>o.Owner</c> is (holds with neither).
        /// </summary>
        public static readonly IAssumption TargetBelieved = new Check("target believed", (ai, o) =>
        {
            if (o.Target != 0) return ai.Beliefs.Knows(o.Target);
            if (o.Owner == 0) return true;
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings) if (b.OwnerId == o.Owner) return true;
            return false;
        });

        /// <summary>
        /// Reachable: its units get from home to <c>o.At</c> over the ground it knows (the reach map): an open path, or one
        /// through walls once it can breach them (a finished Siege workshop of its own, the Breach capability's producer).
        /// Holds while it has no reach map yet.
        /// </summary>
        public static readonly IAssumption Reachable = new Check("reachable", (ai, o) =>
        {
            if (ai.Reach == null || ai.View == null) return true;
            Reach r = ai.Reach.Query((int2)math.floor(ai.State.Home), o.At, ai.View.Tiles, ai.WallCostFn, null, out _, snap: 8);
            return r == Reach.Open || (r == Reach.Walled && ai.State.CompleteCount[(int)BuildingType.SiegeWorkshop] > 0);
        });

        /// <summary>
        /// No trusted forecast against this lane: forecasts are not trusted yet, or none that counts (of an attack on its
        /// own bases, sure enough, soon: as the Survive ambition counts them) names <c>o.Lane</c>. Holds without a lane.
        /// </summary>
        public static readonly IAssumption NoTrustedForecastHere = new Check("no trusted forecast here", (ai, o) =>
        {
            if (o.Lane < 0) return true;
            ForecastManager forecasts = ai.Brain?.Manager<ForecastManager>();
            if (forecasts == null || !forecasts.Trusted(ai)) return true;
            for (int i = 0; i < forecasts.Forecasts.Count; i++)
            {
                AttackForecast f = forecasts.Forecasts[i];
                if (f.Lane == o.Lane && Ambitions.Counts(ai, f)) return false;
            }
            return true;
        });

        /// <summary>
        /// An ally still pushes (a joint objective only): some allied AI's post says it is pushing <c>o.Owner</c>. Holds for
        /// an objective that isn't joint.
        /// </summary>
        public static readonly IAssumption AllyStillPushing = new Check("ally still pushing", (ai, o) =>
        {
            if (!o.Joint) return true;
            TeamView view = ai.View;
            foreach (AiPlayer p in view.Players)
            {
                if (p.OwnerId == ai.Owner || p.Eliminated || view.IsEnemy(p.OwnerId)) continue;
                TeamPost post = TeamBoard.Read(p.OwnerId, ai.Now);
                if (post != null && post.Pushing && post.PushOwner == o.Owner) return true;
            }
            return false;
        });

        /// <summary>
        /// This target and way hasn't failed: the attack memory (when its difficulty keeps one) has not given up on the
        /// target's region (<c>GiveUpAttempts</c> failures there, the last within <c>AvoidSeconds</c>), and for a way that
        /// doesn't breach walls (every Destroy base method but Siege) its latest failure there within <c>AvoidSeconds</c>
        /// wasn't stopped by walls or ground it couldn't reach. The memory records a region, the side and what stopped it,
        /// not the method, so "the way" is what stopped it: walls are a lesson for an open-ground push, not for a siege.
        /// Holds without a memory or a region.
        /// </summary>
        public static readonly IAssumption NotFailedBefore = new Check("not failed before", (ai, o) =>
        {
            AttackMemory memory = ai.Difficulty.AttackMemory ? ai.Brain?.Manager<ArmyManager>()?.Memory : null;
            if (memory == null) return true;
            int region = o.Region >= 0 ? o.Region : ai.State.RegionAt((float2)o.At + 0.5f, 8f);
            if (region < 0) return true;
            double now = ai.Now;
            float avoid = ai.Policy.AvoidSeconds;
            if (memory.GivenUp(region, now, ai.Config.Commander, avoid)) return false;
            if (o.Plan != null && o.Plan.Method is DestroyBaseSiege) return true;
            AttackCause cause = memory.LastCause(region, out double when);
            return !((cause == AttackCause.Walls || cause == AttackCause.Unreached) && now - when < avoid);
        });

        /// <summary>An assumption from a name and a check (static checks: nothing is captured, nothing allocated per call).</summary>
        private sealed class Check : IAssumption
        {
            private readonly System.Func<AiContext, Objective, bool> holds;
            public Check(string name, System.Func<AiContext, Objective, bool> holds) { Name = name; this.holds = holds; }
            /// <inheritdoc/>
            public string Name { get; }
            /// <inheritdoc/>
            public bool Holds(AiContext ai, Objective o) => holds(ai, o);
        }
    }
}
