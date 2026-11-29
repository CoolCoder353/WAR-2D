using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall 3, F6: a ClaimBuilders step whose Builders don't reach the region in time fails (and is repaired); a
/// claimed Builder whose order points elsewhere is sent again; a region dropped at its deadline or for want of a method
/// scores 0 for <c>AvoidSeconds</c>.
/// </summary>
public partial class StallFix3Tests
{
    /// <summary>The nearest region it may take (expandable, not its home's).</summary>
    private static int NearestFreeRegion(AiContext ai)
    {
        int home = ai.State.RegionAt(ai.State.Home), best = -1;
        float bestD = float.MaxValue;
        for (int i = 0; i < ai.View.Regions.Length; i++)
        {
            if (i == home || !ai.View.Regions[i].Expandable) continue;
            float d = math.distance((float2)ai.View.Regions[i].Centre, ai.State.Home);
            if (d < bestD) { bestD = d; best = i; }
        }
        Assume.That(best, Is.GreaterThanOrEqualTo(0), "the map has a region to take");
        return best;
    }

    /// <summary>The farthest region it may take (expandable, not its home's).</summary>
    private static int FarthestFreeRegion(AiContext ai)
    {
        int home = ai.State.RegionAt(ai.State.Home), best = -1;
        float bestD = -1f;
        for (int i = 0; i < ai.View.Regions.Length; i++)
        {
            if (i == home || !ai.View.Regions[i].Expandable) continue;
            float d = math.distance((float2)ai.View.Regions[i].Centre, ai.State.Home);
            if (d > bestD) { bestD = d; best = i; }
        }
        Assume.That(best, Is.GreaterThanOrEqualTo(0), "the map has a region to take");
        return best;
    }

