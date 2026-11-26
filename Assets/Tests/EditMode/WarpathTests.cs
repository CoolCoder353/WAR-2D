using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21 Warpath (spec 2026-11-22): the threat axes (§5). The breach plan (§4.1) and the walls it keeps (§4.2) are tested in
/// <c>MethodRunTests.cs</c> through the commander's Destroy base Siege and Hold lane Wall plans (v0.21.3).
/// </summary>
public class WarpathTests
{
    [TearDown]
    public void TearDown() => ConfigLoader.ResetForTests();

    private static AiSandbox Playing(AiDifficulty difficulty, AiStyle style)
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(difficulty, style);
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "the HQ is placed while HQs are placed");
        world.State = GameState.Playing;
        world.ThinkNow();
        return world;
    }

    private static AiBuilding HqOf(AiSandbox world, int owner) => world.Buildings.First(b => b.OwnerId == owner && b.Type == BuildingType.Base);

    // ---------- §5: threat axes ----------

    [Category("Slow")]
    [Test]
    public void ALaneItWasAttackedThroughBecomesItsTopAxis()
    {
        AiSandbox world = Playing(AiDifficulty.Hard, AiStyle.Balanced);
        world.RevealAll();
        world.Run(31.0); // a replan: axes from what it predicts
        ThreatAxes axes = world.Brain.Board.Axes;
        AiState state = world.Brain.Context.State;
        int home = state.RegionAt(state.Home);
        var mine = axes.Axes.Where(a => a.Region == home).ToList();
        Assert.That(mine.Count, Is.GreaterThanOrEqualTo(2), "its start region has lanes out");
        ThreatAxes.Axis quiet = mine.OrderBy(a => a.Score).First();
        AiBuilding hq = HqOf(world, world.Ai);
        float2 at = state.CentreOf(hq) + quiet.Dir * 9f;
        for (int i = 0; i < 6; i++) world.AddUnit(world.Enemy, UnitType.Tank, at + new float2(i % 3, i / 3));
        world.Run(2.0);
        world.Units.RemoveAll(u => u.OwnerId == world.Enemy);
        world.Run(31.0);
        ThreatAxes.Axis top = axes.Axes.First(a => a.Region == home);
        Assert.That(top.Lane, Is.EqualTo(quiet.Lane), $"the lane it was attacked through leads now ({string.Join(", ", axes.Axes.Select(a => $"{a.Lane}:{a.Score:F2}/{a.Observed:F1}"))})");
        Assert.That(math.distance(state.DefenceSpots[0], top.Spot), Is.LessThan(1f), "and its first defended spot is there");
    }
}
