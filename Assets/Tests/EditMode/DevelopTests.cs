using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>v0.21.4 §3: Develop region's regions, needs and proposals, and its methods (Tasks 4 and 5).</summary>
public partial class DevelopTests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    /// <summary>A playing Hard Balanced AI with everything revealed, its HQ placed and its home layout drawn (as MethodTests.Brain).</summary>
    internal static (AiSandbox world, AiContext ai) Brain(AiStyle style = AiStyle.Balanced)
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, style);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(3.0);
        return (world, world.Brain.Context);
    }

    /// <summary>The nearest expandable region that isn't home.</summary>
    internal static int NearestRegion(AiContext ai)
    {
        int home = ai.State.RegionAt(ai.State.Home), best = -1;
        float bestD = float.MaxValue;
        for (int i = 0; i < ai.View.Regions.Length; i++)
        {
            if (i == home || !ai.View.Regions[i].Expandable) continue;
            float d = math.distance((float2)ai.View.Regions[i].Centre, ai.State.Home);
            if (d < bestD) { bestD = d; best = i; }
        }
        Assert.That(best, Is.GreaterThanOrEqualTo(0));
        return best;
    }

    /// <summary>Gives the AI a finished building in a region and rebuilds the view.</summary>
    internal static int Own(AiSandbox world, BuildingType type, int2 at)
    {
        int id = world.AddBuilding(world.Ai, type, at);
        world.BuildView();
        return id;
    }

    /// <summary>
    /// Makes region <paramref name="r"/> one of its plan regions and held, as a Take region's claim and the Economy manager do
    /// (final review I1, I3: only those are developable), and lets go of any Take region the sandbox's first ambition rounds
    /// started there. Held at once: the commander thinks before the Economy manager, so a region only claimed would be
    /// taken again in the next ambition round. The Economy manager keeps it held while a finished Miner of its own stands there.
    /// </summary>
    internal static void Hold(AiContext ai, int r)
    {
        foreach (Objective o in ai.Commander.All)
            if (o.Running && o.Kind == ObjectiveKind.TakeRegion && o.Region == r) o.State = ObjectiveState.Dropped;
        ai.State.PlanRegions[r] = 0;
        if (!ai.State.Claimed.Contains(r)) ai.State.Claimed.Add(r);
        if (!ai.State.HeldExpansions.Contains(r)) ai.State.HeldExpansions.Add(r);
    }

    [Test]
    public void ARegionIsDevelopableOnceItHasAFinishedBuildingOfItsOwn()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Hold(ai, r);
        Assert.That(RegionDevelopment.Developable(ai, r, ai.Commander), Is.False, "nothing of its own there");
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        Assert.That(RegionDevelopment.Developable(ai, r, ai.Commander), Is.True);
        ai.State.PlanRegions.Remove(r);
        ai.State.HeldExpansions.Remove(r);
        Assert.That(RegionDevelopment.Developable(ai, r, ai.Commander), Is.False, "not one of its plan regions (final review I3)");
        Hold(ai, r);
        Assert.That(RegionDevelopment.Developable(ai, ai.State.RegionAt(ai.State.Home), ai.Commander), Is.False, "never home");
        ai.State.AvoidRegions[r] = ai.Now + 100.0;
        Assert.That(RegionDevelopment.Developable(ai, r, ai.Commander), Is.False, "not while avoided");
    }

    [Test]
    public void LevelCountsFinishedBuildingsAndAMineAsAQuarter()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Own(world, BuildingType.Miner, c);
        Own(world, BuildingType.GunTurret, c + new int2(4, 0));
        Own(world, BuildingType.Mine, c + new int2(0, 4));
        Assert.That(RegionDevelopment.Level(ai, r), Is.EqualTo(2f + ai.Config.Commander.Develop.MineLevel).Within(1e-4f));
        float lr = ai.Config.Commander.Develop.LevelRef;
        Assert.That(RegionDevelopment.Decay(ai, r), Is.EqualTo(1f / (1f + RegionDevelopment.Level(ai, r) / lr)).Within(1e-4f));
    }

    [Test]
    public void DefencesNeedFallsAsTurretsStand()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Own(world, BuildingType.Miner, c);
        ai.Config.Commander.Develop.DefencePressure = 0f; // the sandbox's enemy base would add pressure
        Assert.That(ai.Style.Turrets, Is.EqualTo(2), "Balanced wants two turrets with no pressure");
        Assert.That(RegionDevelopment.DefencesNeed(ai, r), Is.EqualTo(1f).Within(1e-4f));
        Own(world, BuildingType.GunTurret, c + new int2(4, 0));
        Assert.That(RegionDevelopment.DefencesNeed(ai, r), Is.EqualTo(0.5f).Within(1e-4f));
        Own(world, BuildingType.GunTurret, c + new int2(-4, 0));
        Assert.That(RegionDevelopment.DefencesNeed(ai, r), Is.EqualTo(0f));
    }

    [Test]
    public void ProducersNeedHalvesPerProducerAndStopsAtTheMost()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Own(world, BuildingType.Miner, c);
        Assert.That(RegionDevelopment.ProducersNeed(ai, r), Is.EqualTo(1f).Within(1e-4f));
        Own(world, BuildingType.Barracks, c + new int2(5, 0));
        Assert.That(RegionDevelopment.ProducersNeed(ai, r), Is.EqualTo(0.5f).Within(1e-4f));
        ai.Config.Commander.Develop.MaxProducers = 1;
        Assert.That(RegionDevelopment.ProducersNeed(ai, r), Is.EqualTo(0f));
    }

    [Test]
    public void IntelAndRestoreNeeds()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Own(world, BuildingType.GunTurret, c + new int2(4, 0));
        Assert.That(RegionDevelopment.IntelNeed(ai, r), Is.EqualTo(1f));
        Assert.That(RegionDevelopment.Missing(ai, r) & RestoreParts.Miner, Is.EqualTo(RestoreParts.Miner), "its Miner is gone");
        Assert.That(RegionDevelopment.Missing(ai, r) & RestoreParts.Turret, Is.EqualTo(RestoreParts.None));
        Assert.That(RegionDevelopment.RestoreNeed(ai, r), Is.GreaterThan(0f));
        Own(world, BuildingType.Radar, c + new int2(0, 4));
        Own(world, BuildingType.Miner, c);
        Assert.That(RegionDevelopment.IntelNeed(ai, r), Is.EqualTo(0f));
        Assert.That(RegionDevelopment.Missing(ai, r) & (RestoreParts.Miner | RestoreParts.Turret), Is.EqualTo(RestoreParts.None));
    }

    [Test]
    public void ProsperProposesIntelAndRestoreAndNoTakeRegionOnAHeldRegion()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Hold(ai, r);
        Own(world, BuildingType.Miner, c);
        world.Run(4.0); // the Economy manager's held list
        Assert.That(ai.State.HeldExpansions.Contains(r), Is.True);
        Assert.That(ai.Commander.All.Any(o => o.Running && o.Kind == ObjectiveKind.TakeRegion && o.Region == r), Is.False, "a held region isn't taken again");
        // The proposals of an ambition round, read before the next round's choose clears them (final review I1).
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Assert.That(ai.Commander.Proposals.Any(o => o.Kind == ObjectiveKind.TakeRegion && o.Region == r), Is.False, "no Take region proposed on it");
        Assert.That(ai.Commander.Proposals.Any(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Intel), Is.True, "no Radar sees it");
        Assert.That(ai.Commander.Proposals.Any(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Restore), Is.True, "it has no turret");
    }

    [Test]
    public void SurviveProposesDefencesAndAStyleLeanScalesThem()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Hold(ai, r);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        world.Run(1.0);
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Objective d = ai.Commander.Proposals.FirstOrDefault(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Defences);
        Assert.That(d, Is.Not.Null);
        float before = d.Value;
        ai.Style.DevelopLean[0] = 2f;
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Objective again = ai.Commander.Proposals.First(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Defences);
        Assert.That(again.Value, Is.GreaterThan(before * 1.5f));
    }

    /// <summary>Playtest 2026-12-01: a region no Develop method could develop that way isn't proposed (it was dropped at once for NoMethod, again and again).</summary>
    [Test]
    public void NoDevelopRegionIsProposedThatNoMethodCouldBuild()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Hold(ai, r);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        world.Run(1.0);
        Assert.That(RegionDevelopment.AnyMethod(ai, ai.Commander, r, UpgradeKind.Defences), Is.True, "a fresh region has turret spots");
        foreach (Objective o in ai.Commander.All)
            if (o.Running && o.Kind == ObjectiveKind.DevelopRegion && o.Region == r) o.State = ObjectiveState.Dropped; // not one it is developing
        MethodLibrary standard = ai.Commander.Methods;
        ai.Commander.Methods = new MethodLibrary(); // none for Develop region
        try
        {
            ai.Commander.ClearProposals();
            ai.Commander.Ambitions.Think(ai, ai.Commander);
            Assert.That(ai.Commander.Proposals.Any(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r), Is.False,
                "need alone doesn't propose it: no method could build what it wants");
        }
        finally { ai.Commander.Methods = standard; }
        ai.Commander.ClearProposals();
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Assert.That(ai.Commander.Proposals.Any(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Defences), Is.True);
    }

    [Test]
    public void EliminateProposesProducersOnlyAtTheRegionNearestItsEnemyWithinTheRatio()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Hold(ai, r);
        Own(world, BuildingType.Miner, c);
        float2 home = ai.State.Home;
        float2 away = math.normalizesafe((float2)c - home);
        float2 enemyNear = (float2)c + away * 20f;     // well inside ForwardRatio of home's distance
        Assert.That(RegionDevelopment.FrontRegion(ai, ai.Commander, enemyNear), Is.EqualTo(r));
        float2 enemyBehind = home - away * 60f;          // the region is farther from it than home is
        Assert.That(RegionDevelopment.FrontRegion(ai, ai.Commander, enemyBehind), Is.EqualTo(-1));
    }

    [Test]
    public void EliminateProposesAProducersDevelopRegionAtTheFrontRegionOnly()
    {
        // Final review T3: the proposal itself, with a believed enemy HQ beyond the region.
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Hold(ai, r);
        Own(world, BuildingType.Miner, c);
        float2 away = math.normalizesafe((float2)c - ai.State.Home);
        // Past the region's reach (an enemy building there would make it undevelopable), well within ForwardRatio.
        int2 hq = (int2)math.floor((float2)c + away * (RegionDevelopment.Reach(ai.View.Regions[r]) + 14f));
        world.AddBuilding(world.Enemy, BuildingType.Base, hq);
        world.SeeAll = true;
        world.Run(1.0); // the board believes the HQ
        Assume.That(RegionDevelopment.FrontRegion(ai, ai.Commander, (float2)hq + 0.5f), Is.EqualTo(r));
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        var producers = ai.Commander.Proposals.Where(o => o.Kind == ObjectiveKind.DevelopRegion && o.Upgrade == UpgradeKind.Producers).ToList();
        Assert.That(producers.Count, Is.EqualTo(1), "one Producers proposal");
        Assert.That(producers[0].Region, Is.EqualTo(r), "at the front region");
        Assert.That(producers[0].Ambition, Is.EqualTo(AmbitionKind.Eliminate));
    }

    [Test]
    public void TheReadoutsCarryDevelopAndBacklineCounts()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Hold(ai, r);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        Own(world, BuildingType.GunTurret, ai.View.Regions[r].Centre + new int2(4, 0));
        world.Run(4.0);
        var p = world.Brain.Part3();
        foreach (string k in new[] { "developStarted", "developEnded", "expansionLevelMean", "expansionTurrets", "expansionProducers", "expansionMines", "expansionJammers", "expansionRadars", "backlineOrders", "backlineGap", "backlineMade", "backlineLost" })
            Assert.That(p.ContainsKey(k), Is.True, k);
        Assert.That(p["expansionTurrets"], Is.EqualTo(1));
    }
}
