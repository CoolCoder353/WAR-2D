using System.Collections.Generic;
using Config;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: what the Hold lane methods share. The objective's lane is a lane into one of its bases
    /// (<c>o.Region</c>, the threat axis's base; <c>o.At</c> where the lane leaves it): the base's layout is
    /// <see cref="Layouts.OfOrDraft"/> (home's for the home region), and the layout lane is the one pointing most towards
    /// <c>o.At</c> from the layout's centre. Builders walk from home, so each Place step's time and Builder work include that
    /// walk. Its plans depend only on the lane being reachable: a trusted forecast against the lane raises the objective's
    /// value rather than breaking its plan.
    /// </summary>
    public abstract class HoldLaneMethod : MethodBase
    {
        private static readonly IAssumption[] Holds = { WAR2D.Ai.Assumptions.Reachable };

        /// <summary>Plot scratch (a method object belongs to one brain's library).</summary>
        protected readonly List<int2> Plots = new List<int2>(4);

        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.HoldLane;

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => Holds;

        /// <summary>The layout of the lane's base, and the lane in it (-1 without a layout).</summary>
        protected static BaseLayout LayoutOf(AiContext ai, Objective o, out int lane)
        {
            BaseLayout layout = ai.Layouts.OfOrDraft(ai, o.Region);
            lane = layout != null ? LaneOf(layout, o.At) : -1;
            return layout;
        }

        /// <summary>
        /// Fills <see cref="Plots"/> with the anchors to put turrets on: the lane's turret plots not built on yet, or
        /// <c>o.At</c> when the layout has no turret plot for the lane. False when every plot of the lane is built on (its
        /// turrets stand).
        /// </summary>
        protected bool TurretAnchors(AiContext ai, Objective o, BaseLayout layout, int lane)
        {
            int all = TurretPlots(ai, layout, lane, Plots);
            if (all == 0) Plots.Add(o.At);
            return Plots.Count > 0;
        }

        /// <summary>A Place step for a turret a Builder walks to from home.</summary>
        protected static Step Turret(AiContext ai, int2 at) => Place(ai, BuildingType.GunTurret, at, 1, TravelSeconds(ai, at));
    }

    /// <summary>Hold lane, Turrets: a Gun turret on each of the lane's free turret plots, all at once (each step after none).</summary>
    public sealed class HoldLaneTurrets : HoldLaneMethod
    {
        /// <inheritdoc/>
        public override string Name => "HoldLane.Turrets";

        /// <summary>True while a turret plot of the lane is free (or the layout has none for it: one turret at the lane spot).</summary>
        public override bool Applies(AiContext ai, Objective o)
        {
            BaseLayout layout = LayoutOf(ai, o, out int lane);
            return TurretAnchors(ai, o, layout, lane);
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            BaseLayout layout = LayoutOf(ai, o, out int lane);
            if (!TurretAnchors(ai, o, layout, lane)) return p;
            foreach (int2 at in Plots) Then(p, Turret(ai, at), -1);
            return p;
        }
    }

    /// <summary>
    /// Hold lane, Wall: the lane's wall line, and a turret on its first free turret plot (none when its plots are all built
    /// on), side by side. Only for a lane with a wall line no wider (rock to rock) than <c>MaxWallSpan</c>.
    /// </summary>
    public sealed class HoldLaneWall : HoldLaneMethod
    {
        /// <inheritdoc/>
        public override string Name => "HoldLane.Wall";

        /// <summary>True when the lane has a wall line whose span is at most <c>MaxWallSpan</c>.</summary>
        public override bool Applies(AiContext ai, Objective o)
        {
            BaseLayout layout = LayoutOf(ai, o, out int lane);
            WallLine line = WallOf(layout, lane);
            return line != null && line.Span <= ai.Config.Commander.MaxWallSpan;
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            BaseLayout layout = LayoutOf(ai, o, out int lane);
            WallLine line = WallOf(layout, lane);
            if (line == null || line.Span > ai.Config.Commander.MaxWallSpan) return p;
            Then(p, PlaceWall(ai, line, 1, TravelSeconds(ai, line.Centre)), -1);
            if (TurretAnchors(ai, o, layout, lane)) Then(p, Turret(ai, Plots[0]), -1);
            return p;
        }
    }

    /// <summary>
    /// Hold lane, Guard: <c>FormForce</c> of the lane threat × <c>DefendMargin</c> (the enemy strength believed near the lane
    /// spot, at least <c>Survive ThreatMin</c>; share key <c>Force(o.Id)</c>; forming takes units from the pool, so it holds
    /// that strength and takes no time of its own), then <c>Move</c> it to the lane's defence point (else the lane spot), the
    /// walk from home at its army's mean speed.
    /// </summary>
    public sealed class HoldLaneGuard : HoldLaneMethod
    {
        /// <inheritdoc/>
        public override string Name => "HoldLane.Guard";

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            AiSurviveConfig s = ai.Config.Commander.Ambitions.Survive;
            float need = math.max(ThreatNear(ai, (float2)o.At + 0.5f), s.ThreatMin) * s.DefendMargin;
            BaseLayout layout = LayoutOf(ai, o, out int lane);
            int2 post = layout != null && lane >= 0 && lane < layout.DefencePoints.Count ? layout.DefencePoints[lane] : o.At;
            var form = new Step
            {
                Kind = StepKind.FormForce, At = (int2)math.floor(ai.State.Home), Needs = new Needs { Strength = need },
                ShareKey = ShareKeys.Force(o.Id), Text = $"guard of {need:0}",
            };
            int at = Then(p, form, -1);
            var move = new Step
            {
                Kind = StepKind.Move, At = post,
                Needs = new Needs { Seconds = math.distance(ai.State.Home, (float2)post + 0.5f) / ArmySpeed(ai) },
                Text = $"guard to {post.x},{post.y}",
            };
            Then(p, move, at);
            return p;
        }
    }
}
