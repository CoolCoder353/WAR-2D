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

    /// <summary>A playing AI with only the Builder manager (it places its HQ, v0.21.3), and open, explored ground.</summary>
    private static AiSandbox BuilderOnly(out int2 home)
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new BuilderManager());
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
        // Every time it is sent, it walks a little and then its order ends where it stands (a route that stops short), far
        // from the blueprint: each leg is short enough that UnreachableTries + 1 of them stay well short of its 24 tiles.
        int tries = ai.Config.Planner.UnreachableTries;
        double leg = math.clamp(math.floor(16.0 / ((tries + 1) * world.Game.Units[UnitType.Builder].MoveSpeed) / 0.25) * 0.25, 0.5, 1.5);
        double until = world.Time + (ai.Config.Play.AssignSeconds + 4.0) * (tries + 1);
        double orderedAt = double.NaN;
        while (world.Time < until && !Cancelled(world, id))
        {
            world.Run(0.25);
            bool ordered = world.Units.First(u => u.Id == builder).HasOrder;
            if (!ordered) { orderedAt = double.NaN; continue; }
            if (double.IsNaN(orderedAt)) orderedAt = world.Time;
            if (world.Time - orderedAt >= leg) { world.Stop(builder); orderedAt = double.NaN; }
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
    public void EveryLaneGetsItsTurretPlotsOffItsWallLine()
    {
        // v0.21.3 fix wave: the wall lines are drawn before the plots, so no turret plot lands on a line tile (a turret there
        // left the line a tile short for good) and no lane loses a turret plot to its line. Two homes: the one the AI picks,
        // and the first site, whose lane 0 line crosses where its turret plot used to be.
        AiSandbox picked = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        var first = new AiSandbox(256, 5);
        first.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new BuilderManager());
        first.AddBuilding(first.Ai, BuildingType.Base, first.Sites[0]);
        first.State = GameState.Playing;
        first.RevealAll();
        first.Run(5.0);
        int lines = 0;
        foreach (AiSandbox world in new[] { picked, first })
        {
            BaseLayout home = world.Brain.Context.Layouts.Home;
            Assert.That(home, Is.Not.Null, "drawn in its first thinks");
            for (int lane = 0; lane < home.LaneDirs.Count; lane++)
            {
                var plots = home.Plots.Where(p => p.Kind == PlotKind.Defence && p.Lane == lane && !p.Dropped).ToList();
                Assert.That(plots.Count, Is.EqualTo(2), $"lane {lane} at {home.Centre} has its two turret plots");
                WallLine line = lane < home.Walls.Count ? home.Walls[lane] : null;
                if (line == null) continue;
                lines++;
                foreach (Plot p in plots)
                foreach (int2 t in Footprint.Tiles(p.Anchor, p.Size))
                    Assert.That(line.Tiles.Contains(t) || line.Gate.Contains(t), Is.False, $"lane {lane}'s turret plot at {p.Anchor} is off its wall line (tile {t})");
            }
            foreach (Plot p in home.Plots)
            foreach (WallLine line in home.Walls.Where(w => w != null))
            foreach (int2 t in Footprint.Tiles(p.Anchor, p.Size))
                Assert.That(line.Tiles.Contains(t) || line.Gate.Contains(t), Is.False, $"{p.Kind} plot at {p.Anchor} is off every wall line (tile {t})");
        }
        Assert.That(lines, Is.GreaterThan(0), "some lane has a wall line to check against");
    }

    /// <summary>
    /// A believed enemy force on the home region's top lane, a little way out (Hard sees all of it): Survive proposes Hold lane
    /// there, whose turrets (and wall, for a walling style) the Builder executor places. Nothing else makes a Turtle turtle now
    /// (v0.21.3: the timeline that built a style's defences unasked is gone). The sandbox's enemy never moves or fights.
    /// </summary>
    private static ThreatAxes.Axis ThreatenTheTopLane(AiSandbox world)
    {
        world.Run(31.0); // a replan: the axes from what it predicts
        AiState state = world.Brain.Context.State;
        int home = state.RegionAt(state.Home);
        ThreatAxes.Axis axis = world.Brain.Board.Axes.Axes.First(a => a.Region == home);
        float2 at = axis.Spot + axis.Dir * 12f;
        for (int i = 0; i < 10; i++) world.AddUnit(world.Enemy, UnitType.Heavy, at + new float2(i % 4, i / 4));
        world.RevealAll();
        return axis;
    }

    /// <summary>Runs five seconds at a time to <paramref name="seconds"/>, the enemy kept in sight and the bank kept up (not a bottomless one).</summary>
    private static void RunKeepingWatch(AiSandbox world, double seconds)
    {
        for (double t = 0; t < seconds; t += 5.0)
        {
            world.Resources = math.max(world.Resources, 3000f);
            world.RevealAll();
            world.Run(5.0);
        }
    }

    [Test]
    public void NothingButMinersIsPlacedOnACorridor()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Turtle);
        ThreatenTheTopLane(world);
        RunKeepingWatch(world, 480.0);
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

    /// <remarks>Ten sandbox minutes of a Hard brain, which thinks every tick at Speed 5: a few minutes of wall time.</remarks>
    [Test, Timeout(900000)]
    public void TurretsStandWithinReachOfWhatTheyDefend()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Turtle);
        ((IAiBrainDebug)world.Brain).DebugEnabled = true;
        ThreatenTheTopLane(world);
        RunKeepingWatch(world, 600.0);
        AiConfig ai = world.Brain.Context.Config;
        float reach = ai.Layout.DefenceReach + ai.Play.DefenceSpread + 4f;
        var own = world.Buildings.Where(b => b.OwnerId == world.Ai && b.Type != BuildingType.GunTurret && b.Type != BuildingType.Mine).ToList();
        var turrets = world.Buildings.Where(b => b.OwnerId == world.Ai && b.Type == BuildingType.GunTurret).ToList();
        Assert.That(turrets, Is.Not.Empty, "a threatened lane gets turrets");
        BaseLayout home = world.Brain.Context.Layouts.Home;
        foreach (AiBuilding t in turrets)
        {
            var log = new System.Collections.Generic.List<AiLogLine>();
            ((IAiBrainDebug)world.Brain).ReadLog(0, AiLogKind.Place, 400, log);
            Assert.That(own.Min(b => math.distance((float2)b.Anchor, (float2)t.Anchor)), Is.LessThanOrEqualTo(reach),
                $"turret at {t.Anchor} guards something: nearest {own.Min(b => math.distance((float2)b.Anchor, (float2)t.Anchor)):0.0}, home {home?.Centre}, exits {string.Join(" ", home?.Exits ?? new System.Collections.Generic.List<int2>())}, " +
                $"spots {string.Join(" ", world.Brain.Context.State.DefenceSpots)}, defence plots {string.Join(" ", home?.Plots.Where(p => p.Kind == PlotKind.Defence).Select(p => p.Anchor + "/" + p.Lane) ?? new string[0])}, " +
                $"placed {string.Join(" | ", log.Where(l => l.Text.StartsWith("GunTurret")).Select(l => $"{l.Time:0} {l.Tile} {l.Text}"))}");
        }
    }

    // ---------- phase 2: the opening (§5, §6; v0.21.3: the opening Army of the Eliminate ambition) ----------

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

    [Test]
    public void AnExpansionsLaneIsTheWayTheEnemyComesInNotItsBearing()
    {
        // Region 0 (the expansion) joins region 1 to its north and region 2 to its east; the enemy's region 3 lies east,
        // but its only way in is through region 1. The bearing (east) would face whatever is there; the lane is north.
        var view = new TeamView();
        view.Regions = new[]
        {
            new AiRegion { Centre = new int2(50, 50), Radius = 10 },
            new AiRegion { Centre = new int2(50, 80), Radius = 10 },
            new AiRegion { Centre = new int2(80, 50), Radius = 10 },
            new AiRegion { Centre = new int2(100, 60), Radius = 10 },
        };
        view.Lanes = new[] { new AiLane { A = 0, B = 1 }, new AiLane { A = 0, B = 2 }, new AiLane { A = 1, B = 3 } };
        int lane = Layouts.EntryLane(view, 3, 0);
        Assert.That(lane, Is.EqualTo(0), "the shortest way from region 3 comes in from region 1");
        Assert.That(math.dot(Layouts.LaneDir(view, 0, lane), new float2(0f, 1f)), Is.GreaterThan(0.99f), "the lane points north");
        Assert.That(Layouts.EntryLane(view, 2, 0), Is.EqualTo(1));
        Assert.That(Layouts.EntryLane(view, 0, 0), Is.EqualTo(-1), "no lane from a region into itself");
        view.Lanes = new[] { new AiLane { A = 0, B = 1 } };
        Assert.That(Layouts.EntryLane(view, 3, 0), Is.EqualTo(-1), "no way joins them");
    }

    [Test]
    public void ARedrawnLayoutKeepsItsPlotsTheBuildingGapFromWhatStands()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        AiContext ai = world.Brain.Context;
        BaseLayout home = ai.Layouts.Home;
        Plot plot = home.Plots.First(p => p.Kind == PlotKind.Production && !ai.State.Placement.IsUsed(p.Anchor));
        // A Radar standing right against the plot's side, as a searched placement or a stale plot could leave it.
        int2 radar = world.Size(BuildingType.Radar);
        int2 start = Footprint.Start(plot.Anchor, plot.Size) + new int2(plot.Size.x, 0);
        world.AddBuilding(world.Ai, BuildingType.Radar, start + radar / 2);
        world.Run(1.0);
        int gap = ai.Config.Play.BuildingGap;
        Assert.That(ai.State.Placement.GapFree(plot.Anchor, plot.Size, gap), Is.False, "the old plot now has a building in its gap");
        BaseLayout redrawn = BaseLayout.Draw(ai, home.Region, home.Centre, home.Radius, true, home.LaneDirs);
        foreach (Plot p in redrawn.Plots.Where(p => p.Kind != PlotKind.Defence))
            Assert.That(ai.State.Placement.GapFree(p.Anchor, p.Size, gap), Is.True, $"{p.Kind} plot at {p.Anchor} keeps the gap from what stands");
    }
}
