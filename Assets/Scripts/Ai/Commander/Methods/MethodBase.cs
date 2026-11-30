using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: what every method shares. Its weight is its config weight (<c>&lt;Commander&gt;&lt;Methods&gt;</c>, 1 when
    /// unlisted) × its style's leaning on it (<see cref="AiStyleConfig.MethodLeanOf"/>) × <see cref="Situation"/>, made finite
    /// and at least 0. The helpers build steps with estimated needs and find a base's plots, so each method is only its recipe.
    /// </summary>
    public abstract class MethodBase : IMethod
    {
        /// <inheritdoc/>
        public abstract string Name { get; }
        /// <inheritdoc/>
        public abstract ObjectiveKind For { get; }
        /// <inheritdoc/>
        public abstract IReadOnlyList<IAssumption> Assumptions { get; }

        /// <inheritdoc/>
        public virtual bool Applies(AiContext ai, Objective o) => true;

        /// <inheritdoc/>
        public abstract Plan Build(AiContext ai, Objective o);

        /// <inheritdoc/>
        public float Weight(AiContext ai, Objective o)
        {
            float w = ai.Config.Commander.Methods.TryGetValue(Name, out float c) ? c : 1f;
            w *= ai.Style.MethodLeanOf(Name) * Situation(ai, o);
            return math.isfinite(w) ? math.max(0f, w) : 0f;
        }

        /// <summary>How much the situation favours this method for the objective now (1: neutral).</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective.</param>
        protected virtual float Situation(AiContext ai, Objective o) => 1f;

        // ---- needs ----

        /// <summary>A Builder's speed in tiles a second (its unit config; at least 0.5).</summary>
        public static float BuilderSpeed(AiContext ai) =>
            ai.Game.Units.TryGetValue(UnitType.Builder, out UnitConfig c) ? math.max(0.5f, c.MoveSpeed) : 0.5f;

        /// <summary>Its army's speed: the mean speed of its own fighting units (not Builders), else a Builder's.</summary>
        public static float ArmySpeed(AiContext ai)
        {
            float sum = 0f;
            int n = 0;
            foreach (AiUnit u in ai.View.OwnUnits)
            {
                if (u.Type == UnitType.Builder || !ai.Game.Units.TryGetValue(u.Type, out UnitConfig c) || c.MoveSpeed <= 0f) continue;
                sum += c.MoveSpeed;
                n++;
            }
            return n > 0 ? math.max(0.5f, sum / n) : BuilderSpeed(ai);
        }

        /// <summary>Seconds a Builder takes to walk from home to a tile (straight-line distance over its speed).</summary>
        public static float TravelSeconds(AiContext ai, int2 to) =>
            math.distance(ai.State.Home, (float2)to + 0.5f) / BuilderSpeed(ai);

        /// <summary>
        /// Seconds one Builder takes to build a type: its <c>BuildSeconds</c>, else (the health rule) its health over
        /// <c>Siege BuildPower</c>.
        /// </summary>
        public static float BuildSeconds(AiContext ai, BuildingType type)
        {
            BuildingConfig c = ai.State.BuildingOf(type);
            if (c == null) return 0f;
            return c.BuildSeconds > 0f ? c.BuildSeconds : c.Health / math.max(0.1f, ai.Game.Siege.BuildPower);
        }

        /// <summary>
        /// A Place step for a building: its cost, <paramref name="builders"/> Builders at once, the Builder work (one Builder's
        /// build seconds, plus each Builder's walk of <paramref name="travel"/> seconds), and its time (the walk plus the build
        /// split between the Builders). Share key: the building and its anchor.
        /// </summary>
        public static Step Place(AiContext ai, BuildingType type, int2 at, int builders, float travel = 0f)
        {
            builders = math.max(1, builders);
            float build = BuildSeconds(ai, type);
            return new Step
            {
                Kind = StepKind.Place, Building = type, At = at, Count = 1,
                Needs = new Needs { Money = ai.State.CostOf(type), Builders = builders, BuilderSeconds = build + travel * builders, Seconds = travel + build / builders },
                ShareKey = ShareKeys.Place(type, at), Text = $"{type} at {at.x},{at.y}",
            };
        }

        /// <summary>
        /// A Place step for a wall line (<see cref="Step.Wall"/>): At its centre, Count its lane; its needs are its tiles not
        /// yet a wall, each <c>Siege WallCost</c> and a wall's health over <c>BuildPower</c> of Builder work, split between
        /// <paramref name="builders"/> Builders after a walk of <paramref name="travel"/> seconds. Share key: the line's centre.
        /// </summary>
        public static Step PlaceWall(AiContext ai, WallLine line, int builders, float travel = 0f)
        {
            builders = math.max(1, builders);
            int missing = 0;
            foreach (int2 t in line.Tiles) if (ai.View.TileAt(t) != TileType.PlayerWall) missing++;
            float build = missing * ai.Game.Siege.WallHealth / math.max(0.1f, ai.Game.Siege.BuildPower);
            return new Step
            {
                Kind = StepKind.Place, Building = Step.Wall, At = line.Centre, Count = line.Lane,
                Needs = new Needs { Money = missing * ai.Game.Siege.WallCost, Builders = builders, BuilderSeconds = build + travel * builders, Seconds = travel + build / builders },
                ShareKey = ShareKeys.Place(Step.Wall, line.Centre), Text = $"wall line at {line.Centre.x},{line.Centre.y} ({missing} tiles)",
            };
        }

        /// <summary>
        /// The ClaimBuilders step for a region (v0.21.3 Take region's, v0.21.4 Develop region's): <paramref name="builders"/>
        /// Builders at the region's centre, share key <c>Claim(region)</c>, needing them for the walk from home.
        /// </summary>
        protected static Step ClaimStep(AiContext ai, int region, int builders)
        {
            int2 centre = ai.View.Regions[region].Centre;
            float walk = TravelSeconds(ai, centre);
            return new Step
            {
                Kind = StepKind.ClaimBuilders, Count = builders, At = centre,
                Needs = new Needs { Builders = builders, BuilderSeconds = walk * builders, Seconds = walk },
                ShareKey = ShareKeys.Claim(region), Text = $"{builders} Builders to region {region}",
            };
        }

        /// <summary>Appends a step to a plan after the step at <paramref name="after"/> (-1: none) and returns its index.</summary>
        public static int Then(Plan p, Step s, int after)
        {
            s.After = after;
            p.Add(s);
            return p.Steps.Count - 1;
        }

        // ---- threat ----

        /// <summary>The enemy strength it believes near a point (forces seen lately, weighed by nearness on <c>DefendRadius</c>).</summary>
        public static float ThreatNear(AiContext ai, float2 at) =>
            Ambitions.ForcesNear(ai, ai.Beliefs.Forces, at, ai.Config.Play.DefendRadius);

        /// <summary>
        /// The threat at a point as a share (0..1): the enemy strength near it over that and its own army's, 0 while at most
        /// <c>Survive ThreatMin</c>.
        /// </summary>
        public static float ThreatShare(AiContext ai, float2 at)
        {
            float e = ThreatNear(ai, at);
            if (e <= ai.Config.Commander.Ambitions.Survive.ThreatMin) return 0f;
            return e / math.max(1f, e + StrengthEstimate.Own(ai.Game, ai.View, float2.zero, 0f));
        }

        // ---- plots ----

        /// <summary>
        /// The layout lane pointing most towards <paramref name="towards"/> from the layout's centre (0 when the point is the
        /// centre or the layout has one lane).
        /// </summary>
        public static int LaneOf(BaseLayout layout, int2 towards)
        {
            float2 d = math.normalizesafe((float2)(towards - layout.Centre));
            int best = 0;
            float bestDot = float.MinValue;
            for (int i = 0; i < layout.LaneDirs.Count; i++)
            {
                float dot = math.dot(layout.LaneDirs[i], d);
                if (dot > bestDot) { bestDot = dot; best = i; }
            }
            return best;
        }

        /// <summary>
        /// The anchors of a lane's turret plots not yet built on or dropped, in layout order, into <paramref name="into"/>;
        /// returns how many turret plots the lane has at all.
        /// </summary>
        public static int TurretPlots(AiContext ai, BaseLayout layout, int lane, List<int2> into)
        {
            into.Clear();
            int all = 0;
            if (layout == null) return 0;
            foreach (Plot p in layout.Plots)
            {
                if (p.Kind != PlotKind.Defence || p.Lane != lane) continue;
                all++;
                if (!p.Dropped && !ai.State.Placement.IsUsed(p.Anchor)) into.Add(p.Anchor);
            }
            return all;
        }

        /// <summary>The first free plot of a kind (production, intel) in a layout, else <paramref name="fallback"/>.</summary>
        public static int2 FreePlot(AiContext ai, BaseLayout layout, PlotKind kind, int2 fallback)
        {
            if (layout == null) return fallback;
            foreach (Plot p in layout.Plots)
                if (p.Kind == kind && !p.Dropped && !ai.State.Placement.IsUsed(p.Anchor)) return p.Anchor;
            return fallback;
        }

        /// <summary>A lane's wall line in a layout, or null (none drawn: no cross-section narrow enough in reach).</summary>
        public static WallLine WallOf(BaseLayout layout, int lane) =>
            layout != null && lane >= 0 && lane < layout.Walls.Count ? layout.Walls[lane] : null;
    }
}
