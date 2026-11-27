using System.Collections.Generic;
using Config;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: what the Know methods share. Know is done when it has a sighting of the area (<c>o.At</c>) newer than
    /// when the objective started: every plan ends with a <c>WaitUntil</c> on <see cref="Blackboard.LastSeenAt"/> (for a start
    /// site the base guess picked, on <see cref="Blackboard.ClearSeenAt"/>: its whole clearing, stall fix 3, F2; a Probe,
    /// which sees no whole clearing, doesn't apply there, nor a Radar too far to see all of it).
    /// </summary>
    public abstract class KnowMethod : MethodBase
    {
        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.Know;

        /// <summary>
        /// Stall fix 3 (F1, F2): a Know of a start site the base guess picked (no target; the site's index as its lane, so each
        /// site is its own objective). It is done only once the site's whole clearing has been seen.
        /// </summary>
        public static bool GuessedSite(Objective o) => o.Kind == ObjectiveKind.Know && o.Target == 0 && o.Lane >= 0;

        /// <summary>
        /// The closing WaitUntil: a sighting of <c>o.At</c> newer than <c>o.Started</c>; for a guessed start site
        /// (<see cref="GuessedSite"/>), its whole start clearing in sight since then (stall fix 3, F2: an HQ may stand 12 tiles
        /// beyond the site's centre, out of sight of a Scout that sees the centre). Building the plan starts the watch on
        /// <c>o.At</c>.
        /// </summary>
        protected static Step Sighting(AiContext ai, Objective o)
        {
            ai.Board.Watch(o.At);
            int2 at = o.At;
            bool clearing = GuessedSite(o);
            return new Step
            {
                Kind = StepKind.WaitUntil, At = at, Text = $"sight of {at.x},{at.y}",
                Until = ctx => clearing ? ctx.Board.ClearSeenAt(at) > o.Started : ctx.Board.LastSeenAt(at) > o.Started,
            };
        }
    }

    /// <summary>
    /// Know, Scout: a <c>Scout</c> step at the area (the Scouting executor sends a Scout no force holds), then the sighting
    /// wait. Its estimate counts making a Scout when none is free and the walk over ground (stall 2, G7: a Scout taken from a
    /// force never went, and the bare straight walk dropped most Know objectives at their deadline).
    /// </summary>
    public sealed class KnowScout : KnowMethod
    {
        private static readonly IAssumption[] None = new IAssumption[0];

        /// <inheritdoc/>
        public override string Name => "Know.Scout";

        /// <summary>Stall 2 (G7): it has a Scout no force holds, or a Barracks to make one (the executor asks Production then).</summary>
        public override bool Applies(AiContext ai, Objective o) =>
            ai.Brain?.Manager<ScoutingManager>()?.FreeScout(ai, (float2)o.At + 0.5f, out _) == true || ai.State.CompleteCount[(int)BuildingType.Barracks] > 0;

        /// <summary>
        /// Stall 2 (G7): how long a Scout takes to see <paramref name="at"/>: the walk from its free Scout nearest there (none:
        /// one made first, from home: the units of other types queued on its Barracks (<see cref="ArmyMethod.QueuedSeconds"/>,
        /// review M9) and its build seconds), over ground, so × <c>MarchSlack</c> as an army's march.
        /// </summary>
        public static float ScoutSeconds(AiContext ai, int2 at)
        {
            UnitConfig c = ai.State.UnitOf(UnitType.Scout);
            float speed = c != null && c.MoveSpeed > 0f ? c.MoveSpeed : ArmySpeed(ai);
            float2 to = (float2)at + 0.5f, from = ai.State.Home;
            float make = 0f;
            ScoutingManager scouting = ai.Brain?.Manager<ScoutingManager>();
            if (scouting == null || !scouting.FreeScout(ai, to, out from))
            {
                from = ai.State.Home;
                int barracks = math.max(1, ai.State.CompleteCount[(int)BuildingType.Barracks]);
                make = ArmyMethod.QueuedSeconds(ai, BuildingType.Barracks, UnitType.Scout, barracks) + (c != null ? c.BuildSeconds : 0f);
            }
            return make + math.distance(from, to) / math.max(0.5f, speed) * math.max(1f, ai.Config.Play.MarchSlack);
        }

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => None;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            var scout = new Step
            {
                Kind = StepKind.Scout, At = o.At, Unit = UnitType.Scout, Count = 1,
                Needs = new Needs { Seconds = ScoutSeconds(ai, o.At) },
                Text = $"scout {o.At.x},{o.At.y}",
            };
            Then(p, Sighting(ai, o), Then(p, scout, -1));
            return p;
        }
    }

    /// <summary>
    /// Know, Radar: a Radar on an intel plot of a held base that reaches the area (within the Radar's sight of
    /// <c>o.At</c>), then the sighting wait. Applies only when such a plot is free.
    /// </summary>
    public sealed class KnowRadar : KnowMethod
    {
        private static readonly IAssumption[] None = new IAssumption[0];

        /// <inheritdoc/>
        public override string Name => "Know.Radar";

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => None;

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => PlotFor(ai, o, out _);

        /// <summary>The first free intel plot of a held base within the Radar's sight of <c>o.At</c> (of the whole clearing, for a guessed start site).</summary>
        public static bool PlotFor(AiContext ai, Objective o, out int2 anchor)
        {
            anchor = default;
            BuildingConfig radar = ai.State.BuildingOf(BuildingType.Radar);
            if (radar == null || radar.Sight <= 0f) return false;
            // Stall fix 3 (F2): a guessed start site's whole clearing must be in its sight.
            float reach = GuessedSite(o) ? radar.Sight - (ai.View.HqClearRadius + 1f) : radar.Sight;
            if (reach <= 0f) return false;
            float r2 = reach * reach;
            foreach (BaseLayout l in ai.Layouts.All)
                foreach (Plot pl in l.Plots)
                {
                    if (pl.Kind != PlotKind.Intel || pl.Dropped || ai.State.Placement.IsUsed(pl.Anchor)) continue;
                    if (math.distancesq((float2)pl.Anchor, (float2)o.At) > r2) continue;
                    anchor = pl.Anchor;
                    return true;
                }
            return false;
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            if (!PlotFor(ai, o, out int2 at)) return p;
            Then(p, Sighting(ai, o), Then(p, Place(ai, BuildingType.Radar, at, 1, TravelSeconds(ai, at)), -1));
            return p;
        }
    }

    /// <summary>
    /// Know, Probe: a small force (<c>ProbeStrength</c>) walks to the area and home again: <c>FormForce</c> (share key
    /// <c>Force(o.Id)</c>) → <c>Move</c> there → <c>Move</c> home, then the sighting wait.
    /// </summary>
    public sealed class KnowProbe : KnowMethod
    {
        private static readonly IAssumption[] Holds = { WAR2D.Ai.Assumptions.Reachable };

        /// <inheritdoc/>
        public override string Name => "Know.Probe";

        /// <summary>Stall fix 3 (F2): not for a guessed start site: a probe's few units never see its whole clearing at once.</summary>
        public override bool Applies(AiContext ai, Objective o) => !GuessedSite(o);

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => Holds;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int2 home = (int2)math.floor(ai.State.Home);
            float walk = math.distance(ai.State.Home, (float2)o.At + 0.5f) / ArmySpeed(ai);
            float strength = ai.Config.Commander.ProbeStrength;
            int form = Then(p, new Step
            {
                Kind = StepKind.FormForce, At = home, Needs = new Needs { Strength = strength },
                ShareKey = ShareKeys.Force(o.Id), Text = $"probe of {strength:0}",
            }, -1);
            int there = Then(p, new Step { Kind = StepKind.Move, At = o.At, Needs = new Needs { Seconds = walk }, Text = $"probe to {o.At.x},{o.At.y}" }, form);
            int back = Then(p, new Step { Kind = StepKind.Move, At = home, Needs = new Needs { Seconds = walk }, Text = "probe home" }, there);
            Then(p, Sighting(ai, o), back);
            return p;
        }
    }
}
