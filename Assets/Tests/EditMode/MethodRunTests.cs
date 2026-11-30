using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 Task 5.6: every method whose steps all have executors runs to Done for real in <see cref="AiSandbox"/>. Each test
/// is a Hard brain with the commander and the executors its method needs (Builder: Place and ClaimBuilders; Production:
/// Produce; ForceCommander and Army: FormForce, Move, Attack; the commander runs WaitUntil itself), the method library
/// restricted to the one method under test (so it is the one chosen), and a fake ambition that proposes the objective until
/// it is done. The sandbox has no combat, no wall building and no walking round walls, so where the plan waits for the
/// world to change the test stands in for it, and says so: a building of theirs is removed when a unit of ours is beside
/// it (it fell), a wall blueprint becomes a wall (the Builders finished it). The plan-shape tests of
/// <c>MethodTests.cs</c> stay as they are.
/// </summary>
public partial class MethodTests
{
    // ---- the rig ----

    /// <summary>The executors a run has besides the commander (Forces brings the Army manager's Attack with it).</summary>
    [System.Flags]
    private enum Execs { None = 0, Builder = 1, Production = 2, Forces = 4 }

    private sealed class Rig
    {
        public readonly AiSandbox World = new AiSandbox(256, 5);
        public readonly CommanderManager C = new CommanderManager();
        public BuilderManager Builder;
        public ProductionManager Production;
        public ForceCommander Forces;
        public ArmyManager Army;
        /// <summary>The brain's context (as of its latest think).</summary>
        public AiContext Ai => World.Brain.Context;
        /// <summary>Its HQ's tile, the first start site.</summary>
        public int2 HomeTile => World.Sites[0];
        public float2 Home => (float2)World.Sites[0];
    }

