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
    /// v0.21.3 §6.3: a method whose plans breach walls (Destroy base, Siege): an attack that walls stopped is no lesson
    /// against it (<see cref="Assumptions.NotFailedBefore"/>).
    /// </summary>
    public interface IBreaches { }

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
        /// Our force will beat theirs (a plan that raises its army first: Destroy base). Until its force is formed (its
        /// <c>FormForce</c> under <c>ShareKeys.Force(o.Id)</c> not yet done: a force still forming would break the plan) it is <see cref="StrongerThere"/> with its own
        /// strength the larger of its army now and what the plan raises (<see cref="PlannedStrength"/>): it breaks when the
        /// enemy believed there outgrows what the plan was sized for (stall 2, G3: the commander resizes a Destroy base's plan
        /// before each check while its force hasn't formed, so this break is rare, and a break then isn't a failed method). The
        /// margin is the attack's need now (<see cref="DestroyBaseMethod.AttackFactor"/>). Once the force is
        /// formed its own strength is that force's (its units alive now: <see cref="ForceStrength"/>; its whole army now
        /// while the force can't be found), and it breaks when that over theirs falls under <c>RetreatAdvantage</c> (the
        /// retreat line): losses count, and the attack goes on above the line even under <c>AttackAdvantage</c>.
        /// </summary>
        public static readonly IAssumption StrongerProjected = new Check("stronger there (projected)", (ai, o) => Stronger(ai, o, projected: true));

        private static bool Stronger(AiContext ai, Objective o, bool projected)
        {
            float enemy = BelievedThere(ai, o);
            if (enemy <= ai.Config.Commander.Ambitions.Survive.ThreatMin) return true;
            float own = StrengthEstimate.Own(ai.Game, ai.View, float2.zero, 0f);
            if (!projected) return own >= enemy * math.max(1f, ai.Policy.AttackAdvantage);
            Step form = FormStep(o);
            if (form != null && form.Done)
            {
                float force = ForceStrength(ai, form.Handle);
                if (!float.IsNaN(force)) own = force;
                return own >= enemy * math.max(0f, ai.Policy.RetreatAdvantage);
            }
            // Stall 2 (G1): the advantage the attack wants now (part 3's need: the style's ratio, its caution, the idle clock).
            own = math.max(own, PlannedStrength(ai, o));
            return own >= enemy * DestroyBaseMethod.AttackFactor(ai);
        }

        /// <summary>
        /// The enemy forces it believes in (seen within <c>EventMemorySeconds</c>) within the objective's region (its radius + 4
        /// of the centre; else <c>DefendRadius</c> of <c>o.At</c>): what the "stronger there" checks weigh its force against.
        /// </summary>
        internal static float BelievedThere(AiContext ai, Objective o)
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
            return enemy;
        }

        /// <summary>The plan's FormForce under <c>ShareKeys.Force(o.Id)</c> (its main force), or null.</summary>
        public static Step FormStep(Objective o)
        {
            if (o.Plan == null) return null;
            long key = ShareKeys.Force(o.Id);
            foreach (Step s in o.Plan.Steps)
                if (s.Kind == StepKind.FormForce && s.ShareKey == key) return s;
            return null;
        }

        /// <summary>
        /// The strength of a formed force by its handle (a FormForce step's <c>Handle</c> is the force commander's force id):
        /// its units alive now; NaN when no force has that id.
        /// </summary>
        public static float ForceStrength(AiContext ai, int handle)
        {
            ForceCommander forces = handle != 0 ? ai.Brain?.Manager<ForceCommander>() : null;
            if (forces == null) return float.NaN;
            IReadOnlyList<ForceGroup> run = forces.Groups;
            for (int i = 0; i < run.Count; i++)
            {
                if (run[i].Id != handle) continue;
                float sum = 0f;
                foreach (AiUnit u in ai.View.OwnUnits) if (run[i].Units.Contains(u.Id)) sum += StrengthEstimate.Of(ai.Game, u);
                return sum;
            }
            return float.NaN;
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
        /// here), or the plan's attack on it (an Attack step on <c>o.Target</c>) is under way or done, so a target gone from
        /// its beliefs is taken as destroyed and the plan goes on (plans are checked before steps run: on the think the target
        /// goes, its Attack step can't have finished yet; v0.21.3 Task 5.3, as <see cref="BaseBelieved"/>); without a
        /// target, some building of <c>o.Owner</c> is (holds with neither).
        /// </summary>
        public static readonly IAssumption TargetBelieved = new Check("target believed", (ai, o) =>
        {
            if (o.Target != 0) return ai.Beliefs.Knows(o.Target) || AttackOn(o, o.Target);
            if (o.Owner == 0) return true;
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings) if (b.OwnerId == o.Owner) return true;
            return false;
        });

        /// <summary>
        /// The base where we believe (Destroy base): its HQ <c>o.Target</c> is still among the buildings it believes in, or the
        /// plan's attack on the HQ (its Attack step on <c>o.Target</c>) is under way or done, so a HQ gone from its beliefs is
        /// taken as destroyed and the plan goes on to the rest of the base. Under way counts as well as done because plans
        /// are checked before steps are run: on the think the HQ disappears its Attack step can't have finished yet. While
        /// believed buildings of <c>o.Owner</c> stand within <c>BaseRadius</c> of <c>o.At</c> the attack has work left; once
        /// none do, the plan's closing wait ends the objective Done (this assumption doesn't break on success).
        /// </summary>
        public static readonly IAssumption BaseBelieved = new Check("base believed", (ai, o) =>
            o.Target == 0 || ai.Beliefs.Knows(o.Target) || AttackOn(o, o.Target));

        /// <summary>True when the objective's plan has an Attack step on <paramref name="target"/> under way or done.</summary>
        private static bool AttackOn(Objective o, int target)
        {
            if (o.Plan == null) return false;
            foreach (Step s in o.Plan.Steps)
                if (s.Kind == StepKind.Attack && s.Target == target && (s.Done || s.State == StepState.Running)) return true;
            return false;
        }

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
                TeamPost post = TeamBoard.ReadOrSeen(ai.State, p.OwnerId, ai.Now);
                if (post != null && post.Pushing && post.PushOwner == o.Owner) return true;
            }
            return false;
        });

        /// <summary>
        /// This target and way hasn't failed: the attack memory (when its difficulty keeps one) has not given up on the
        /// target's region (<c>GiveUpAttempts</c> failures there, the last within <c>AvoidSeconds</c>), and, for a method
        /// that doesn't breach walls (not an <see cref="IBreaches"/>), its latest failure there within <c>AvoidSeconds</c>
        /// wasn't stopped by walls or ground it couldn't reach. The memory records a region, the side and what stopped it,
        /// not the method, so "the way" is what stopped it: walls are a lesson for an open-ground push, not for a siege.
        /// Holds without a memory or a region. One pass over the region's entries, nothing allocated.
        /// </summary>
        public static readonly IAssumption NotFailedBefore = new Check("not failed before", (ai, o) =>
        {
            AttackMemory memory = ai.Difficulty.AttackMemory ? ai.Brain?.Manager<ArmyManager>()?.Memory : null;
            if (memory == null) return true;
            int region = o.Region >= 0 ? o.Region : ai.State.RegionAt((float2)o.At + 0.5f, 8f);
            if (region < 0) return true;
            double now = ai.Now;
            float avoid = ai.Policy.AvoidSeconds;
            memory.Summary(region, out int failures, out double last, out AttackCause cause);
            if (failures == 0 || now - last >= avoid) return true;
            if (failures >= ai.Config.Commander.GiveUpAttempts) return false;
            if (o.Plan != null && o.Plan.Method is IBreaches) return true;
            return cause != AttackCause.Walls && cause != AttackCause.Unreached;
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
