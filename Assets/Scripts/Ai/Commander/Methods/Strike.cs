using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: what the Strike methods share. A Strike objective is about a target (<c>o.Target</c>, a building it
    /// believes in, at <c>o.At</c>). A force (fast units first; the Needs only count strength: the executor picks the units)
    /// of the target's defence, at least a threat's worth, × <c>AttackAdvantage</c> is formed and sent.
    /// </summary>
    public abstract class StrikeMethod : MethodBase
    {
        private static readonly IAssumption[] Holds = { WAR2D.Ai.Assumptions.TargetBelieved, WAR2D.Ai.Assumptions.StrongerThere };

        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.Strike;

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => Holds;

        /// <summary>
        /// A staging point <c>StageDistance</c> short of a target, on the side <paramref name="from"/> is on (ground near it);
        /// the target itself when it is within one and a half of that. It deliberately omits ArmyManager.BeginStage's attack-memory
        /// sides and breach distance: a raid doesn't breach walls and a failed side isn't a lesson for one.
        /// </summary>
        public static int2 StagingPoint(AiContext ai, float2 from, int2 target)
        {
            float stage = ai.Config.Play.StageDistance;
            float2 to = (float2)target + 0.5f;
            float d = math.distance(from, to);
            if (stage <= 0f || d <= stage * 1.5f) return target;
            return ai.State.GroundNear(to + (from - to) / d * stage, (int)math.max(stage, 2f));
        }

        /// <summary>The target's believed defence: its known turrets and the army seen near it (its fight-model worth; at least the army seen within <c>DefendRadius</c> lately, stall fix 3).</summary>
        public static float DefenceOf(AiContext ai, Objective o) => DefenceOf(ai, o.At, o.Owner, o.Target);

        /// <summary>
        /// A target's believed defence (its known turrets and the army seen near it), by its tile, owner (0: the target's) and
        /// id; the turrets within <c>ArmyRadius</c> of it, or within <paramref name="radius"/> when that is more (an area
        /// strike on a whole expansion: review M8).
        /// </summary>
        public static float DefenceOf(AiContext ai, int2 target, int owner, int targetId, float radius = 0f)
        {
            AiPlayConfig play = ai.Config.Play;
            float2 at = (float2)target + 0.5f;
            Force defence = AiForces.KnownTurrets(ai, at, math.max(play.ArmyRadius, radius));
            if (owner == 0 && ai.Beliefs.TryGetBuilding(targetId, out AiBuilding b)) owner = b.OwnerId;
            float army = 0f;
            if (owner != 0 && ai.Beliefs.TryGetArmy(owner, out ArmySighting seen) && math.distancesq(seen.Centre, at) <= 4f * play.ArmyRadius * play.ArmyRadius)
                army = AiForces.EnemyArmy(ai, owner).Value;
            // Stall fix 3 (F5): and at least the enemy army it saw near the target lately (its sighting's centre may be far off
            // when the army stands between home and its expansions).
            army = math.max(army, ArmyNear(ai, target, owner));
            return defence.Value + army;
        }

        /// <summary>
        /// Stall fix 3 (F5): the enemy army it saw within <c>DefendRadius</c> of a target in the last <c>EventMemorySeconds</c>
        /// (<see cref="Blackboard.EnemySeenNear"/>): <paramref name="owner"/>'s units only (review minor 3; 0: any enemy's), as
        /// misjudged for them.
        /// </summary>
        public static float ArmyNear(AiContext ai, int2 target, int owner)
        {
            float near = ai.Board.EnemySeenNear((float2)target + 0.5f, ai.Config.Play.DefendRadius, ai.Board.EventMemorySeconds, owner);
            return owner != 0 ? near * ai.Beliefs.TheirFactor(owner, near) : near;
        }

        /// <summary>The strength a strike wants: <see cref="Strength"/> of the target's believed defence.</summary>
        protected static float Wanted(AiContext ai, Objective o) => Strength(ai, DefenceOf(ai, o));

        /// <summary>
        /// The strength a strike on a believed <paramref name="defence"/> wants: the defence, at least a threat's worth
        /// (<c>Survive ThreatMin</c>: stall 2, G2, what it saw there is often nothing, and one Scout met the real defenders),
        /// × <c>AttackAdvantage</c>.
        /// </summary>
        public static float Strength(AiContext ai, float defence) =>
            math.max(defence, ai.Config.Commander.Ambitions.Survive.ThreatMin) * math.max(1f, ai.Policy.AttackAdvantage);

        /// <summary>The FormForce step of a strike (share key <c>Force(o.Id)</c>), at home.</summary>
        protected static Step Form(AiContext ai, Objective o, float strength) => new Step
        {
            Kind = StepKind.FormForce, At = (int2)math.floor(ai.State.Home), Needs = new Needs { Strength = strength },
            ShareKey = ShareKeys.Force(o.Id), Text = $"strike force of {strength:0}",
        };

        /// <summary>A Move step of the force to a tile, at its army's speed from home.</summary>
        protected static Step MoveTo(AiContext ai, int2 at, string text) => new Step
        {
            Kind = StepKind.Move, At = at, Needs = new Needs { Seconds = math.distance(ai.State.Home, (float2)at + 0.5f) / ArmySpeed(ai) }, Text = text,
        };
    }

    /// <summary>
    /// Strike, Raid: <c>FormForce</c> (fast units first, strength <see cref="StrikeMethod.Strength"/>) → <c>Move</c> to the
    /// staging point → <c>Attack</c> the target → <c>Attack</c> the rest of its expansion (its region, stall 2) → <c>Move</c> home.
    /// </summary>
    public sealed class StrikeRaid : StrikeMethod
    {
        /// <inheritdoc/>
        public override string Name => "Strike.Raid";

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int2 home = (int2)math.floor(ai.State.Home);
            int2 stage = StagingPoint(ai, ai.State.Home, o.At);
            int form = Then(p, Form(ai, o, Wanted(ai, o)), -1);
            int move = Then(p, MoveTo(ai, stage, $"raid staging {stage.x},{stage.y}"), form);
            var attack = new Step
            {
                Kind = StepKind.Attack, At = o.At, Target = o.Target,
                Needs = new Needs { Seconds = math.distance((float2)stage, (float2)o.At) / ArmySpeed(ai) }, Text = $"raid {o.At.x},{o.At.y}",
            };
            int hit = Then(p, attack, move);
            // Stall 2 (G2): then the rest of the target's expansion (every building of theirs in its region).
            int region = ai.State.RegionAt((float2)o.At + 0.5f, 8f);
            if (region >= 0 && region < ai.View.Regions.Length)
            {
                AiRegion r = ai.View.Regions[region];
                hit = Then(p, new Step
                {
                    Kind = StepKind.Attack, At = (int2)r.Centre, Radius = r.Radius + 4f,
                    Needs = new Needs { Seconds = (r.Radius + 4f) / ArmySpeed(ai) }, Text = $"clear the expansion at {r.Centre.x},{r.Centre.y}",
                }, hit);
            }
            Then(p, MoveTo(ai, home, "raid home"), hit);
            return p;
        }
    }

    /// <summary>
    /// Strike, Post: <c>FormForce</c> → <c>Move</c> to the choke of the target's region (where it leaves towards home) →
    /// <c>WaitUntil</c> the target is destroyed or <c>PostSeconds</c> (Warpath) have passed since it arrived.
    /// </summary>
    public sealed class StrikePost : StrikeMethod
    {
        /// <inheritdoc/>
        public override string Name => "Strike.Post";

        /// <summary>The point of the target's region on the side of home (the target itself without a region).</summary>
        public static int2 ChokeOf(AiContext ai, int2 target)
        {
            int region = ai.State.RegionAt((float2)target + 0.5f);
            if (region < 0 || region >= ai.View.Regions.Length) return target;
            AiRegion r = ai.View.Regions[region];
            float2 toHome = math.normalizesafe(ai.State.Home - (float2)r.Centre);
            return ai.State.GroundNear((float2)r.Centre + toHome * r.Radius, math.max(2, r.Radius / 2));
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int2 choke = ChokeOf(ai, o.At);
            float seconds = ai.Config.Warpath.PostSeconds;
            int form = Then(p, Form(ai, o, Wanted(ai, o)), -1);
            Step move = MoveTo(ai, choke, $"post at {choke.x},{choke.y}");
            int at = Then(p, move, form);
            int target = o.Target;
            double[] first = { double.NaN };   // when the wait was first evaluated (the post's arrival)
            var wait = new Step
            {
                Kind = StepKind.WaitUntil, At = choke, Needs = new Needs { Seconds = seconds },
                // Target gone: also true when a stale ghost of it expires (accepted: the target is no longer believed in).
                Until = ai =>
                {
                    if (double.IsNaN(first[0])) first[0] = ai.Now;
                    return (target != 0 && !ai.Beliefs.Knows(target)) || ai.Now - first[0] >= seconds;
                },
                Text = $"hold the post {seconds:0}s",
            };
            Then(p, wait, at);
            return p;
        }
    }
}
