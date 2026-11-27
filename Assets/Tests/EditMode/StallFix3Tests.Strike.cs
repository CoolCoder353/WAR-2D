using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall 3, F5: a strike is sized against the enemy army seen near its target; Starve leaves out an expansion whose
/// army is bigger than its free army, and gives way to Timing when its strikes' marches outlast the commit cap.
/// </summary>
public partial class StallFix3Tests
{
    /// <summary>Two start sites away from both bases and from each other.</summary>
    private static int2[] AwaySites(AiSandbox world, AiContext ai, int2 enemyHq, int n)
    {
        float baseR = ai.Config.Play.BaseRadius;
        var picked = new System.Collections.Generic.List<int2>();
        foreach (int2 s in world.Sites.OrderBy(x => math.distancesq((float2)x, ai.State.Home)))
        {
            if (math.distance((float2)s, (float2)enemyHq) <= baseR + 8f || math.distance((float2)s, ai.State.Home) <= baseR + 8f) continue;
            if (picked.Any(p => math.distance((float2)p, (float2)s) < 60f)) continue;
            picked.Add(s);
            if (picked.Count == n) break;
        }
        Assume.That(picked.Count, Is.EqualTo(n), "enough sites away from both bases");
        return picked.ToArray();
    }

    /// <summary>
    /// Fifteen enemy Tanks stand by the Miner it would strike and forty more elsewhere: its sighting's centre is far from the
    /// Miner, so before, the strike was sized at a threat's worth (about four Tanks). Now it is sized at least as the army it
    /// saw near the target, by the attack advantage.
    /// </summary>
    [Test]
    public void AStrikeIsSizedAgainstTheEnemyArmySeenNearItsTarget()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 hqAt = FarSite(world, ai);
        world.AddBuilding(world.Enemy, BuildingType.Base, hqAt);
        int2[] away = AwaySites(world, ai, hqAt, 1);
        int miner = world.AddBuilding(world.Enemy, BuildingType.Miner, away[0]);
        Units(world, world.Enemy, UnitType.Tank, 15, (float2)away[0] + new float2(4f, 4f));
        Units(world, world.Enemy, UnitType.Tank, 40, (float2)hqAt + new float2(6f, 6f));
        world.SeeAll = true;
        world.Run(2.0);
        world.SeeAll = false;
        world.Run(1.0);
        var o = new Objective { Id = 41, Kind = ObjectiveKind.Strike, Ambition = AmbitionKind.Eliminate, At = away[0], Target = miner, Owner = world.Enemy, Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        Plan raid = Method(ai, ObjectiveKind.Strike, "Strike.Raid").Build(ai, o);
        float near = 15 * StrengthEstimate.Value(ai.Game, UnitType.Tank);
        Assert.That(raid.Steps[0].Needs.Strength, Is.GreaterThanOrEqualTo(near * ai.Policy.AttackAdvantage * 0.95f), "the fifteen Tanks it saw by the Miner, by the attack advantage");
    }

    /// <summary>Starve leaves out an expansion whose army seen there is bigger than its free army, and strikes the others.</summary>
    [Test]
    public void StarveLeavesOutAnExpansionDefendedBeyondItsFreeArmy()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 hqAt = FarSite(world, ai);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, hqAt);
        int2[] away = AwaySites(world, ai, hqAt, 2);
        world.AddBuilding(world.Enemy, BuildingType.Miner, away[0]);
        world.AddBuilding(world.Enemy, BuildingType.Miner, away[1]);
        Units(world, world.Enemy, UnitType.Tank, 40, (float2)away[0] + new float2(4f, 4f));
        Units(world, world.Ai, UnitType.Tank, 10, ai.State.Home + new float2(4f, 4f));
        world.SeeAll = true;
        world.Run(2.0);
        world.SeeAll = false;
        world.Run(1.0);
        Objective o = DestroyBase(ai, world.Enemy, hqAt, hq);
        Plan p = Method(ai, ObjectiveKind.DestroyBase, "DestroyBase.Starve").Build(ai, o);
        var strikes = p.Steps.Where(s => s.Kind == StepKind.Attack && s.Text.StartsWith("strike")).ToList();
        Assert.That(strikes.Any(s => math.distance((float2)s.At, (float2)away[1]) < 16f), Is.True, "the undefended expansion is struck");
        Assert.That(strikes.Any(s => math.distance((float2)s.At, (float2)away[0]) < 16f), Is.False, "the one its forty Tanks hold is left out");
    }

    /// <summary>
    /// Starve's strikes march out one after the other before the push: when those marches and the push's outlast
    /// <c>CommitMaxSeconds</c>, Timing weighs more and is tried first.
    /// </summary>
    [Test]
    public void StarveGivesWayToTimingWhenItsMarchesOutlastTheCommitCap()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 hqAt = FarSite(world, ai);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, hqAt);
        int2[] away = AwaySites(world, ai, hqAt, 2);
        world.AddBuilding(world.Enemy, BuildingType.Miner, away[0]);
        world.AddBuilding(world.Enemy, BuildingType.Miner, away[1]);
        Units(world, world.Ai, UnitType.Tank, 10, ai.State.Home + new float2(4f, 4f));
        world.SeeAll = true;
        world.Run(2.0);
        Objective o = DestroyBase(ai, world.Enemy, hqAt, hq);
        IMethod starve = Method(ai, ObjectiveKind.DestroyBase, "DestroyBase.Starve"), timing = Method(ai, ObjectiveKind.DestroyBase, "DestroyBase.Timing");
        Assume.That(starve.Weight(ai, o), Is.GreaterThan(timing.Weight(ai, o)), "all their Miners are out: Starve leads");
        ai.Config.Commander.CommitMaxSeconds = 5f;
        Assert.That(starve.Weight(ai, o), Is.LessThan(timing.Weight(ai, o)), "its marches outlast the cap: Timing first");
    }
}
