using System.Collections.Generic;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall 3, F7 (and F6's): the bench readouts that tell these stalls apart: when it first believed an enemy HQ,
/// Know proposals held by the Done-block, Recall holds, what broke its Take regions, failed claims and claimed Builders lost.
/// </summary>
public partial class StallFix3Tests
{
    [Test]
    public void TheBrainsReadoutsSayWhenItFirstBelievedAnEnemyHqAndCountTheNewStalls()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        Dictionary<string, object> p = Part3(world);
        foreach (string key in new[] { "hqBelievedAt", "knowBlocked", "recallHolds", "recallSeconds", "takeRegionBreaks", "claimFailures", "claimDeaths" })
            Assert.That(p.ContainsKey(key), Is.True, $"part3 has {key}");
        Assert.That(System.Convert.ToDouble(p["hqBelievedAt"]), Is.EqualTo(-1.0), "no enemy HQ believed yet");
        int2 at = FarSite(world, ai);
        world.AddBuilding(world.Enemy, BuildingType.Base, at);
        world.SeeAll = true;
        world.Run(4.0);
        double seen = System.Convert.ToDouble(Part3(world)["hqBelievedAt"]);
        Assert.That(seen, Is.GreaterThanOrEqualTo(0.0), "the seconds of play when it first believed their HQ");
        Assert.That(seen, Is.LessThanOrEqualTo(ai.State.PlayingSeconds));
    }
}
