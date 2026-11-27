using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall fix 3, review fixes (review-stall3.md, Minor 1 to 7): what a clearing record is kept for, the enemy army
/// near a place counted per owner and kept until its whole cell is seen, Starve's weight from the expansions it strikes,
/// a claim's clock from when it holds its Builders, and housekeeping that prunes only stale entries.
/// </summary>
public partial class StallFix3Tests
{
    // ---- Minor 1: a clearing is a start site's record ----

    /// <summary>
    /// Review minor 1: a watched tile that is no start site has no clearing record (only a guessed site's Know reads one,
    /// and its tile is the site's); a start site's record is its whole clearing seen. Before, every watched tile in sight
    /// tested the fog over its whole clearing at every think.
    /// </summary>
    [Test]
    public void OnlyAStartSiteKeepsARecordOfItsWholeClearingSeen()
    {
        var (world, ai) = Brain(AiStyle.Balanced, noSweep: true, reveal: false);
        int2 site = NearSite(world, ai.State.Home);
        int2 tile = site + new int2(30, 0);
        if (tile.x >= world.Width - 20) tile = site - new int2(30, 0);
        Assume.That(world.Sites.All(s => math.distance((float2)s, (float2)tile) > 20f), "the tile is no start site");
        ai.Board.Watch(tile);
        ai.Board.Watch(site);
        world.SeeAll = true;
        world.Run(1.0);
        Assert.That(ai.Board.ClearSeenAt(site), Is.GreaterThan(double.NegativeInfinity), "the site's whole clearing was seen");
        Assert.That(ai.Board.LastSeenAt(tile), Is.GreaterThan(double.NegativeInfinity), "the tile was seen");
        Assert.That(ai.Board.ClearSeenAt(tile), Is.EqualTo(double.NegativeInfinity), "the tile is no site: no clearing record");
    }

    // ---- Minor 2 and 3: the army near a place is counted per owner ----

    /// <summary>
    /// Review minor 3: in a free-for-all, a third player's army standing by an enemy's expansion is not that enemy's
    /// defence: a strike on it (and Starve) counts only the target owner's units. Before, every enemy's units near it counted.
    /// </summary>
    [Test]
    public void AThirdPlayersArmyByAnExpansionIsNotItsOwnersDefence()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int third = world.AddPlayer(11, 2);
        int2 hqAt = FarSite(world, ai);
        world.AddBuilding(world.Enemy, BuildingType.Base, hqAt);
        int2[] away = AwaySites(world, ai, hqAt, 1);
        world.AddBuilding(world.Enemy, BuildingType.Miner, away[0]);
        Units(world, third, UnitType.Tank, 15, (float2)away[0] + new float2(4f, 4f));
        world.SeeAll = true;
        world.Run(2.0);
        world.SeeAll = false;
        world.Run(1.0);
        Assert.That(StrikeMethod.ArmyNear(ai, away[0], third), Is.GreaterThan(0f), "the third player's Tanks were seen there");
        Assert.That(StrikeMethod.ArmyNear(ai, away[0], world.Enemy), Is.EqualTo(0f), "and are not the expansion owner's");
    }

    // ---- Minor 4: a cell is forgotten only when it is all seen ----

    /// <summary>
    /// Review minor 4: an enemy army seen in a corner of a 16-tile cell is not forgotten when the cell's centre is in sight
    /// but its corner isn't. Before, the centre's fog cell in sight with no enemy wiped the cell.
    /// </summary>
    [Test]
    public void AnArmySeenInACellIsKeptWhileOnlyPartOfTheCellIsSeen()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 far = FarSite(world, ai);
        int2 corner = (int2)math.floor((float2)far / 16f) * 16;
        int2 at = corner + new int2(2, 2);
        Units(world, world.Enemy, UnitType.Tank, 6, (float2)at);
        world.SeeAll = true;
        world.Run(2.0);
        float2 q = (float2)at + 2f;
        float seen = ai.Board.EnemySeenNear(q, 6f, ai.Board.EventMemorySeconds);
        Assume.That(seen, Is.GreaterThan(0f), "the Tanks were seen");
        for (int y = -2; y <= 3; y++)
            for (int x = -2; x <= 5; x++)
                world.Blind.Add(at + new int2(x, y)); // their corner goes out of sight; the cell's centre stays in sight
        world.Run(1.0);
        Assume.That(world.Sees(corner + new int2(8, 8)), Is.True, "the cell's centre is in sight");
        Assert.That(ai.Board.EnemySeenNear(q, 6f, ai.Board.EventMemorySeconds), Is.EqualTo(seen), "the army seen there is kept");
    }

    // ---- Minor 5: Starve's weight counts the Miners it strikes ----

    /// <summary>
    /// Review minor 5: Starve's weight is the share of their Miners at the expansions it would strike. Three of their four
    /// Miners stand where an army bigger than its free army was seen, so that expansion is left out and the weight falls to
    /// a quarter. Before, it still counted the Miners it left out (Starve could lead with one small expansion to strike).
    /// </summary>
    [Test]
    public void StarvesWeightCountsOnlyTheMinersOfTheExpansionsItStrikes()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 hqAt = FarSite(world, ai);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, hqAt);
        int2[] away = AwaySites(world, ai, hqAt, 2);
        foreach (int2 d in new[] { new int2(0, 0), new int2(3, 0), new int2(0, 3) }) world.AddBuilding(world.Enemy, BuildingType.Miner, away[0] + d);
        world.AddBuilding(world.Enemy, BuildingType.Miner, away[1]);
        Units(world, world.Ai, UnitType.Tank, 10, ai.State.Home + new float2(4f, 4f));
        world.SeeAll = true;
        world.Run(2.0);
        Objective o = DestroyBase(ai, world.Enemy, hqAt, hq);
        IMethod starve = Method(ai, ObjectiveKind.DestroyBase, "DestroyBase.Starve");
        float all = starve.Weight(ai, o);
        Assume.That(all, Is.GreaterThan(0f), "every Miner of theirs is out: Starve weighs 2 × 4 / 4");
        Units(world, world.Enemy, UnitType.Tank, 40, (float2)away[0] + new float2(5f, 5f));
        world.Run(2.0);
        Assert.That(starve.Weight(ai, o), Is.EqualTo(all * 0.25f).Within(all * 0.01f), "only the expansion it strikes: 2 × 1 / 4");
    }
}
