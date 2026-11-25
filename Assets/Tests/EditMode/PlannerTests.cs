using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>v0.21 part 2 (spec 2026-11-22-v0.21-planner): blueprints, the planner, layouts, defence.</summary>
public class PlannerTests
{
    [TearDown]
    public void TearDown() => ConfigLoader.ResetForTests();

    /// <summary>A playing AI with only the Opening (its HQ) and Builder managers, and open, explored ground.</summary>
    private static AiSandbox BuilderOnly(out int2 home)
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new OpeningManager(), new BuilderManager());
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "the HQ is placed");
        world.State = GameState.Playing;
        world.Resources = 0; // nothing else gets placed: the blueprints under test are the only ones
        world.RevealAll();
        home = (int2)math.floor(world.Brain.Context.State.Home);
        for (int y = -30; y <= 30; y++)
            for (int x = -30; x <= 30; x++)
            {
                int2 t = home + new int2(x, y);
                if (world.TileAt(t) != TileType.Border && !world.IsUsed(t)) world.SetTile(t, TileType.Ground);
            }
        world.ThinkNow();
        return world;
    }

    /// <summary>A blueprint of the AI's that never progresses on its own (the sandbox builds only what it placed itself).</summary>
    private static int FrozenBlueprint(AiSandbox world, BuildingType type, int2 anchor)
    {
        int id = world.AddBuilding(world.Ai, type, anchor);
        int i = world.Buildings.FindIndex(b => b.Id == id);
        AiBuilding b = world.Buildings[i];
        b.Progress = 0;
        b.Producing = UnitType.None;
        world.Buildings[i] = b;
        return id;
    }

    private static bool Cancelled(AiSandbox world, int id) =>
        world.Actions.Any(a => a.Kind == AiActionKind.CancelBuildings && a.Ids.Contains(id));

    private static int CancelsFor(AiSandbox world, AiCancelReason reason) =>
        world.Brain.Context.Cancels.TryGetValue(reason, out int n) ? n : 0;

    [Test]
    public void ABlueprintNoBuilderReachedIsNeverCancelled()
    {
        AiSandbox world = BuilderOnly(out int2 home);
        int id = FrozenBlueprint(world, BuildingType.GunTurret, home + new int2(10, 0));
        float limit = world.Brain.Context.Config.Play.StuckBlueprintSeconds;
        world.Run(limit * 3);
        Assert.That(Cancelled(world, id), Is.False, "no Builder ever got there: waiting is not stuck");
    }

    [Test]
    public void ABlueprintItsBuilderReachedButCantBuildIsCancelledAsStuck()
    {
        AiSandbox world = BuilderOnly(out int2 home);
        world.AddUnit(world.Ai, UnitType.Builder, (float2)home + new float2(4, 4));
        int id = FrozenBlueprint(world, BuildingType.GunTurret, home + new int2(10, 0));
        float limit = world.Brain.Context.Config.Play.StuckBlueprintSeconds;
        world.Run(limit * 0.5f);
        Assert.That(Cancelled(world, id), Is.False, "too soon");
        world.Run(limit + 10f);
        Assert.That(Cancelled(world, id), Is.True, "its Builder stood at it for the whole limit");
        Assert.That(CancelsFor(world, AiCancelReason.Stuck), Is.EqualTo(1));
    }

    [Test]
    public void ABlueprintItsBuildersKeepStoppingShortOfIsCancelledAsUnreachable()
    {
        AiSandbox world = BuilderOnly(out int2 home);
        int builder = world.AddUnit(world.Ai, UnitType.Builder, (float2)home + new float2(4, 4));
        int id = FrozenBlueprint(world, BuildingType.GunTurret, home + new int2(28, 0));
        AiContext ai = world.Brain.Context;
        ((IAiBrainDebug)world.Brain).DebugEnabled = true;
        // Every time it is sent, it walks for a second and a half and then its order ends where it stands (a route that
        // stops short), far from the blueprint.
        double until = world.Time + (ai.Config.Play.AssignSeconds + 4.0) * (ai.Config.Planner.UnreachableTries + 1);
        double orderedAt = double.NaN;
        while (world.Time < until && !Cancelled(world, id))
        {
            world.Run(0.25);
            bool ordered = world.Units.First(u => u.Id == builder).HasOrder;
            if (!ordered) { orderedAt = double.NaN; continue; }
            if (double.IsNaN(orderedAt)) orderedAt = world.Time;
            if (world.Time - orderedAt >= 1.5) { world.Stop(builder); orderedAt = double.NaN; }
        }
        var log = new System.Collections.Generic.List<AiLogLine>();
        ((IAiBrainDebug)world.Brain).ReadLog(0, null, 50, log);
        Assert.That(Cancelled(world, id), Is.True, string.Join("\n", log.Select(l => $"{l.Time:0.0} {l.Kind} {l.Text}")) + $"\nbuilder at {world.Units.First(u => u.Id == builder).Position}, blueprint at {home + new int2(25, 0)}");
        Assert.That(CancelsFor(world, AiCancelReason.Unreachable), Is.EqualTo(1));
        Assert.That(CancelsFor(world, AiCancelReason.Stuck), Is.Zero);
    }

    // ---------- phase 1: layouts (§7.1) ----------

    /// <summary>A playing AI on the generated map with everything revealed, after a few thinks (its home layout drawn).</summary>
    private static AiSandbox Laid(AiDifficulty difficulty, AiStyle style)
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(difficulty, style);
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "the HQ is placed");
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(3.0);
        return world;
    }

    [Test]
    public void TheHomeLayoutKeepsCorridorsToItsExitsAndPlotsOffThem()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        BaseLayout home = world.Brain.Context.Layouts.Home;
        Assert.That(home, Is.Not.Null, "drawn in its first thinks");
        Assert.That(home.Corridor, Is.Not.Empty);
        foreach (int2 exit in home.Exits) Assert.That(home.Corridor.Contains(exit), Is.True, $"a corridor reaches exit {exit}");
        Assert.That(home.Plots.Any(p => p.Kind == PlotKind.Production), Is.True, "production plots");
        Assert.That(home.Plots.Any(p => p.Kind == PlotKind.Defence), Is.True, "defence plots");
        foreach (Plot p in home.Plots) Assert.That(home.OnCorridor(p.Anchor, p.Size), Is.False, $"{p.Kind} plot at {p.Anchor} is off the corridors");
        float2 top = home.LaneDirs[0];
        foreach (Plot p in home.Plots.Where(p => p.Kind == PlotKind.Production))
            Assert.That(math.dot(Footprint.VisualCenter(p.Anchor, p.Size) - (float2)home.Centre, top), Is.LessThan(0.5f), "production stands behind the HQ, away from the top lane");
    }

    [Test]
    public void NothingButMinersIsPlacedOnACorridor()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Turtle);
        world.Run(480.0);
        Placement placement = world.Brain.Context.State.Placement;
        int checkedOnes = 0;
        foreach (AiBuilding b in world.Buildings.Where(b => b.OwnerId == world.Ai && b.Type != BuildingType.Miner && b.Type != BuildingType.Base))
        {
            checkedOnes++;
            foreach (int2 t in Footprint.Tiles(b.Anchor, world.Size(b.Type)))
                Assert.That(placement.IsCorridor(t), Is.False, $"{b.Type} at {b.Anchor} stands on a corridor tile {t}");
        }
        Assert.That(checkedOnes, Is.GreaterThan(3), "it built something to check");
    }

    [Test]
    public void TurretsStandWithinReachOfWhatTheyDefend()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Turtle);
        ((IAiBrainDebug)world.Brain).DebugEnabled = true;
        world.Run(600.0);
        AiConfig ai = world.Brain.Context.Config;
        float reach = ai.Layout.DefenceReach + ai.Play.DefenceSpread + 4f;
        var own = world.Buildings.Where(b => b.OwnerId == world.Ai && b.Type != BuildingType.GunTurret && b.Type != BuildingType.Mine).ToList();
        var turrets = world.Buildings.Where(b => b.OwnerId == world.Ai && b.Type == BuildingType.GunTurret).ToList();
        Assert.That(turrets, Is.Not.Empty, "a Turtle builds turrets");
        foreach (AiBuilding t in turrets)
        {
            BaseLayout home = world.Brain.Context.Layouts.Home;
            var log = new System.Collections.Generic.List<AiLogLine>();
            ((IAiBrainDebug)world.Brain).ReadLog(0, AiLogKind.Place, 400, log);
            Assert.That(own.Min(b => math.distance((float2)b.Anchor, (float2)t.Anchor)), Is.LessThanOrEqualTo(reach),
                $"turret at {t.Anchor} guards something: nearest {own.Min(b => math.distance((float2)b.Anchor, (float2)t.Anchor)):0.0}, home {home?.Centre}, exits {string.Join(" ", home?.Exits ?? new System.Collections.Generic.List<int2>())}, " +
                $"spots {string.Join(" ", world.Brain.Context.State.DefenceSpots)}, defence plots {string.Join(" ", home?.Plots.Where(p => p.Kind == PlotKind.Defence).Select(p => p.Anchor + "/" + p.Lane) ?? new string[0])}, " +
                $"placed {string.Join(" | ", log.Where(l => l.Text.StartsWith("GunTurret")).Select(l => $"{l.Time:0} {l.Tile} {l.Text}"))}");
        }
    }

    // ---------- phase 2: strategy and the timeline (§5, §6) ----------

    [Test]
    public void ARushExpectedStartsADefendGoalAtOnce()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        AiContext ai = world.Brain.Context;
        ai.State.OpeningDone = true;
        // The Strategy manager sets RushExpected from what it sees each think: set it before every think.
        bool defended = false;
        for (int i = 0; i < 40 && !defended; i++)
        {
            ai.State.RushExpected = true;
            ai.Goals.Think(ai);
            defended = ai.Goals.Has(GoalKind.Defend);
            world.Run(0.1);
        }
        Assert.That(defended, Is.True, "a rush expected is a Defend goal");
    }

    [Test]
    public void TheTimelinePlacesNoMoreThanItsBuildersCanStartAndNothingFarAway()
    {
        AiSandbox world = BuilderOnly(out int2 home);
        world.Resources = 100000;
        world.AddUnit(world.Ai, UnitType.Builder, (float2)home + new float2(3, 3));
        world.ThinkNow();
        AiContext ai = world.Brain.Context;
        AiState state = ai.State;
        state.Wants.Clear();
        state.BuildRequests.Clear();
        for (int k = 0; k < 4; k++)
            state.Want(WantCategory.Defence, BuildingType.GunTurret, home + new int2(6 + 3 * k, 0), 4f, 1f, AiKeys.Of(AiKeys.Place, (int)BuildingType.GunTurret, 700 + k));
        state.Want(WantCategory.Defence, BuildingType.GunTurret, home + new int2(0, 180), 4f, 1f, AiKeys.Of(AiKeys.Place, (int)BuildingType.GunTurret, 799));
        ai.Timeline.Plan(ai);
        int unstarted = state.Blueprints.Count(i => world.View.Buildings[i].Progress == 0) + state.Pending.Count;
        Assert.That(state.BuildRequests.Count, Is.LessThanOrEqualTo(System.Math.Max(0, state.Builders.Count - unstarted)), "no more new blueprints than Builders free to start them");
        Assert.That(state.BuildRequests.Any(r => r.Near.y >= home.y + 100), Is.False, "nothing its Builders can't reach soon");
        Assert.That(ai.Timeline.Items.Any(it => it.Waiting == "Builder"), Is.True, "the rest wait on a Builder");
    }

    [Test]
    public void EachStyleBuildsItsFirstProducerFirst()
    {
        foreach (AiStyle style in new[] { AiStyle.Rusher, AiStyle.Turtle })
        {
            AiSandbox world = Laid(AiDifficulty.Hard, style);
            BuildingType first = BuildingType.None;
            for (int k = 0; k < 360 && first == BuildingType.None; k++)
            {
                world.Run(1.0);
                foreach (AiAction a in world.Actions)
                    if (a.Kind == AiActionKind.PlaceBuilding && SpawnerRules.IsProducer((BuildingType)a.Value) && (BuildingType)a.Value != BuildingType.Base) { first = (BuildingType)a.Value; break; }
            }
            Assert.That(first, Is.EqualTo(world.Brain.Context.Style.FirstProducer), $"{style}'s first producer");
        }
    }

    // ---------- phase 3: expansion packages (§7.2) ----------

    [Test]
    public void AHeldExpansionWithAMinerWantsATurretOnItsLane()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        AiContext ai = world.Brain.Context;
        AiState state = ai.State;
        int r = System.Array.FindIndex(world.View.Regions, g => g.Kind == AiRegionKind.Expansion);
        Assume.That(r, Is.GreaterThanOrEqualTo(0), "the map has an expansion");
        int2 centre = world.View.Regions[r].Centre;
        world.AddBuilding(world.Ai, BuildingType.Miner, centre);
        world.ThinkNow();
        state.OpeningDone = true;
        state.HeldExpansions.Clear();
        state.HeldExpansions.Add(r);
        state.Wants.Clear();
        ExpansionPackages.Want(ai, world.Brain.Manager<BuilderManager>(), world.View, state);
        Assert.That(state.Wants.Any(w => w.Type == BuildingType.GunTurret && w.Category == WantCategory.Expansion), Is.True, "its turret is wanted once a Miner stands");
        world.AddBuilding(world.Ai, BuildingType.GunTurret, centre + new int2(3, 3));
        world.ThinkNow();
        state.OpeningDone = true;
        state.HeldExpansions.Clear();
        state.HeldExpansions.Add(r);
        state.Wants.Clear();
        ExpansionPackages.Want(ai, world.Brain.Manager<BuilderManager>(), world.View, state);
        Assert.That(state.Wants.Any(w => w.Type == BuildingType.GunTurret && w.Category == WantCategory.Expansion), Is.False, "one is enough");
    }

    // ---------- phase 4: alarms and responses (§8.3) ----------

    [Test]
    public void TwoAlarmsAwayFromHomeGetTwoResponsesAndASmallOneDoesNotTakeTheArmy()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        AiContext ai = world.Brain.Context;
        int2 home = (int2)math.floor(ai.State.Home);
        for (int y = -60; y <= 60; y++)
            for (int x = -60; x <= 60; x++)
            {
                int2 t = home + new int2(x, y);
                if (world.TileAt(t) != TileType.Border && !world.IsUsed(t)) world.SetTile(t, TileType.Ground);
            }
        int2 a = home + new int2(50, 0), b = home + new int2(-50, 0);
        world.AddBuilding(world.Ai, BuildingType.Radar, a);
        world.AddBuilding(world.Ai, BuildingType.Radar, b);
        for (int i = 0; i < 16; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)home + new float2(-6 + i % 8, -6 - i / 8));
        world.AddUnit(world.Enemy, UnitType.Scout, (float2)a + new float2(4, 0));
        world.AddUnit(world.Enemy, UnitType.Scout, (float2)b + new float2(-4, 0));
        world.Run(ai.Difficulty.ReactionSeconds + 3.0);
        AlarmManager alarms = world.Brain.Manager<AlarmManager>();
        Assert.That(alarms.Open.Count(x => !x.Home), Is.EqualTo(2), "an alarm at each");
        foreach (AlarmManager.Alarm x in alarms.Open.Where(x => !x.Home)) Assert.That(x.Responders, Is.Not.Empty, $"alarm {x.Id} answered");
        int sent = alarms.Open.Sum(x => x.Responders.Count);
        Assert.That(sent, Is.LessThan(16), "two Scouts don't take the whole army");
    }
}
