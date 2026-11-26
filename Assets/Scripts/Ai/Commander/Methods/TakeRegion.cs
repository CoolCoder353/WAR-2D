using System.Collections.Generic;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: what the Take region methods share. Every plan starts the same way: <c>ClaimBuilders</c> (Count =
    /// <c>ExpansionBuilders</c>, At the region's centre, share key <c>Claim(region)</c>; needs those Builders for the walk
    /// from home, straight-line distance over a Builder's speed, and that walk as Builder work), then <c>Place Miner</c> at
    /// the region's centre (a search point: the Builder executor finds the gem spot near it, as expansion Miners always
    /// have), built by the claimed Builders. The base's plots come from <see cref="Layouts.OfOrDraft"/>: the region's layout,
    /// or a draft of it while it isn't claimed yet. Its plans depend on the region being free, reachable, and on no stronger
    /// enemy force there.
    /// </summary>
    public abstract class TakeRegionMethod : MethodBase
    {
        private static readonly IAssumption[] Holds =
        {
            WAR2D.Ai.Assumptions.RegionFree, WAR2D.Ai.Assumptions.Reachable, WAR2D.Ai.Assumptions.StrongerThere,
        };

        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.TakeRegion;

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => Holds;

        /// <summary>True for an objective about a region of the map.</summary>
        public override bool Applies(AiContext ai, Objective o) => o.Region >= 0 && o.Region < ai.View.Regions.Length;

        /// <summary>Appends ClaimBuilders and Place Miner (in that order) and returns the Miner step's index.</summary>
        protected static int ClaimAndMiner(AiContext ai, Objective o, Plan p)
        {
            AiRegion region = ai.View.Regions[o.Region];
            int builders = Builders(ai);
            float walk = TravelSeconds(ai, region.Centre);
            var claim = new Step
            {
                Kind = StepKind.ClaimBuilders, Count = builders, At = region.Centre,
                Needs = new Needs { Builders = builders, BuilderSeconds = walk * builders, Seconds = walk },
                ShareKey = ShareKeys.Claim(o.Region), Text = $"{builders} Builders to region {o.Region}",
            };
            int at = Then(p, claim, -1);
            return Then(p, Place(ai, BuildingType.Miner, region.Centre, builders), at);
        }

        /// <summary>
        /// Appends the package after step <paramref name="after"/>, each step after the one before: a Gun turret on the
        /// layout's top lane (towards the enemy) turret plot, else that lane's defence point, else the region's centre; the
        /// top lane's wall line when the layout has one no wider than <c>MaxWallSpan</c>; a Radar on an intel plot, else at
        /// the centre. Returns the last step's index.
        /// </summary>
        protected static int Package(AiContext ai, Objective o, Plan p, int after, List<int2> scratch)
        {
            AiRegion region = ai.View.Regions[o.Region];
            BaseLayout layout = ai.Layouts.OfOrDraft(ai, o.Region);
            int builders = Builders(ai);
            int2 turret = region.Centre;
            if (layout != null && layout.DefencePoints.Count > 0) turret = layout.DefencePoints[0];
            if (TurretPlots(ai, layout, 0, scratch) > 0 && scratch.Count > 0) turret = scratch[0];
            after = Then(p, Place(ai, BuildingType.GunTurret, turret, builders), after);
            WallLine line = WallOf(layout, 0);
            if (line != null && line.Span <= ai.Config.Commander.MaxWallSpan) after = Then(p, PlaceWall(ai, line, builders), after);
            return Then(p, Place(ai, BuildingType.Radar, FreePlot(ai, layout, PlotKind.Intel, region.Centre), builders), after);
        }

        /// <summary>The Builders an expansion claims (<c>ExpansionBuilders</c>).</summary>
        protected static int Builders(AiContext ai) => math.max(1, ai.Config.Commander.ExpansionBuilders);
    }

    /// <summary>
    /// Take region, Full: claim the Builders, walk, Miner, a turret on the lane plot, the lane's wall line, Radar. Its weight
    /// rises with the threat at the region: × (1 + the enemy strength believed near its centre over that and its own army's).
    /// </summary>
    public sealed class TakeRegionFull : TakeRegionMethod
    {
        private readonly List<int2> scratch = new List<int2>(4);

        /// <inheritdoc/>
        public override string Name => "TakeRegion.Full";

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            Package(ai, o, p, ClaimAndMiner(ai, o, p), scratch);
            return p;
        }

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) =>
            o.Region < 0 || o.Region >= ai.View.Regions.Length ? 1f : 1f + ThreatShare(ai, (float2)ai.View.Regions[o.Region].Centre);
    }

    /// <summary>
    /// Take region, Quick: claim the Builders and put down the Miner only (Hold lane is proposed later if the lane is
    /// threatened). Its weight rises when money is short: × (1 + the share the bank is under <c>BankHigh</c>).
    /// </summary>
    public sealed class TakeRegionQuick : TakeRegionMethod
    {
        /// <inheritdoc/>
        public override string Name => "TakeRegion.Quick";

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            ClaimAndMiner(ai, o, p);
            return p;
        }

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) =>
            o.Region < 0 || o.Region >= ai.View.Regions.Length ? 1f
                : 1f + math.saturate(1f - math.max(0f, ai.View.Resources) / math.max(1f, ai.Policy.BankHigh));
    }

    /// <summary>
    /// Take region, Forward: Full's steps, then a producer on a production plot (else at the centre): a forward base, paid
    /// from the bank. It applies only while the bank is over <c>BankHigh</c> (the policy's "money piling up" line, the
    /// forward bases' own trigger) and it has fewer than <c>MaxForwardBases</c> forward bases (those standing,
    /// <see cref="AiState.ForwardRegions"/>, plus running Take region objectives using this method). The producer is the style's <c>FirstProducer</c>, unless it
    /// already has a finished producer of every type; then the type whose units its army mix weighs most.
    /// </summary>
    public sealed class TakeRegionForward : TakeRegionMethod
    {
        private static readonly BuildingType[] ProducerTypes = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };
        private readonly List<int2> scratch = new List<int2>(4);

        /// <inheritdoc/>
        public override string Name => "TakeRegion.Forward";

        /// <summary>A piled-up bank favours a forward base: × (1 + (bank over BankHigh) / BankHigh, at most 2 over).</summary>
        protected override float Situation(AiContext ai, Objective o) =>
            1f + math.clamp((ai.View.Resources - ai.Policy.BankHigh) / math.max(1f, ai.Policy.BankHigh), 0f, 2f);

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) =>
            base.Applies(ai, o) && ai.View.Resources > ai.Policy.BankHigh && ForwardBases(ai, o) < ai.MaxForwardBases;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int last = Package(ai, o, p, ClaimAndMiner(ai, o, p), scratch);
            BaseLayout layout = ai.Layouts.OfOrDraft(ai, o.Region);
            int2 at = FreePlot(ai, layout, PlotKind.Production, ai.View.Regions[o.Region].Centre);
            Then(p, Place(ai, Producer(ai), at, Builders(ai)), last);
            return p;
        }

        /// <summary>Its forward bases: those standing (<see cref="AiState.ForwardRegions"/>), and the other running Take region objectives planned by this method.</summary>
        private int ForwardBases(AiContext ai, Objective o)
        {
            int n = ai.State.ForwardRegions.Count;
            IReadOnlyList<Objective> all = ai.Commander?.All;
            if (all != null)
                for (int i = 0; i < all.Count; i++)
                {
                    Objective other = all[i];
                    if (other != o && other.Running && other.Kind == ObjectiveKind.TakeRegion && other.Plan != null && other.Plan.Method == this) n++;
                }
            return n;
        }

        /// <summary>The producer a forward base gets (see the class summary).</summary>
        public static BuildingType Producer(AiContext ai)
        {
            BuildingType first = System.Array.IndexOf(ProducerTypes, ai.Style.FirstProducer) >= 0 ? ai.Style.FirstProducer : BuildingType.Barracks;
            foreach (BuildingType t in ProducerTypes)
                if (ai.State.CompleteCount[(int)t] == 0) return first;
            BuildingType best = first;
            float bestMix = 0f;
            foreach (BuildingType t in ProducerTypes)
            {
                float mix = 0f;
                foreach (UnitType u in SpawnerRules.Produces(t))
                    if (ai.Style.ArmyMix.TryGetValue(u, out float w)) mix += math.max(0f, w);
                if (mix > bestMix) { bestMix = mix; best = t; }
            }
            return best;
        }
    }
}
