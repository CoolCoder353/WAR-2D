using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;

public partial class DevelopTests
{
    private static IMethod Method(AiContext ai, string name) => ai.Commander.Methods.For(ObjectiveKind.DevelopRegion).Single(m => m.Name == name);

    private static Objective Develop(AiContext ai, int region, UpgradeKind kind) =>
        new Objective { Id = 9, Kind = ObjectiveKind.DevelopRegion, Ambition = AmbitionKind.Survive, Region = region, Upgrade = kind, At = ai.View.Regions[region].Centre, Value = 1f, State = ObjectiveState.Running };

    private static string Shape(Plan p) =>
        string.Join(", ", p.Steps.Select(s => s.Kind == StepKind.Place ? (s.IsWall ? "Place Wall" : $"Place {s.Building}") : s.Kind.ToString()));

    [Test]
    public void TheLibraryHasTheSevenDevelopMethodsEachInTheConfig()
    {
        var (_, ai) = Brain();
        var names = ai.Commander.Methods.For(ObjectiveKind.DevelopRegion).Select(m => m.Name).ToList();
        Assert.That(names, Is.EquivalentTo(new[] { "Develop.Turrets", "Develop.Wall", "Develop.Mines", "Develop.Producer", "Develop.Jammer", "Develop.Radar", "Develop.Rebuild" }));
        foreach (string n in names) Assert.That(ai.Config.Commander.Methods.ContainsKey(n), Is.True, n);
    }

