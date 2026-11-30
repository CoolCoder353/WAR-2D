using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 §4.3: each method's plan shape (step kinds and order, needs, share keys). Executors come in phase 5; until then
/// the plans are built directly on a playing Hard brain (Task 5.6 turns these into runs to done with the real executors).
/// </summary>
public partial class MethodTests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    private sealed class FakeAmbitions : Ambitions
    {
        public System.Action<AiContext, CommanderManager> Do;
        public override void Think(AiContext ai, CommanderManager c) => Do?.Invoke(ai, c);
    }

    /// <summary>Stands in for the executors of phase 5 (copied from CommanderLoopTests): every step it handles is done at once.</summary>
    private sealed class FakeExecutor : IStepExecutor
    {
        public StepState Result = StepState.Done;
        public int Runs, Releases;
        public bool Handles(StepKind kind) => true;
        public StepState Run(AiContext ai, Objective o, Step s) { Runs++; return Result; }
        public void Release(AiContext ai, Objective o, Step s) => Releases++;
    }

    /// <summary>A playing Hard (Speed 1, Mistakes 0) Balanced AI with everything revealed, its HQ placed and its home layout drawn.</summary>
    private static (AiSandbox world, AiContext ai) Brain()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "the HQ is placed");
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(3.0);
        AiContext ai = world.Brain.Context;
        Assert.That(ai.Layouts.Home, Is.Not.Null, "the home layout is drawn");
        return (world, ai);
    }

    /// <summary>The nearest region it may take (expandable, not its home's).</summary>
    private static int NearestFreeRegion(AiContext ai)
    {
        int home = ai.State.RegionAt(ai.State.Home), best = -1;
        float bestD = float.MaxValue;
        for (int i = 0; i < ai.View.Regions.Length; i++)
        {
            if (i == home || !ai.View.Regions[i].Expandable) continue;
            float d = math.distance((float2)ai.View.Regions[i].Centre, ai.State.Home);
            if (d < bestD) { bestD = d; best = i; }
        }
        Assert.That(best, Is.GreaterThanOrEqualTo(0), "the map has a region to take");
        return best;
    }

    private static Objective TakeRegion(AiContext ai, int region) =>
        new Objective { Id = 1, Kind = ObjectiveKind.TakeRegion, Ambition = AmbitionKind.Prosper, Region = region, At = ai.View.Regions[region].Centre, Value = 1f, State = ObjectiveState.Running };

    /// <summary>Makes sure a layout has a wall line on a lane (one drawn by the map, else a short one across the lane's defence point).</summary>
    private static WallLine EnsureWall(BaseLayout layout, int lane, int span)
    {
        while (layout.Walls.Count <= lane) layout.Walls.Add(null);
        WallLine line = layout.Walls[lane];
        if (line == null)
        {
            int2 c = layout.DefencePoints.Count > lane ? layout.DefencePoints[lane] : layout.Centre;
            line = new WallLine { Lane = lane, Centre = c };
            for (int k = -2; k <= 2; k++) line.Tiles.Add(c + new int2(k, 0));
            layout.Walls[lane] = line;
        }
        line.Span = span;
        return line;
    }

    private static IMethod Method(AiContext ai, string name) =>
        ai.Commander.Methods.For(KindOf(name))
            .Single(m => m.Name == name);

    private static ObjectiveKind KindOf(string name) =>
        name.StartsWith("Develop") ? ObjectiveKind.DevelopRegion : name.StartsWith("TakeRegion") ? ObjectiveKind.TakeRegion : name.StartsWith("Army") ? ObjectiveKind.Army : name.StartsWith("Capability") ? ObjectiveKind.Capability
        : name.StartsWith("Know") ? ObjectiveKind.Know : name.StartsWith("Strike") ? ObjectiveKind.Strike : name.StartsWith("DestroyBase") ? ObjectiveKind.DestroyBase
        : name.StartsWith("Defend") ? ObjectiveKind.Defend : ObjectiveKind.HoldLane;

    private static void AssertChained(Plan p)
    {
        for (int i = 0; i < p.Steps.Count; i++) Assert.That(p.Steps[i].After, Is.EqualTo(i - 1), $"step {i} ({p.Steps[i].Kind} {p.Steps[i].Text}) follows the one before");
    }

    private static string Shape(Plan p) =>
        string.Join(", ", p.Steps.Select(s => s.Kind == StepKind.Place ? (s.IsWall ? "Place Wall" : $"Place {s.Building}") : s.Kind.ToString()));

    private static Objective Army(AiContext ai, float strength, double by, int owner = 0) =>
        new Objective { Id = 7, Kind = ObjectiveKind.Army, Ambition = AmbitionKind.Eliminate, At = (int2)math.floor(ai.State.Home), Owner = owner, Strength = strength, By = by, Value = 1f, State = ObjectiveState.Running };

    private static Objective Capability(AiContext ai, CapabilityKind k) =>
        new Objective { Id = 8, Kind = ObjectiveKind.Capability, Ambition = AmbitionKind.Eliminate, Capability = k, At = (int2)math.floor(ai.State.Home), Value = 1f, State = ObjectiveState.Running };

    /// <summary>Marks producers as finished (the state is rebuilt from the view on the next think, which these tests don't run).</summary>
    private static void HaveProducers(AiContext ai, params BuildingType[] types) { foreach (BuildingType t in types) { ai.State.CompleteCount[(int)t] = 1; ai.State.BuildingCount[(int)t] = 1; } }

    [Test]
    public void TheStandardLibraryHasTheTakeRegionAndHoldLaneMethodsEachListedInTheConfig()
    {
        var (_, ai) = Brain();
        var names = ai.Commander.Methods.For(ObjectiveKind.TakeRegion).Select(m => m.Name)
            .Concat(ai.Commander.Methods.For(ObjectiveKind.HoldLane).Select(m => m.Name)).ToList();
        Assert.That(names, Is.EquivalentTo(new[] { "TakeRegion.Full", "TakeRegion.Quick", "TakeRegion.Forward", "HoldLane.Turrets", "HoldLane.Wall", "HoldLane.Guard" }));
        foreach (string n in names) Assert.That(ai.Config.Commander.Methods.ContainsKey(n), Is.True, $"{n} has a weight in <Commander><Methods>");
    }

    [Test]
    public void TakeRegionFullClaimsMinesTurretsWallsAndWatchesInOrder()
    {
        var (_, ai) = Brain();
        int r = NearestFreeRegion(ai);
        BaseLayout layout = ai.Layouts.OfOrDraft(ai, r);
        Assert.That(layout, Is.Not.Null, "a draft of the region's layout");
        WallLine line = EnsureWall(layout, 0, 6);
        Objective o = TakeRegion(ai, r);

        Plan p = Method(ai, "TakeRegion.Full").Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("ClaimBuilders, Place Miner, Place GunTurret, Place Wall, Place Radar"));
        AssertChained(p);

        int n = ai.Config.Commander.ExpansionBuilders;
        Step claim = p.Steps[0];
        Assert.That(claim.Count, Is.EqualTo(n));
        Assert.That(claim.At, Is.EqualTo(ai.View.Regions[r].Centre));
        Assert.That(claim.ShareKey, Is.EqualTo(ShareKeys.Claim(r)));
        Assert.That(claim.Needs.Builders, Is.EqualTo(n));
        float speed = ai.Game.Units[UnitType.Builder].MoveSpeed;
        Assert.That(claim.Needs.Seconds, Is.EqualTo(math.distance(ai.State.Home, (float2)ai.View.Regions[r].Centre + 0.5f) / speed).Within(1e-3f), "the walk from home");

        Step miner = p.Steps[1];
        BuildingConfig mc = ai.Game.Buildings[BuildingType.Miner];
        float minerBuild = mc.BuildSeconds > 0f ? mc.BuildSeconds : mc.Health / ai.Game.Siege.BuildPower;
        Assert.That(miner.Needs.Money, Is.EqualTo(mc.UpfrontCost));
        Assert.That(miner.Needs.Builders, Is.EqualTo(n));
        Assert.That(miner.Needs.BuilderSeconds, Is.EqualTo(minerBuild).Within(1e-3f), "one Builder's build time of work");
        Assert.That(miner.Needs.Seconds, Is.EqualTo(minerBuild / n).Within(1e-3f), "split between the claimed Builders");
        Assert.That(miner.ShareKey, Is.EqualTo(ShareKeys.Place(BuildingType.Miner, miner.At)));

        Step turret = p.Steps[2];
        Assert.That(turret.Needs.Money, Is.EqualTo(ai.Game.Buildings[BuildingType.GunTurret].UpfrontCost));
        Assert.That(turret.Needs.Seconds, Is.EqualTo(ai.Game.Buildings[BuildingType.GunTurret].BuildSeconds / n).Within(1e-3f));
        Plot plot = layout.Plots.FirstOrDefault(q => q.Kind == PlotKind.Defence && q.Lane == 0 && !q.Dropped && !ai.State.Placement.IsUsed(q.Anchor));
        if (plot != null) Assert.That(turret.At, Is.EqualTo(plot.Anchor), "on the top lane's turret plot");

        Step wall = p.Steps[3];
        Assert.That(wall.At, Is.EqualTo(line.Centre), "the line is found by its centre");
        Assert.That(wall.Count, Is.EqualTo(line.Lane));
        Assert.That(wall.ShareKey, Is.EqualTo(ShareKeys.Place(Step.Wall, line.Centre)));
        Assert.That(wall.Needs.Money, Is.EqualTo(line.Tiles.Count * ai.Game.Siege.WallCost).Within(1e-3f), "every tile of the line is still ground");

        Assert.That(p.Steps[4].Needs.Money, Is.EqualTo(ai.Game.Buildings[BuildingType.Radar].UpfrontCost));
        Assert.That(p.Steps.Select(s => s.ShareKey).Distinct().Count(), Is.EqualTo(p.Steps.Count), "every step its own key");
    }

    [Test]
    public void TakeRegionQuickIsFullsFirstTwoStepsUnderTheSameKeys()
    {
        var (_, ai) = Brain();
        int r = NearestFreeRegion(ai);
        Objective o = TakeRegion(ai, r);
        Plan full = Method(ai, "TakeRegion.Full").Build(ai, o);
        Plan quick = Method(ai, "TakeRegion.Quick").Build(ai, o);
        Assert.That(Shape(quick), Is.EqualTo("ClaimBuilders, Place Miner"));
        AssertChained(quick);
        Assert.That(quick.Steps[0].ShareKey, Is.EqualTo(full.Steps[0].ShareKey));
        Assert.That(quick.Steps[1].ShareKey, Is.EqualTo(full.Steps[1].ShareKey));

        // Switching from Quick to Full keeps the claim and the Miner done.
        quick.Steps[0].State = StepState.Done;
        quick.Steps[1].State = StepState.Done;
        full.KeepDone(quick);
        Assert.That(full.Steps.Take(2).All(s => s.Done), Is.True);
        Assert.That(full.Steps.Skip(2).Any(s => s.Done), Is.False);
    }

    [Test]
    public void TakeRegionForwardAddsAProducerAndNeedsABank()
    {
        var (world, ai) = Brain();
        int r = NearestFreeRegion(ai);
        Objective o = TakeRegion(ai, r);
        IMethod forward = Method(ai, "TakeRegion.Forward");

        world.Resources = ai.Policy.BankHigh * 0.5f;
        world.BuildView();
        Assert.That(forward.Applies(ai, o), Is.False, "under BankHigh: no forward base");

        world.Resources = ai.Policy.BankHigh + 1000f;
        world.BuildView();
        Assert.That(forward.Applies(ai, o), Is.True, "banked: a forward base");
        Plan p = forward.Build(ai, o);
        Plan full = Method(ai, "TakeRegion.Full").Build(ai, o);
        Assert.That(p.Steps.Count, Is.EqualTo(full.Steps.Count + 1), "Full's steps plus one");
        for (int i = 0; i < full.Steps.Count; i++) Assert.That(p.Steps[i].ShareKey, Is.EqualTo(full.Steps[i].ShareKey), $"step {i} as Full's");
        Step producer = p.Steps[p.Steps.Count - 1];
        Assert.That(producer.Kind, Is.EqualTo(StepKind.Place));
        Assert.That(SpawnerRules.IsProducer(producer.Building) && producer.Building != BuildingType.Base, Is.True, $"a producer ({producer.Building})");
        Assert.That(producer.Building, Is.EqualTo(ai.Style.FirstProducer), "it lacks producers of some type: the style's first");
        AssertChained(p);
    }

    [Test]
    public void TakeRegionWeightsFollowConfigLeanAndSituation()
    {
        var (world, ai) = Brain();
        int r = NearestFreeRegion(ai);
        Objective o = TakeRegion(ai, r);
        IMethod quick = Method(ai, "TakeRegion.Quick");
        world.Resources = 0f;
        world.BuildView();
        Assert.That(quick.Weight(ai, o), Is.EqualTo(2f).Within(1e-4f), "weight 1 x lean 1 x (1 + a full bank shortfall)");
        world.Resources = ai.Policy.BankHigh * 2f;
        world.BuildView();
        Assert.That(quick.Weight(ai, o), Is.EqualTo(1f).Within(1e-4f), "no shortfall");
        ai.Config.Commander.Methods["TakeRegion.Quick"] = 3f;
        Assert.That(quick.Weight(ai, o), Is.EqualTo(3f).Within(1e-4f), "the config weight");
        Assert.That(Method(ai, "TakeRegion.Full").Weight(ai, o), Is.EqualTo(1f).Within(1e-4f), "no enemy near: no threat");
    }

    // ---- Hold lane ----

    /// <summary>A Hold lane objective on the home base's top lane (its spot out along that lane).</summary>
    private static (Objective o, BaseLayout layout) HoldTop(AiContext ai)
    {
        BaseLayout home = ai.Layouts.Home;
        int2 spot = home.Centre + (int2)math.round(home.LaneDirs[0] * 12f);
        var o = new Objective { Id = 7, Kind = ObjectiveKind.HoldLane, Ambition = AmbitionKind.Survive, Region = ai.State.RegionAt(ai.State.Home), Lane = 0, At = spot, Value = 1f, State = ObjectiveState.Running };
        return (o, home);
    }

    [Test]
    public void HoldLaneTurretsPutsATurretOnEachFreePlotAtOnce()
    {
        var (_, ai) = Brain();
        var (o, home) = HoldTop(ai);
        bool plots = home.Plots.Any(q => q.Kind == PlotKind.Defence && q.Lane == 0);
        List<int2> free = home.Plots.Where(q => q.Kind == PlotKind.Defence && q.Lane == 0 && !q.Dropped && !ai.State.Placement.IsUsed(q.Anchor)).Select(q => q.Anchor).ToList();
        IMethod turrets = Method(ai, "HoldLane.Turrets");
        if (plots && free.Count == 0)
        {
            Assert.That(turrets.Applies(ai, o), Is.False, "every turret plot of the lane is built on: nothing to add");
            return;
        }
        Assert.That(turrets.Applies(ai, o), Is.True);
        Plan p = turrets.Build(ai, o);
        Assert.That(p.Steps, Is.Not.Empty);
        foreach (Step s in p.Steps)
        {
            Assert.That(s.Kind, Is.EqualTo(StepKind.Place));
            Assert.That(s.Building, Is.EqualTo(BuildingType.GunTurret));
            Assert.That(s.After, Is.EqualTo(-1), "turrets go up side by side");
            Assert.That(s.ShareKey, Is.EqualTo(ShareKeys.Place(BuildingType.GunTurret, s.At)));
            Assert.That(s.Needs.Builders, Is.EqualTo(1));
            Assert.That(s.Needs.Seconds, Is.GreaterThan(ai.Game.Buildings[BuildingType.GunTurret].BuildSeconds), "the build plus the walk there");
        }
        if (plots)
            Assert.That(p.Steps.Select(s => s.At), Is.EqualTo(free), "one per free plot of the lane, in layout order");
        else
            Assert.That(p.Steps.Single().At, Is.EqualTo(o.At), "no plots: one at the lane spot");
    }

    [Test]
    public void HoldLaneWallWallsTheLineWithATurretAndRefusesAWideLane()
    {
        var (_, ai) = Brain();
        var (o, home) = HoldTop(ai);
        IMethod wall = Method(ai, "HoldLane.Wall");
        WallLine line = EnsureWall(home, 0, 12);
        Assert.That(wall.Applies(ai, o), Is.True, "a lane 12 wide");
        Plan p = wall.Build(ai, o);
        Assert.That(p.Steps[0].IsWall, Is.True);
        Assert.That(p.Steps[0].At, Is.EqualTo(line.Centre));
        Assert.That(p.Steps[0].ShareKey, Is.EqualTo(ShareKeys.Place(Step.Wall, line.Centre)));
        Assert.That(p.Steps.All(s => s.After == -1), Is.True, "the wall and its turret side by side");
        bool turretPlotFree = home.Plots.Any(q => q.Kind == PlotKind.Defence && q.Lane == 0 && !q.Dropped && !ai.State.Placement.IsUsed(q.Anchor))
            || !home.Plots.Any(q => q.Kind == PlotKind.Defence && q.Lane == 0);
        if (turretPlotFree)
        {
            Assert.That(Shape(p), Is.EqualTo("Place Wall, Place GunTurret"));
            Plan turrets = Method(ai, "HoldLane.Turrets").Build(ai, o);
            Assert.That(p.Steps[1].ShareKey, Is.EqualTo(turrets.Steps[0].ShareKey), "the first plot, as Turrets would build it");
        }

        line.Span = (int)ai.Config.Commander.MaxWallSpan;
        Assert.That(wall.Applies(ai, o), Is.True, "exactly MaxWallSpan wide");
        line.Span = (int)ai.Config.Commander.MaxWallSpan + 1;
        Assert.That(wall.Applies(ai, o), Is.False, "a lane wider than MaxWallSpan: no wall");
        home.Walls[0] = null;
        Assert.That(wall.Applies(ai, o), Is.False, "no line: no wall");
    }

    [Test]
    public void HoldLaneGuardFormsAForceThenPostsIt()
    {
        var (_, ai) = Brain();
        var (o, home) = HoldTop(ai);
        Plan p = Method(ai, "HoldLane.Guard").Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("FormForce, Move"));
        AssertChained(p);
        AiSurviveConfig s = ai.Config.Commander.Ambitions.Survive;
        Assert.That(p.Steps[0].Needs.Strength, Is.EqualTo(s.ThreatMin * s.DefendMargin).Within(1e-3f), "no enemy seen: the least threat x DefendMargin");
        Assert.That(p.Steps[0].ShareKey, Is.EqualTo(ShareKeys.Force(o.Id)));
        Assert.That(p.Steps[1].At, Is.EqualTo(home.DefencePoints[0]), "posted at the lane's defence point");
        Assert.That(p.Steps[1].Needs.Seconds, Is.GreaterThan(0f), "the walk there");
    }

    [Test]
    public void SharedAssumptionsHoldOnAQuietMapAndBreakOnAnEnemyBuilding()
    {
        var (world, ai) = Brain();
        int r = NearestFreeRegion(ai);
        Objective o = TakeRegion(ai, r);
        Assert.That(Assumptions.RegionFree.Holds(ai, o), Is.True);
        Assert.That(Assumptions.StrongerThere.Holds(ai, o), Is.True, "no enemy force believed there");
        Assert.That(Assumptions.Reachable.Holds(ai, o), Is.True);
        Assert.That(Assumptions.TargetBelieved.Holds(ai, new Objective { Owner = 0 }), Is.True);

        world.SeeAll = true;
        world.AddBuilding(world.Enemy, BuildingType.Miner, ai.View.Regions[r].Centre);
        world.Run(2.0);
        Assert.That(Assumptions.RegionFree.Holds(ai, o), Is.False, "an enemy Miner stands in the region");
    }

    [Test]
    public void ATakeRegionObjectiveRunsToDoneOnItsBestMethod()
    {
        // A commander-only brain (as in CommanderLoopTests): the fake executor does every due step at once.
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c);
        world.Brain.SetDials(1f, 0f);
        var exec = new FakeExecutor();
        c.Register(exec);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        for (int i = 0; i < 2; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)world.Sites[0] + new float2(4f + i, 0f));
        world.Resources = world.Game.Ai.Policy.BankHigh * 2f; // no shortfall, with room to spend: Quick's weight stays 1
        // Full and Quick only, in the standard order: a bank over BankHigh would let Forward apply and win (its Situation).
        var take = new MethodLibrary();
        take.Add(new TakeRegionFull());
        take.Add(new TakeRegionQuick());
        c.Methods = take;
        world.State = GameState.Playing;
        world.RevealAll();
        int region = -1;
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                if (region < 0) region = NearestFreeRegion(ai);
                cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, ai.View.Regions[region].Centre, region);
            },
        };
        world.Run(20.0);
        Assert.That(c.Started, Is.EqualTo(1));
        Assert.That(c.Finished, Is.EqualTo(1), "its plan ran to done");
        Objective o = c.All[0];
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Done));
        Assert.That(o.Plan.Method.Name, Is.EqualTo("TakeRegion.Full"), "equal weights (no threat, no bank shortfall): the first listed");
        Assert.That(exec.Runs, Is.EqualTo(o.Plan.Steps.Count), "each step run once");
        Assert.That(o.Plan.Steps[0].Kind, Is.EqualTo(StepKind.ClaimBuilders));
    }

    [Test]
    public void TakeRegionQuickRunsToDoneWithTheRealBuilderExecutor()
    {
        // v0.21.3 §6.4 (Task 5.1): the commander and the real Builder executor (ClaimBuilders, Place Miner), Quick only.
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var builder = new BuilderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, builder);
        world.Brain.SetDials(1f, 0f);
        var quick = new MethodLibrary();
        quick.Add(new TakeRegionQuick());
        c.Methods = quick;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        for (int i = 0; i < 2; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)world.Sites[0] + new float2(4f + i, 0f));
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        int region = -1;
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                if (region < 0) region = NearestFreeRegion(ai);
                cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, ai.View.Regions[region].Centre, region);
            },
        };
        double start = world.Time;
        while (world.Time - start < 120.0 && c.Finished == 0) world.Run(1.0);

        Assert.That(region, Is.GreaterThanOrEqualTo(0), "a region was proposed");
        Objective o = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.TakeRegion);
        Assert.That(o, Is.Not.Null, "the Take region objective started");
        string steps = o.Plan == null ? "no plan" : string.Join(", ", o.Plan.Steps.Select(s => $"{s.Kind} {s.Building} {s.State} (fails {s.Fails})"));
        Assert.That(c.Finished, Is.EqualTo(1), $"done within 120 s of sandbox time ({o.State} {o.End}; {steps})");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Done));
        Assert.That(o.Plan.Method.Name, Is.EqualTo("TakeRegion.Quick"));
        AiRegion r = world.Regions[region];
        Assert.That(world.Buildings.Any(b => b.OwnerId == world.Ai && b.Type == BuildingType.Miner && b.Progress >= 100
            && math.cmax(math.abs((float2)b.Anchor - (float2)r.Centre)) <= r.Radius + 4f), Is.True, "a finished Miner of its own stands in the region");
        Assert.That(world.Brain.Context.State.ClaimedBuilders.Count, Is.Zero, "its Builders are let go once the objective is done");
    }

    [Test]
    public void KnowScoutRunsToDoneWithTheRealScoutingAndProductionExecutors()
    {
        // v0.21.3 §6.4 (Task 5.4): the commander, the real Scouting executor and Production: no Scout stands, so Production makes
        // one; it walks to the far site, and the objective ends Done once the area is seen.
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var scouting = new ScoutingManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, scouting, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        var know = new MethodLibrary();
        know.Add(new KnowScout());
        c.Methods = know;
        var proposals = new FakeAmbitions(); // from the first think: the real ambitions would start their own Know (a nearer site)
        c.Ambitions = proposals;
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        AiBuilding hqBuilding = world.Buildings.Single(b => b.Id == hq);
        world.AddBuilding(world.Ai, BuildingType.Barracks, hqBuilding.Anchor + new int2(9, 0));
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.ThinkNow();
        int2 far = FarSite(world, world.Brain.Context);
        Assert.That(world.Brain.Context.View.FogAt((float2)far + 0.5f), Is.Not.EqualTo(2), "the area is out of sight at the start");
        Assert.That(scouting.Handles(StepKind.Scout), Is.True);
        proposals.Do = (ai, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, far);
        double start = world.Time;
        while (world.Time - start < 240.0 && c.Finished == 0) world.Run(1.0);

        Objective o = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.Know);
        Assert.That(o, Is.Not.Null, "the Know objective started");
        string steps = o.Plan == null ? "no plan" : string.Join(", ", o.Plan.Steps.Select(s => $"{s.Kind} {s.State}"));
        Assert.That(c.Finished, Is.EqualTo(1), $"done within 240 s of sandbox time ({o.State} {o.End}; {steps})");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Done));
        Assert.That(o.Plan.Method.Name, Is.EqualTo("Know.Scout"));
        Assert.That(world.Count(world.Ai, UnitType.Scout), Is.GreaterThanOrEqualTo(1), "Production made a Scout");
        Assert.That(world.Brain.Context.View.FogAt((float2)far + 0.5f), Is.GreaterThanOrEqualTo(1), "the area was seen");
    }

    [Test]
    public void APackagedRegionWhoseMinersAreDestroyedIsUnpackagedAndCountedLost()
    {
        // The Economy registers a plan's region as packaged once its Miner and turret stand, and lets it go when they are gone
        // (Prosper skips packaged regions, so it may propose the region again).
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new EconomyManager());
        world.Brain.SetDials(1f, 0f);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.ThinkNow();
        AiContext ai = world.Brain.Context;
        int region = NearestFreeRegion(ai);
        int2 centre = ai.View.Regions[region].Centre;
        int miner = world.AddBuilding(world.Ai, BuildingType.Miner, centre);
        world.AddBuilding(world.Ai, BuildingType.GunTurret, centre + new int2(3, 0));
        ai.State.PlanRegions[region] = 0;
        var eco = world.Brain.Manager<EconomyManager>();
        world.Run(2.0);
        Assert.That(ai.State.PackagedExpansions.Contains(region), Is.True, "Miner and turret stand: packaged");
        Assert.That(eco.ExpansionsBuilt, Is.EqualTo(1));
        Assert.That(eco.ExpansionsLost, Is.Zero);

        world.Buildings.RemoveAll(b => b.Id == miner);
        world.Run(2.0);
        Assert.That(ai.State.PackagedExpansions.Contains(region), Is.False, "its Miner is gone: no longer packaged, so Prosper may propose it");
        Assert.That(eco.ExpansionsLost, Is.EqualTo(1));
    }

    [Test]
    public void ACommittedTakeRegionWhoseMinerCantBeAffordedEndsAtItsDeadlineAfterCommitMaxSeconds()
    {
        // v0.21.3 §6.1 (Task 5.1 fix): commitment keeps an objective past its deadline only for CommitMaxSeconds after it started.
        var world = new AiSandbox(256, 5);
        const float commitMax = 150f; // 600 in the config: shortened so the test runs quickly
        world.Game.Ai.Commander.CommitMaxSeconds = commitMax;
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, new BuilderManager());
        world.Brain.SetDials(1f, 0f);
        var quick = new MethodLibrary();
        quick.Add(new TakeRegionQuick());
        c.Methods = quick;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        for (int i = 0; i < 2; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)world.Sites[0] + new float2(4f + i, 0f));
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        int region = -1;
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                if (region < 0) region = NearestFreeRegion(ai);
                cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, ai.View.Regions[region].Centre, region);
            },
        };
        Objective o = null;
        for (int t = 0; t < 120 && (o == null || !o.Committed); t++)
        {
            world.Run(0.25);
            o = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.TakeRegion && x.Running);
        }
        Assert.That(o, Is.Not.Null, "the Take region objective started");
        Assert.That(o.Committed, Is.True, "its Builders are claimed: it is committed");
        double started = o.Started;
        Assert.That(o.Deadline, Is.LessThan(started + commitMax - 10), "its deadline comes well before CommitMaxSeconds");

        // From now on it never has the 50 a Miner costs (passive income is 20 a second, the bank emptied every quarter second).
        bool keptPastDeadline = false;
        while (o.Running && world.Time < started + commitMax + 20)
        {
            world.Resources = 0f;
            world.Run(0.25);
            if (o.Running && world.Time > o.Deadline + 1 && world.Time < started + commitMax - 1) keptPastDeadline = true;
        }
        Assert.That(world.Count(world.Ai, BuildingType.Miner), Is.Zero, "no Miner could be afforded");
        Assert.That(keptPastDeadline, Is.True, "commitment kept it past its deadline at first");
        Assert.That(o.Running, Is.False, "it ended");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Deadline));
        Assert.That(o.Ended - started, Is.GreaterThan(commitMax).And.LessThan(commitMax + 5), "at its deadline once CommitMaxSeconds had passed");
    }

    [Test]
    public void ArmyProduceMakesOneStepPerTypeOfTheMakeupAtOnce()
    {
        var (_, ai) = Brain();
        HaveProducers(ai, BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop);
        Objective o = Army(ai, 3000f, ai.Now + 120);
        IMethod m = Method(ai, "Army.Produce");
        Assert.That(m.Applies(ai, o), Is.True);
        Plan p = m.Build(ai, o);
        Assert.That(p.Steps.Count, Is.GreaterThan(0));
        float sum = 0f;
        var seen = new HashSet<UnitType>();
        foreach (Step s in p.Steps)
        {
            Assert.That(s.Kind, Is.EqualTo(StepKind.Produce));
            Assert.That(s.After, Is.EqualTo(-1), "all at once");
            Assert.That(seen.Add(s.Unit), Is.True, "one step per type");
            BuildingType producer = SpawnerRules.Produces(BuildingType.Barracks).Contains(s.Unit) ? BuildingType.Barracks
                : SpawnerRules.Produces(BuildingType.HeavyFactory).Contains(s.Unit) ? BuildingType.HeavyFactory : BuildingType.SiegeWorkshop;
            UnitConfig c = ai.Game.Units[s.Unit];
            Assert.That(s.Needs.Producer, Is.EqualTo(producer));
            Assert.That(s.Needs.Money, Is.EqualTo(c.UpfrontCost * s.Count).Within(1e-3f));
            Assert.That(s.Needs.Seconds, Is.EqualTo(c.BuildSeconds * s.Count).Within(1e-3f), "one finished producer of the type");
            Assert.That(s.Needs.Strength, Is.EqualTo(-c.UpfrontCost * s.Count).Within(1e-3f), "adds strength at its finish");
            Assert.That(s.ShareKey, Is.EqualTo(ShareKeys.Produce(s.Unit, o.Id)));
            sum += -s.Needs.Strength;
        }
        Assert.That(sum, Is.GreaterThanOrEqualTo(3000f - 1e-2f), "the counts carry the strength wanted");
    }

    [Test]
    public void ArmyProduceOnlyUsesTypesWhoseProducerStands()
    {
        var (_, ai) = Brain();
        Objective o = Army(ai, 3000f, ai.Now + 120);
        Assert.That(Method(ai, "Army.Produce").Applies(ai, o), Is.False, "no producer but the HQ yet");
        HaveProducers(ai, BuildingType.Barracks);
        Plan p = Method(ai, "Army.Produce").Build(ai, o);
        Assert.That(p.Steps.Count, Is.GreaterThan(0));
        foreach (Step s in p.Steps) Assert.That(SpawnerRules.Produces(BuildingType.Barracks), Does.Contain(s.Unit));
    }

    [Test]
    public void TheMakeupCountersWhatItBelievesTheEnemyHas()
    {
        var (world, ai) = Brain();
        int Count(List<(UnitType type, int count)> l, UnitType t) => l.Where(x => x.type == t).Sum(x => x.count);
        int before = Count(ArmyMakeup.For(ai, world.Enemy, 6000f), UnitType.Sniper);
        int2 far = world.Sites[0];
        foreach (int2 s in world.Sites) if (math.distancesq((float2)s, ai.State.Home) > math.distancesq((float2)far, ai.State.Home)) far = s;
        for (int i = 0; i < 6; i++) world.AddUnit(world.Enemy, UnitType.Heavy, (float2)far + new float2(i, 3));
        world.SeeAll = true;
        world.Run(3.0);
        Assert.That(ai.Beliefs.MakeupOf(world.Enemy).ContainsKey(UnitType.Heavy), Is.True, "it has seen the Heavies");
        int after = Count(ArmyMakeup.For(ai, world.Enemy, 6000f), UnitType.Sniper);
        Assert.That(after, Is.GreaterThan(before), "Snipers counter Heavies");
        Assert.That(ArmyMakeup.For(ai, 0, 0f), Is.Empty, "no strength, no units");
    }

    [Test]
    public void ArmyExpandProductionPlacesAProducerThenProducesAfterIt()
    {
        var (_, ai) = Brain();
        HaveProducers(ai, BuildingType.Barracks);
        Objective o = Army(ai, 100000f, ai.Now + 60);
        IMethod m = Method(ai, "Army.ExpandProduction");
        Assert.That(m.Applies(ai, o), Is.True, "one Barracks can't make that in a minute");
        Plan p = m.Build(ai, o);
        Assert.That(p.Steps[0].Kind, Is.EqualTo(StepKind.Place));
        Assert.That(SpawnerRules.IsProducer(p.Steps[0].Building), Is.True);
        Assert.That(p.Steps.Count, Is.GreaterThan(1));
        for (int i = 1; i < p.Steps.Count; i++)
        {
            Assert.That(p.Steps[i].Kind, Is.EqualTo(StepKind.Produce));
            Assert.That(p.Steps[i].After, Is.EqualTo(0), "after the producer");
        }
        Assert.That(p.Steps[0].ShareKey, Is.EqualTo(ShareKeys.Place(p.Steps[0].Building, p.Steps[0].At)));

        HaveProducers(ai, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop);
        Assert.That(m.Applies(ai, Army(ai, 100f, ai.Now + 240)), Is.False, "plenty of production for a small army");
    }

    [Test]
    public void ArmyExpandProductionOnlyProducesWhatItsProducersWillMake()
    {
        var (_, ai) = Brain();
        ai.Style.ArmyMix = new Dictionary<UnitType, float> { { UnitType.Tank, 1f }, { UnitType.Heavy, 8f }, { UnitType.Digger, 1f }, { UnitType.Bomber, 1f } };
        // Heavy weighs 8 of 11 so it still clearly beats the Siege workshop's types (2 of 11) once its load is halved by the
        // Heavy factory already being a blueprint (8/11 / 2 against 2/11 / 1): no near tie decided by rounding.
        HaveProducers(ai, BuildingType.Barracks);
        Objective o = Army(ai, 100000f, ai.Now + 60);
        IMethod m = Method(ai, "Army.ExpandProduction");
        Assert.That(m.Applies(ai, o), Is.True);
        Plan p = m.Build(ai, o);
        Assert.That(p.Steps[0].Kind, Is.EqualTo(StepKind.Place));
        Assert.That(p.Steps[0].Building, Is.EqualTo(BuildingType.HeavyFactory), "the Heavies carry the most strength per producer");
        Assert.That(p.Steps.Skip(1).Any(s => s.Needs.Producer == BuildingType.HeavyFactory), Is.True);
        foreach (Step s in p.Steps.Skip(1))
            Assert.That(s.Needs.Producer, Is.Not.EqualTo(BuildingType.SiegeWorkshop), "no Siege workshop stands or is placed: no step may need one");

        // A Heavy factory already being built is not placed again.
        ai.State.BuildingCount[(int)BuildingType.HeavyFactory] = 1;
        Plan q = m.Build(ai, o);
        Assert.That(q.Steps.Any(s => s.Kind == StepKind.Place), Is.False, "one is under construction");
    }

    [Test]
    public void CapabilityTechDoesNotPlaceAProducerThatIsBeingBuilt()
    {
        var (_, ai) = Brain();
        ai.State.BuildingCount[(int)BuildingType.SiegeWorkshop] = 1; // a blueprint: not complete
        Plan b = Method(ai, "Capability.Tech").Build(ai, Capability(ai, CapabilityKind.Breach));
        Assert.That(Shape(b), Is.EqualTo("Produce"));
        Assert.That(b.Steps[0].After, Is.EqualTo(-1));
        ai.State.BuildingCount[(int)BuildingType.Radar] = 1;
        Assert.That(Method(ai, "Capability.Tech").Applies(ai, Capability(ai, CapabilityKind.Vision)), Is.False, "a Radar is already being built");
    }

    [Test]
    public void CapabilityTechPlacesTheProducerThenMakesTheFirstUnits()
    {
        var (_, ai) = Brain();
        IMethod m = Method(ai, "Capability.Tech");
        int first = ai.Config.Commander.CapabilityFirstUnits;
        Assert.That(first, Is.EqualTo(2));

        Objective breach = Capability(ai, CapabilityKind.Breach);
        Assert.That(m.Applies(ai, breach), Is.True);
        Plan b = m.Build(ai, breach);
        Assert.That(b.Steps.Count, Is.EqualTo(2));
        Assert.That(b.Steps[0].Kind, Is.EqualTo(StepKind.Place));
        Assert.That(b.Steps[1].Kind, Is.EqualTo(StepKind.Produce));
        Assert.That(b.Steps[1].After, Is.EqualTo(0));
        Assert.That(b.Steps[1].Count, Is.EqualTo(first));
        Assert.That(b.Steps[1].Unit == UnitType.Digger || b.Steps[1].Unit == UnitType.Bomber, Is.True, "the Siege workshop's units break walls best per cost");
        Assert.That(b.Steps[0].Building, Is.EqualTo(BuildingType.SiegeWorkshop));
        Assert.That(b.Steps[1].ShareKey, Is.EqualTo(ShareKeys.Produce(b.Steps[1].Unit, breach.Id)));

        Plan v = m.Build(ai, Capability(ai, CapabilityKind.Vision));
        Assert.That(Shape(v), Is.EqualTo("Place Radar"));

        HaveProducers(ai, BuildingType.HeavyFactory);
        Plan a = m.Build(ai, Capability(ai, CapabilityKind.AntiHeavy));
        Assert.That(a.Steps[a.Steps.Count - 1].Kind, Is.EqualTo(StepKind.Produce));
        Assert.That(a.Steps[a.Steps.Count - 1].Count, Is.EqualTo(first));
    }

    [Test]
    public void AntiHeavyPicksTheBestCounterToTheHeaviestSeenAndItsProducerIsPlaced()
    {
        var (world, ai) = Brain();
        int2 far = world.Sites[0];
        foreach (int2 s in world.Sites) if (math.distancesq((float2)s, ai.State.Home) > math.distancesq((float2)far, ai.State.Home)) far = s;
        for (int i = 0; i < 4; i++) world.AddUnit(world.Enemy, UnitType.Heavy, (float2)far + new float2(i, 3));
        world.SeeAll = true;
        world.Run(3.0);
        Plan p = Method(ai, "Capability.Tech").Build(ai, Capability(ai, CapabilityKind.AntiHeavy));
        Assert.That(Shape(p), Is.EqualTo("Place HeavyFactory, Produce"));
        Assert.That(p.Steps[1].Unit, Is.EqualTo(UnitType.Sniper), "the highest weight in the Heavy counter row");
    }

    [Test]
    public void AnArmyWhoseParentIsNotRunningEndsNoLongerNeeded()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c);
        world.Brain.SetDials(1f, 0f);
        var exec = new FakeExecutor { Result = StepState.Running };
        c.Register(exec);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) => cm.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, 1f, (int2)math.floor(ai.State.Home), strength: 500f, by: ai.Now + 120, parent: 99),
        };
        world.Run(20.0);
        Assert.That(c.Started, Is.GreaterThanOrEqualTo(1));
        Assert.That(c.Ends.GetValueOrDefault(ObjectiveEnd.NoLongerNeeded), Is.GreaterThanOrEqualTo(1), "its parent never ran");
        Assert.That(c.Finished, Is.EqualTo(0));
    }

    [Test]
    public void ARunningKnowKeepsItsWatchAndItsSightingForAsLongAsItRuns()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c);
        world.Brain.SetDials(1f, 0f);
        c.Register(new FakeExecutor { Result = StepState.Running });
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.SeeAll = false;
        int2 far = world.Sites[0];
        foreach (int2 s in world.Sites) if (math.distancesq((float2)s, (float2)world.Sites[0]) > math.distancesq((float2)far, (float2)world.Sites[0])) far = s;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, far) };
        world.Run(6.0);
        Objective know = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.Know && x.Running);
        Assert.That(know, Is.Not.Null, "the Know objective runs");
        for (int t = 0; t < 30; t++)   // 300 s, nobody calls LastSeenAt; a sighting at about 200 s
        {
            know.Committed = true;     // the fake executor never finishes it: keep the deadline out of this test
            world.SeeAll = t == 19;
            world.Run(10.0);
        }
        world.SeeAll = false;
        Assert.That(know.Running, Is.True);
        Assert.That(world.Brain.Context.Board.LastSeenAt(far), Is.GreaterThan(know.Started), "the watch outlived its 120 s expiry and kept the sighting");
    }

    [Test]
    public void ABankedForwardBaseOutweighsFullAndTheMethodsSurviveARegionOutOfRange()
    {
        var (world, ai) = Brain();
        int r = NearestFreeRegion(ai);
        Objective o = TakeRegion(ai, r);
        world.Resources = ai.Policy.BankHigh * 3f;
        world.BuildView();
        IMethod forward = Method(ai, "TakeRegion.Forward"), full = Method(ai, "TakeRegion.Full");
        Assert.That(forward.Applies(ai, o), Is.True);
        Assert.That(forward.Weight(ai, o), Is.GreaterThan(full.Weight(ai, o)), "a piled-up bank favours a forward base");
        Objective nowhere = TakeRegion(ai, r);
        nowhere.Region = ai.View.Regions.Length + 5;
        Assert.That(full.Weight(ai, nowhere), Is.GreaterThanOrEqualTo(0f), "no throw for a region out of range");
        Assert.That(Method(ai, "TakeRegion.Quick").Weight(ai, nowhere), Is.GreaterThanOrEqualTo(0f));
    }

    private static Objective Know(AiContext ai, int2 at) =>
        new Objective { Id = 9, Kind = ObjectiveKind.Know, Ambition = AmbitionKind.Eliminate, At = at, Value = 1f, State = ObjectiveState.Running, Started = ai.Now };

    private static int2 FarSite(AiSandbox world, AiContext ai)
    {
        int2 far = world.Sites[0];
        foreach (int2 s in world.Sites) if (math.distancesq((float2)s, ai.State.Home) > math.distancesq((float2)far, ai.State.Home)) far = s;
        return far;
    }

    [Test]
    public void KnowMethodsEndInASightingWaitAndEachHasItsShape()
    {
        var (world, ai) = Brain();
        int2 far = FarSite(world, ai);
        Objective o = Know(ai, far);
        foreach (string n in new[] { "Know.Scout", "Know.Radar", "Know.Probe" })
            Assert.That(ai.Config.Commander.Methods.ContainsKey(n), Is.True, $"{n} has a weight in <Commander><Methods>");

        Plan scout = Method(ai, "Know.Scout").Build(ai, o);
        Assert.That(Shape(scout), Is.EqualTo("Scout, WaitUntil"));
        Assert.That(scout.Steps[0].At, Is.EqualTo(far));
        AssertChained(scout);

        Plan probe = Method(ai, "Know.Probe").Build(ai, o);
        Assert.That(Shape(probe), Is.EqualTo("FormForce, Move, Move, WaitUntil"));
        AssertChained(probe);
        Assert.That(probe.Steps[0].Needs.Strength, Is.EqualTo(ai.Config.Commander.ProbeStrength));
        Assert.That(probe.Steps[0].ShareKey, Is.EqualTo(ShareKeys.Force(o.Id)));
        Assert.That(probe.Steps[1].At, Is.EqualTo(far));
        Assert.That(probe.Steps[2].At, Is.EqualTo((int2)math.floor(ai.State.Home)));

        Step wait = scout.Steps[1];
        Assert.That(wait.Until, Is.Not.Null);
        world.SeeAll = false;
        o.Started = ai.Now + 1000;
        Assert.That(wait.Until(ai), Is.False, "no sighting newer than the start");
    }

    [Test]
    public void KnowRadarAppliesOnlyWithAnIntelPlotThatReachesTheArea()
    {
        var (world, ai) = Brain();
        IMethod radar = Method(ai, "Know.Radar");
        Assert.That(radar.Applies(ai, Know(ai, FarSite(world, ai))), Is.False, "no held plot within a Radar's sight of a far site");
        BaseLayout home = ai.Layouts.Home;
        int2 spot = home.Centre + new int2(2, 0);
        if (!home.Plots.Any(p => p.Kind == PlotKind.Intel && !p.Dropped && !ai.State.Placement.IsUsed(p.Anchor)))
            home.Plots.Add(new Plot { Kind = PlotKind.Intel, Anchor = spot, Size = new int2(2, 2) });
        Objective o = Know(ai, home.Centre);
        Assert.That(radar.Applies(ai, o), Is.True, "a free intel plot of the home base reaches its centre");
        Plan p2 = radar.Build(ai, o);
        Assert.That(Shape(p2), Is.EqualTo("Place Radar, WaitUntil"));
        AssertChained(p2);
    }

    [Test]
    public void ASightingMadeAfterTheBuildAndBeforeTheWaitIsEvaluatedIsNotLost()
    {
        var (world, ai) = Brain();
        int2 far = FarSite(world, ai);
        world.SeeAll = false;
        world.Run(3.0);
        Objective o = Know(ai, far);
        Plan p = Method(ai, "Know.Probe").Build(ai, o);   // starts the watch
        Step wait = p.Steps[p.Steps.Count - 1];
        world.SeeAll = true;
        world.Run(3.0);                                    // the area is seen
        world.SeeAll = false;
        world.Run(3.0);                                    // and dark again, the wait not yet evaluated
        Assert.That(ai.Board.LastSeenAt(far), Is.GreaterThan(o.Started), "the sighting was recorded while watching");
        Assert.That(wait.Until(ai), Is.True);
    }

    [Test]
    public void AWatchExpiresAfterItsLastTouch()
    {
        var (world, ai) = Brain();
        int2 far = FarSite(world, ai);
        world.SeeAll = true;
        ai.Board.Watch(far);
        world.Run(3.0);
        Assert.That(ai.Board.LastSeenAt(far), Is.GreaterThan(double.NegativeInfinity));
        world.SeeAll = false;
        world.Run(Blackboard.WatchExpirySeconds + 10.0);
        // dropped: a fresh ask starts a new watch that has seen nothing
        Assert.That(ai.Board.LastSeenAt(far), Is.EqualTo(double.NegativeInfinity));
    }

    private static Objective Strike(AiContext ai, int2 at, int target = 0) =>
        new Objective { Id = 11, Kind = ObjectiveKind.Strike, Ambition = AmbitionKind.Eliminate, At = at, Target = target, Value = 1f, State = ObjectiveState.Running, Started = ai.Now };

    [Test]
    public void StrikeRaidAndPostPlanShapes()
    {
        var (world, ai) = Brain();
        int2 far = FarSite(world, ai);
        int id = world.AddBuilding(world.Enemy, BuildingType.Miner, far);
        world.SeeAll = true;
        world.Run(3.0);
        Objective o = Strike(ai, far, id);
        Assert.That(ai.Config.Commander.Methods.ContainsKey("Strike.Raid") && ai.Config.Commander.Methods.ContainsKey("Strike.Post"), Is.True);

        Plan raid = Method(ai, "Strike.Raid").Build(ai, o);
        bool area = ai.State.RegionAt((float2)far + 0.5f, 8f) >= 0; // stall 2 (G2): then the rest of its expansion
        Assert.That(Shape(raid), Is.EqualTo(area ? "FormForce, Move, Attack, Attack, Move" : "FormForce, Move, Attack, Move"));
        AssertChained(raid);
        Assert.That(raid.Steps[0].ShareKey, Is.EqualTo(ShareKeys.Force(o.Id)));
        Assert.That(raid.Steps[0].Needs.Strength, Is.GreaterThan(0f));
        Assert.That(raid.Steps[2].Target, Is.EqualTo(id));
        Assert.That(raid.Steps[raid.Steps.Count - 1].At, Is.EqualTo((int2)math.floor(ai.State.Home)));

        Plan post = Method(ai, "Strike.Post").Build(ai, o);
        Assert.That(Shape(post), Is.EqualTo("FormForce, Move, WaitUntil"));
        AssertChained(post);
        Assert.That(post.Steps[2].Until, Is.Not.Null);
        Assert.That(post.Steps[2].Until(ai), Is.False, "the target stands and the post has not been held");

        foreach (string n in new[] { "Strike.Raid", "Strike.Post" })
        {
            var names = Method(ai, n).Assumptions.Select(a => a.Name).ToList();
            Assert.That(names, Does.Contain("target believed"));
            Assert.That(names, Does.Contain("stronger there"));
        }
    }

    /// <summary>
    /// The Scouts a strike on an undefended sandbox Miner forms from: enough for the least strength a strike wants
    /// (<see cref="StrikeMethod.Strength"/> of no defence: a threat's worth × <c>AttackAdvantage</c>), at least the four these
    /// tests were written with. The rigs have no production, so a force the Scouts can't cover never forms; sized from the
    /// config, the runs hold whatever the tuned numbers are.
    /// </summary>
    private static int StrikeScouts(AiContext ai) =>
        math.max(4, (int)math.ceil(StrikeMethod.Strength(ai, 0f) / StrengthEstimate.Value(ai.Game, UnitType.Scout)));

    [Test]
    public void StrikeRaidOnASandboxMinerDestroysIt()
    {
        // v0.21.3 §6.4 (Task 5.3): the commander with the real force executors (ForceCommander: FormForce and Move;
        // ArmyManager: Attack), Strike.Raid only. The sandbox has no combat: a unit of its own beside the Miner destroys it.
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var forces = new ForceCommander();
        var army = new ArmyManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, forces, army);
        world.Brain.SetDials(1f, 0f);
        var raidOnly = new MethodLibrary();
        raidOnly.Add(new StrikeRaid());
        c.Methods = raidOnly;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        float2 home = (float2)world.Sites[0];
        for (int i = 0, n = StrikeScouts(world.Brain.Context); i < n; i++) world.AddUnit(world.Ai, UnitType.Scout, home + new float2(6f + i, 6f));
        int2 site = world.Sites.Skip(1).OrderBy(x => math.distance((float2)x, home)).First();
        int miner = world.AddBuilding(world.Enemy, BuildingType.Miner, site);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.SeeAll = true;
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                if (ai.Beliefs.Knows(miner)) cm.Propose(ObjectiveKind.Strike, AmbitionKind.Eliminate, 1f, site, owner: world.Enemy, target: miner);
            },
        };
        float2 minerAt = Footprint.VisualCenter(site, world.Size(BuildingType.Miner));
        bool destroyed = false;
        double start = world.Time;
        while (world.Time - start < 300.0 && c.Finished == 0)
        {
            world.Run(1.0);
            if (!destroyed && world.Units.Any(u => u.OwnerId == world.Ai && math.distance(u.Position, minerAt) <= 3f))
            {
                world.Buildings.RemoveAll(b => b.Id == miner);
                destroyed = true;
            }
        }

        Objective o = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.Strike);
        Assert.That(o, Is.Not.Null, "the Strike objective started");
        string steps = o.Plan == null ? "no plan" : string.Join(", ", o.Plan.Steps.Select(st => $"{st.Kind} {st.State} (fails {st.Fails})"));
        Assert.That(destroyed, Is.True, $"its raid reached the Miner and destroyed it ({o.State} {o.End}; {steps}; army log: {string.Join(" | ", army.Log)})");
        Assert.That(world.Buildings.Any(b => b.Id == miner), Is.False);
        Assert.That(forces.Formed.GetValueOrDefault(ForceKind.Raid), Is.GreaterThanOrEqualTo(1), "a Raid force was formed for it");
        Assert.That(army.Attacks, Is.GreaterThanOrEqualTo(1), "the Army executor ran its Attack");
        Assert.That(world.Actions.Any(a => a.Kind == AiActionKind.Order && a.Order == OrderKind.AttackMove && a.Tile.Equals(site)), Is.True, "it attack-moved onto the Miner");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Done), $"the strike is done once its target is destroyed and its force is home ({steps})");
        Assert.That(o.Plan.Method.Name, Is.EqualTo("Strike.Raid"));
        Assert.That(o.Plan.Steps.All(st => st.Done), Is.True, steps);
        world.Run(2.0);
        Assert.That(forces.Groups.Any(f => f.Objective == o.Id), Is.False, "its force is let go once the objective is done");
    }

    /// <summary>Runs each objective's ready steps once, as the commander's dispatch does (FormForce and Move: the force commander; Attack: the Army).</summary>
    private static void RunSteps(AiContext ai, IStepExecutor forces, IStepExecutor army, params Objective[] all)
    {
        foreach (Objective o in all)
        {
            if (!o.Running) continue;
            foreach (Step s in o.Plan.Steps)
            {
                if (s.State == StepState.Done || s.State == StepState.Failed) continue;
                if (s.State != StepState.Running && !o.Plan.Ready(s)) { s.State = StepState.Waiting; continue; }
                StepState r = (s.Kind == StepKind.Attack ? army : forces).Run(ai, o, s);
                if (r == StepState.Failed) s.Fails++;
                s.State = r;
            }
        }
    }

    [Test]
    public void ARecallHoldsTheDestroyBaseForceAndHandsItBackWithNoFailures()
    {
        // v0.21.3 Task 5.3 (fix I4): while a Defend's Recall holds a Destroy base's Main force, the Destroy base's steps wait
        // (Running, no failures, no lesson); handed back, its plan resumes from the Move before its Attack, with the same force.
        var world = new AiSandbox(256, 5);
        var forces = new ForceCommander();
        var army = new ArmyManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, forces, army);
        world.Brain.SetDials(1f, 0f);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        float2 site = (float2)world.Sites[0];
        for (int i = 0; i < 6; i++) world.AddUnit(world.Ai, UnitType.Tank, site + new float2(4f + i, 4f));
        int2 far = world.Sites.OrderByDescending(x => math.distance((float2)x, site)).First();
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, far);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.SeeAll = true;
        world.Run(2.0);
        AiContext ai = world.Brain.Context;
        Assert.That(ai.Beliefs.Knows(hq), Is.True, "the enemy HQ is believed");
        int2 homeTile = (int2)math.floor(ai.State.Home);

        // The Destroy base: form all six Tanks, gather just by home, attack the far HQ (the objectives are only listed: no
        // commander runs here, so no assumption check or method switch gets in the way).
        var d = new Objective { Id = 50, Kind = ObjectiveKind.DestroyBase, Ambition = AmbitionKind.Eliminate, Owner = world.Enemy, Target = hq, At = far, Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        var dp = new Plan(null);
        float six = 6f * StrengthEstimate.Value(world.Game, UnitType.Tank);
        int form = MethodBase.Then(dp, new Step { Kind = StepKind.FormForce, At = homeTile, Needs = new Needs { Strength = six }, ShareKey = ShareKeys.Force(d.Id) }, -1);
        int gather = MethodBase.Then(dp, new Step { Kind = StepKind.Move, At = homeTile + new int2(8, 0) }, form);
        MethodBase.Then(dp, new Step { Kind = StepKind.Attack, At = far, Target = hq }, gather);
        d.Plan = dp;
        ai.Commander.Track(d);
        Step move = dp.Steps[1], attack = dp.Steps[2];
        for (int t = 0; t < 10 && attack.State != StepState.Running; t++) { world.Run(1.0); RunSteps(ai, forces, army, d); }
        Assert.That(attack.State, Is.EqualTo(StepState.Running), $"formed, gathered and attacking ({string.Join(", ", dp.Steps.Select(st => $"{st.Kind} {st.State}"))})");
        ForceGroup f = forces.ById(dp.Steps[0].Handle);
        Assert.That(f, Is.Not.Null);
        Assert.That(f.Kind, Is.EqualTo(ForceKind.Main));
        Assert.That(f.Units.Count, Is.EqualTo(6));
        Assert.That(army.Attacks, Is.EqualTo(1));

        // A Recall takes the force home for 30 s.
        var r = new Objective { Id = 51, Kind = ObjectiveKind.Defend, Ambition = AmbitionKind.Survive, At = homeTile, Value = 2f, State = ObjectiveState.Running, Started = ai.Now };
        var rp = new Plan(null);
        MethodBase.Then(rp, new Step { Kind = StepKind.Move, At = homeTile, ForceId = f.Id, Target = d.Id }, -1);
        r.Plan = rp;
        ai.Commander.Track(r);
        double taken = world.Time;
        while (world.Time - taken < 30.0)
        {
            world.Run(1.0);
            RunSteps(ai, forces, army, r, d);
            Assert.That(f.TakenBy, Is.EqualTo(r.Id), "the Recall holds the force");
            Assert.That(attack.State, Is.EqualTo(StepState.Running), "the Destroy base's Attack waits while the force is held");
        }
        Assert.That(d.Running, Is.True);
        Assert.That(dp.Steps.All(st => st.Fails == 0), Is.True, "no failures while held");
        Assert.That(army.Caution, Is.EqualTo(1f), "the stopped attack taught nothing");
        Assert.That(army.Retreats, Is.Zero);

        // The Recall ends (its running steps released, as the commander does); the force goes back to the Destroy base.
        r.State = ObjectiveState.Done;
        foreach (Step st in rp.Steps) if (st.State == StepState.Running) ((IStepExecutor)forces).Release(ai, r, st);
        world.Run(1.0); // the force commander's think lets go of a hold whose Recall ended
        Assert.That(f.TakenBy, Is.Zero, "handed back");
        RunSteps(ai, forces, army, d);
        Assert.That(move.State, Is.EqualTo(StepState.Due), "it resumes from its Move");
        Assert.That(attack.State, Is.EqualTo(StepState.Waiting), "its Attack waits for the Move");
        for (int t = 0; t < 60 && attack.State != StepState.Running; t++) { world.Run(1.0); RunSteps(ai, forces, army, d); }
        Assert.That(move.State, Is.EqualTo(StepState.Done), "gathered again");
        Assert.That(attack.State, Is.EqualTo(StepState.Running), "and attacks again");
        Assert.That(army.Attacks, Is.EqualTo(2));
        Assert.That(d.Running, Is.True, "the Destroy base is still running");
        Assert.That(dp.Steps.All(st => st.Fails == 0), Is.True, "no failures at all");
        Assert.That(forces.ById(f.Id), Is.SameAs(f), "with the same force");
    }

    // ---- Task 4.9: the library ----

    [Test]
    public void TheStandardLibraryRegistersEveryNamedMethodOnceAndTheConfigListsExactlyThem()
    {
        MethodLibrary lib = MethodLibrary.Standard();
        var registered = lib.All.Select(m => m.Name).ToList();
        Assert.That(registered.Count, Is.EqualTo(28), "the 21 methods of §4.3 and the seven Develop methods");
        Assert.That(registered, Is.Unique);
        Assert.That(registered, Is.EquivalentTo(MethodLibrary.Names), "MethodLibrary.Names is what Standard() registers");
        foreach (IMethod m in lib.All) Assert.That(m.For, Is.EqualTo(KindOf(m.Name)), $"{m.Name} is filed under its objective kind");
        GameConfigData game = ConfigLoader.LoadConfig();
        Assert.That(game.Ai.Commander.Methods.Keys, Is.EquivalentTo(registered), "<Commander><Methods> lists every registered method and nothing else");
    }

    // ---- Task 4.7: Destroy base ----

    private static Objective DestroyBase(AiContext ai, int owner, int2 at, int target, int id = 9012) =>
        new Objective
        {
            Id = id, Kind = ObjectiveKind.DestroyBase, Ambition = AmbitionKind.Eliminate, Owner = owner, Target = target, At = at,
            Region = ai.State.RegionAt((float2)at + 0.5f, 8f), Value = 1f, State = ObjectiveState.Running, Started = ai.Now,
        };

    /// <summary>A playing brain that has seen an enemy HQ at the site farthest from its own.</summary>
    private static (AiSandbox world, AiContext ai, int hq, int2 at) EnemyBase()
    {
        var (world, ai) = Brain();
        int2 far = FarSite(world, ai);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, far);
        world.SeeAll = true;
        world.Run(3.0);
        Assert.That(ai.Beliefs.Knows(hq), Is.True, "the enemy HQ is believed");
        return (world, ai, hq, far);
    }

    private static string AssumptionNames(IMethod m) => string.Join(", ", m.Assumptions.Select(a => a.Name));

    [Test]
    public void DestroyBaseTimingRaisesItsArmyFormsGathersAndAttacksTheHqThenTheRest()
    {
        var (world, ai, hq, at) = EnemyBase();
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        o.Strength = 1e6f; // more than it has: the army wait can't be met
        IMethod m = Method(ai, "DestroyBase.Timing");
        Assert.That(m.Applies(ai, o), Is.True);
        Plan p = m.Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("WaitUntil, FormForce, Move, Attack, Attack, WaitUntil"));
        AssertChained(p);
        float needed = DestroyBaseMethod.Needed(ai, o);
        Assert.That(needed, Is.EqualTo(1e6f));
        Step form = p.Steps[1];
        Assert.That(form.ShareKey, Is.EqualTo(ShareKeys.Force(o.Id)));
        Assert.That(form.Needs.Strength, Is.EqualTo(needed));
        Assert.That(p.Steps[2].Needs.Strength, Is.EqualTo(needed), "the force holds its strength on the march");
        Assert.That(p.Steps[2].At, Is.EqualTo(DestroyBaseMethod.GatherPoint(ai, o)), "it gathers at the staging point");
        Assert.That(p.Steps[3].Target, Is.EqualTo(hq), "the HQ first");
        Assert.That(p.Steps[3].At, Is.EqualTo(at));
        Assert.That(p.Steps[4].Target, Is.EqualTo(0), "then the rest of the base");
        Assert.That(p.Steps[5].Until(ai), Is.False, "their HQ stands: the base isn't gone");

        Objective army = ai.Commander.Proposals.SingleOrDefault(x => x.Kind == ObjectiveKind.Army && x.Parent == o.Id);
        Assert.That(army, Is.Not.Null, "building the plan proposes its child Army");
        Assert.That(army.Owner, Is.EqualTo(world.Enemy));
        Assert.That(army.Strength, Is.EqualTo(needed));
        m.Build(ai, o);
        Assert.That(p.Steps[0].Until(ai), Is.False, "its army is far short of the strength");
        Assert.That(ai.Commander.Proposals.Count(x => x.Kind == ObjectiveKind.Army && x.Parent == o.Id), Is.EqualTo(1), "building again, or waiting, refreshes the one proposal");

        string names = AssumptionNames(m);
        Assert.That(names, Does.Contain("base believed"));
        Assert.That(names, Does.Contain("not failed before"));
        Assert.That(names, Does.Contain("stronger there (projected)"));
    }

    [Test]
    public void DestroyBaseAssumptionsReadThePlannedForceAndTheAttackMemory()
    {
        var (world, ai, hq, at) = EnemyBase();
        for (int i = 0; i < 12; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)at + new float2(3 + i % 4, 3 + i / 4));
        world.Run(3.0);
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        o.Plan = Method(ai, "DestroyBase.Timing").Build(ai, o);
        Assert.That(Assumptions.StrongerThere.Holds(ai, o), Is.False, "its army now is no match for theirs");
        Assert.That(Assumptions.StrongerProjected.Holds(ai, o), Is.True, "the force the plan raises is");

        Assume.That(ai.Difficulty.AttackMemory, Is.True);
        AttackMemory memory = world.Brain.Manager<ArmyManager>().Memory;
        Assert.That(Assumptions.NotFailedBefore.Holds(ai, o), Is.True, "nothing learned yet");
        int region = o.Region >= 0 ? o.Region : ai.State.RegionAt((float2)at + 0.5f, 8f);
        Assume.That(region, Is.GreaterThanOrEqualTo(0), "their HQ is in a region");
        memory.Record(region, 0, true, AttackCause.Walls, ai.Now);
        Assert.That(Assumptions.NotFailedBefore.Holds(ai, o), Is.False, "walls stopped an open-ground push there");
        o.Plan = Method(ai, "DestroyBase.Siege").Build(ai, o);
        Assert.That(Assumptions.NotFailedBefore.Holds(ai, o), Is.True, "walls are no lesson for a siege");
        for (int k = 1; k < ai.Config.Commander.GiveUpAttempts; k++) memory.Record(region, k, true, AttackCause.Army, ai.Now);
        Assert.That(Assumptions.NotFailedBefore.Holds(ai, o), Is.False, "given up on the target, whatever the way");
    }

    [Test]
    public void DestroyBaseSiegeWaitsForABreachThenAttacksTheWallInTheWay()
    {
        var (world, ai) = Brain();
        int2 home = (int2)math.floor(ai.State.Home);
        int dir = home.x < world.Width / 2 ? 1 : -1;
        for (int y = -40; y <= 40; y++)
            for (int x = -40; x <= 40; x++)
            {
                int2 t = home + new int2(x, y);
                if (t.x >= 8 && t.y >= 8 && t.x < world.Width - 8 && t.y < world.Height - 8 && !world.IsUsed(t)) world.SetTile(t, TileType.Ground);
            }
        int2 at = home + new int2(25 * dir, 0);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, at);
        world.Ring(at, 5, TileType.PlayerWall, world.Enemy);
        world.SeeAll = true;
        world.Run(3.0);
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        var breach = new List<int2>();
        Assert.That(DestroyBaseMethod.Walled(ai, o, breach), Is.True, "walls all round their HQ");
        Assert.That(DestroyBaseMethod.BreachReady(ai), Is.False, "no breaching units yet");
        IMethod siege = Method(ai, "DestroyBase.Siege"), timing = Method(ai, "DestroyBase.Timing");
        Assert.That(siege.Applies(ai, o), Is.True);
        Assert.That(timing.Applies(ai, o), Is.False, "an open-ground push can't get through");
        Assert.That(siege.Weight(ai, o), Is.GreaterThan(0f));

        Plan p = siege.Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("WaitUntil, WaitUntil, FormForce, Move, Attack, Attack, Attack, WaitUntil"));
        AssertChained(p);
        Step wall = p.Steps[4];
        Assert.That(wall.Count, Is.EqualTo(breach.Count), "the wall tiles in the way");
        Assert.That(wall.At, Is.EqualTo(breach[0]), "the first of them");
        Assert.That(world.TileAt(wall.At), Is.EqualTo(TileType.PlayerWall));
        Assert.That(p.Steps[5].Target, Is.EqualTo(hq), "then the HQ");
        Assert.That(p.Steps[0].Until(ai), Is.False, "no breach capability yet");
        Assert.That(p.Steps[0].Needs.Seconds, Is.GreaterThan(0f), "the breach takes time to get");
        Assert.That(ai.Commander.Proposals.Any(x => x.Kind == ObjectiveKind.Capability && x.Capability == CapabilityKind.Breach && x.Parent == o.Id), Is.True,
            "it asks for the Breach capability");

        Objective open = DestroyBase(ai, world.Enemy, home + new int2(-25 * dir, 0), 0);
        Assert.That(siege.Applies(ai, open), Is.False, "no siege where the way is open");
    }

    [Test]
    public void DestroyBaseStarveStrikesEachExpansionThenTimes()
    {
        var (world, ai, hq, at) = EnemyBase();
        float baseR = ai.Config.Play.BaseRadius;
        int2[] away = world.Sites.Where(s => math.distance((float2)s, (float2)at) > baseR + 4f && math.distance((float2)s, ai.State.Home) > baseR + 4f).ToArray();
        Assume.That(away.Length, Is.GreaterThan(0), "a site away from both bases");
        IMethod m = Method(ai, "DestroyBase.Starve");
        Assert.That(m.Applies(ai, DestroyBase(ai, world.Enemy, at, hq)), Is.False, "no expansion known");
        int miner = world.AddBuilding(world.Enemy, BuildingType.Miner, away[0]);
        world.AddBuilding(world.Enemy, BuildingType.Miner, at + new int2(4, 0)); // at their HQ: not an expansion
        world.Run(3.0);
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        Assert.That(m.Applies(ai, o), Is.True);
        Assert.That(m.Weight(ai, o), Is.EqualTo(1f).Within(1e-4f), "half their Miners stand outside their base");

        Plan p = m.Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("FormForce, Attack, WaitUntil, FormForce, Move, Attack, Attack, WaitUntil"));
        AssertChained(p);
        // Stall 2 (G2): the expansion is struck as a whole (its region), with at least a threat's worth.
        int region = ai.State.RegionAt((float2)away[0] + 0.5f, 8f);
        Assume.That(region, Is.GreaterThanOrEqualTo(0), "the expansion's site is in a region");
        Assert.That(p.Steps[0].ShareKey, Is.EqualTo(ShareKeys.ForceForExpansion(region, miner)));
        Assert.That(p.Steps[0].Needs.Strength, Is.GreaterThanOrEqualTo(ai.Config.Commander.Ambitions.Survive.ThreatMin * ai.Policy.AttackAdvantage - 0.01f));
        Assert.That(p.Steps[1].ShareKey, Is.EqualTo(ShareKeys.HitExpansion(region, miner)));
        Assert.That(p.Steps[1].Target, Is.EqualTo(0), "the whole expansion");
        Assert.That(p.Steps[1].Radius, Is.GreaterThan(0f));
        Assert.That(p.Steps[1].At, Is.EqualTo(ai.View.Regions[region].Centre));
        Assert.That(p.Steps[3].ShareKey, Is.EqualTo(ShareKeys.Force(o.Id)), "then the main force");
        Assert.That(p.Steps[5].Target, Is.EqualTo(hq));
    }

    [Test]
    public void DestroyBaseJointWaitsForTheAlliedPushAndGathersWhereTheAllyDoes()
    {
        TeamBoard.Clear();
        try
        {
            var (world, ai, hq, at) = EnemyBase();
            int mate = world.AddPlayer(9, 0);
            world.SharesWithAi.Add(mate);
            world.Run(1.0);
            Objective o = DestroyBase(ai, world.Enemy, at, hq);
            IMethod m = Method(ai, "DestroyBase.Joint");
            Assert.That(m.Applies(ai, o), Is.False, "not a joint objective");
            o.Joint = true;
            Assert.That(m.Applies(ai, o), Is.False, "no ally pushes them");

            TeamPost post = TeamBoard.PostOf(mate);
            post.Time = ai.Now;
            post.Home = (float2)world.Sites.Where(s => !s.Equals(at)).OrderByDescending(s => math.distance((float2)s, ai.State.Home)).First();
            post.Pushing = true;
            post.PushOwner = world.Enemy;
            post.PushTarget = at;
            post.PushArrival = ai.Now + 1000;
            Assert.That(m.Applies(ai, o), Is.True);
            Assert.That(m.Weight(ai, o), Is.GreaterThan(Method(ai, "DestroyBase.Timing").Weight(ai, o)), "a joint push prefers joining");

            Plan p = m.Build(ai, o);
            Assert.That(Shape(p), Is.EqualTo("WaitUntil, WaitUntil, FormForce, Move, Attack, Attack, WaitUntil"));
            AssertChained(p);
            Assert.That(p.Steps[3].At, Is.EqualTo(DestroyBaseJoint.SharedGather(ai, post)), "the shared gathering point");
            Assert.That(p.Steps[0].Until(ai), Is.False, "the ally arrives much later");
            post.PushArrival = ai.Now;
            Assert.That(p.Steps[0].Until(ai), Is.True, "time to go");

            Assert.That(m.Assumptions, Does.Contain(Assumptions.AllyStillPushing));
            Assert.That(Assumptions.AllyStillPushing.Holds(ai, o), Is.True);
            post.Pushing = false;
            Assert.That(Assumptions.AllyStillPushing.Holds(ai, o), Is.False, "the ally gave up");
        }
        finally { TeamBoard.Clear(); }
    }

    // ---- Task 4.8: Defend ----

    private static Objective Defend(AiContext ai, int2 at, bool ally = false, int owner = 0) =>
        new Objective
        {
            Id = 9013, Kind = ObjectiveKind.Defend, Ambition = ally ? AmbitionKind.Support : AmbitionKind.Survive, At = at,
            Region = ai.State.RegionAt((float2)at + 0.5f), Ally = ally, Owner = owner, Value = 100f, State = ObjectiveState.Running, Started = ai.Now,
        };

    [Test]
    public void DefendHoldIsTheBeatenWaitWhichNeedsTheBaseClearForDefendClearSeconds()
    {
        var (world, ai) = Brain();
        float clear = ai.Config.Commander.DefendClearSeconds;
        Assert.That(clear, Is.EqualTo(15f));
        int2 spot = (int2)math.floor(ai.State.Home) + new int2(6, 0);
        Objective o = Defend(ai, spot);
        IMethod hold = Method(ai, "Defend.Hold");
        Assert.That(hold.Applies(ai, o), Is.True);
        Assert.That(hold.Assumptions, Is.Empty, "Defend ends by its wait or with the base");
        Plan p = hold.Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("WaitUntil"));

        // Attackers in the base: never beaten while they are.
        for (int i = 0; i < 6; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)spot + new float2(i % 3, i / 3));
        world.Run(2.0);
        Step wait = p.Steps[0];
        Assert.That(wait.Until(ai), Is.False);
        world.Run(clear + 1.0);
        Assert.That(wait.Until(ai), Is.False, "the attackers are still in the base");

        // Gone, and no longer believed in: beaten DefendClearSeconds later.
        world.Units.RemoveAll(u => u.OwnerId == world.Enemy);
        world.Run(ai.Board.EventMemorySeconds + 1.0);
        Assert.That(wait.Until(ai), Is.False, "the clock starts once the base is clear");
        world.Run(clear + 1.0);
        Assert.That(wait.Until(ai), Is.True, "clear that long: beaten");
    }

    [Test]
    public void DefendRespondFormsAResponseOfTheThreatTimesTheMarginAndAnAllysBaseGetsOnlyIt()
    {
        var (world, ai) = Brain();
        int2 spot = (int2)math.floor(ai.State.Home) + new int2(6, 0);
        for (int i = 0; i < 8; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)spot + new float2(i % 4, i / 4));
        world.Run(2.0);
        Objective o = Defend(ai, spot);
        IMethod respond = Method(ai, "Defend.Respond");
        Assert.That(respond.Applies(ai, o), Is.True);
        Plan p = respond.Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("FormForce, Move, Attack, WaitUntil"));
        AssertChained(p);
        AiSurviveConfig s = ai.Config.Commander.Ambitions.Survive;
        float need = DefendMethod.Need(ai, o);
        Assert.That(need, Is.EqualTo(math.max(MethodBase.ThreatNear(ai, (float2)spot + 0.5f), s.ThreatMin) * s.DefendMargin).Within(1e-3f));
        Assert.That(need, Is.GreaterThan(s.ThreatMin * s.DefendMargin), "eight Tanks are more than the floor");
        Assert.That(p.Steps[0].Needs.Strength, Is.EqualTo(need));
        Assert.That(p.Steps[0].ShareKey, Is.EqualTo(ShareKeys.Force(o.Id)));
        Assert.That(p.Steps[1].At, Is.EqualTo(spot));
        Assert.That(p.Steps[2].At, Is.EqualTo(spot));
        Assert.That(p.Steps[3].Until(ai), Is.False, "the attackers are still there");

        Objective ally = Defend(ai, spot, ally: true, owner: 9);
        Assert.That(Method(ai, "Defend.Hold").Applies(ai, ally), Is.False, "an ally's base: no Hold");
        Assert.That(Method(ai, "Defend.Recall").Applies(ai, ally), Is.False, "an ally's base: no Recall");
        Assert.That(respond.Applies(ai, ally), Is.True, "an ally's base gets a response only");
        Assert.That(respond.Weight(ai, ally), Is.EqualTo(1f).Within(1e-4f));
        Assert.That(Shape(respond.Build(ai, ally)), Is.EqualTo("FormForce, Move, Attack, WaitUntil"));
    }

    [Test]
    public void DefendRecallBringsTheMainForceHomeOnlyWhenAResponseCantBeGathered()
    {
        var (world, ai) = Brain();
        int2 spot = (int2)math.floor(ai.State.Home) + new int2(6, 0);
        Objective o = Defend(ai, spot);
        IMethod recall = Method(ai, "Defend.Recall");
        Assert.That(recall.Applies(ai, o), Is.False, "no main force away");
        for (int i = 0; i < 40; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)spot + new float2(i % 8, i / 8));
        world.Run(2.0);

        Objective attack = DestroyBase(ai, world.Enemy, FarSite(world, ai), 0, id: 9021);
        attack.Plan = Method(ai, "DestroyBase.Timing").Build(ai, attack);
        Step form = attack.Plan.Steps.First(st => st.Kind == StepKind.FormForce);
        form.State = StepState.Done;
        form.Handle = 77;
        attack.Plan.Steps.First(st => st.Kind == StepKind.Move).State = StepState.Running;
        ai.Commander.Track(attack);

        Assert.That(DefendMethod.Available(ai, o), Is.LessThan(DefendMethod.Need(ai, o)), "forty Tanks at the door: no response in time");
        Assert.That(recall.Applies(ai, o), Is.True);
        Assert.That(recall.Weight(ai, o), Is.GreaterThan(Method(ai, "Defend.Respond").Weight(ai, o)), "the main force beats a response it can't gather");

        Plan p = recall.Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("Move, Attack, WaitUntil"));
        AssertChained(p);
        Assert.That(p.Steps[0].ForceId, Is.EqualTo(77), "the Destroy base's force");
        Assert.That(p.Steps[0].Target, Is.EqualTo(attack.Id));
        Assert.That(p.Steps[0].At, Is.EqualTo(spot));
        Assert.That(p.Steps[1].ForceId, Is.EqualTo(77));
    }

    // ---- fix round 1: past the HQ, losses, raiders ----

    /// <summary>Runs steps the plain way until phase 5's executors: a wait by its condition, an attack on a target until it is no longer believed, the rest at once.</summary>
    private sealed class ConditionExecutor : IStepExecutor
    {
        public bool Handles(StepKind kind) => true;
        public StepState Run(AiContext ai, Objective o, Step s)
        {
            if (s.Kind == StepKind.WaitUntil) return s.Until == null || s.Until(ai) ? StepState.Done : StepState.Running;
            if (s.Kind == StepKind.Attack && s.Target != 0) return ai.Beliefs.Knows(s.Target) ? StepState.Running : StepState.Done;
            return StepState.Done;
        }
        public void Release(AiContext ai, Objective o, Step s) { }
    }

    [Test]
    public void DestroyBaseGoesOnPastTheHqAndEndsDoneWhenTheBaseIsGone()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c);
        world.Brain.SetDials(1f, 0f);
        c.Register(new ConditionExecutor());
        int2 home = world.Sites[0];
        world.AddBuilding(world.Ai, BuildingType.Base, home);
        for (int i = 0; i < 20; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)home + new float2(-4 + i % 5, 4 + i / 5));
        int2 far = world.Sites.OrderByDescending(s => math.distancesq((float2)s, (float2)home)).First();
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, far);
        int barracks = world.AddBuilding(world.Enemy, BuildingType.Barracks, far + new int2(5, 0));
        int scout = world.AddUnit(world.Enemy, UnitType.Tank, (float2)far + new float2(-3f, -3f)); // stall 2 (G4): their army seen, small (review I3: a Tank, not a Scout)
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.SeeAll = true;
        world.RevealAll();
        c.Ambitions = new FakeAmbitions
        {
            Do = (ctx, cm) => cm.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, 1f, far, ctx.State.RegionAt((float2)far + 0.5f, 8f), owner: world.Enemy, target: hq),
        };
        AiContext ai = world.Brain.Context;
        world.Run(1.0);
        world.Units.RemoveAll(u => u.Id == scout); // seen, then gone: the sighting remembers it
        world.Run(7.0);
        Objective o = c.All.Single(x => x.Kind == ObjectiveKind.DestroyBase);
        Assert.That(o.Running, Is.True);
        Assert.That(o.Plan?.Method.Name, Is.EqualTo("DestroyBase.Timing"));
        Step hqAttack = o.Plan.Steps.Single(s => s.Kind == StepKind.Attack && s.Target == hq);
        Assert.That(hqAttack.State, Is.EqualTo(StepState.Running), "at their HQ");

        world.Buildings.RemoveAll(b => b.Id == hq); // the HQ falls; their Barracks stands
        world.Run(8.0);
        Assert.That(ai.Beliefs.Knows(hq), Is.False);
        Assert.That(o.Running, Is.True, "the plan holds past the HQ");
        Assert.That(o.Failed, Is.Empty, "no method given up");
        Assert.That(hqAttack.Done, Is.True);
        Assert.That(o.Plan.Steps[o.Plan.Steps.Count - 1].Done, Is.False, "their Barracks still stands");

        world.Buildings.RemoveAll(b => b.Id == barracks);
        world.Run(8.0);
        Assert.That(o.State, Is.EqualTo(ObjectiveState.Done));
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Done));
    }

    [Test]
    public void AFormedForceThatLosesMostOfItsUnitsBreaksStrongerProjected()
    {
        var (world, ai, hq, at) = EnemyBase();
        for (int i = 0; i < 8; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)at + new float2(3 + i % 4, 3 + i / 4));
        var mine = new List<int>();
        for (int i = 0; i < 12; i++) mine.Add(world.AddUnit(world.Ai, UnitType.Tank, ai.State.Home + new float2(-6 + i % 6, -6 - i / 6)));
        world.Run(3.0);
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        o.Plan = Method(ai, "DestroyBase.Timing").Build(ai, o);
        Step form = Assumptions.FormStep(o);
        Assert.That(form, Is.Not.Null);
        form.State = StepState.Done;
        form.Handle = 9501;
        var force = new ForceGroup { Id = 9501, Kind = ForceKind.Main };
        foreach (int id in mine) force.Units.Add(id);
        world.Brain.Manager<ForceCommander>().Track(force);

        float tank = StrengthEstimate.Value(ai.Game, UnitType.Tank);
        Assert.That(Assumptions.ForceStrength(ai, 9501), Is.EqualTo(12 * tank).Within(1e-3f));
        Assert.That(12f / 8f, Is.GreaterThan(ai.Policy.RetreatAdvantage));
        Assert.That(Assumptions.StrongerProjected.Holds(ai, o), Is.True, "twelve Tanks against eight: above the retreat line");

        world.Units.RemoveAll(u => u.OwnerId == world.Ai && mine.IndexOf(u.Id) >= 2); // ten of them lost
        world.BuildView();
        Assert.That(Assumptions.ForceStrength(ai, 9501), Is.EqualTo(2 * tank).Within(1e-3f));
        Assert.That(2f / 8f, Is.LessThan(ai.Policy.RetreatAdvantage));
        Assert.That(Assumptions.StrongerProjected.Holds(ai, o), Is.False, "two Tanks against eight: under the retreat line");
    }

    [Test]
    public void ARaiderSeenInTheBaseKeepsTheAttackUnbeatenWhileItsArmyStandsElsewhere()
    {
        var (world, ai) = Brain();
        world.SeeAll = true;
        float clear = ai.Config.Commander.DefendClearSeconds;
        int2 spot = (int2)math.floor(ai.State.Home) + new int2(6, 0);
        Objective o = Defend(ai, spot);
        DefendMethod.Area(ai, o, out float2 centre, out float radius);
        int2 far = FarSite(world, ai);
        Assume.That(math.distance((float2)far, centre), Is.GreaterThan(radius * 2f), "the far site is well outside the base");
        for (int i = 0; i < 12; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)far + new float2(i % 4, i / 4));
        int raider = world.AddUnit(world.Enemy, UnitType.Scout, (float2)spot);
        world.Run(2.0);
        Assert.That(DefendMethod.EnemyIn(ai, centre, radius), Is.EqualTo(0f), "their army's centre is far away");
        Assert.That(DefendMethod.EnemySeenIn(ai, centre, radius), Is.GreaterThan(0f), "the raider is seen in the base");

        Step wait = Method(ai, "Defend.Hold").Build(ai, o).Steps[0];
        Assert.That(wait.Until(ai), Is.False);
        world.Run(clear + 1.0);
        Assert.That(wait.Until(ai), Is.False, "the raider is still there");
        world.Units.RemoveAll(u => u.Id == raider);
        world.Run(1.0);
        Assert.That(wait.Until(ai), Is.False, "the clock starts once the base is clear");
        world.Run(clear + 1.0);
        Assert.That(wait.Until(ai), Is.True, "clear that long: beaten");
    }

    [Test]
    public void ProductionExecutesAProduceStepToFourTanksAndDone()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        AiBuilding hqBuilding = world.Buildings.Single(b => b.Id == hq);
        world.AddBuilding(world.Ai, BuildingType.Barracks, hqBuilding.Anchor + new int2(9, 0));
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.ThinkNow();
        AiContext ai = world.Brain.Context;
        var production = world.Brain.Manager<ProductionManager>();
        Assert.That(production.Handles(StepKind.Produce), Is.True);
        var o = new Objective { Id = 7, Kind = ObjectiveKind.Army, Ambition = AmbitionKind.Eliminate, Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        var step = new Step { Kind = StepKind.Produce, Unit = UnitType.Tank, Building = BuildingType.Barracks, Count = 4, Text = "4 Tank" };
        var plan = new Plan(null);
        plan.Add(step);
        o.Plan = plan;
        StepState state = StepState.Waiting;
        for (int i = 0; i < 120 && state != StepState.Done; i++)
        {
            world.Run(1.0);
            state = production.Run(world.Brain.Context, o, step);
            Assert.That(state, Is.Not.EqualTo(StepState.Failed), "a Barracks stands");
        }
        Assert.That(state, Is.EqualTo(StepState.Done), "the step finishes once it made its four");
        Assert.That(world.Count(world.Ai, UnitType.Tank), Is.GreaterThanOrEqualTo(4), "four Tanks exist");
        Assert.That(world.Count(world.Ai, UnitType.Tank), Is.LessThan(8), "it made no more than the step asked for, give or take a queue");
    }

    [Test]
    public void AProduceStepWithNoProducerFailsAfterTheWait()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.ThinkNow();
        var production = world.Brain.Manager<ProductionManager>();
        var o = new Objective { Id = 7, Kind = ObjectiveKind.Army, Value = 1f, State = ObjectiveState.Running };
        var step = new Step { Kind = StepKind.Produce, Unit = UnitType.Tank, Building = BuildingType.Barracks, Count = 4 };
        StepState state = StepState.Waiting;
        for (int i = 0; i < 60 && state != StepState.Failed; i++)
        {
            world.Run(1.0);
            state = production.Run(world.Brain.Context, o, step);
        }
        Assert.That(state, Is.EqualTo(StepState.Failed));
        Assert.That(world.Brain.Context.Now, Is.GreaterThanOrEqualTo(world.Brain.Context.Config.Commander.ProducerWaitSeconds));
    }

    private sealed class PlacesBarracks : IMethod
    {
        public string Name => "PlacesBarracks";
        public ObjectiveKind For => ObjectiveKind.Know;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => 1f;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            p.Add(new Step { Kind = StepKind.Place, Building = BuildingType.Barracks, Needs = new Needs { Seconds = 5f }, ShareKey = 1, Text = "Barracks" });
            return p;
        }
    }

    [Test]
    public void TwoProduceStepsOfOneTypeShareTheTargetWithoutDoubleCounting()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.AddBuilding(world.Ai, BuildingType.Barracks, world.Buildings.Single(b => b.Id == hq).Anchor + new int2(9, 0));
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.ThinkNow();
        var production = world.Brain.Manager<ProductionManager>();
        var o1 = new Objective { Id = 7, Kind = ObjectiveKind.Army, Value = 1f, State = ObjectiveState.Running };
        var o2 = new Objective { Id = 8, Kind = ObjectiveKind.Army, Value = 1f, State = ObjectiveState.Running };
        var a = new Step { Kind = StepKind.Produce, Unit = UnitType.Tank, Building = BuildingType.Barracks, Count = 2 };
        var b = new Step { Kind = StepKind.Produce, Unit = UnitType.Tank, Building = BuildingType.Barracks, Count = 2 };
        StepState sa = StepState.Waiting, sb = StepState.Waiting;
        for (int i = 0; i < 120 && !(sa == StepState.Done && sb == StepState.Done); i++)
        {
            world.Run(1.0);
            if (sa != StepState.Done) sa = production.Run(world.Brain.Context, o1, a);
            if (sb != StepState.Done) sb = production.Run(world.Brain.Context, o2, b);
        }
        Assert.That(sa, Is.EqualTo(StepState.Done));
        Assert.That(sb, Is.EqualTo(StepState.Done));
        Assert.That(world.Count(world.Ai, UnitType.Tank), Is.GreaterThanOrEqualTo(4));
        Assert.That(world.Count(world.Ai, UnitType.Tank), Is.LessThan(8), "the target was the sum, not twice each");
    }

    [Test]
    public void APlannedPlaceStepInAnotherRunningObjectiveKeepsAProduceStepFromFailing()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        c.Register(new FakeExecutor { Result = StepState.Running });
        var lib = new MethodLibrary(); lib.Add(new PlacesBarracks());
        c.Methods = lib;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, new int2(10, 10)) };
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(6.0);
        Assert.That(c.All.Any(x => x.Running && x.Plan != null && x.Plan.Steps.Any(st => st.Kind == StepKind.Place && st.Building == BuildingType.Barracks && !st.Done)), Is.True, "another objective plans the Barracks");
        var production = world.Brain.Manager<ProductionManager>();
        var mine = new Objective { Id = 99, Kind = ObjectiveKind.Army, Value = 1f, State = ObjectiveState.Running };
        var step = new Step { Kind = StepKind.Produce, Unit = UnitType.Tank, Building = BuildingType.Barracks, Count = 4 };
        StepState state = StepState.Waiting;
        for (int i = 0; i < 45; i++)
        {
            world.Run(1.0);
            state = production.Run(world.Brain.Context, mine, step);
        }
        Assert.That(state, Is.EqualTo(StepState.Running), "past the 30 s wait, still not failed: the Barracks is planned");
    }
}
