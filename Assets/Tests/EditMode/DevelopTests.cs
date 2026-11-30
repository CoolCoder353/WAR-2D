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

    [Test]
    public void ARegionIsDevelopableOnceItHasAFinishedBuildingOfItsOwn()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Assert.That(RegionDevelopment.Developable(ai, r, ai.Commander), Is.False, "nothing of its own there");
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        Assert.That(RegionDevelopment.Developable(ai, r, ai.Commander), Is.True);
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
        Own(world, BuildingType.Miner, c);
        world.Run(4.0); // an ambition round and the Economy manager's held list
        Assert.That(ai.State.HeldExpansions.Contains(r), Is.True);
        Assert.That(ai.Commander.All.Any(o => o.Kind == ObjectiveKind.TakeRegion && o.Region == r), Is.False, "a held region isn't taken again");
        Assert.That(ai.Commander.Proposals.Any(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Intel), Is.True, "no Radar sees it");
        Assert.That(ai.Commander.Proposals.Any(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Restore), Is.True, "it has no turret");
    }

    [Test]
    public void SurviveProposesDefencesAndAStyleLeanScalesThem()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        world.Run(4.0);
        Objective d = ai.Commander.Proposals.FirstOrDefault(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Defences);
        Assert.That(d, Is.Not.Null);
        float before = d.Value;
        ai.Style.DevelopLean[0] = 2f;
        world.Run(4.0);
        Objective again = ai.Commander.Proposals.First(o => o.Kind == ObjectiveKind.DevelopRegion && o.Region == r && o.Upgrade == UpgradeKind.Defences);
        Assert.That(again.Value, Is.GreaterThan(before * 1.5f));
    }

    [Test]
    public void EliminateProposesProducersOnlyAtTheRegionNearestItsEnemyWithinTheRatio()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        int2 c = ai.View.Regions[r].Centre;
        Own(world, BuildingType.Miner, c);
        float2 home = ai.State.Home;
        float2 away = math.normalizesafe((float2)c - home);
        float2 enemyNear = (float2)c + away * 20f;     // well inside ForwardRatio of home's distance
        Assert.That(RegionDevelopment.FrontRegion(ai, ai.Commander, enemyNear), Is.EqualTo(r));
        float2 enemyBehind = home - away * 60f;          // the region is farther from it than home is
        Assert.That(RegionDevelopment.FrontRegion(ai, ai.Commander, enemyBehind), Is.EqualTo(-1));
    }

    [Test]
    public void TheReadoutsCarryDevelopAndBacklineCounts()
    {
        var (world, ai) = Brain();
        int r = NearestRegion(ai);
        Own(world, BuildingType.Miner, ai.View.Regions[r].Centre);
        Own(world, BuildingType.GunTurret, ai.View.Regions[r].Centre + new int2(4, 0));
        world.Run(4.0);
        var p = world.Brain.Part3();
        foreach (string k in new[] { "developStarted", "developEnded", "expansionLevelMean", "expansionTurrets", "expansionProducers", "expansionMines", "expansionJammers", "expansionRadars", "backlineOrders", "backlineGap", "backlineMade", "backlineLost" })
            Assert.That(p.ContainsKey(k), Is.True, k);
        Assert.That(p["expansionTurrets"], Is.EqualTo(1));
    }
}
