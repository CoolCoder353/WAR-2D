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
public class MethodTests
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
        ai.Commander.Methods.For(name.StartsWith("TakeRegion") ? ObjectiveKind.TakeRegion : name.StartsWith("Army") ? ObjectiveKind.Army : name.StartsWith("Capability") ? ObjectiveKind.Capability : name.StartsWith("Know") ? ObjectiveKind.Know : name.StartsWith("Strike") ? ObjectiveKind.Strike : ObjectiveKind.HoldLane)
            .Single(m => m.Name == name);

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
        Assert.That(ai.Config.Commander.MaxWallSpan, Is.EqualTo(16f));
        Assert.That(wall.Applies(ai, o), Is.False, "a lane wider than 16: no wall");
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
        ai.Style.ArmyMix = new Dictionary<UnitType, float> { { UnitType.Tank, 1f }, { UnitType.Heavy, 4f }, { UnitType.Digger, 1f }, { UnitType.Bomber, 1f } };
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
        Assert.That(Shape(raid), Is.EqualTo("FormForce, Move, Attack, Move"));
        AssertChained(raid);
        Assert.That(raid.Steps[0].ShareKey, Is.EqualTo(ShareKeys.Force(o.Id)));
        Assert.That(raid.Steps[0].Needs.Strength, Is.GreaterThan(0f));
        Assert.That(raid.Steps[2].Target, Is.EqualTo(id));
        Assert.That(raid.Steps[3].At, Is.EqualTo((int2)math.floor(ai.State.Home)));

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
}
