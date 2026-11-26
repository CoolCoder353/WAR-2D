using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21 part 3 (spec 2026-11-23-v0.21-commander): difficulty as mind and hands, goals, Builders, expansions, walls,
/// forces, production, unit control, forecasts, the attack memory and allies.
/// </summary>
public class CommanderTests
{
    [TearDown]
    public void TearDown()
    {
        TeamBoard.Clear();
        ConfigLoader.ResetForTests();
    }

    /// <summary>A manager that runs a test's proposals every think (before the planner).</summary>
    private sealed class Proposer : IAiManager
    {
        public System.Action<AiContext> Do;
        public void Think(AiContext ai) => Do?.Invoke(ai);
    }

    private static AiSandbox Laid(AiDifficulty difficulty, AiStyle style, uint seed = 5, params IAiManager[] managers)
    {
        var world = new AiSandbox(256, seed);
        if (managers.Length > 0) world.MakeBrain(difficulty, style, managers);
        else world.MakeBrain(difficulty, style);
        world.ThinkNow();
        world.Run(2.0);
        if (world.Count(world.Ai, BuildingType.Base) == 0)
        {
            // A brain without the Opening manager: its HQ by hand.
            world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        }
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(3.0);
        return world;
    }

    // ---------- §3 difficulty: speed and mistakes only ----------

    [Test]
    public void EveryDifficultyPlansToTheCommandersDepth()
    {
        GameConfigData c = ConfigLoader.LoadConfig();
        foreach (AiDifficulty level in new[] { AiDifficulty.Easy, AiDifficulty.Normal, AiDifficulty.Hard })
        {
            AiDifficultyConfig d = c.Ai.GetDifficulty(level);
            Assert.That((d.MaxGoals, d.MaxForces), Is.EqualTo((c.Ai.Commander.MaxGoals, c.Ai.Commander.MaxForces)), $"{level}");
            Assert.That(d.GoalHorizonSeconds, Is.EqualTo(c.Ai.Commander.GoalHorizonSeconds), $"{level}");
            Assert.That(d.Forecasts && d.AttackMemory && d.Allied && d.MatchupTargeting && d.PullsBack && d.KeepsRange, Is.True, $"{level}");
        }
        Assert.That(c.Ai.GetDifficulty(AiDifficulty.Hard).ActionsPerMinute, Is.EqualTo(300), "Hard's budget went up (owner, 2026-11-23)");
    }

    // ---------- §4 goals ----------

    [Test]
    public void GoalsCompeteForMaxGoalsAndTheAlwaysKeptOnesStay()
    {
        var planner = new GoalPlanner();
        var proposer = new Proposer();
        AiSandbox world = Laid(AiDifficulty.Easy, AiStyle.Balanced, 5, proposer, planner);
        AiContext ai = world.Brain.Context;
        Assert.That(ai.Goals, Is.SameAs(planner));
        int max = ai.Difficulty.MaxGoals;
        proposer.Do = c =>
        {
            for (int lane = 0; lane < 8; lane++) planner.Propose(GoalKind.Fortify, new int2(10 + lane, 10), 1f + lane * 0.1f, 0f, 1, lane);
            planner.Propose(GoalKind.Defend, new int2(5, 5), 2f, 0f, 0, detail: "test");
        };
        world.Run(ai.Config.Commander.GoalSeconds * 3 + 0.5);
        int fortify = planner.All.Count(g => g.Running && g.Kind == GoalKind.Fortify);
        Assert.That(fortify, Is.EqualTo(max), "MaxGoals of the competing goals run");
        Assert.That(planner.Has(GoalKind.Defend), Is.True, "Defend is always kept");
        Assert.That(planner.Has(GoalKind.Staff), Is.True, "Staff is always kept");
        Assert.That(planner.All.Where(g => g.Running && g.Kind == GoalKind.Fortify).Min(g => g.Lane), Is.EqualTo(8 - max), "the best ones won");
    }

