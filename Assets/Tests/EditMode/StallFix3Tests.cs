using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall 3 (stall-3-diagnosis.md): two big armies sat in Defend on 1024 maps because neither ever believed in the
/// other's HQ. F2 a start site counts as seen only when its whole clearing is in sight (the sweep and a guessed site's
/// Know); F1 the base guess moves on from sites seen empty, towards what it knows of the enemy, and a Know is not
/// Done-blocked while its enemy's HQ is unknown. The other fixes are in the partial files beside this one.
/// </summary>
public partial class StallFix3Tests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    private sealed class FakeAmbitions : Ambitions
    {
        public System.Action<AiContext, CommanderManager> Do;
        public override void Think(AiContext ai, CommanderManager c) => Do?.Invoke(ai, c);
    }

    /// <summary>A playing full brain of a style with its HQ placed and the home layout drawn (the opening sweep off when <paramref name="noSweep"/>).</summary>
    private static (AiSandbox world, AiContext ai) Brain(AiStyle style, bool noSweep = false, bool reveal = true)
    {
        var world = new AiSandbox(256, 5);
        if (noSweep) world.Game.Ai.Commander.OpeningScoutSeconds = 0f;
        world.MakeBrain(AiDifficulty.Hard, style);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "the HQ is placed");
        world.State = GameState.Playing;
        if (reveal) world.RevealAll();
        world.Run(3.0);
        return (world, world.Brain.Context);
    }

    private static int2 FarSite(AiSandbox world, AiContext ai)
    {
        int2 far = world.Sites[0];
        foreach (int2 s in world.Sites) if (math.distancesq((float2)s, ai.State.Home) > math.distancesq((float2)far, ai.State.Home)) far = s;
        return far;
    }

    /// <summary>The start site nearest <paramref name="home"/> that isn't its own (further than twice a clearing).</summary>
    private static int2 NearSite(AiSandbox world, float2 home)
    {
        float own = 2f * WAR2D.World.MapGenerator.HqClearRadius;
        return world.Sites.Where(s => math.distance((float2)s, home) >= own).OrderBy(s => math.distancesq((float2)s, home)).First();
    }

    private static void Units(AiSandbox world, int owner, UnitType type, int n, float2 at)
    {
        for (int i = 0; i < n; i++) world.AddUnit(owner, type, at + new float2(i % 5, i / 5));
    }

    private static IMethod Method(AiContext ai, ObjectiveKind kind, string name) => ai.Commander.Methods.For(kind).Single(m => m.Name == name);

    private static Objective DestroyBase(AiContext ai, int owner, int2 at, int target, int id = 9312) =>
        new Objective
        {
            Id = id, Kind = ObjectiveKind.DestroyBase, Ambition = AmbitionKind.Eliminate, Owner = owner, Target = target, At = at,
            Region = ai.State.RegionAt((float2)at + 0.5f, 8f), Value = 1f, State = ObjectiveState.Running, Started = ai.Now,
        };

    private static Dictionary<string, object> Part3(AiSandbox world) => (Dictionary<string, object>)world.Brain.Status()["part3"];

    // ---- F2: a site is seen when its whole clearing is ----

    /// <summary>
    /// A Scout 18 tiles short of the nearest start site sees the site's centre (its sight is 21) but not the far side of its
    /// clearing, where an HQ may stand 12 tiles from the centre. The sweep's route keeps that site (before, a site whose
    /// centre was ever explored was left out, and a stop counted once its centre cell was in sight), and the sweep finds the
    /// HQ standing on its far side.
    /// </summary>
    [Test]
    public void TheSweepKeepsASiteWhoseCentreItSawUntilItHasSeenTheWholeClearing()
    {
        var world = new AiSandbox(256, 5);
        var scouting = new ScoutingManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, scouting);
        world.Brain.SetDials(1f, 0f);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        float2 home = (float2)world.Sites[0] + 0.5f;
        int2 site = NearSite(world, home);
        float2 dir = math.normalize((float2)site - home);
        world.AddUnit(world.Ai, UnitType.Scout, (float2)site + 0.5f - dir * 18f);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, (int2)math.floor((float2)site + dir * 9f));
        world.State = GameState.Playing;
        world.ThinkNow();
        Assert.That(world.Brain.Context.View.FogAt((float2)site + 0.5f), Is.EqualTo(2), "the site's centre is in sight at the start");
        Assert.That(world.Brain.Context.Beliefs.Knows(hq), Is.False, "the HQ on the far side of the clearing is not");
        Assert.That(scouting.Route, Does.Contain(site), "the sweep keeps the site: its clearing hasn't been seen");
        world.Run(60.0);
        Assert.That(world.Brain.Context.Beliefs.Knows(hq), Is.True, "the sweep looked at the whole clearing and found the HQ");
    }

    /// <summary>
    /// A Know of a start site the base guess picked (no target, the site's index as its lane) is done only once the site's
    /// whole clearing has been seen: a Scout 18 tiles
    /// short of it, seeing its centre, walks on until it has (before, the Know ended Done at once with the HQ on the far side
    /// of the clearing unseen).
    /// </summary>
    [Test]
    public void AKnowOfAGuessedSiteIsDoneOnlyOnceItsWholeClearingIsSeen()
    {
        var world = new AiSandbox(256, 5);
        world.Game.Ai.Commander.OpeningScoutSeconds = 0f;
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, new ScoutingManager(), new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        var know = new MethodLibrary();
        know.Add(new KnowScout());
        c.Methods = know;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        float2 home = (float2)world.Sites[0] + 0.5f;
        int2 site = NearSite(world, home);
        float2 dir = math.normalize((float2)site - home);
        world.AddUnit(world.Ai, UnitType.Scout, (float2)site + 0.5f - dir * 18f);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, (int2)math.floor((float2)site + dir * 9f));
        world.State = GameState.Playing;
        int index = System.Array.IndexOf(world.Sites, site);
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, site, lane: index, owner: world.Enemy) };
        double start = world.Time;
        while (world.Time - start < 120.0 && c.Finished == 0) world.Run(0.5);
        Assert.That(c.Finished, Is.EqualTo(1), "the Know ended");
        Objective ended = c.All.Single(o => o.Kind == ObjectiveKind.Know);
        Assert.That(ended.End, Is.EqualTo(ObjectiveEnd.Done), "Done (review minor 10: by its sighting of the clearing, not dropped)");
        Assert.That(world.Brain.Context.Beliefs.Knows(hq), Is.True, "it was not done before the HQ on the far side of the clearing was seen");
    }
}
