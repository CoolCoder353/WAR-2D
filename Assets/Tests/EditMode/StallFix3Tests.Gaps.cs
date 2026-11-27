using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall fix 3, review minor 10: the test gaps. F1's Done-block exemption and its round robin once every site is
/// seen; F2's Probe and Radar exclusions for a guessed site; F6's NoMethod path to the region avoidance; F7's readouts'
/// values.
/// </summary>
public partial class StallFix3Tests
{
    // ---- F1: the Done-block exemption and the round robin ----

    /// <summary>
    /// The only start site its guess may pick (every other is an ally's home) is seen empty: its Know ends Done, and while
    /// their HQ is unknown the same Know is not held by the Done-block. It starts again (the round robin of a single site).
    /// </summary>
    [Test]
    public void AGuessedSitesKnowIsNotHeldByTheDoneBlockWhileTheirHqIsUnknown()
    {
        TeamBoard.Clear();
        try
        {
            var (world, ai) = Brain(AiStyle.Balanced, noSweep: true, reveal: false);
            float own = ai.Config.Play.BaseRadius;
            // Not the nearest site: the setup's first guess, whose Know ended (for want of a Scout) and rests.
            int2 only = world.Sites.Where(s => math.distance((float2)s, ai.State.Home) > own).OrderBy(s => math.distancesq((float2)s, ai.State.Home)).ElementAt(1);
            var posts = new List<TeamPost>();
            int id = 20;
            foreach (int2 s in world.Sites)
            {
                if (s.Equals(only) || math.distance((float2)s, ai.State.Home) <= own) continue;
                int mate = world.AddPlayer(id++, 0);
                TeamPost post = TeamBoard.PostOf(mate);
                post.Home = (float2)s;
                posts.Add(post);
            }
            world.AddBuilding(world.Ai, BuildingType.Barracks, (int2)math.floor(ai.State.Home) + new int2(8, -8)); // Know.Scout applies
            world.SeeAll = true; // the site is seen empty at once
            CommanderManager c = ai.Commander;
            bool OfSite(Objective o) => KnowMethod.GuessedSite(o) && o.At.Equals(only);
            double start = world.Time;
            while (world.Time - start < 20.0)
            {
                foreach (TeamPost p in posts) p.Time = ai.Now;
                world.Run(1.0);
            }
            Assert.That(c.Ambitions.SeekingHq, Is.True, "no HQ of theirs is known");
            Assert.That(c.All.Count(o => OfSite(o) && o.End == ObjectiveEnd.Done), Is.GreaterThanOrEqualTo(1), $"its Know ended Done (site {only}; knows: {string.Join("; ", c.All.Where(o => o.Kind == ObjectiveKind.Know).Select(o => $"{o.At} lane {o.Lane} {o.State} {o.End} {o.Plan?.Method.Name}"))}; proposals {string.Join("; ", c.Proposals.Select(o => o.ToString()))}; blocked {c.KnowBlocked})");
            Assert.That(c.All.Count(OfSite), Is.GreaterThanOrEqualTo(2), "and the same Know started again, not held by the Done-block");
        }
        finally { TeamBoard.Clear(); }
    }

    /// <summary>
    /// Once it has seen every start site, the guess is the one it saw longest ago: after a second look at that one, the
    /// guess moves to another.
    /// </summary>
    [Test]
    public void OnceEverySiteIsSeenTheGuessIsTheSiteSeenLongestAgo()
    {
        var (world, ai) = Brain(AiStyle.Balanced, noSweep: true, reveal: false);
        world.SeeAll = true;
        world.Run(1.0);
        world.SeeAll = false;
        world.Run(1.0);
        Assume.That(Enumerable.Range(0, world.Sites.Length).All(k => ai.Board.SiteSeenAt(k) > double.NegativeInfinity), "every site was seen");
        CommanderManager c = ai.Commander;
        c.Ambitions.Think(ai, c);
        Objective first = c.Proposals.FirstOrDefault(p => KnowMethod.GuessedSite(p));
        Assert.That(first, Is.Not.Null, "a Know of a guessed site is proposed");
        int2 a = first.At;
        int scout = world.AddUnit(world.Ai, UnitType.Scout, (float2)a + 0.5f);
        world.Run(1.0);
        world.Units.RemoveAll(u => u.Id == scout);
        int ia = System.Array.IndexOf(world.Sites, a);
        Assume.That(Enumerable.Range(0, world.Sites.Length).Where(k => k != ia).All(k => ai.Board.SiteSeenAt(k) < ai.Board.SiteSeenAt(ia)), "it was seen again last");
        c.Ambitions.Think(ai, c);
        Assert.That(c.Proposals.Any(p => KnowMethod.GuessedSite(p) && !p.At.Equals(a)), Is.True, "the guess moved on to a site seen longer ago");
    }