    /// <summary>
    /// A playing Hard brain (Speed 1, Mistakes 0) with the commander and the given executors, only the given methods, an HQ,
    /// <paramref name="builders"/> Builders, 5000 money and a map it sees all of. No ambition proposes anything yet.
    /// </summary>
    private static Rig Rigged(Execs execs, int builders, params IMethod[] methods)
    {
        var r = new Rig();
        var managers = new List<IAiManager> { r.C };
        if (execs.HasFlag(Execs.Builder)) managers.Add(r.Builder = new BuilderManager());
        if (execs.HasFlag(Execs.Production)) managers.Add(r.Production = new ProductionManager());
        if (execs.HasFlag(Execs.Forces)) { managers.Add(r.Forces = new ForceCommander()); managers.Add(r.Army = new ArmyManager()); }
        // OpeningDone is set for every brain now (after OpenSeconds of play, or its first producer and Miners): from then on its
        // buildings' upkeep is held to BuildingUpkeepShare of its income, and a rig with no Miners has none, so a run past 180 s
        // would refuse every building with upkeep. These runs are about the plans, not that share: it is lifted here.
        r.World.Game.Ai.Policy.BuildingUpkeepShare = 1000f;
        r.World.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, managers.ToArray());
        r.World.Brain.SetDials(1f, 0f);
        var library = new MethodLibrary();
        foreach (IMethod m in methods) library.Add(m);
        r.C.Methods = library;
        r.C.Ambitions = new FakeAmbitions();
        r.World.AddBuilding(r.World.Ai, BuildingType.Base, r.HomeTile);
        for (int i = 0; i < builders; i++) r.World.AddUnit(r.World.Ai, UnitType.Builder, r.Home + new float2(4f + i, 0f));
        r.World.Resources = 5000f;
        r.World.State = GameState.Playing;
        r.World.RevealAll();
        r.World.SeeAll = true;
        return r;
    }

    private static void Tanks(Rig r, int n)
    {
        for (int i = 0; i < n; i++) r.World.AddUnit(r.World.Ai, UnitType.Tank, r.Home + new float2(-4 + i % 5, 4 + i / 5));
    }

    /// <summary>
    /// The fake ambition: proposes an objective of this kind each round until one has ended Done or its plan is complete (a
    /// Hold lane or a Defend stays running while proposed, so it is let go to end Done).
    /// </summary>
    private static void ProposeUntilDone(Rig r, ObjectiveKind kind, System.Action<AiContext, CommanderManager> propose)
    {
        r.C.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                if (cm.DoneByKind.GetValueOrDefault(kind) > 0) return;
                Objective o = cm.Find(kind);
                if (o != null && o.Plan != null && o.Plan.Complete) return;
                propose(ai, cm);
            },
        };
    }

    /// <summary>
    /// Sandbox time a Defend needs at most: its "attack beaten" wait keeps a force it no longer sees for the memory window
    /// (<c>EventMemorySeconds</c>), then wants <c>DefendClearSeconds</c> clear, with the default run's slack on top.
    /// </summary>
    private static double DefendRunSeconds(Rig r) =>
        math.max(300.0, r.Ai.Board.EventMemorySeconds + r.Ai.Config.Commander.DefendClearSeconds + 120.0);

    /// <summary>Runs the world a second at a time until an objective of the kind ended Done or <paramref name="seconds"/> of sandbox time passed; <paramref name="each"/> runs after every second.</summary>
    private static Objective RunToDone(Rig r, ObjectiveKind kind, System.Action each = null, double seconds = 300.0)
    {
        double start = r.World.Time;
        while (r.World.Time - start < seconds && r.C.DoneByKind.GetValueOrDefault(kind) == 0)
        {
            r.World.Run(1.0);
            each?.Invoke();
        }
        return r.C.All.FirstOrDefault(x => x.Kind == kind);
    }

    private static string StepsOf(Objective o) =>
        o == null ? "no objective" : o.Plan == null ? $"{o.State} {o.End}; no plan" : $"{o.State} {o.End}; " + string.Join(", ", o.Plan.Steps.Select(s => $"{s.Kind} {s.Text} {s.State} (fails {s.Fails})"));

    /// <summary>The objective ended Done by this method with every step done (the plan's steps listed in the message when not).</summary>
    private static void AssertRanDone(Objective o, ObjectiveKind kind, string method)
    {
        Assert.That(o, Is.Not.Null, $"the {kind} objective started");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Done), $"done within the run ({StepsOf(o)})");
        Assert.That(o.Plan.Method.Name, Is.EqualTo(method));
        Assert.That(o.Plan.Steps.All(s => s.Done), Is.True, StepsOf(o));
    }

    private static bool Stands(AiSandbox w, BuildingType type, float2 near, float within) =>
        w.Buildings.Any(b => b.OwnerId == w.Ai && b.Type == type && b.Progress >= 100 && math.distance((float2)b.Anchor, near) <= within);

    /// <summary>Stand-in for the Builders finishing walls (the sandbox only places blueprints): every wall blueprint becomes a wall of its side.</summary>
    private static void FinishWalls(AiSandbox w)
    {
        for (int i = 0; i < w.Tiles.Length; i++)
            if (w.Tiles[i] == (byte)TileType.WallBlueprint) w.SetTile(new int2(i % w.Width, i / w.Width), TileType.PlayerWall, w.Ai);
    }

    /// <summary>
    /// Stand-in for combat: a building of this owner falls once a fighting unit of ours is within <paramref name="reach"/> of
    /// its middle (the sandbox has no damage).
    /// </summary>
    private static void Raze(AiSandbox w, int owner, float reach = 4f)
    {
        for (int i = w.Buildings.Count - 1; i >= 0; i--)
        {
            AiBuilding b = w.Buildings[i];
            if (b.OwnerId != owner) continue;
            float2 middle = Footprint.VisualCenter(b.Anchor, w.Size(b.Type));
            foreach (AiUnit u in w.Units)
                if (u.OwnerId == w.Ai && u.Type != UnitType.Builder && math.distance(u.Position, middle) <= reach) { w.Buildings.RemoveAt(i); break; }
        }
    }

    /// <summary>Stand-in for combat: units of this owner die once a fighting unit of ours is within <paramref name="reach"/> of them.</summary>
    private static void Slay(AiSandbox w, int owner, float reach = 5f)
    {
        var ours = w.Units.Where(u => u.OwnerId == w.Ai && u.Type != UnitType.Builder).Select(u => u.Position).ToList();
        w.Units.RemoveAll(u => u.OwnerId == owner && ours.Any(p => math.distance(p, u.Position) <= reach));
    }

    /// <summary>The nearest start site at least <paramref name="min"/> tiles from home.</summary>
    private static int2 SiteBeyond(AiSandbox world, float2 home, float min) =>
        world.Sites.Where(s => math.distance((float2)s, home) >= min).OrderBy(s => math.distance((float2)s, home)).First();

    private static int2 ClampToMap(AiSandbox world, int2 t) => math.clamp(t, new int2(10, 10), new int2(world.Width - 10, world.Height - 10));

    // ---- Take region ----

    [Test]
    public void TakeRegionFullRunsToDoneWithTheRealBuilder()
    {
        // Claim the Builders, Miner, a turret on the lane plot, the lane's wall line (when the region's layout has one) and a Radar.
        Rig r = Rigged(Execs.Builder, 2, new TakeRegionFull());
        r.World.Run(4.0); // the home layout is drawn
        int region = NearestFreeRegion(r.Ai);
        ProposeUntilDone(r, ObjectiveKind.TakeRegion, (ai, cm) => cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, ai.View.Regions[region].Centre, region));
        Objective o = RunToDone(r, ObjectiveKind.TakeRegion, () => FinishWalls(r.World));

        AssertRanDone(o, ObjectiveKind.TakeRegion, "TakeRegion.Full");
        Assert.That(o.Plan.Steps[0].Kind, Is.EqualTo(StepKind.ClaimBuilders));
        AiRegion reg = r.World.Regions[region];
        float reach = reg.Radius + r.Ai.Config.Play.BaseRadius;
        Assert.That(Stands(r.World, BuildingType.Miner, (float2)reg.Centre, reg.Radius + 4f), Is.True, "a finished Miner in the region");
        Assert.That(Stands(r.World, BuildingType.GunTurret, (float2)reg.Centre, reach), Is.True, "a finished turret at the region");
        Assert.That(Stands(r.World, BuildingType.Radar, (float2)reg.Centre, reach), Is.True, "a finished Radar at the region");
        Assert.That(r.Ai.State.ClaimedBuilders.Count, Is.Zero, "its Builders are let go once the objective is done");
    }

    [Test]
    public void TakeRegionForwardRunsToDoneAndLeavesAProducerStanding()
    {
        // Full's steps and a producer at the region (the bank starts at 5000, over BankHigh, which Forward needs).
        Rig r = Rigged(Execs.Builder, 2, new TakeRegionForward());
        r.World.Run(4.0);
        Assert.That(r.Ai.View.Resources, Is.GreaterThan(r.Ai.Policy.BankHigh), "the bank is over BankHigh");
        int region = NearestFreeRegion(r.Ai);
        ProposeUntilDone(r, ObjectiveKind.TakeRegion, (ai, cm) => cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, ai.View.Regions[region].Centre, region));
        Objective o = RunToDone(r, ObjectiveKind.TakeRegion, () => FinishWalls(r.World));

        AssertRanDone(o, ObjectiveKind.TakeRegion, "TakeRegion.Forward");
        AiRegion reg = r.World.Regions[region];
        float reach = reg.Radius + r.Ai.Config.Play.BaseRadius;
        Assert.That(Stands(r.World, BuildingType.Miner, (float2)reg.Centre, reg.Radius + 4f), Is.True, "a finished Miner in the region");
        Step producer = o.Plan.Steps.Last(s => s.Kind == StepKind.Place);
        Assert.That(SpawnerRules.IsProducer(producer.Building), Is.True, "its last step places a producer");
        Assert.That(Stands(r.World, producer.Building, (float2)reg.Centre, reach), Is.True, $"a finished {producer.Building} at the region");
    }

    // ---- Hold lane ----

    [Test]
    public void HoldLaneTurretsRunsToDoneWithATurretOnEachFreePlot()
    {
        Rig r = Rigged(Execs.Builder, 4, new HoldLaneTurrets()); // a Builder for each turret: they build side by side (90 s each)
        r.World.Run(5.0); // the home layout is drawn
        var (spot, home) = HoldTop(r.Ai);
        int expected = home.Plots.Count(q => q.Kind == PlotKind.Defence && q.Lane == 0 && !q.Dropped && !r.Ai.State.Placement.IsUsed(q.Anchor));
        if (!home.Plots.Any(q => q.Kind == PlotKind.Defence && q.Lane == 0)) expected = 1;
        Assert.That(expected, Is.GreaterThan(0), "the lane has a free turret plot (or none at all: one turret at its spot)");
        ProposeUntilDone(r, ObjectiveKind.HoldLane, (ai, cm) => cm.Propose(ObjectiveKind.HoldLane, AmbitionKind.Survive, 1f, spot.At, spot.Region, 0));
        Objective o = RunToDone(r, ObjectiveKind.HoldLane);

        AssertRanDone(o, ObjectiveKind.HoldLane, "HoldLane.Turrets");
        Assert.That(o.Plan.Steps.Count, Is.EqualTo(expected), "one step per free plot");
        Assert.That(r.World.Count(r.World.Ai, BuildingType.GunTurret, completeOnly: true), Is.EqualTo(expected), "a finished turret for each");
    }

    /// <summary>
    /// The lane's wall line and a turret side by side, run to Done with the Builder executor: a lane whose wall line the map drew
    /// is used; else one is put on lane 0 directly (rock tiles on it made ground), as the shape test does.
    /// </summary>
    private static Objective RunHoldLaneWall(out Rig r, out WallLine line)
    {
        r = Rigged(Execs.Builder, 4, new HoldLaneWall());
        Rig rig = r;
        rig.World.Run(5.0);
        BaseLayout home = rig.Ai.Layouts.Home;
        int lane = home.Walls.FindIndex(w => w != null && w.Span <= rig.Ai.Config.Commander.MaxWallSpan);
        if (lane >= 0) line = home.Walls[lane];
        else
        {
            lane = 0;
            line = EnsureWall(home, 0, 8);
            foreach (int2 t in line.Tiles)
                if (!TileRules.IsFloor(rig.World.TileAt(t)) && !rig.World.IsUsed(t)) rig.World.SetTile(t, TileType.Ground);
            rig.World.Run(1.0);
        }
        int2 at = home.Centre + (int2)math.round(home.LaneDirs[lane] * 12f);
        int region = rig.Ai.State.RegionAt(rig.Ai.State.Home);
        IMethod wall = Method(rig.Ai, "HoldLane.Wall");
        Assert.That(wall.Applies(rig.Ai, new Objective { Kind = ObjectiveKind.HoldLane, Region = region, Lane = lane, At = at }), Is.True, "the lane has a wall line it may build");
        ProposeUntilDone(rig, ObjectiveKind.HoldLane, (ai, cm) => cm.Propose(ObjectiveKind.HoldLane, AmbitionKind.Survive, 1f, at, region, lane));
        return RunToDone(rig, ObjectiveKind.HoldLane, () => FinishWalls(rig.World));
    }

    [Test]
    public void HoldLaneWallRunsToDoneWithTheLinesWallsUp()
    {
        Objective o = RunHoldLaneWall(out Rig r, out WallLine line);

        AssertRanDone(o, ObjectiveKind.HoldLane, "HoldLane.Wall");
        Assert.That(o.Plan.Steps[0].IsWall, Is.True);
        Assert.That(line.Tiles.All(t => r.World.TileAt(t) == TileType.PlayerWall), Is.True, "every tile of the line is a wall");
        // The lane's turret plot (or its spot) is free in a fresh rig, so the plan always has its turret step (v0.21.3 5.6 review).
        Assert.That(o.Plan.Steps.Any(s => s.Kind == StepKind.Place && s.Building == BuildingType.GunTurret), Is.True, $"the plan has a turret step ({StepsOf(o)})");
        Assert.That(r.World.Count(r.World.Ai, BuildingType.GunTurret, completeOnly: true), Is.GreaterThanOrEqualTo(1), "and its turret stands");
    }

    [Test]
    public void AFinishedWallLinesDestroyedTileIsPutBackOnceSeen()
    {
        // v0.21.3 6.3: part 1's "a destroyed wall tile is put back", through the commander's wall (a finished line stays wanted
        // while its region is held: the Builder manager's KeepFinishedWalls).
        RunHoldLaneWall(out Rig r, out WallLine line);
        AiSandbox world = r.World;
        BuilderManager builder = r.Builder;
        int2 tile = line.Tiles[line.Tiles.Count / 2];
        Assert.That(world.TileAt(tile), Is.EqualTo(TileType.PlayerWall), "the line stands");
        world.Run(2.0);
        // A tile of it is destroyed.
        world.SetTile(tile, TileType.Ground);
        int before = world.Actions.Count;
        world.Resources = math.max(world.Resources, 3000f);
        // A line is placed again only once its last placement settled (ProposalWaitSeconds + AssignSeconds), then at a wall check.
        world.Run(world.Game.Ai.Brain.ProposalWaitSeconds + world.Game.Ai.Play.AssignSeconds + world.Game.Ai.Warpath.WallCheckSeconds + 2.0);
        Assert.That(world.Actions.Skip(before).Any(a => a.Kind == AiActionKind.PlaceWall && a.Tile.Equals(tile) && a.To.Equals(tile)), Is.True,
            $"it puts the tile back {tile} (lines {builder.WallsWanted}, missing {builder.WallTilesMissing}, rebuilt {builder.RebuiltWalls}, waiting {world.Brain.Budget.Pending}, walls placed since {string.Join(" ", world.Actions.Skip(before).Where(a => a.Kind == AiActionKind.PlaceWall).Select(a => $"{a.Tile}-{a.To}"))})");

        // 2026-11-24: a destroyed tile out of sight isn't placed (the server would refuse it); a Builder goes to look.
        world.SetTile(tile, TileType.PlayerWall, world.Ai);
        world.Run(2.0);
        world.SetTile(tile, TileType.Ground);
        world.Blind.Add(tile);
        int looks = builder.WallLooks;
        before = world.Actions.Count;
        world.Resources = math.max(world.Resources, 3000f);
        // Its Builders may all be busy: a look takes a busy one once the line waited WallBuilderWaitSeconds.
        world.Run(world.Game.Ai.Warpath.WallCheckSeconds + world.Game.Ai.Warpath.WallBuilderWaitSeconds + 2.0);
        Assert.That(world.Actions.Skip(before).Any(a => a.Kind == AiActionKind.PlaceWall && a.Tile.Equals(tile)), Is.False, "no wall on a tile it can't see");
        Assert.That(builder.WallTilesUnseen, Is.GreaterThan(0), "the unseen tile is counted");
        AiContext ai = r.Ai;
        Assert.That(builder.WallLooks > looks || builder.Lookers > 0 || ai.State.Builders.Any(i => ai.View.OwnUnits[i].HasOrder
            && math.distance((float2)ai.View.OwnUnits[i].OrderGoal, (float2)tile) < 12f), Is.True,
            $"a Builder goes to look (looks {builder.WallLooks} from {looks}, held {builder.Lookers}, unseen {builder.WallTilesUnseen}, idle {ai.State.IdleBuilders.Count} of {ai.State.Builders.Count})");
        // Seen again, it is put back.
        world.Blind.Remove(tile);
        before = world.Actions.Count;
        world.Run(world.Game.Ai.Brain.ProposalWaitSeconds + world.Game.Ai.Play.AssignSeconds + world.Game.Ai.Warpath.WallCheckSeconds + 2.0);
        Assert.That(world.Actions.Skip(before).Any(a => a.Kind == AiActionKind.PlaceWall && a.Tile.Equals(tile)), Is.True, "put back once seen");
    }

    [Test]
    public void HoldLaneGuardRunsToDoneWithAGuardForceAtTheDefencePoint()
    {
        Rig r = Rigged(Execs.Forces | Execs.Builder, 0, new HoldLaneGuard()); // the Builder manager draws the home layout (its lanes)
        Tanks(r, 8);
        r.World.Run(5.0);
        var (spot, _) = HoldTop(r.Ai);
        int2 post = r.Ai.Layouts.Home != null && r.Ai.Layouts.Home.DefencePoints.Count > 0 ? r.Ai.Layouts.Home.DefencePoints[0] : spot.At;
        bool there = false;
        ProposeUntilDone(r, ObjectiveKind.HoldLane, (ai, cm) => cm.Propose(ObjectiveKind.HoldLane, AmbitionKind.Survive, 1f, spot.At, spot.Region, 0));
        Objective o = RunToDone(r, ObjectiveKind.HoldLane, () =>
        {
            float2 p = (float2)post + 0.5f;
            there |= r.World.Units.Any(u => u.OwnerId == r.World.Ai && u.Type == UnitType.Tank && math.distance(u.Position, p) <= r.Ai.Config.Play.ArmyRadius);
        });

        AssertRanDone(o, ObjectiveKind.HoldLane, "HoldLane.Guard");
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Guard), Is.GreaterThanOrEqualTo(1), "a Guard force was formed");
        Assert.That(there, Is.True, "its Tanks reached the lane's defence point");
    }

    // ---- Army ----

    [Test]
    public void ArmyProduceRunsToDoneAndTheUnitsExist()
    {
        // One Produce step per type of the makeup, from the Barracks that stands.
        Rig r = Rigged(Execs.Production, 0, new ArmyProduce());
        r.World.AddBuilding(r.World.Ai, BuildingType.Barracks, r.HomeTile + new int2(9, 0));
        r.World.Run(2.0);
        float want = 4f * StrengthEstimate.Value(r.World.Game, UnitType.Tank);
        ProposeUntilDone(r, ObjectiveKind.Army, (ai, cm) => cm.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, 1f, (int2)math.floor(ai.State.Home), strength: want, by: ai.Now + 240));
        Objective o = RunToDone(r, ObjectiveKind.Army);

        AssertRanDone(o, ObjectiveKind.Army, "Army.Produce");
        foreach (Step s in o.Plan.Steps)
            Assert.That(r.World.Count(r.World.Ai, s.Unit), Is.GreaterThanOrEqualTo(s.Count), $"{s.Count} {s.Unit} exist");
        Assert.That(StrengthEstimate.Own(r.World.Game, r.Ai.View, float2.zero, 0f), Is.GreaterThanOrEqualTo(want * 0.99f), "the army is as strong as it was asked for");
    }

    [Test]
    public void ArmyExpandProductionRunsToDoneWithANewProducerAndItsUnits()
    {
        // No producer stands: Place one (built after a blueprint's time), then the units of the makeup it can make.
        Rig r = Rigged(Execs.Builder | Execs.Production, 2, new ArmyExpandProduction());
        r.World.Run(5.0);
        float want = 4f * StrengthEstimate.Value(r.World.Game, UnitType.Tank);
        ProposeUntilDone(r, ObjectiveKind.Army, (ai, cm) => cm.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, 1f, (int2)math.floor(ai.State.Home), strength: want, by: ai.Now + 240));
        Objective o = RunToDone(r, ObjectiveKind.Army);

        AssertRanDone(o, ObjectiveKind.Army, "Army.ExpandProduction");
        Step place = o.Plan.Steps[0];
        Assert.That(place.Kind, Is.EqualTo(StepKind.Place));
        Assert.That(r.World.Count(r.World.Ai, place.Building, completeOnly: true), Is.GreaterThanOrEqualTo(1), $"the new {place.Building} stands");
        foreach (Step s in o.Plan.Steps.Where(s => s.Kind == StepKind.Produce))
            Assert.That(r.World.Count(r.World.Ai, s.Unit), Is.GreaterThanOrEqualTo(s.Count), $"{s.Count} {s.Unit} exist");
    }

    // ---- Capability ----

    [Test]
    public void CapabilityTechRunsToDoneWithTheProducerAndItsFirstUnits()
    {
        Rig r = Rigged(Execs.Builder | Execs.Production, 2, new CapabilityTech());
        r.World.Run(5.0);
        UnitType unit = CapabilityTech.Breacher(r.Ai);
        Assert.That(unit, Is.Not.EqualTo(UnitType.None), "the game has a unit that breaches");
        BuildingType producer = ArmyMakeup.ProducerOf(unit);
        ProposeUntilDone(r, ObjectiveKind.Capability, (ai, cm) => cm.Propose(ObjectiveKind.Capability, AmbitionKind.Eliminate, 1f, (int2)math.floor(ai.State.Home), capability: CapabilityKind.Breach));
        Objective o = RunToDone(r, ObjectiveKind.Capability);

        AssertRanDone(o, ObjectiveKind.Capability, "Capability.Tech");
        Assert.That(r.World.Count(r.World.Ai, producer, completeOnly: true), Is.GreaterThanOrEqualTo(1), $"its {producer} stands");
        Assert.That(r.World.Count(r.World.Ai, unit), Is.GreaterThanOrEqualTo(r.Ai.Config.Commander.CapabilityFirstUnits), $"its first {unit}s exist");
        Assert.That(DestroyBaseMethod.BreachReady(r.Ai), Is.True, "the breach capability is ready");
    }

    // ---- Know ----

    [Test]
    public void KnowRadarRunsToDoneWhenTheRadarSeesTheArea()
    {
        // An area out of sight of home but within a Radar's sight of a free intel plot: the Radar goes up and the area is seen.
        Rig r = Rigged(Execs.Builder, 2, new KnowRadar());
        r.World.SeeAll = false;
        r.World.Run(5.0);
        AiContext ai = r.Ai;
        Plot intel = ai.Layouts.All.SelectMany(l => l.Plots).FirstOrDefault(p => p.Kind == PlotKind.Intel && !p.Dropped && !ai.State.Placement.IsUsed(p.Anchor));
        Assert.That(intel, Is.Not.Null, "a free intel plot on the home layout");
        float2 away = math.normalizesafe((float2)intel.Anchor - r.Home, new float2(1f, 0f));
        int2 at = ClampToMap(r.World, intel.Anchor + (int2)math.round(away * 15f));
        Assert.That(KnowRadar.PlotFor(ai, new Objective { At = at }, out _), Is.True, "the plot reaches the area");
        Assert.That(ai.Board.LastSeenAt(at), Is.EqualTo(double.NegativeInfinity), "the area is out of sight at the start");
        ProposeUntilDone(r, ObjectiveKind.Know, (a, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, at));
        Objective o = RunToDone(r, ObjectiveKind.Know);

        AssertRanDone(o, ObjectiveKind.Know, "Know.Radar");
        Assert.That(Stands(r.World, BuildingType.Radar, (float2)intel.Anchor, 30f), Is.True, "a finished Radar stands near the plot");
        Assert.That(r.Ai.Board.LastSeenAt(at), Is.GreaterThan(o.Started), "the area was seen after the objective started");
    }

    [Test]
    public void KnowProbeRunsToDoneWhenTheProbeHasSeenTheAreaAndComeHome()
    {
        Rig r = Rigged(Execs.Forces, 0, new KnowProbe());
        r.World.SeeAll = false;
        Tanks(r, 6);
        r.World.Run(3.0);
        AiContext ai = r.Ai;
        int2 at = SiteBeyond(r.World, r.Home, 40f);
        Assert.That(ai.Board.LastSeenAt(at), Is.EqualTo(double.NegativeInfinity), "the area is out of sight at the start");
        bool visited = false;
        ProposeUntilDone(r, ObjectiveKind.Know, (a, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, at));
        Objective o = RunToDone(r, ObjectiveKind.Know, () =>
            visited |= r.World.Units.Any(u => u.OwnerId == r.World.Ai && math.distance(u.Position, (float2)at + 0.5f) <= r.Ai.Config.Play.ArmyRadius)); // a march has arrived within ArmyRadius

        AssertRanDone(o, ObjectiveKind.Know, "Know.Probe");
        Assert.That(visited, Is.True, "a unit of the probe walked to the area");
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Probe), Is.GreaterThanOrEqualTo(1), "a Probe force was formed");
        Assert.That(r.Ai.Board.LastSeenAt(at), Is.GreaterThan(o.Started), "the area was seen after the objective started");
    }

    // ---- Strike ----

    [Test]
    public void StrikePostRunsToDoneAfterHoldingThePostForPostSeconds()
    {
        // FormForce (fast units), Move to the choke of the target's region, hold it PostSeconds; the Miner is not attacked.
        Rig r = Rigged(Execs.Forces, 0, new StrikePost());
        for (int i = 0, n = StrikeScouts(r.Ai); i < n; i++) r.World.AddUnit(r.World.Ai, UnitType.Scout, r.Home + new float2(6f + i, 6f));
        int2 site = r.World.Sites.Skip(1).OrderBy(x => math.distance((float2)x, r.Home)).First();
        int miner = r.World.AddBuilding(r.World.Enemy, BuildingType.Miner, site);
        r.World.Run(2.0);
        int2 choke = StrikePost.ChokeOf(r.Ai, site);
        bool reached = false;
        ProposeUntilDone(r, ObjectiveKind.Strike, (ai, cm) =>
        {
            if (ai.Beliefs.Knows(miner)) cm.Propose(ObjectiveKind.Strike, AmbitionKind.Eliminate, 1f, site, owner: r.World.Enemy, target: miner);
        });
        Objective o = RunToDone(r, ObjectiveKind.Strike, () =>
            reached |= r.World.Units.Any(u => u.OwnerId == r.World.Ai && math.distance(u.Position, (float2)choke + 0.5f) <= 6f));

        AssertRanDone(o, ObjectiveKind.Strike, "Strike.Post");
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Post), Is.GreaterThanOrEqualTo(1), "a Post force was formed");
        Assert.That(reached, Is.True, "its force reached the choke");
        Assert.That(r.Forces.PostsTaken, Is.InRange(1, r.Forces.Formed[ForceKind.Post]), "the force's arrival at its spot was counted once");
        Assert.That(r.World.Buildings.Any(b => b.Id == miner), Is.True, "a post only holds the ground: the Miner stands");
    }

    // ---- Destroy base ----

    /// <summary>
    /// A rig for the Destroy base methods: <paramref name="tanks"/> Tanks at home (a push waits for the style's AttackArmySize
    /// free units, review I3: twelve for Balanced), their HQ at the farthest site, believed, and a Tank of theirs seen there.
    /// </summary>
    private static (Rig r, int hq, int2 far) DestroyRig(Execs extra, int tanks, params IMethod[] methods)
    {
        Rig r = Rigged(Execs.Forces | extra, extra.HasFlag(Execs.Builder) ? 2 : 0, methods);
        Tanks(r, tanks);
        int2 far = r.World.Sites.OrderByDescending(s => math.distancesq((float2)s, r.Home)).First();
        int hq = r.World.AddBuilding(r.World.Enemy, BuildingType.Base, far);
        SeeTheirArmySmall(r, far);
        Assert.That(r.Ai.Beliefs.Knows(hq), Is.True, "the enemy HQ is believed");
        return (r, hq, far);
    }

    /// <summary>
    /// Stall 2 (G4): an army it has never seen counts as its own when an attack is sized, so a rig whose enemy has no army
    /// shows it one Tank (seen, then gone: the sighting and the model remember it) to size its attacks small (review I3: a
    /// Scout or Builders alone are no army seen).
    /// </summary>
    private static void SeeTheirArmySmall(Rig r, int2 far)
    {
        int scout = r.World.AddUnit(r.World.Enemy, UnitType.Tank, (float2)far + new float2(-3f, -3f));
        r.World.Run(3.0);
        r.World.Units.RemoveAll(u => u.Id == scout);
    }

    private static void ProposeDestroyBase(Rig r, int2 far, int hq, bool joint = false, float strength = 0f)
    {
        ProposeUntilDone(r, ObjectiveKind.DestroyBase, (ai, cm) =>
        {
            if (ai.Beliefs.Knows(hq))
                cm.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, 1f, far, ai.State.RegionAt((float2)far + 0.5f, 8f), owner: r.World.Enemy, target: hq, strength: strength, joint: joint);
        });
    }

    [Test]
    public void DestroyBaseTimingRunsToDoneAndTheirBaseIsGone()
    {
        // Form, gather, attack the HQ, then the rest of the base. Their buildings fall when a Tank of ours is beside them.
        var (r, hq, far) = DestroyRig(Execs.None, 12, new DestroyBaseTiming());
        r.World.AddBuilding(r.World.Enemy, BuildingType.Barracks, far + new int2(5, 0));
        ProposeDestroyBase(r, far, hq);
        Objective o = RunToDone(r, ObjectiveKind.DestroyBase, () => Raze(r.World, r.World.Enemy));

        AssertRanDone(o, ObjectiveKind.DestroyBase, "DestroyBase.Timing");
        Assert.That(r.World.Buildings.Any(b => b.OwnerId == r.World.Enemy), Is.False, "their HQ and Barracks are gone");
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Main), Is.GreaterThanOrEqualTo(1), "a Main force was formed");
        Assert.That(r.Army.Attacks, Is.GreaterThanOrEqualTo(2), "the Army executor ran the HQ attack and the rest of the base");
        Assert.That(o.Failed, Is.Empty, "no method given up");
    }

    [Test]
    public void DestroyBaseStarveRunsToDoneStrikingTheExpansionThenTheBase()
    {
        var (r, hq, far) = DestroyRig(Execs.None, 12, new DestroyBaseStarve());
        float baseR = r.Ai.Config.Play.BaseRadius;
        int2 away = r.World.Sites.Where(s => math.distance((float2)s, (float2)far) > baseR + 4f && math.distance((float2)s, r.Home) > baseR + 4f)
            .OrderBy(s => math.distance((float2)s, r.Home)).FirstOrDefault();
        Assert.That(away.Equals(default(int2)), Is.False, "a site away from both bases");
        int miner = r.World.AddBuilding(r.World.Enemy, BuildingType.Miner, away); // their expansion
        r.World.Run(3.0);
        ProposeDestroyBase(r, far, hq);
        Objective o = RunToDone(r, ObjectiveKind.DestroyBase, () => Raze(r.World, r.World.Enemy));

        AssertRanDone(o, ObjectiveKind.DestroyBase, "DestroyBase.Starve");
        Assert.That(r.World.Buildings.Any(b => b.OwnerId == r.World.Enemy), Is.False, "the expansion and their base are gone");
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Raid), Is.GreaterThanOrEqualTo(1), "a force was formed for the expansion");
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Main), Is.GreaterThanOrEqualTo(1), "then the main force");
        Assert.That(r.Ai.Beliefs.Knows(miner), Is.False);
        Assert.That(r.Army.Attacks, Is.GreaterThanOrEqualTo(1), "the Army executor ran an Attack");
    }

    [Test]
    public void DestroyBaseJointRunsToDoneOnceTheAlliedPushIsNear()
    {
        // The ally is a post on the team board (the situation is set directly: there is no second AI in the sandbox): it
        // pushes their HQ and arrives in 20 s, from the far side of the map; the joint plan gathers where it does.
        TeamBoard.Clear();
        try
        {
            var (r, hq, far) = DestroyRig(Execs.None, 12, new DestroyBaseJoint());
            int mate = r.World.AddPlayer(9, 0);
            r.World.SharesWithAi.Add(mate);
            r.World.Run(1.0);
            TeamPost post = TeamBoard.PostOf(mate);
            post.Time = r.Ai.Now;
            post.Home = (float2)r.World.Sites.Where(s => !s.Equals(far)).OrderByDescending(s => math.distance((float2)s, r.Home)).First();
            post.Pushing = true;
            post.PushOwner = r.World.Enemy;
            post.PushTarget = far;
            post.PushArrival = r.Ai.Now + 20;
            ProposeDestroyBase(r, far, hq, joint: true);
            Objective o = RunToDone(r, ObjectiveKind.DestroyBase, () =>
            {
                post.Time = r.Ai.Now; // the ally keeps posting
                Raze(r.World, r.World.Enemy);
            });

            AssertRanDone(o, ObjectiveKind.DestroyBase, "DestroyBase.Joint");
            Assert.That(r.World.Buildings.Any(b => b.OwnerId == r.World.Enemy), Is.False, "their HQ is gone");
            Assert.That(o.Plan.Steps.Any(s => s.Kind == StepKind.Move && s.At.Equals(DestroyBaseJoint.SharedGather(r.Ai, post))), Is.True, "it gathered where the ally does");
        }
        finally { TeamBoard.Clear(); }
    }

    /// <summary>
    /// Their HQ in a ring of walls (Chebyshev radius 5) 25 tiles from home along x, on ground carved round home (as the shape
    /// test does: the situation is built directly); the rig's own HQ of theirs at the far site is removed. <c>dir</c> is the
    /// x direction from home to it.
    /// </summary>
    private static (int target, int2 at, int dir) WalledHq(Rig r)
    {
        r.World.Buildings.RemoveAll(b => b.OwnerId == r.World.Enemy); // the rig's HQ at the far site: the siege has its own
        r.World.Run(2.0);
        int2 home = r.HomeTile;
        int dir = home.x < r.World.Width / 2 ? 1 : -1;
        for (int y = -40; y <= 40; y++)
            for (int x = -40; x <= 40; x++)
            {
                int2 t = home + new int2(x, y);
                if (t.x >= 8 && t.y >= 8 && t.x < r.World.Width - 8 && t.y < r.World.Height - 8 && !r.World.IsUsed(t)) r.World.SetTile(t, TileType.Ground);
            }
        int2 at = home + new int2(25 * dir, 0);
        int target = r.World.AddBuilding(r.World.Enemy, BuildingType.Base, at);
        r.World.Ring(at, 5, TileType.PlayerWall, r.World.Enemy);
        r.World.Run(3.0);
        return (target, at, dir);
    }

    /// <summary>
    /// Review R2-5: every wall tile of the ring that touches its side costs the same to break; the Siege plan breaches the one
    /// facing home (on the way from home to their HQ), and gathers on its side of the ring, where its units can walk from home
    /// without crossing a wall, not BreachStage short of an arbitrary tile (a far or side tile put that inside the ring).
    /// </summary>
    [Test]
    public void ASiegeBreachesTheWallFacingHomeAndGathersOnItsSide()
    {
        var (r, _, _) = DestroyRig(Execs.None, 12, new DestroyBaseSiege());
        var (target, at, dir) = WalledHq(r);
        var o = new Objective
        {
            Id = 9201, Kind = ObjectiveKind.DestroyBase, Ambition = AmbitionKind.Eliminate, Owner = r.World.Enemy, Target = target, At = at,
            Value = 1f, State = ObjectiveState.Running, Started = r.Ai.Now,
        };
        Assume.That(DestroyBaseMethod.Walled(r.Ai, o, null), Is.True, "walls all round their HQ");
        Plan p = new DestroyBaseSiege().Build(r.Ai, o);
        Step breach = p.Steps.Single(s => s.Kind == StepKind.Attack && s.Count > 0);
        Step gather = p.Steps.Single(s => s.Kind == StepKind.Move);
        Assert.That(breach.At.x, Is.EqualTo(at.x - 5 * dir), $"the wall tile facing home, not {breach.At} (their HQ at {at})");
        Assert.That(math.abs(breach.At.y - at.y), Is.LessThanOrEqualTo(1), $"on the way from home to their HQ, not {breach.At}");
        ReachMap reach = r.Ai.Reach;
        int side = reach.ComponentAt(reach.NearestFloor(r.HomeTile, 8));
        Assert.That(reach.ComponentAt(gather.At), Is.EqualTo(side), $"its gathering point {gather.At} is on its side of the ring");
        Assert.That(math.cmax(math.abs(gather.At - at)), Is.GreaterThan(5), $"outside the ring: {gather.At}");
        Assert.That(math.distance((float2)gather.At, (float2)breach.At), Is.LessThanOrEqualTo(r.Ai.Config.Reach.BreachStage + 2f), "BreachStage short of the wall");
    }

    [Test]
    public void DestroyBaseSiegeRunsToDoneThroughTheirWalls()
    {
        // Walls all round their HQ (ground carved round both bases, as the shape test does: the situation is built directly).
        // Siege waits for the Breach capability (Capability.Tech: a producer, then breaching units), gathers short of the wall
        // and attacks it. The sandbox has no digging: the ring of walls falls once a unit of ours is near it, and their HQ
        // once one is beside it.
        // A push of the rig's twelve Tanks (Balanced's AttackArmySize) and the Diggers production adds. The breach is the wall
        // tile facing home and the force gathers on its side of the ring (review R2-5), so it stands at the wall before it
        // goes in, even in this sandbox where units walk through walls.
        var (r, _, _) = DestroyRig(Execs.Builder | Execs.Production, 12, new DestroyBaseSiege(), new CapabilityTech());
        var (target, at, _) = WalledHq(r);
        var probe = new Objective { Kind = ObjectiveKind.DestroyBase, Owner = r.World.Enemy, Target = target, At = at };
        Assert.That(DestroyBaseMethod.Walled(r.Ai, probe, null), Is.True, "walls all round their HQ");
        Assert.That(DestroyBaseMethod.BreachReady(r.Ai), Is.False, "no breaching units yet");
        bool breached = false;
        double stoodSince = double.NaN, breachedAt = double.NaN; // when the force first stood at the wall (the breach stage), and the ring fell
        ProposeUntilDone(r, ObjectiveKind.DestroyBase, (ai, cm) =>
        {
            if (ai.Beliefs.Knows(target))
                cm.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, 1f, at, ai.State.RegionAt((float2)at + 0.5f, 8f), owner: r.World.Enemy, target: target);
        });
        Objective o = RunToDone(r, ObjectiveKind.DestroyBase, () =>
        {
            // The ring falls only once the force has stood at the wall for a few seconds (the Army executor's breach stage, "at the
            // wall"), so the Attack on the wall tiles is exercised, not skipped by the ring going when the force is first near.
            if (double.IsNaN(stoodSince) && r.Army.BreachStatus.Contains("at the wall")) stoodSince = r.World.Time;
            if (!breached && !double.IsNaN(stoodSince) && r.World.Time - stoodSince >= 4.0 && r.World.TileAt(at + new int2(5, 0)) == TileType.PlayerWall)
            {
                r.World.Ring(at, 5, TileType.Ground); // the breach: the ring falls
                breached = true;
                breachedAt = r.World.Time;
            }
            if (breached) Raze(r.World, r.World.Enemy);
        });

        AssertRanDone(o, ObjectiveKind.DestroyBase, "DestroyBase.Siege");
        Assert.That(breached, Is.True, "its force stood at the wall");
        Assert.That(r.Army.BreachesStarted, Is.GreaterThanOrEqualTo(1), "the Army executor planned a breach");
        Assert.That(r.Army.Attacks, Is.GreaterThanOrEqualTo(1), "and ran its Attacks");
        // Part 1's breach plan (a walled HQ: the wall first, then the HQ): attack-moves at the wall's tiles (one tile in or out of
        // the ring of radius 5) before it fell, and at the HQ after.
        int Chebyshev(int2 a, int2 b2) => math.cmax(math.abs(a - b2));
        var orders = r.World.Actions.Select((a, i) => (a, t: r.World.ActionTimes[i])).Where(x => x.a.Kind == AiActionKind.Order && x.a.Order == OrderKind.AttackMove).ToList();
        Assert.That(orders.Any(x => x.t <= breachedAt && Chebyshev(x.a.Tile, at) is 4 or 6), Is.True,
            $"it attack-moved to the wall before it fell (orders {string.Join(" ", orders.Select(x => $"{x.t:0}s@{x.a.Tile}"))})");
        // The sandbox lets units walk through walls, so the force may be inside the ring (the way open from where it stands) and
        // sent at the HQ before the stand-in breach: the order that matters is the wall first, then the HQ.
        // The HQ order must also wait until the force has stood at the wall (the Breach aim's stage), so a breach that ended early
        // while the walls stood would fail here.
        double firstAtWall = orders.Where(x => Chebyshev(x.a.Tile, at) is 4 or 6).Min(x => x.t);
        Assert.That(orders.Any(x => x.t > firstAtWall && x.t >= stoodSince && Chebyshev(x.a.Tile, at) <= 2), Is.True,
            $"and on to the HQ after the wall, once the force stood at it ({stoodSince:0} s)");
        Assert.That(r.World.Buildings.Any(b => b.Id == target), Is.False, "their HQ is gone");
        Assert.That(r.C.DoneByKind.GetValueOrDefault(ObjectiveKind.Capability), Is.GreaterThanOrEqualTo(1), "the Breach capability it waited for was made");
        Assert.That(o.Plan.Steps.Any(s => s.Kind == StepKind.Attack && s.Count > 0), Is.True, "it had an Attack on the wall tiles");
    }

    // ---- Defend ----

    [Test]
    public void DefendHoldRunsToDoneOnceTheAttackIsBeaten()
    {
        // The plan is only the "attack beaten" wait. Raiders stand in the base; they die at 10 s (the base's guard and turrets
        // fought them: the sandbox has no combat); the wait is Done DefendClearSeconds after the base is clear and unbelieved.
        Rig r = Rigged(Execs.None, 0, new DefendHold());
        r.World.Run(3.0);
        int2 spot = (int2)math.floor(r.Ai.State.Home) + new int2(6, 0);
        int region = r.Ai.State.RegionAt((float2)spot + 0.5f);
        for (int i = 0; i < 4; i++) r.World.AddUnit(r.World.Enemy, UnitType.Tank, (float2)spot + new float2(i % 2, i / 2));
        double start = r.World.Time;
        bool slain = false;
        ProposeUntilDone(r, ObjectiveKind.Defend, (ai, cm) => cm.Propose(ObjectiveKind.Defend, AmbitionKind.Survive, 100f, spot, region));
        Objective o = RunToDone(r, ObjectiveKind.Defend, () =>
        {
            if (!slain && r.World.Time - start >= 10.0)
            {
                Assert.That(r.C.DoneByKind.GetValueOrDefault(ObjectiveKind.Defend), Is.Zero, "not beaten while the raiders stand");
                r.World.Units.RemoveAll(u => u.OwnerId == r.World.Enemy);
                slain = true;
            }
        }, DefendRunSeconds(r));

        AssertRanDone(o, ObjectiveKind.Defend, "Defend.Hold");
        Assert.That(slain, Is.True);
        Assert.That(r.World.Time - start, Is.GreaterThanOrEqualTo(10.0 + r.Ai.Config.Commander.DefendClearSeconds), "beaten only DefendClearSeconds after the raiders were gone");
    }

    [Test]
    public void DefendRespondRunsToDoneWithAResponseThatClearsTheBase()
    {
        // FormForce, Move to the attack, Attack it, the beaten wait. The raiders die when a Tank of ours is beside them.
        Rig r = Rigged(Execs.Forces, 0, new DefendRespond());
        Tanks(r, 10);
        r.World.Run(3.0);
        int2 spot = (int2)math.floor(r.Ai.State.Home) + new int2(6, 0);
        int region = r.Ai.State.RegionAt((float2)spot + 0.5f);
        for (int i = 0; i < 3; i++) r.World.AddUnit(r.World.Enemy, UnitType.Tank, (float2)spot + new float2(i, 0));
        ProposeUntilDone(r, ObjectiveKind.Defend, (ai, cm) => cm.Propose(ObjectiveKind.Defend, AmbitionKind.Survive, 100f, spot, region));
        Objective o = RunToDone(r, ObjectiveKind.Defend, () => Slay(r.World, r.World.Enemy), DefendRunSeconds(r));

        AssertRanDone(o, ObjectiveKind.Defend, "Defend.Respond");
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Response), Is.GreaterThanOrEqualTo(1), "a Response force was formed");
        Assert.That(r.Army.Attacks, Is.GreaterThanOrEqualTo(1), "the Army executor ran its Attack");
        Assert.That(r.World.Units.Any(u => u.OwnerId == r.World.Enemy), Is.False, "the raiders are dead");
    }

    [Test]
    public void DefendRecallRunsToDoneWithTheMainForceBroughtHome()
    {
        // A Destroy base's Main force (all twelve Tanks: a push waits for AttackArmySize free units and takes its whole free
        // army, review I1 and I3) is on its way; raiders come into the base (twelve Tanks, after the force was formed: more
        // than the force at home could answer, so the Recall applies). Respond isn't in the library, and Recall applies only when a response can't be gathered (it can't: the
        // Tanks are all in the force). The Recall takes the force over, attacks the raiders (they die when a Tank is beside
        // them) and holds until the base is clear; the Destroy base waited meanwhile with no failure.
        Rig r = Rigged(Execs.Forces, 0, new DestroyBaseTiming(), new DefendRecall());
        Tanks(r, 12);
        int2 far = r.World.Sites.OrderByDescending(s => math.distancesq((float2)s, r.Home)).First();
        int hq = r.World.AddBuilding(r.World.Enemy, BuildingType.Base, far);
        SeeTheirArmySmall(r, far);
        Assert.That(r.Ai.Beliefs.Knows(hq), Is.True, "the enemy HQ is believed");
        // The raiders come in on the side away from their HQ, so the force that is leaving does not pass them.
        int2 spot = (int2)math.floor(r.Ai.State.Home) + new int2(far.x > r.HomeTile.x ? -6 : 6, 0);
        int region = r.Ai.State.RegionAt((float2)spot + 0.5f);
        float all = 11.5f * StrengthEstimate.Value(r.World.Game, UnitType.Tank); // more than eleven Tanks are worth: the force takes all twelve
        bool raided = false, taken = false;
        r.C.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                if (ai.Beliefs.Knows(hq))
                    cm.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, 1f, far, ai.State.RegionAt((float2)far + 0.5f, 8f), owner: r.World.Enemy, target: hq, strength: all);
                if (!raided || cm.DoneByKind.GetValueOrDefault(ObjectiveKind.Defend) > 0) return;
                Objective d = cm.Find(ObjectiveKind.Defend);
                if (d == null || d.Plan == null || !d.Plan.Complete) cm.Propose(ObjectiveKind.Defend, AmbitionKind.Survive, 100f, spot, region);
            },
        };
        Objective o = RunToDone(r, ObjectiveKind.Defend, () =>
        {
            Objective attack = r.C.Find(ObjectiveKind.DestroyBase);
            Step form = attack?.Plan?.Steps.FirstOrDefault(s => s.Kind == StepKind.FormForce);
            if (!raided && form != null && form.Done)
            {
                for (int i = 0; i < 12; i++) r.World.AddUnit(r.World.Enemy, UnitType.Tank, (float2)spot + new float2(i % 4, i / 4));
                raided = true;
            }
            Objective defend = r.C.Find(ObjectiveKind.Defend);
            ForceGroup f = form != null ? r.Forces.ById(form.Handle) : null;
            if (defend != null && f != null && f.TakenBy == defend.Id) taken = true;
            if (taken) Slay(r.World, r.World.Enemy); // only once the Recall has the force: the Main force leaving does not kill them
        }, DefendRunSeconds(r));

        AssertRanDone(o, ObjectiveKind.Defend, "Defend.Recall");
        Assert.That(taken, Is.True, "the Recall held the Destroy base's force");
        Objective destroy = r.C.All.First(x => x.Kind == ObjectiveKind.DestroyBase);
        Assert.That(destroy.Running, Is.True, "the Destroy base goes on");
        Assert.That(destroy.Plan.Steps.All(s => s.Fails == 0), Is.True, $"no failures while the force was held ({StepsOf(destroy)})");
    }
}