    [Test]
    public void AMethodAppliesOnlyToItsUpgrade()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        Assert.That(Method(ai, "Develop.Turrets").Applies(ai, Develop(ai, r, UpgradeKind.Intel)), Is.False);
        Assert.That(Method(ai, "Develop.Radar").Applies(ai, Develop(ai, r, UpgradeKind.Intel)), Is.True);
    }

    [Test]
    public void TurretsClaimThenPlaceAtMostTurretsPerPlan()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        Objective o = Develop(ai, r, UpgradeKind.Defences);
        IMethod m = Method(ai, "Develop.Turrets");
        Assert.That(m.Applies(ai, o), Is.True);
        Plan p = m.Build(ai, o);
        Assert.That(p.Steps[0].Kind, Is.EqualTo(StepKind.ClaimBuilders));
        Assert.That(p.Steps[0].ShareKey, Is.EqualTo(ShareKeys.Claim(r)));
        int turrets = p.Steps.Count(s => s.Kind == StepKind.Place && s.Building == BuildingType.GunTurret);
        Assert.That(turrets, Is.InRange(1, ai.Config.Commander.Develop.TurretsPerPlan));
        Assert.That(p.Steps.Count, Is.EqualTo(1 + turrets));
    }

    [Test]
    public void WallAppliesOnlyForAWallingStyleWithAnUnfinishedLine()
    {
        var (world, ai) = Brain(AiStyle.Turtle);
        int r = NearestRegion(ai);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        Objective o = Develop(ai, r, UpgradeKind.Defences);
        BaseLayout layout = ai.Layouts.OfOrDraft(ai, r);
        int lane = DevelopMethod.ThreatLane(ai, layout, ai.View.Regions[r]);
        while (layout.Walls.Count <= lane) layout.Walls.Add(null);
        int2 c = layout.DefencePoints.Count > lane ? layout.DefencePoints[lane] : layout.Centre;
        var line = new WallLine { Lane = lane, Centre = c, Span = 6 };
        for (int k = -2; k <= 2; k++) line.Tiles.Add(c + new int2(k, 0));
        layout.Walls[lane] = line;
        Assert.That(Method(ai, "Develop.Wall").Applies(ai, o), Is.True);
        Assert.That(Shape(Method(ai, "Develop.Wall").Build(ai, o)), Is.EqualTo("ClaimBuilders, Place Wall"));
        line.Span = (int)ai.Config.Commander.MaxWallSpan + 1;
        Assert.That(Method(ai, "Develop.Wall").Applies(ai, o), Is.False, "too wide");
    }

    [Test]
    public void MinesGoOutAlongTheLaneAndLeanToChokeHolders()
    {
        var (world, ai) = Brain(AiStyle.Turtle);
        int r = NearestRegion(ai);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        Objective o = Develop(ai, r, UpgradeKind.Defences);
        IMethod m = Method(ai, "Develop.Mines");
        Assert.That(m.Applies(ai, o), Is.True);
        Plan p = m.Build(ai, o);
        var mines = p.Steps.Where(s => s.Kind == StepKind.Place && s.Building == BuildingType.Mine).ToList();
        Assert.That(mines.Count, Is.EqualTo(ai.Config.Commander.Develop.MinesPerLane));
        Assert.That(mines.Select(s => s.At).Distinct().Count(), Is.EqualTo(mines.Count), "each its own tile");
        Assert.That(m.Weight(ai, o), Is.EqualTo(2f).Within(1e-4f), "weight 1 × lean 1 × 2 for a choke holder");
    }

    [Test]
    public void TheFirstProducerThereIsTheStylesThenWhatTheMixLacks()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Own(world, BuildingType.Miner, c);
        Assert.That(DevelopProducer.Producer(ai, r), Is.EqualTo(ai.Style.FirstProducer));
        Own(world, BuildingType.Barracks, c + new int2(5, 0));
        ai.State.CompleteCount[(int)BuildingType.Barracks] = 3;
        ai.State.CompleteCount[(int)BuildingType.HeavyFactory] = 0;
        ai.State.CompleteCount[(int)BuildingType.SiegeWorkshop] = 0;
        Assert.That(DevelopProducer.Producer(ai, r), Is.Not.EqualTo(BuildingType.Barracks), "three Barracks already: another type");
        Objective o = Develop(ai, r, UpgradeKind.Producers);
        Assert.That(Shape(Method(ai, "Develop.Producer").Build(ai, o)), Does.StartWith("ClaimBuilders, Place "));
    }

    [Test]
    public void AJammerNeedsAProducerThereAndAnEnemyBaseInReach()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Own(world, BuildingType.Miner, c);
        Objective o = Develop(ai, r, UpgradeKind.Producers);
        IMethod jammer = Method(ai, "Develop.Jammer");
        Assert.That(jammer.Applies(ai, o), Is.False, "no producer there");
        Own(world, BuildingType.Barracks, c + new int2(5, 0));
        world.AddBuilding(world.Enemy, BuildingType.Base, c + new int2(30, 0));
        world.SeeAll = true; // 30 tiles out: past what its buildings there see
        world.Run(1.0); // the board learns the enemy base
        Assert.That(jammer.Applies(ai, o), Is.True);
        Assert.That(Shape(jammer.Build(ai, o)), Is.EqualTo("ClaimBuilders, Place Jammer"));
        ai.Config.Commander.Develop.JammerReach = 5f;
        Assert.That(jammer.Applies(ai, o), Is.False, "too far");
    }

    [Test]
    public void RadarAndRebuildPlans()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Own(world, BuildingType.GunTurret, c + new int2(4, 0));
        Assert.That(Shape(Method(ai, "Develop.Radar").Build(ai, Develop(ai, r, UpgradeKind.Intel))), Is.EqualTo("ClaimBuilders, Place Radar"));
        Objective o = Develop(ai, r, UpgradeKind.Restore);
        IMethod rebuild = Method(ai, "Develop.Rebuild");
        Assert.That(rebuild.Applies(ai, o), Is.True, "its Miner is missing");
        Assert.That(Shape(rebuild.Build(ai, o)), Is.EqualTo("ClaimBuilders, Place Miner"), "only what is missing (Balanced doesn't wall)");
        Own(world, BuildingType.Miner, c);
        Assert.That(rebuild.Applies(ai, o), Is.False, "nothing missing");
    }

    [Test]
    public void RadarAppliesOnlyWithAFreeIntelPlot()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        BaseLayout layout = ai.Layouts.OfOrDraft(ai, r);
        var intel = layout.Plots.Where(p => p.Kind == PlotKind.Intel).ToList();
        if (intel.Count == 0) Assert.Ignore("the draft layout has no Intel plot");
        Objective o = Develop(ai, r, UpgradeKind.Intel);
        IMethod radar = Method(ai, "Develop.Radar");
        foreach (Plot p in intel) p.Dropped = true;
        Assert.That(radar.Applies(ai, o), Is.False, "every Intel plot dropped");
        intel[0].Dropped = false;
        Assert.That(radar.Applies(ai, o), Is.True);
    }
}