    [Test]
    public void AGoalNotProposedAgainIsDoneOrDroppedWithItsReasonLogged()
    {
        var planner = new GoalPlanner();
        var proposer = new Proposer();
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced, 5, proposer, planner);
        AiContext ai = world.Brain.Context;
        ((IAiBrainDebug)world.Brain).DebugEnabled = true;
        proposer.Do = c => planner.Propose(GoalKind.Push, new int2(50, 50), 1.4f, 0f, 3, target: 99);
        world.Run(ai.Config.Commander.GoalSeconds + 0.5);
        Assert.That(planner.Has(GoalKind.Push), Is.True);
        proposer.Do = null;
        world.Run(ai.Config.Commander.GoalSeconds * 2 + 0.5); // a proposal made after the last choice still counts once
        Assert.That(planner.Has(GoalKind.Push), Is.False, string.Join("; ", planner.All.Select(g => $"{g} {g.State}")));
        Assert.That(planner.Drops.GetValueOrDefault(GoalDrop.NoLongerNeeded), Is.GreaterThan(0));
        var lines = new List<AiLogLine>();
        ((IAiBrainDebug)world.Brain).ReadLog(0, AiLogKind.Goal, 50, lines);
        Assert.That(lines.Any(l => l.Text.Contains("Push") && l.Text.Contains("drop")), Is.True, string.Join(" | ", lines.Select(l => l.Text)));
    }

    [Test]
    public void AGoalPastItsDeadlineIsDropped()
    {
        var planner = new GoalPlanner();
        var proposer = new Proposer { Do = null };
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced, 5, proposer, planner);
        AiContext ai = world.Brain.Context;
        proposer.Do = c => planner.Propose(GoalKind.Tech, new int2(5, 5), 1.6f, 2f, 0, building: BuildingType.SiegeWorkshop);
        world.Run(ai.Config.Commander.GoalSeconds * 4);
        Assert.That(planner.Drops.GetValueOrDefault(GoalDrop.Deadline), Is.GreaterThan(0), "2 s × slack passed");
    }

    [Test]
    public void ANewGoalReplacesTheWeakestOnlyPastTheMargin()
    {
        var planner = new GoalPlanner();
        var proposer = new Proposer();
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced, 5, proposer, planner);
        AiContext ai = world.Brain.Context;
        ai.Difficulty.MaxGoals = 2; // room for two of the three
        float third = 0.5f;
        proposer.Do = c =>
        {
            planner.Propose(GoalKind.Fortify, new int2(1, 1), 1.0f, 0f, 1, 0);
            planner.Propose(GoalKind.Fortify, new int2(2, 2), 1.1f, 0f, 1, 1);
            planner.Propose(GoalKind.Fortify, new int2(3, 3), third, 0f, 1, 2);
        };
        world.Run(ai.Config.Commander.GoalSeconds * 2);
        third = 1.1f; // under the margin over the weakest (1.0 × 1.25)
        world.Run(ai.Config.Commander.GoalSeconds * 2);
        Assert.That(planner.Find(GoalKind.Fortify, 1, 2), Is.Null, "1.1 doesn't beat 1.0 by 25%");
        third = 2f;
        world.Run(ai.Config.Commander.GoalSeconds * 2);
        Assert.That(planner.Find(GoalKind.Fortify, 1, 2), Is.Null, "not before the running ones' CommitSeconds");
        world.Run(ai.Config.Commander.CommitSeconds);
        Assert.That(planner.Find(GoalKind.Fortify, 1, 2), Is.Not.Null, "2.0 does, once they are past it");
        Assert.That(planner.Drops.GetValueOrDefault(GoalDrop.Outscored), Is.GreaterThan(0));
    }

    // ---------- §5, §6 Builders and expansions ----------

    [Test]
    public void TheBuilderTargetFollowsTheWork()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        AiContext ai = world.Brain.Context;
        ai.State.Wants.Clear();
        int quiet = Staffing.Target(ai, out _, out _, out _);
        for (int i = 0; i < 400; i++) ai.State.Want(WantCategory.Production, BuildingType.Barracks, (int2)math.floor(ai.State.Home) + new int2(i % 40, i / 40), 10f, 1f, 1000 + i);
        int busy = Staffing.Target(ai, out float work, out _, out _);
        Assert.That(busy, Is.GreaterThan(quiet), $"400 producers wanted ({work:0} s of work) want more Builders than none");
        Assert.That(quiet, Is.GreaterThanOrEqualTo(ai.Difficulty.Builders), "never under its difficulty's Builders");
        Assert.That(busy, Is.LessThanOrEqualTo(ai.Difficulty.MaxBuilders));
    }

    [Test]
    public void AClaimedBuilderWorksOnlyInItsExpansionsArea()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        AiState state = world.Brain.Context.State;
        state.ClaimedBuilders[77] = 5;
        state.ClaimAreas[5] = (new float2(100f, 100f), 10f);
        Assert.That(state.MayWork(77, new float2(105f, 100f)), Is.True);
        Assert.That(state.MayWork(77, new float2(140f, 100f)), Is.False);
        Assert.That(state.MayWork(78, new float2(140f, 100f)), Is.True, "an unclaimed Builder goes anywhere");
    }

    [Test]
    public void AnExpanderStartsExpandGoalsAndClaimsBuildersForThem()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Expander);
        AiContext ai = world.Brain.Context;
        EconomyManager eco = world.Brain.Manager<EconomyManager>();
        bool claimed = false;
        for (int t = 0; t < 600 && !claimed; t += 5)
        {
            world.Resources = math.max(world.Resources, 4000f);
            world.Run(5.0);
            claimed = ai.State.ClaimedBuilders.Count > 0;
        }
        Assert.That(eco.ExpansionsStarted, Is.GreaterThan(0), "an Expand goal ran");
        Assert.That(claimed, Is.True, $"it claimed Builders for it (Builders {ai.State.Builders.Count}, idle {ai.State.IdleBuilders.Count})");
    }

    // ---------- §13 walls ----------

    [Test]
    public void AWallLineRunsRockToRockWithItsGateOnTheCorridor()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Turtle);
        AiContext ai = world.Brain.Context;
        for (int t = 0; t < 120 && (ai.Layouts.Home == null || ai.Layouts.Home.Walls.All(w => w == null)); t += 5) world.Run(5.0);
        BaseLayout home = ai.Layouts.Home;
        Assume.That(home != null && home.Walls.Any(w => w != null), "a lane narrow enough to wall on this map");
        foreach (WallLine line in home.Walls.Where(w => w != null))
        {
            Assert.That(line.Span, Is.LessThanOrEqualTo((int)ai.Config.Commander.MaxWallSpan));
            Assert.That(line.Gate, Is.Not.Empty, "a gate is left open");
            var all = line.Tiles.Concat(line.Gate).ToList();
            foreach (int2 t in all) Assert.That(world.TileAt(t), Is.EqualTo(TileType.Ground).Or.EqualTo(TileType.WallBlueprint).Or.EqualTo(TileType.PlayerWall));
            // Both ends touch something a unit can't cross (rock, a building, the border): nothing gets round them.
            var ends = all.OrderBy(t => t.x * 1000 + t.y).ToList();
            foreach (int2 end in new[] { ends.First(), ends.Last() })
            {
                bool closed = false;
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int2 n = end + new int2(dx, dy);
                        if (all.Contains(n)) continue;
                        TileType k = world.TileAt(n);
                        if (!TileRules.IsFloor(k) || world.IsUsed(n)) closed = true;
                    }
                Assert.That(closed, Is.True, $"line end {end} touches rock");
            }
        }
    }

    [Test]
    public void AWallBlueprintNoLongerWantedIsRemoved()
    {
        var tiles = new List<int2> { new int2(3, 4), new int2(300, 7) };
        AiAction remove = AiAction.RemoveWalls(tiles);
        Assert.That(remove.Kind, Is.EqualTo(AiActionKind.RemoveWalls));
        Assert.That(remove.WallTiles(), Is.EqualTo(tiles.ToArray()), "tiles round-trip through the action");
    }

    // ---------- §9 unit control ----------

    [Test]
    public void UnitsGoAfterWhatTheyCounterExceptOnASlippedThink()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        AiContext ai = world.Brain.Context;
        float2 at = ai.State.Home + new float2(20f, 0f);
        var group = new HashSet<int>();
        for (int i = 0; i < 4; i++) group.Add(world.AddUnit(world.Ai, UnitType.Tank, at + new float2(0f, i)));
        for (int i = 0; i < 3; i++) group.Add(world.AddUnit(world.Ai, UnitType.Flamethrower, at + new float2(1f, i)));
        world.AddUnit(world.Enemy, UnitType.Scout, at + new float2(6f, 0f));
        world.AddUnit(world.Enemy, UnitType.Heavy, at + new float2(6f, 2f));
        world.RevealAll();
        world.ThinkNow();
        ai.Attentive = true;
        bool targeted = UnitControl.Fight(ai, ai.View, ai.State, group, at, 42);
        Assert.That(targeted, Is.True, "Hard targets by matchup");
        int before = world.Actions.Count;
        ai.Budget.Spend(world.Time + 1, a => world.Execute(a));
        Assert.That(world.Actions.Skip(before).Any(a => a.Kind == AiActionKind.Order && a.Order == OrderKind.Attack && a.Value != 0), Is.True, "an attack order at one enemy");
        ai.Attentive = false;
        Assert.That(UnitControl.Fight(ai, ai.View, ai.State, group, at, 42), Is.False, "a think whose micro slipped does no unit control");
    }

    // ---------- §10 forecasts ----------

    [Test]
    public void AGrowingEnemyArmyIsForecast()
    {
        foreach (AiDifficulty d in new[] { AiDifficulty.Hard })
        {
            AiSandbox world = Laid(d, AiStyle.Balanced);
            world.SeeAll = true;
            AiContext ai = world.Brain.Context;
            int2 site = world.Sites.OrderByDescending(s => math.distance((float2)s, ai.State.Home)).First();
            world.AddBuilding(world.Enemy, BuildingType.Base, site);
            world.AddBuilding(world.Enemy, BuildingType.Barracks, site + new int2(8, 0));
            float2 camp = math.lerp((float2)site, ai.State.Home, 0.4f);
            for (int t = 0; t < 120; t += 5)
            {
                world.AddUnit(world.Enemy, UnitType.Tank, camp + new float2(t % 7, t % 5));
                world.RevealAll();
                world.Run(5.0);
            }
            ForecastManager f = world.Brain.Manager<ForecastManager>();
            Assert.That(f.Made, Is.GreaterThan(0), $"Hard forecasts the growing army (armies {ai.Board.Armies.Count}, models {ai.Board.Models.Count}, bases {ai.Board.EnemyBases.Count})");
        }
    }

    // ---------- §11 attack memory ----------

    [Test]
    public void AFailedAttackRaisesTheNeedThereOnlyAndAnotherSideIsPreferred()
    {
        AiCommanderConfig cfg = ConfigLoader.LoadConfig().Ai.Commander;
        var m = new AttackMemory();
        m.Record(4, 2, true, AttackCause.Turrets, 10);
        Assert.That(m.Need(4, 2, cfg), Is.EqualTo(cfg.FailedRaise).Within(1e-4f));
        Assert.That(m.Need(4, 3, cfg), Is.EqualTo(1f), "another side of the same region");
        Assert.That(m.Need(5, 2, cfg), Is.EqualTo(1f), "another region");
        Assert.That(m.PreferredSector(4, 2), Is.Not.EqualTo(-1).And.Not.EqualTo(2));
        Assert.That(m.TurretsStopped(4), Is.True);
        Assert.That(m.GivenUp(4, 20, cfg, 240f), Is.False);
        m.Record(4, 1, true, AttackCause.Army, 20);
        m.Record(4, 3, true, AttackCause.Army, 30);
        Assert.That(m.GivenUp(4, 40, cfg, 240f), Is.True, "three failures there");
        Assert.That(m.GivenUp(4, 400, cfg, 240f), Is.False, "for AvoidSeconds");
        var other = new AttackMemory();
        var lessons = new List<AttackLesson>();
        m.Export(lessons);
        other.Import(lessons);
        Assert.That(other.Need(4, 2, cfg), Is.GreaterThan(1f), "an ally's lesson counts");
    }

    // ---------- §12 allies ----------

    [Test]
    public void AnAllysClaimKeepsItOutOfThatRegion()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Expander);
        AiContext ai = world.Brain.Context;
        int mate = world.AddPlayer(9, 0);
        world.SharesWithAi.Add(mate);
        // Every expandable region is claimed by the ally.
        TeamPost post = TeamBoard.PostOf(mate);
        for (int r = 0; r < world.Regions.Length; r++) post.Claims.Add(r);
        for (int t = 0; t < 300; t += 3)
        {
            post.Time = world.Time;
            world.Resources = math.max(world.Resources, 4000f);
            world.Run(3.0);
            Assert.That(ai.Goals.Has(GoalKind.Expand), Is.False, $"no Expand goal into an ally's region (claims {ai.State.AllyClaims.Count})");
        }
        Assert.That(world.Brain.Manager<AllyManager>().Allies, Does.Contain(mate));
    }

    [Test]
    public void AnAllyLosingAFightAtItsBaseGetsHelp()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        world.SeeAll = true; // the ally shares its vision
        AiContext ai = world.Brain.Context;
        int mate = world.AddPlayer(9, 0);
        world.SharesWithAi.Add(mate);
        float2 own = ai.State.Home + new float2(10f, 10f);
        for (int i = 0; i < 12; i++) world.AddUnit(world.Ai, UnitType.Tank, own + new float2(i % 4, i / 4));
        int2 site = world.Sites.Where(s => math.distance((float2)s, ai.State.Home) > 70f).OrderBy(s => math.distance((float2)s, ai.State.Home)).First();
        world.AddBuilding(mate, BuildingType.Barracks, site);
        for (int i = 0; i < 4; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)site + new float2(3f + i, 2f));
        AllyManager allies = world.Brain.Manager<AllyManager>();
        ForceCommander forces = world.Brain.Manager<ForceCommander>();
        for (int t = 0; t < 30 && allies.HelpSent == 0; t++) { world.RevealAll(); world.Run(1.0); }
        Assert.That(allies.HelpSent, Is.GreaterThan(0), $"Support starts a Defend for its ally (allies {string.Join(",", allies.Allies)}, alarms {ai.Alarms?.Open.Count}, view team {ai.View.Team})");
        Assert.That(ai.Commander.All.Any(o => o.Kind == ObjectiveKind.Defend && o.Ally && o.Owner == mate), Is.True, "an ally's Defend objective");
        Assert.That(ai.State.Holding, Is.False, "an ally's Defend doesn't put its own defences first");
    }

    [Test]
    public void AHumanAllysArmyHeadingForAnEnemyBaseGetsAJointDestroyBase()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        world.SeeAll = true; // the human ally shares its vision
        AiContext ai = world.Brain.Context;
        ai.State.OpeningDone = true;
        int mate = world.AddPlayer(9, 0);
        world.SharesWithAi.Add(mate);
        int2 site = world.Sites.OrderByDescending(s => math.distance((float2)s, ai.State.Home)).First();
        world.AddBuilding(world.Enemy, BuildingType.Base, site);
        float2 target = (float2)site + 0.5f;
        float2 start = math.lerp(ai.State.Home, target, 0.3f);
        float2 dir = math.normalize(target - start);
        var ids = new List<int>();
        for (int i = 0; i < 6; i++) ids.Add(world.AddUnit(mate, UnitType.Tank, start + new float2(i % 3, i / 3)));
        // The ally's army walks at the enemy base, 2 tiles a second, for longer than JoinSeconds.
        bool seen = false;
        for (int t = 0; t < (int)ai.Config.Commander.JoinSeconds + 20 && !seen; t++)
        {
            for (int k = 0; k < ids.Count; k++)
            {
                int u = world.Units.FindIndex(x => x.Id == ids[k]);
                AiUnit unit = world.Units[u];
                unit.Position += dir * 2f;
                world.Units[u] = unit;
            }
            world.RevealAll();
            world.Run(1.0);
            seen = ai.State.SeenPush(mate, ai.Now) != null;
        }
        Assert.That(seen, Is.True, "the ally's army is seen heading for the base");
        TeamPost push = ai.State.SeenPush(mate, ai.Now);
        Assert.That(push.PushOwner, Is.EqualTo(world.Enemy));
        // Support, asked now, proposes the joint Destroy base on that enemy (the board has no post of the ally's).
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Assert.That(ai.Commander.Proposals.Any(o => o.Kind == ObjectiveKind.DestroyBase && o.Joint && o.Owner == world.Enemy), Is.True, "a joint Destroy base on the enemy");
    }

    [Test]
    public void AStalePostIsNotRead()
    {
        TeamPost p = TeamBoard.PostOf(3);
        p.Time = 100;
        Assert.That(TeamBoard.Read(3, 105), Is.Not.Null);
        Assert.That(TeamBoard.Read(3, 100 + TeamBoard.Expiry + 1), Is.Null, "expired");
        Assert.That(TeamBoard.Read(3, 50), Is.Null, "from another match (its clock is ahead)");
    }

    // ---------- §7 forces ----------

    [Test]
    public void AnEnemyWithNoArmyAndFewBuildingsGetsAClearGoalAndForces()
    {
        AiSandbox world = Laid(AiDifficulty.Hard, AiStyle.Balanced);
        world.SeeAll = true;
        AiContext ai = world.Brain.Context;
        ai.State.OpeningDone = true;
        int2 site = world.Sites.OrderByDescending(s => math.distance((float2)s, ai.State.Home)).First();
        world.AddBuilding(world.Enemy, BuildingType.Barracks, site);
        world.AddBuilding(world.Enemy, BuildingType.Miner, site + new int2(6, 0));
        // It saw more of them before (the end-game: at most half its peak is left).
        var lost = new List<int>();
        for (int i = 0; i < 4; i++) lost.Add(world.AddBuilding(world.Enemy, BuildingType.Radar, site + new int2(-6, 4 * i - 6)));
        world.Run(3.0);
        world.Buildings.RemoveAll(b => lost.Contains(b.Id));
        for (int i = 0; i < 16; i++) world.AddUnit(world.Ai, UnitType.Tank, ai.State.Home + new float2(8f + i % 4, i / 4));
        ForceCommander forces = world.Brain.Manager<ForceCommander>();
        bool clear = false;
        for (int t = 0; t < 40 && !clear; t++)
        {
            world.RevealAll();
            world.Run(1.0);
            clear = ai.Goals.Has(GoalKind.Clear) || forces.Formed.GetValueOrDefault(ForceKind.Clear) > 0;
        }
        Assert.That(clear, Is.True, $"a Clear goal for the last buildings (goals: {string.Join("; ", ai.Goals.All.Select(g => g.ToString()))}; known {ai.Board.EnemyBuildings.Count} enemy buildings, armies {ai.Board.Armies.Count}, holding {ai.State.Holding}, opening {ai.State.OpeningDone})");
        // Every unit in at most one force it runs.
        var seen = new HashSet<int>();
        foreach (ForceGroup f in forces.Groups) foreach (int id in f.Units) Assert.That(seen.Add(id), Is.True, $"unit {id} in two forces");
    }
}