    // ---- F2: Probe and Radar for a guessed site ----

    /// <summary>A Probe never sees a whole clearing: it doesn't apply to a guessed site's Know, and does to a Know of a point.</summary>
    [Test]
    public void AProbeDoesNotApplyToAGuessedSitesKnow()
    {
        var (world, ai) = Brain(AiStyle.Balanced, noSweep: true, reveal: false);
        int2 site = NearSite(world, ai.State.Home);
        int index = System.Array.IndexOf(world.Sites, site);
        var guessed = new Objective { Id = 51, Kind = ObjectiveKind.Know, At = site, Lane = index, Owner = world.Enemy, State = ObjectiveState.Running, Started = ai.Now };
        var point = new Objective { Id = 52, Kind = ObjectiveKind.Know, At = site, Owner = world.Enemy, State = ObjectiveState.Running, Started = ai.Now };
        IMethod probe = Method(ai, ObjectiveKind.Know, "Know.Probe");
        Assert.That(probe.Applies(ai, guessed), Is.False, "not for a guessed site");
        Assert.That(probe.Applies(ai, point), Is.True, "for a Know of a point");
    }

    /// <summary>
    /// A Radar plot that sees a site's centre but not its whole clearing doesn't do for a guessed site's Know (it does for a
    /// Know of the point), and a plot that sees the whole clearing does.
    /// </summary>
    [Test]
    public void ARadarForAGuessedSiteMustSeeItsWholeClearing()
    {
        var (world, ai) = Brain(AiStyle.Balanced, noSweep: true, reveal: false);
        float sight = ai.State.BuildingOf(BuildingType.Radar).Sight;
        float clear = ai.View.HqClearRadius + 1f;
        List<int2> plots = ai.Layouts.All.SelectMany(l => l.Plots).Where(p => p.Kind == PlotKind.Intel && !p.Dropped && !ai.State.Placement.IsUsed(p.Anchor)).Select(p => p.Anchor).ToList();
        Assume.That(plots.Count, Is.GreaterThan(0), "a free intel plot");
        float2 home = ai.State.Home;
        int2 plot = plots[0];
        float2 dir = math.normalizesafe((float2)plot - home, new float2(1f, 0f));
        float Nearest(int2 t) => plots.Min(p => math.distance((float2)p, (float2)t));
        int2 within = (int2)math.round((float2)plot + dir * (sight - clear - 2f)), edge = (int2)math.round((float2)plot + dir * (sight - 3f));
        Assume.That(Nearest(edge), Is.GreaterThan(sight - clear), "the far point sees no clearing from any plot");
        Objective Know(int2 at, int lane) => new Objective { Id = 53, Kind = ObjectiveKind.Know, At = at, Lane = lane, Owner = world.Enemy, State = ObjectiveState.Running, Started = ai.Now };
        IMethod radar = Method(ai, ObjectiveKind.Know, "Know.Radar");
        Assert.That(radar.Applies(ai, Know(edge, 0)), Is.False, "a guessed site at the edge of its sight: the clearing isn't all in sight");
        Assert.That(radar.Applies(ai, Know(edge, -1)), Is.True, "a Know of that point: its sight reaches it");
        Assert.That(radar.Applies(ai, Know(within, 0)), Is.True, "a guessed site whose whole clearing it sees");
    }

