using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: what the Defend methods share. A Defend objective is about a base attacked or forecast to be: the base's
    /// region <c>o.Region</c> (its centre and radius + 4, at least <c>BaseRadius</c>; without a region, <c>BaseRadius</c> of
    /// <c>o.At</c>), the attack at <c>o.At</c>; an ally's (<c>o.Ally</c>, <c>o.Owner</c> the ally) only by a response. Every
    /// plan ends in the "attack beaten" wait: no enemy unit it sees now within the base, and no enemy force it believes in
    /// (seen within <c>EventMemorySeconds</c>) centred there, for <c>DefendClearSeconds</c>. The response a threat needs is the enemy strength believed near <c>o.At</c> (at
    /// least <c>Survive ThreatMin</c>) × <c>DefendMargin</c>. Defend depends on no assumption: it ends by its wait, or with the
    /// base (§4.2). The methods weigh by how well each can meet that need: Hold by the defence already at the base, Respond by
    /// what it can gather in ten reaction times, Recall 1 (it applies only when Respond can't gather it).
    /// </summary>
    public abstract class DefendMethod : MethodBase
    {
        private static readonly IAssumption[] None = new IAssumption[0];

        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.Defend;

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => None;

        /// <summary>The base a Defend is about: its region's centre and radius + 4 (at least <c>BaseRadius</c>), else <c>BaseRadius</c> of <c>o.At</c>.</summary>
        public static void Area(AiContext ai, Objective o, out float2 centre, out float radius)
        {
            float baseRadius = ai.Config.Play.BaseRadius;
            if (o.Region >= 0 && o.Region < ai.View.Regions.Length)
            {
                AiRegion r = ai.View.Regions[o.Region];
                centre = (float2)r.Centre + 0.5f;
                radius = math.max(baseRadius, r.Radius + 4f);
            }
            else
            {
                centre = (float2)o.At + 0.5f;
                radius = baseRadius;
            }
        }

        /// <summary>
        /// The enemy strength it believes in within <paramref name="radius"/> of a point (forces seen within
        /// <c>EventMemorySeconds</c>, by their centre: one per enemy owner).
        /// </summary>
        public static float EnemyIn(AiContext ai, float2 centre, float radius)
        {
            TeamView view = ai.View;
            double memory = ai.Board.EventMemorySeconds;
            float r2 = radius * radius, sum = 0f;
            IReadOnlyList<BelievedForce> forces = ai.Beliefs.Forces;
            for (int i = 0; i < forces.Count; i++)
            {
                BelievedForce f = forces[i];
                if (view.IsEnemy(f.Owner) && ai.Now - f.LastSeen <= memory && math.distancesq(f.Centre, centre) <= r2) sum += f.Strength;
            }
            return sum;
        }

        /// <summary>
        /// The enemy units it sees now within <paramref name="radius"/> of a point (its view's other units on its attack mask):
        /// a few raiders in the base while the rest of their army stands elsewhere, which one centre per owner misses.
        /// </summary>
        public static float EnemySeenIn(AiContext ai, float2 centre, float radius)
        {
            TeamView view = ai.View;
            float r2 = radius * radius, sum = 0f;
            foreach (AiUnit u in view.OtherUnits)
                if (view.IsEnemy(u.OwnerId) && math.distancesq(u.Position, centre) <= r2) sum += StrengthEstimate.Of(ai.Game, u);
            return sum;
        }

        /// <summary>The strength a response needs: the enemy strength believed near <c>o.At</c>, at least <c>Survive ThreatMin</c>, × <c>DefendMargin</c>.</summary>
        public static float Need(AiContext ai, Objective o)
        {
            AiSurviveConfig s = ai.Config.Commander.Ambitions.Survive;
            return math.max(ThreatNear(ai, (float2)o.At + 0.5f), s.ThreatMin) * s.DefendMargin;
        }

        /// <summary>The defence already at the base: its own fighting units within the base and its finished turrets there.</summary>
        public static float Local(AiContext ai, Objective o)
        {
            Area(ai, o, out float2 c, out float r);
            float sum = StrengthEstimate.Own(ai.Game, ai.View, c, r), r2 = r * r;
            foreach (AiBuilding b in ai.View.Buildings)
                if (b.OwnerId == ai.Owner && !b.Ghost && math.distancesq(ai.State.CentreOf(b), c) <= r2)
                    sum += StrengthEstimate.Of(ai.Game, b, ai.Config.Play.TurretStrength);
            return sum;
        }

        /// <summary>
        /// The strength it can gather for a response within <c>ReactionSeconds</c> × 10: its own units within
        /// <c>DefendRadius</c> of the base (those away with the main force are not), plus what its spare income buys by then.
        /// </summary>
        public static float Available(AiContext ai, Objective o)
        {
            Area(ai, o, out float2 c, out float _);
            float window = math.max(0f, ai.Difficulty.ReactionSeconds) * 10f;
            float spare = math.max(0f, ai.State.Income - ai.State.Upkeep);
            return StrengthEstimate.Own(ai.Game, ai.View, c, ai.Config.Play.DefendRadius) + spare * window;
        }

        /// <summary>
        /// The closing wait: the attack is beaten once, for <c>DefendClearSeconds</c>, no enemy unit it sees now has been within
        /// the base (<see cref="EnemySeenIn"/>) and no enemy force it believes in has been centred there (<see cref="EnemyIn"/>,
        /// which keeps an attack it no longer sees for the memory window); the clock starts again whenever either is.
        /// </summary>
        protected static Step Beaten(AiContext ai, Objective o)
        {
            Area(ai, o, out float2 c, out float r);
            float clear = ai.Config.Commander.DefendClearSeconds;
            double[] since = { double.NaN };   // since when the base has been clear
            return new Step
            {
                Kind = StepKind.WaitUntil, At = o.At, Needs = new Needs { Seconds = clear },
                Until = ctx =>
                {
                    if (EnemySeenIn(ctx, c, r) > 0f || EnemyIn(ctx, c, r) > 0f) { since[0] = double.NaN; return false; }
                    if (double.IsNaN(since[0])) since[0] = ctx.Now;
                    return ctx.Now - since[0] >= clear;
                },
                Text = $"the attack beaten ({clear:0}s clear)",
            };
        }

        /// <summary>The share of <paramref name="need"/> that <paramref name="have"/> meets, at most 1 (finite).</summary>
        protected static float Meets(float have, float need) => need > 0f ? math.clamp(have / need, 0f, 1f) : 1f;
    }

    /// <summary>
    /// Defend, Hold: the base's guard (a reflex of the force commander) and turrets hold; the plan is only the "attack
    /// beaten" wait. Its own bases only; it weighs the share of the need the defence at the base meets.
    /// </summary>
    public sealed class DefendHold : DefendMethod
    {
        /// <inheritdoc/>
        public override string Name => "Defend.Hold";

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => !o.Ally;

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) => Meets(Local(ai, o), Need(ai, o));

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            Then(p, Beaten(ai, o), -1);
            return p;
        }
    }

    /// <summary>
    /// Defend, Respond: <c>FormForce</c> a response of the need (share key <c>Force(o.Id)</c>) → <c>Move</c> it to the attack
    /// → <c>Attack</c> the attackers there → the "attack beaten" wait. The force holds its strength until the wait. The only
    /// method for an ally's base (<c>o.At</c> is where the ally is attacked). For its own bases it weighs the share of the need
    /// it can gather in ten reaction times.
    /// </summary>
    public sealed class DefendRespond : DefendMethod
    {
        /// <inheritdoc/>
        public override string Name => "Defend.Respond";

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) => o.Ally ? 1f : Meets(Available(ai, o), Need(ai, o));

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            float need = Need(ai, o);
            int2 home = (int2)math.floor(ai.State.Home);
            float clear = ai.Config.Commander.DefendClearSeconds;
            int at = Then(p, new Step
            {
                Kind = StepKind.FormForce, At = home, Needs = new Needs { Strength = need },
                ShareKey = ShareKeys.Force(o.Id), Text = $"response of {need:0}",
            }, -1);
            at = Then(p, new Step
            {
                Kind = StepKind.Move, At = o.At, Needs = new Needs { Strength = need, Seconds = math.distance(ai.State.Home, (float2)o.At + 0.5f) / ArmySpeed(ai) },
                Text = $"respond to {o.At.x},{o.At.y}",
            }, at);
            at = Then(p, new Step
            {
                Kind = StepKind.Attack, At = o.At, Needs = new Needs { Strength = need, Seconds = clear },
                Text = $"attack the attackers at {o.At.x},{o.At.y}",
            }, at);
            Then(p, Beaten(ai, o), at);
            return p;
        }
    }

    /// <summary>
    /// Defend, Recall: the main force (the force of the most valued running Destroy base whose FormForce is under way or
    /// done; a Defend of its own base has no owner, <c>o.Owner</c> 0, so any Destroy base counts; a Defend that names an
    /// owner takes only the Destroy base against that owner) comes home: <c>Move</c> it to the attack
    /// (<c>ForceId</c> its force's handle) → <c>Attack</c> the attackers → the "attack beaten" wait. Its own bases only, and
    /// only when a response can't gather the need in ten reaction times.
    /// </summary>
    public sealed class DefendRecall : DefendMethod
    {
        /// <inheritdoc/>
        public override string Name => "Defend.Recall";

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) =>
            !o.Ally && MainForce(ai, o, out _, out _) && Available(ai, o) < Need(ai, o);

        /// <summary>
        /// The main force: the most valued running Destroy base whose FormForce (share key <c>Force(id)</c>) is running or
        /// done, and that step. With <c>o.Owner</c> 0 (a Defend of its own base) any Destroy base counts; with an owner set,
        /// only one against that owner.
        /// </summary>
        public static bool MainForce(AiContext ai, Objective o, out Objective attack, out Step form)
        {
            attack = null;
            form = null;
            IReadOnlyList<Objective> all = ai.Commander?.All;
            if (all == null) return false;
            for (int i = 0; i < all.Count; i++)
            {
                Objective d = all[i];
                if (!d.Running || d.Kind != ObjectiveKind.DestroyBase || d.Plan == null) continue;
                if (o.Owner != 0 && d.Owner != o.Owner) continue;
                long key = ShareKeys.Force(d.Id);
                Step f = null;
                foreach (Step s in d.Plan.Steps)
                    if (s.Kind == StepKind.FormForce && s.ShareKey == key && (s.Done || s.State == StepState.Running)) { f = s; break; }
                if (f == null || (attack != null && d.Value <= attack.Value)) continue;
                attack = d;
                form = f;
            }
            return attack != null;
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            if (!MainForce(ai, o, out Objective attack, out Step form)) return p;
            // Where the force is: the farthest point of its plan under way or done (its gathering point, the HQ), else home.
            float2 from = ai.State.Home;
            foreach (Step s in attack.Plan.Steps)
                if ((s.Kind == StepKind.Move || s.Kind == StepKind.Attack) && (s.Done || s.State == StepState.Running)) from = (float2)s.At + 0.5f;
            int force = form.Handle;
            float clear = ai.Config.Commander.DefendClearSeconds;
            int at = Then(p, new Step
            {
                Kind = StepKind.Move, At = o.At, ForceId = force, Target = attack.Id,
                Needs = new Needs { Seconds = math.distance(from, (float2)o.At + 0.5f) / ArmySpeed(ai) },
                Text = $"recall the main force to {o.At.x},{o.At.y}",
            }, -1);
            at = Then(p, new Step
            {
                Kind = StepKind.Attack, At = o.At, ForceId = force, Needs = new Needs { Seconds = clear },
                Text = $"attack the attackers at {o.At.x},{o.At.y}",
            }, at);
            Then(p, Beaten(ai, o), at);
            return p;
        }
    }
}
