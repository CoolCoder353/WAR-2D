using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.4 §3.4: what the Develop region methods share. Each plan claims <c>ExpansionBuilders</c> for the region
    /// (share key <c>Claim(region)</c>, the walk from home as Take region's) and then places one to three buildings on the
    /// region's layout plots (<see cref="Layouts.OfOrDraft"/>). A method applies only to objectives of its upgrade kind.
    /// </summary>
    public abstract class DevelopMethod : MethodBase
    {
        private static readonly IAssumption[] Holds = { WAR2D.Ai.Assumptions.RegionHeld, WAR2D.Ai.Assumptions.Reachable };

        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.DevelopRegion;

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => Holds;

        /// <summary>The upgrade kind it is a recipe for.</summary>
        protected abstract UpgradeKind Upgrade { get; }

        /// <summary>True for a Develop region objective of its kind about a region of the map.</summary>
        public override bool Applies(AiContext ai, Objective o) => o.Upgrade == Upgrade && o.Region >= 0 && o.Region < ai.View.Regions.Length;

        /// <summary>The Builders a plan claims (<c>ExpansionBuilders</c>).</summary>
        protected static int Builders(AiContext ai) => math.max(1, ai.Config.Commander.ExpansionBuilders);

        /// <summary>The region's layout (claimed, else a draft).</summary>
        protected static BaseLayout Layout(AiContext ai, Objective o) => ai.Layouts.OfOrDraft(ai, o.Region);

        /// <summary>Appends ClaimBuilders for the region (as Take region's) and returns its index.</summary>
        protected static int Claim(AiContext ai, Objective o, Plan p)
        {
            Step claim = ClaimStep(ai, o.Region, Builders(ai));
            return Then(p, claim, -1);
        }

        /// <summary>
        /// The region's most threatened lane: the one pointing at the strongest enemy force it believes near the region (seen
        /// within <c>EventMemorySeconds</c>, weighed by nearness on <c>DefendRadius</c>), else at its nearest known enemy base,
        /// else lane 0.
        /// </summary>
        public static int ThreatLane(AiContext ai, BaseLayout layout, AiRegion region)
        {
            if (layout == null || layout.LaneDirs.Count == 0) return 0;
            float2 centre = (float2)region.Centre + 0.5f;
            float scale = math.max(1f, ai.Config.Play.DefendRadius), best = 0f;
            float2 towards = centre;
            bool found = false;
            IReadOnlyList<BelievedForce> forces = ai.Beliefs.Forces;
            for (int i = 0; i < forces.Count; i++)
            {
                BelievedForce f = forces[i];
                if (!ai.View.IsEnemy(f.Owner) || ai.Now - f.LastSeen > ai.Board.EventMemorySeconds) continue;
                float w = f.Strength * math.exp(-math.distance(f.Centre, centre) / scale);
                if (w > best) { best = w; towards = f.Centre; found = true; }
            }
            if (!found)
            {
                float bestD = float.MaxValue;
                foreach (EnemyBase b in ai.Board.EnemyBases.Values)
                {
                    if (!ai.View.IsEnemy(b.OwnerId)) continue;
                    float d = math.distance((float2)b.Anchor, centre);
                    if (d < bestD) { bestD = d; towards = (float2)b.Anchor; found = true; }
                }
            }
            return found ? LaneOf(layout, (int2)math.floor(towards)) : 0;
        }

        private static readonly List<int2> LaneScratch = new List<int2>(4);

        /// <summary>
        /// Up to <paramref name="most"/> free turret plots: the threat lane's first, then the other lanes' in order; when the
        /// layout has no turret plot at all, the threat lane's defence point (else the centre). Returns how many.
        /// </summary>
        public static int TurretSpots(AiContext ai, BaseLayout layout, AiRegion region, int most, List<int2> into)
        {
            into.Clear();
            List<int2> lanePlots = LaneScratch;
            int lane = ThreatLane(ai, layout, region), lanes = layout != null ? math.max(1, layout.LaneDirs.Count) : 1, plots = 0;
            for (int k = 0; k < lanes && into.Count < most; k++)
            {
                int l = (lane + k) % lanes;
                plots += TurretPlots(ai, layout, l, lanePlots);
                foreach (int2 a in lanePlots) if (into.Count < most) into.Add(a);
            }
            if (plots == 0 && into.Count == 0)
                into.Add(layout != null && lane < layout.DefencePoints.Count ? layout.DefencePoints[lane] : region.Centre);
            return into.Count;
        }
    }

    /// <summary>Develop region, Turrets: Gun turrets on free turret plots, the most threatened lane's first (<c>TurretsPerPlan</c> at most). × (1 + the threat share at the region).</summary>
    public sealed class DevelopTurrets : DevelopMethod
    {
        private readonly List<int2> scratch = new List<int2>(4);

        /// <inheritdoc/>
        public override string Name => "Develop.Turrets";

        /// <inheritdoc/>
        protected override UpgradeKind Upgrade => UpgradeKind.Defences;

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) =>
            base.Applies(ai, o) && TurretSpots(ai, Layout(ai, o), ai.View.Regions[o.Region], Most(ai), scratch) > 0;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int after = Claim(ai, o, p);
            TurretSpots(ai, Layout(ai, o), ai.View.Regions[o.Region], Most(ai), scratch);
            foreach (int2 at in scratch) after = Then(p, Place(ai, BuildingType.GunTurret, at, Builders(ai)), after);
            return p;
        }

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) => 1f + ThreatShare(ai, (float2)ai.View.Regions[o.Region].Centre);

        private static int Most(AiContext ai) => math.max(1, ai.Config.Commander.Develop.TurretsPerPlan);
    }

    /// <summary>Develop region, Wall: the most threatened lane's wall line, for a walling style, when it spans at most <c>MaxWallSpan</c> and isn't finished. × (1 + threat share).</summary>
    public sealed class DevelopWall : DevelopMethod
    {
        /// <inheritdoc/>
        public override string Name => "Develop.Wall";

        /// <inheritdoc/>
        protected override UpgradeKind Upgrade => UpgradeKind.Defences;

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => base.Applies(ai, o) && Line(ai, o) != null;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int after = Claim(ai, o, p);
            Then(p, PlaceWall(ai, Line(ai, o), Builders(ai)), after);
            return p;
        }

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) => 1f + ThreatShare(ai, (float2)ai.View.Regions[o.Region].Centre);

        /// <summary>The line it would build, or null.</summary>
        private static WallLine Line(AiContext ai, Objective o)
        {
            if (!ai.Style.Walls) return null;
            BaseLayout layout = Layout(ai, o);
            WallLine line = WallOf(layout, ThreatLane(ai, layout, ai.View.Regions[o.Region]));
            if (line == null || line.Span > ai.Config.Commander.MaxWallSpan) return null;
            foreach (int2 t in line.Tiles) if (ai.View.TileAt(t) != TileType.PlayerWall) return line;
            return null;
        }
    }

    /// <summary>
    /// Develop region, Mines: up to <c>MinesPerLane</c> Mines on the most threatened lane, from <c>MineAhead</c> tiles past
    /// its defence point outwards, <c>MineSpacing</c> apart, less the Mines of its own already there. × 2 for a style that
    /// holds its chokes.
    /// </summary>
    public sealed class DevelopMines : DevelopMethod
    {
        private readonly List<int2> scratch = new List<int2>(8);

        /// <inheritdoc/>
        public override string Name => "Develop.Mines";

        /// <inheritdoc/>
        protected override UpgradeKind Upgrade => UpgradeKind.Defences;

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => base.Applies(ai, o) && Spots(ai, o, scratch) > 0;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int after = Claim(ai, o, p);
            Spots(ai, o, scratch);
            foreach (int2 at in scratch) after = Then(p, Place(ai, BuildingType.Mine, at, Builders(ai)), after);
            return p;
        }

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) => ai.Style.HoldsChokes ? 2f : 1f;

        /// <summary>The Mine spots still to fill on the threat lane (none without a lane direction).</summary>
        private static int Spots(AiContext ai, Objective o, List<int2> into)
        {
            into.Clear();
            BaseLayout layout = Layout(ai, o);
            AiRegion region = ai.View.Regions[o.Region];
            if (layout == null || layout.LaneDirs.Count == 0) return 0;
            AiDevelopConfig d = ai.Config.Commander.Develop;
            int lane = ThreatLane(ai, layout, region);
            float2 dir = layout.LaneDirs[lane];
            float2 start = lane < layout.DefencePoints.Count ? (float2)layout.DefencePoints[lane] : (float2)layout.Centre + dir * region.Radius;
            float2 mid = start + dir * (d.MineAhead + d.MineSpacing * (d.MinesPerLane - 1) * 0.5f);
            int have = ai.State.CountNear(BuildingType.Mine, mid, d.MineSpacing * d.MinesPerLane * 0.5f + 1f);
            for (int k = 0; k < d.MinesPerLane && into.Count < d.MinesPerLane - have; k++)
            {
                int2 at = (int2)math.floor(start + dir * (d.MineAhead + d.MineSpacing * k));
                if (!ai.State.Placement.IsUsed(at) && !into.Contains(at)) into.Add(at);
            }
            return into.Count;
        }
    }

    /// <summary>
    /// Develop region, Producer: one producer on a free Production plot (else the region's centre). The style's
    /// <c>FirstProducer</c> when it has none there; else the type whose units its army mix weighs most per finished
    /// producer of that type it has in all its bases.
    /// </summary>
    public sealed class DevelopProducer : DevelopMethod
    {
        private static readonly BuildingType[] Types = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };

        /// <inheritdoc/>
        public override string Name => "Develop.Producer";

        /// <inheritdoc/>
        protected override UpgradeKind Upgrade => UpgradeKind.Producers;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int2 at = FreePlot(ai, Layout(ai, o), PlotKind.Production, ai.View.Regions[o.Region].Centre);
            int after = Claim(ai, o, p);
            Then(p, Place(ai, Producer(ai, o.Region), at, Builders(ai)), after);
            return p;
        }

        /// <summary>The producer a region gets next (see the class summary).</summary>
        public static BuildingType Producer(AiContext ai, int region)
        {
            BuildingType first = System.Array.IndexOf(Types, ai.Style.FirstProducer) >= 0 ? ai.Style.FirstProducer : BuildingType.Barracks;
            if (RegionDevelopment.ProducersAt(ai, region) == 0) return first;
            BuildingType best = first;
            float bestScore = -1f;
            foreach (BuildingType t in Types)
            {
                float mix = 0f;
                foreach (UnitType u in SpawnerRules.Produces(t))
                    if (ai.Style.ArmyMix.TryGetValue(u, out float w)) mix += math.max(0f, w);
                float score = mix / (1f + ai.State.CompleteCount[(int)t]);
                if (score > bestScore) { bestScore = score; best = t; }
            }
            return best;
        }
    }

    /// <summary>
    /// Develop region, Jammer: a Jammer on a free Intel plot (else the centre) once a producer of its own stands there, none
    /// of its Jammers does, and it believes an enemy base within <c>JammerReach</c>. × (1 + producers there).
    /// </summary>
    public sealed class DevelopJammer : DevelopMethod
    {
        /// <inheritdoc/>
        public override string Name => "Develop.Jammer";

        /// <inheritdoc/>
        protected override UpgradeKind Upgrade => UpgradeKind.Producers;

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o)
        {
            if (!base.Applies(ai, o)) return false;
            AiRegion region = ai.View.Regions[o.Region];
            if (RegionDevelopment.ProducersAt(ai, o.Region) == 0) return false;
            if (ai.State.CountNear(BuildingType.Jammer, region.Centre, RegionDevelopment.Reach(region)) > 0) return false;
            float reach = ai.Config.Commander.Develop.JammerReach;
            foreach (EnemyBase b in ai.Board.EnemyBases.Values)
                if (ai.View.IsEnemy(b.OwnerId) && math.distance((float2)b.Anchor, (float2)region.Centre) <= reach) return true;
            return false;
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int2 at = FreePlot(ai, Layout(ai, o), PlotKind.Intel, ai.View.Regions[o.Region].Centre);
            int after = Claim(ai, o, p);
            Then(p, Place(ai, BuildingType.Jammer, at, Builders(ai)), after);
            return p;
        }

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) => 1f + RegionDevelopment.ProducersAt(ai, o.Region);
    }

    /// <summary>Develop region, Radar: a Radar on the free Intel plot towards the most threatened lane (else the centre).</summary>
    public sealed class DevelopRadar : DevelopMethod
    {
        /// <inheritdoc/>
        public override string Name => "Develop.Radar";

        /// <inheritdoc/>
        protected override UpgradeKind Upgrade => UpgradeKind.Intel;

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o)
        {
            if (!base.Applies(ai, o)) return false;
            BaseLayout layout = Layout(ai, o);
            if (layout == null) return true;
            bool any = false;
            foreach (Plot pl in layout.Plots)
            {
                if (pl.Kind != PlotKind.Intel) continue;
                any = true;
                if (!pl.Dropped && !ai.State.Placement.IsUsed(pl.Anchor)) return true;
            }
            return !any;
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            AiRegion region = ai.View.Regions[o.Region];
            BaseLayout layout = Layout(ai, o);
            int2 at = region.Centre;
            if (layout != null)
            {
                int lane = ThreatLane(ai, layout, region);
                float2 dir = lane < layout.LaneDirs.Count ? layout.LaneDirs[lane] : float2.zero;
                float best = float.MinValue;
                foreach (Plot pl in layout.Plots)
                {
                    if (pl.Kind != PlotKind.Intel || pl.Dropped || ai.State.Placement.IsUsed(pl.Anchor)) continue;
                    float dot = math.dot(math.normalizesafe((float2)(pl.Anchor - layout.Centre)), dir);
                    if (dot > best) { best = dot; at = pl.Anchor; }
                }
            }
            int after = Claim(ai, o, p);
            Then(p, Place(ai, BuildingType.Radar, at, Builders(ai)), after);
            return p;
        }
    }

    /// <summary>
    /// Develop region, Rebuild: what of its package the region lacks (<see cref="RegionDevelopment.Missing"/>), in the
    /// package's order: the Miner (a search point at the centre), one turret (as Develop.Turrets places them), the top
    /// lane's wall line.
    /// </summary>
    public sealed class DevelopRebuild : DevelopMethod
    {
        private readonly List<int2> scratch = new List<int2>(2);

        /// <inheritdoc/>
        public override string Name => "Develop.Rebuild";

        /// <inheritdoc/>
        protected override UpgradeKind Upgrade => UpgradeKind.Restore;

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => base.Applies(ai, o) && RegionDevelopment.Missing(ai, o.Region) != RestoreParts.None;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            AiRegion region = ai.View.Regions[o.Region];
            RestoreParts m = RegionDevelopment.Missing(ai, o.Region);
            int after = Claim(ai, o, p);
            if ((m & RestoreParts.Miner) != 0) after = Then(p, Place(ai, BuildingType.Miner, region.Centre, Builders(ai)), after);
            if ((m & RestoreParts.Turret) != 0 && TurretSpots(ai, Layout(ai, o), region, 1, scratch) > 0)
                after = Then(p, Place(ai, BuildingType.GunTurret, scratch[0], Builders(ai)), after);
            if ((m & RestoreParts.Wall) != 0) Then(p, PlaceWall(ai, RegionDevelopment.TopWall(ai, o.Region), Builders(ai)), after);
            return p;
        }
    }
}
