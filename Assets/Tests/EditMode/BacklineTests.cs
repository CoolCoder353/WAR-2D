using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>v0.21.4 §4: the backline's spot and orders.</summary>
public class BacklineTests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    [Test]
    public void WithAnEnemyTheSpotIsOnTheLineAtTheStandOff()
    {
        float2 front = new float2(50, 50), enemy = new float2(60, 50);
        float2 s = Backline.Spot(front, new float2(80, 50), true, enemy, 28.8f, 6f);
        Assert.That(s.x, Is.EqualTo(60f - 28.8f).Within(1e-3f));
        Assert.That(s.y, Is.EqualTo(50f).Within(1e-3f));
    }

    [Test]
    public void WithoutAnEnemyTheSpotTrailsTheFront()
    {
        float2 s = Backline.Spot(new float2(50, 50), new float2(50, 90), false, default, 28.8f, 6f);
        Assert.That(s.x, Is.EqualTo(50f).Within(1e-3f));
        Assert.That(s.y, Is.EqualTo(44f).Within(1e-3f));
    }

    private static (AiSandbox world, AiContext ai) Brain()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(3.0);
        return (world, world.Brain.Context);
    }

    [Test]
    public void OnlyTheConfiguredTypesAreBackline()
    {
        var (_, ai) = Brain();
        Assert.That(Backline.Is(ai, UnitType.Artillery), Is.True);
        Assert.That(Backline.Is(ai, UnitType.Tank), Is.False);
        ai.Config.Commander.Backline.Units.Remove(UnitType.Artillery);
        Assert.That(Backline.Is(ai, UnitType.Artillery), Is.False);
    }

    [Test]
    public void ACloseBacklineUnitIsMovedBackAndAFarOneAttackMovesUp()
    {
        var (world, ai) = Brain();
        float2 home = ai.State.Home;
        float2 front = home + new float2(40, 0);
        int near = world.AddUnit(world.Ai, UnitType.Sniper, front + new float2(4, 0));
        int tank = world.AddUnit(world.Ai, UnitType.Tank, front);
        world.AddUnit(world.Enemy, UnitType.Tank, front + new float2(8, 0));
        world.UpdateView(); // the Sniper's and the Tank's sight: the enemy Tank is seen (BuildView alone keeps the old fog)
        Assert.That(ai.View.OtherUnits.Count(u => u.OwnerId == world.Enemy), Is.GreaterThan(0), "the enemy Tank is in view");
        var group = new HashSet<int> { near, tank };
        world.Actions.Clear();
        int orders = Backline.Keep(ai, group, front, front + new float2(30, 0), 77);
        Assert.That(orders, Is.EqualTo(1));
        Assert.That(ai.State.BacklineOrders, Is.EqualTo(1));
        // The Sniper is 4 tiles past the front, the enemy 8: it is moved (not attack-moved) back.
        Assert.That(ai.State.BacklineGapCount, Is.GreaterThan(0));
        Assert.That(Backline.Keep(ai, group, front, front + new float2(30, 0), 77), Is.EqualTo(0), "not again within Seconds");
    }

    [Test]
    public void TrackCountsBacklineUnitsMadeAndLost()
    {
        var (world, ai) = Brain();
        int a = world.AddUnit(world.Ai, UnitType.Artillery, ai.State.Home + new float2(6, 0));
        world.AddUnit(world.Ai, UnitType.Tank, ai.State.Home + new float2(7, 0));
        world.BuildView();
        Backline.Track(ai);
        Assert.That(ai.State.BacklineMade, Is.EqualTo(1));
        world.Units.RemoveAll(u => u.Id == a);
        world.BuildView();
        Backline.Track(ai);
        Assert.That(ai.State.BacklineLost, Is.EqualTo(1));
    }

    [Test]
    public void AMarchLeavesItsBacklineOutOfItsOrdersAndCount()
    {
        var (world, ai) = Brain();
        float2 home = ai.State.Home;
        int tank = world.AddUnit(world.Ai, UnitType.Tank, home + new float2(6, 0));
        int art = world.AddUnit(world.Ai, UnitType.Artillery, home + new float2(7, 0));
        world.BuildView();
        var units = new HashSet<int> { tank, art };
        var skip = new HashSet<int>();
        Backline.Collect(ai, units, skip);
        Assert.That(skip, Is.EquivalentTo(new[] { art }));
        var march = new March();
        int2 to = (int2)math.floor(home) + new int2(60, 0);
        march.Begin(ai, units, home, to, OrderKind.AttackMove, 10f, AiPriority.High, 5, skip);
        float tankTime = 60f / ai.Game.Units[UnitType.Tank].MoveSpeed * ai.Config.Play.MarchSlack;
        Assert.That(march.Limit, Is.EqualTo(math.max(10f, tankTime)).Within(1f), "timed by the front (the Tank), not the Artillery");
    }

    [Test]
    public void AGroupOfOnlyBacklineUnitsHasNoBacklineAndMarchesAsTheFront()
    {
        var (world, ai) = Brain();
        float2 home = ai.State.Home;
        int a = world.AddUnit(world.Ai, UnitType.Artillery, home + new float2(6, 0));
        int b = world.AddUnit(world.Ai, UnitType.Artillery, home + new float2(7, 0));
        world.BuildView();
        var units = new HashSet<int> { a, b };
        var skip = new HashSet<int>();
        Backline.Collect(ai, units, skip);
        Assert.That(skip, Is.Empty);
        var march = new March();
        int2 to = (int2)math.floor(home) + new int2(60, 0);
        march.Begin(ai, units, home, to, OrderKind.AttackMove, 10f, AiPriority.High, 5, skip);
        float artTime = 60f / ai.Game.Units[UnitType.Artillery].MoveSpeed * ai.Config.Play.MarchSlack;
        Assert.That(march.Limit, Is.EqualTo(math.max(10f, artTime)).Within(1f), "timed by the Artillery");
    }
}
