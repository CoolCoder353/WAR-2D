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
}
