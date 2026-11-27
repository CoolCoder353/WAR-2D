using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>v0.21.3 stall 3, F1: the base guess moves on from start sites seen empty, towards what it knows of the enemy.</summary>
public partial class StallFix3Tests
{
    // ---- F1: the base guess moves on ----

    /// <summary>
    /// With the enemy's HQ at the farthest site and nothing of theirs seen, the first Know looks at the nearest site and finds
    /// it empty; the next Know starts at another site (before, the same site was proposed again under the same key and the
    /// Done-block kept every Know from starting for the rest of the match).
    /// </summary>
    [Test]
    public void AfterAGuessedSiteIsSeenEmptyAnotherKnowStartsElsewhere()
    {
        var (world, ai) = Brain(AiStyle.Balanced, noSweep: true, reveal: false);
        int2 far = FarSite(world, ai);
        world.AddBuilding(world.Enemy, BuildingType.Base, far);
        world.Resources = 50000f;
        CommanderManager c = ai.Commander;
        Objective first = null;
        double doneAt = double.NaN, lastStart = double.NegativeInfinity;
        var sites = new HashSet<int2>();
        double start = world.Time;
        while (world.Time - start < 600.0)
        {
            world.Resources = math.max(world.Resources, 20000f);
            world.Run(1.0);
            foreach (Objective o in c.All)
            {
                if (o.Kind != ObjectiveKind.Know || o.Target != 0) continue;
                if (first == null) first = o;
                sites.Add(o.At);
                if (o.Started > lastStart) lastStart = o.Started;
                if (double.IsNaN(doneAt) && o.End == ObjectiveEnd.Done) doneAt = o.Ended;
            }
            if (!double.IsNaN(doneAt) && lastStart > doneAt) break;
        }
        Assert.That(first, Is.Not.Null, "a Know of their base started");
        Assert.That(doneAt, Is.Not.NaN, "a Know of their base ended Done (a site seen)");
        Assert.That(lastStart, Is.GreaterThan(doneAt), "another Know started after it");
        Assert.That(sites.Count, Is.GreaterThanOrEqualTo(2), "at another site");
    }

    /// <summary>
    /// With an enemy building seen beside a far start site (no HQ), the base guess is the site nearest what it knows of them,
    /// not the site nearest home.
    /// </summary>
    [Test]
    public void TheBaseGuessIsTheSiteNearestTheEnemysKnownBuildings()
    {
        var (world, ai) = Brain(AiStyle.Balanced, noSweep: true, reveal: false);
        int2 far = FarSite(world, ai);
        int2 near = NearSite(world, ai.State.Home);
        Assume.That(math.distance((float2)far, (float2)near), Is.GreaterThan(60f));
        int2 at = far + new int2(16, 0);
        if (at.x >= world.Width - 4) at = far - new int2(16, 0);
        world.AddBuilding(world.Enemy, BuildingType.Barracks, at);
        int scout = world.AddUnit(world.Ai, UnitType.Scout, (float2)at + 0.5f);
        world.Run(1.0);
        world.Units.RemoveAll(u => u.Id == scout);
        Assert.That(ai.Beliefs.Buildings.Count, Is.GreaterThan(0), "the Barracks is believed (a ghost)");
        world.Run(6.0);
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Objective know = ai.Commander.Proposals.FirstOrDefault(p => p.Kind == ObjectiveKind.Know && p.Target == 0);
        Assert.That(know, Is.Not.Null, "a Know of their base is proposed");
        Assert.That(know.At, Is.EqualTo(far), "at the site nearest the Barracks it saw");
    }
}