    /// <summary>
    /// The commander and the real Builder executor, Take region Quick only, two Builders at home, proposing the farthest free
    /// region. With <paramref name="economy"/>, the Economy manager too (it counts claimed Builders that die and replaces lost ones).
    /// </summary>
    private static (AiSandbox world, CommanderManager c, int region) ClaimRig(bool economy = false)
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        if (economy) world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, new EconomyManager(), new BuilderManager());
        else world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, new BuilderManager());
        world.Brain.SetDials(1f, 0f);
        var quick = new MethodLibrary();
        quick.Add(new TakeRegionQuick());
        c.Methods = quick;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        for (int i = 0; i < 2; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)world.Sites[0] + new float2(4f + i, 0f));
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        int region = -1;
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                if (region < 0) region = FarthestFreeRegion(ai);
                cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, ai.View.Regions[region].Centre, region);
            },
        };
        world.Run(3.0);
        Assume.That(world.Brain.Context.State.ClaimedBuilders.Count, Is.EqualTo(2), "both Builders claimed");
        return (world, c, region);
    }

    /// <summary>
    /// The claimed Builders never get there (each second they are back home): the ClaimBuilders step fails once its walk ×
    /// <c>MarchSlack</c> + <c>ScoutStopSeconds</c> has passed, and the plan repairs it. Before, it ran until the commit cap.
    /// </summary>
    [Test]
    public void AClaimWhoseBuildersNeverArriveFailsInTime()
    {
        var (world, c, _) = ClaimRig();
        AiContext ai = world.Brain.Context;
        float2 home = (float2)world.Sites[0] + new float2(4f, 0f);
        Step claim = null;
        double start = world.Time;
        while (world.Time - start < 400.0)
        {
            for (int i = 0; i < world.Units.Count; i++)
                if (world.Units[i].Type == UnitType.Builder) { AiUnit u = world.Units[i]; u.Position = home; world.Units[i] = u; }
            world.Run(1.0);
            Objective o = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.TakeRegion);
            claim ??= o?.Plan?.Steps.FirstOrDefault(s => s.Kind == StepKind.ClaimBuilders);
            if (claim != null && claim.Fails > 0) break;
            if (o != null && !o.Running) break;
        }
        Assert.That(claim, Is.Not.Null, "the claim step ran");
        float budget = claim.Needs.Seconds * math.max(1f, ai.Config.Play.MarchSlack) + ai.Config.Play.ScoutStopSeconds;
        Objective tr = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.TakeRegion);
        Assert.That(claim.Fails, Is.GreaterThanOrEqualTo(1), $"the claim failed (after {world.Time - start:0} s, budget {budget:0}; claim {claim.State}, objective {tr?.State} {tr?.End}, claimed {ai.State.ClaimedBuilders.Count}, builders at {string.Join(" ", world.Units.Where(u => u.Type == UnitType.Builder).Select(u => $"{u.Position.x:0},{u.Position.y:0} order {u.HasOrder}"))})");
        Assert.That(world.Time - start, Is.LessThan(budget + 30.0), "within its walk's budget");
    }

    /// <summary>A claimed Builder given another order (it points away from the region) is sent to the claim again.</summary>
    [Test]
    public void AClaimedBuilderWhoseOrderPointsElsewhereIsSentAgain()
    {
        var (world, c, region) = ClaimRig();
        AiContext ai = world.Brain.Context;
        int id = ai.State.ClaimedBuilders.Keys.First();
        world.Stop(id);
        int i = world.Units.FindIndex(u => u.Id == id);
        AiUnit b = world.Units[i];
        b.HasOrder = true;
        b.OrderGoal = (float2)world.Sites[0] - new float2(10f, 10f);
        world.Units[i] = b;
        double from = world.Time;
        world.Run(ai.Config.Play.AssignSeconds + 2.0);
        AiRegion r = world.Regions[region];
        bool resent = false;
        for (int k = 0; k < world.Actions.Count; k++)
        {
            AiAction a = world.Actions[k];
            if (world.ActionTimes[k] < from || a.Kind != AiActionKind.Order || a.Order != OrderKind.Move || a.Ids == null || !a.Ids.Contains(id)) continue;
            if (math.distance((float2)a.Tile, (float2)r.Centre) <= r.Radius + ai.Config.Commander.ClaimMargin) resent = true;
        }
        Assert.That(resent, Is.True, $"a Move to the claim was ordered again (claim actions {string.Join("; ", world.Actions.Select((a, k) => (a, k)).Where(x => x.a.Kind == AiActionKind.Order && x.a.Ids != null && x.a.Ids.Contains(id)).Select(x => $"{world.ActionTimes[x.k]:0.0}s {x.a.Order} {x.a.Tile.x},{x.a.Tile.y}"))}; from {from:0.0}; claimed {ai.State.ClaimedBuilders.Count})");
    }

    /// <summary>A Take region dropped at its deadline scores 0 for <c>AvoidSeconds</c>, so it isn't taken up again at once.</summary>
    [Test]
    public void ARegionDroppedAtItsDeadlineScoresZeroForAvoidSeconds()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, new BuilderManager());
        world.Brain.SetDials(1f, 0f);
        var quick = new MethodLibrary();
        quick.Add(new TakeRegionQuick());
        c.Methods = quick;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        int r = -1;
        c.Ambitions = new FakeAmbitions
        {
            Do = (a, cm) =>
            {
                if (r < 0) r = NearestFreeRegion(a);
                cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, a.View.Regions[r].Centre, r);
            },
        };
        world.Run(4.0);
        AiContext ai = world.Brain.Context;
        Objective o = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.TakeRegion && x.Running);
        Assert.That(o, Is.Not.Null, "the Take region runs (no Builder to claim: not committed)");
        Assert.That(RegionScore.Of(ai, r), Is.GreaterThan(0f));
        o.Deadline = world.Time - 1.0;
        world.Run(0.5);
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Deadline));
        Assert.That(RegionScore.Of(ai, r), Is.EqualTo(0f), "a region just dropped is avoided");
        world.Run(ai.Policy.AvoidSeconds + 2.0);
        Assert.That(RegionScore.Of(ai, r), Is.GreaterThan(0f), "and taken up again after AvoidSeconds");
    }

    /// <summary>
    /// Kills one Builder claimed for the claim (the objective's id negated) that hasn't reached its area yet, and stands a
    /// new one at home (the HQ replacing it); false when none is on its way.
    /// </summary>
    private static bool KillOneClaimed(AiSandbox world, AiContext ai, Objective o, AiRegion region)
    {
        int claim = -System.Math.Max(1, o.Id);
        float area = region.Radius + ai.Config.Commander.ClaimMargin;
        foreach (var c in ai.State.ClaimedBuilders)
        {
            if (c.Value != claim) continue;
            int i = world.Units.FindIndex(u => u.Id == c.Key);
            if (i < 0 || math.distance(world.Units[i].Position, (float2)region.Centre + 0.5f) <= area) continue;
            world.Units.RemoveAt(i);
            world.AddUnit(world.Ai, UnitType.Builder, (float2)world.Sites[0] + new float2(4f, 2f));
            return true;
        }
        return false;
    }

    /// <summary>
    /// v0.21.3 (owner's ruling): a claim whose Builders keep dying on the walk gives up. Its claimed Builders are killed one
    /// at a time on their way (the Economy manager counts each; a new one stands at home); once <c>ClaimLosses</c> died the
    /// ClaimBuilders step fails, sends no more Builders, lets its claim go, and the objective ends NoMethod (its only
    /// method's claim fails at every redo) with its region avoided for <c>AvoidSeconds</c>. Before, the claim ran on,
    /// claiming each replacement.
    /// </summary>
    [Test]
    public void AClaimThatLosesItsBuildersPastTheLimitFailsAndItsRegionIsAvoided()
    {
        var (world, c, region) = ClaimRig(economy: true);
        AiContext ai = world.Brain.Context;
        int limit = ai.Config.Commander.ClaimLosses;
        Assume.That(limit, Is.GreaterThanOrEqualTo(1));
        Assume.That(RegionScore.Of(ai, region), Is.GreaterThan(0f));
        AiRegion r = world.Regions[region];
        Objective o = c.All.First(x => x.Kind == ObjectiveKind.TakeRegion && x.Running);
        int claim = -System.Math.Max(1, o.Id);
        Step step = o.Plan.Steps.First(s => s.Kind == StepKind.ClaimBuilders);
        int killed = 0;
        double start = world.Time, lastKill = double.NegativeInfinity;
        while (o.Running && world.Time - start < 120.0)
        {
            if (killed < limit + 3 && world.Time - lastKill >= 3.0 && KillOneClaimed(world, ai, o, r)) { killed++; lastKill = world.Time; }
            world.Run(0.5);
        }
        ai.State.ClaimDeaths.TryGetValue(claim, out int dead);
        Assert.That(dead, Is.EqualTo(limit), $"the claim stopped claiming Builders once {limit} died (killed {killed}; step {step.State}, fails {step.Fails}; objective {o.State} {o.End})");
        Assert.That(o.Running, Is.False, $"the objective gave up (step {step.State}, fails {step.Fails}, given up {world.Brain.Manager<BuilderManager>().ClaimsGivenUp})");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.NoMethod), $"its only method's claim failed at every redo (ended {o.End} at {o.Ended - start:0} s; killed {killed}; dead {dead}; fails {step.Fails})");
        Assert.That(world.Brain.Manager<BuilderManager>().ClaimsGivenUp, Is.EqualTo(1));
        Assert.That(ai.State.ClaimedBuilders.ContainsValue(claim), Is.False, "its surviving Builders were let go");
        Assert.That(ai.State.AvoidRegions.ContainsKey(region), Is.True, "the region is avoided");
        world.Run(1.0);
        Assert.That(RegionScore.Of(ai, region), Is.EqualTo(0f), "so it isn't taken up again at once");
        Assert.That(c.All.Any(x => x.Kind == ObjectiveKind.TakeRegion && x.Running && x.Region == region), Is.False, "and no new objective walks back in");
    }

    /// <summary>
    /// v0.21.3: a claim that loses fewer than <c>ClaimLosses</c> of its Builders keeps going: the one killed on its way is
    /// replaced (a new one at home), that one is claimed, and the claim gets there.
    /// </summary>
    [Test]
    public void AClaimThatLosesFewerBuildersKeepsGoing()
    {
        var (world, c, region) = ClaimRig(economy: true);
        AiContext ai = world.Brain.Context;
        Assume.That(ai.Config.Commander.ClaimLosses, Is.GreaterThanOrEqualTo(2), "one loss is under the limit");
        AiRegion r = world.Regions[region];
        Objective o = c.All.First(x => x.Kind == ObjectiveKind.TakeRegion && x.Running);
        Step step = o.Plan.Steps.First(s => s.Kind == StepKind.ClaimBuilders);
        world.Run(2.0);
        Assert.That(KillOneClaimed(world, ai, o, r), Is.True, "a claimed Builder on its way is killed");
        double start = world.Time;
        while (o.Running && step.State != StepState.Done && world.Time - start < 300.0) world.Run(1.0);
        ai.State.ClaimDeaths.TryGetValue(-System.Math.Max(1, o.Id), out int dead);
        Assert.That(dead, Is.EqualTo(1));
        Assert.That(step.State, Is.EqualTo(StepState.Done), $"the claim got there (fails {step.Fails}; objective {o.State} {o.End}; {world.Time - start:0} s)");
        Assert.That(step.Fails, Is.EqualTo(0));
        Assert.That(world.Brain.Manager<BuilderManager>().ClaimsGivenUp, Is.EqualTo(0), "one loss doesn't give up");
        Assert.That(ai.State.AvoidRegions.ContainsKey(region), Is.False);
    }
}