    // ---- F6 and F7: a Take region that ends NoMethod, what broke it, and the readouts ----

    /// <summary>
    /// An enemy building seen in the region it claims breaks the Take region's "region free"; with no other method it ends
    /// NoMethod, and the region scores 0 for <c>AvoidSeconds</c>. The readout counts the break by its assumption.
    /// </summary>
    [Test]
    public void ATakeRegionEndingNoMethodIsAvoidedAndItsBreakIsCounted()
    {
        var (world, c, region) = ClaimRig();
        AiContext ai = world.Brain.Context;
        Assume.That(RegionScore.Of(ai, region), Is.GreaterThan(0f));
        world.AddBuilding(world.Enemy, BuildingType.Barracks, (int2)world.Regions[region].Centre);
        world.SeeAll = true;
        Objective o = c.All.First(x => x.Kind == ObjectiveKind.TakeRegion && x.Running);
        double start = world.Time;
        while (o.Running && world.Time - start < 30.0) world.Run(0.5);
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.NoMethod), "its only method broke");
        Assert.That(c.TakeRegionBreaks.TryGetValue("region free", out int n) ? n : 0, Is.EqualTo(1), "the break, by its assumption");
        var breaks = (Dictionary<string, int>)Part3(world)["takeRegionBreaks"];
        Assert.That(breaks["region free"], Is.EqualTo(1), "and in the readout");
        Assert.That(ai.State.AvoidRegions.ContainsKey(region), Is.True, "the region is avoided");
        world.Buildings.RemoveAll(b => b.OwnerId == world.Enemy);
        world.Run(1.0);
        Assert.That(RegionScore.Of(ai, region), Is.EqualTo(0f), "for AvoidSeconds, with the region free again");
    }

    /// <summary>F7: the readouts' values follow their counts: Recall holds and seconds, failed claims and claimed Builders lost.</summary>
    [Test]
    public void TheStallReadoutsCountRecallHoldsClaimFailuresAndClaimDeaths()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        ForceCommander forces = world.Brain.Manager<ForceCommander>();
        forces.Track(new ForceGroup { Id = 9701, Kind = ForceKind.Main, TakenBy = 9702 });
        world.Run(3.0);
        Dictionary<string, object> p = Part3(world);
        Assert.That(System.Convert.ToInt32(p["recallHolds"]), Is.EqualTo(1), "one force taken over by a Recall");
        Assert.That(System.Convert.ToDouble(p["recallSeconds"]), Is.InRange(2.0, 3.5), "held about three seconds");

        int builder = world.AddUnit(world.Ai, UnitType.Builder, ai.State.Home + new float2(3f, 0f));
        world.Run(1.0);
        ai.State.ClaimedBuilders[builder] = 424243;
        world.Units.RemoveAll(u => u.Id == builder);
        world.Run(1.0);
        Assert.That(System.Convert.ToInt32(Part3(world)["claimDeaths"]), Is.EqualTo(1), "a claimed Builder died");
    }

    /// <summary>F7: a claim that fails in time is counted in the readout.</summary>
    [Test]
    public void AClaimThatFailsInTimeIsCountedInTheReadout()
    {
        var (world, c, _) = ClaimRig();
        float2 home = (float2)world.Sites[0] + new float2(4f, 0f);
        Step claim = null;
        double start = world.Time;
        while (world.Time - start < 400.0 && (claim == null || claim.Fails == 0))
        {
            for (int i = 0; i < world.Units.Count; i++)
                if (world.Units[i].Type == UnitType.Builder) { AiUnit u = world.Units[i]; u.Position = home; world.Units[i] = u; }
            world.Run(1.0);
            claim ??= c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.TakeRegion)?.Plan?.Steps.FirstOrDefault(s => s.Kind == StepKind.ClaimBuilders);
        }
        Assume.That(claim?.Fails ?? 0, Is.GreaterThanOrEqualTo(1), "the claim failed");
        Assert.That(System.Convert.ToInt32(Part3(world)["claimFailures"]), Is.EqualTo(claim.Fails), "each failure counted");
    }
}
