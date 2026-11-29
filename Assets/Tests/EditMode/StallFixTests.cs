using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall 1 (stall-1-diagnosis.md): the fixes for an AI that kept a huge bank and almost no army. F1 idle producers
/// make the mix once money piles up; F3 an Army short of its strength isn't blocked by a Done; F4 a Defend no longer
/// proposed ends Done; F5 the opening Army is AttackArmySize units; F6 a Take region ending Done counts as built; N1 a lane
/// never gets three turret plots; F7 money piling up adds producers. The review's fixes (review-stall1.md): I1 to I4 the
/// reflexes spend only what the plans leave (queued units are money spent, one ledger a think, the producer reflex's gate
/// at each payment), M1 to M7.
/// </summary>
public class StallFixTests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    private sealed class FakeAmbitions : Ambitions
    {
        public System.Action<AiContext, CommanderManager> Do;
        public override void Think(AiContext ai, CommanderManager c) => Do?.Invoke(ai, c);
    }

    /// <summary>A method of any kind: one Scout step (the fake executor finishes it at once); counts its plans.</summary>
    private sealed class OneStep : IMethod
    {
        public ObjectiveKind Kind;
        public int Builds;
        public string Name => "OneStep";
        public ObjectiveKind For => Kind;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => 1f;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o)
        {
            Builds++;
            var p = new Plan(this);
            p.Add(new Step { Kind = StepKind.Scout, Needs = new Needs { Seconds = 1f }, ShareKey = 100, Text = "one step" });
            return p;
        }
    }

    private sealed class FakeExecutor : IStepExecutor
    {
        public StepState Result = StepState.Done;
        public bool Handles(StepKind kind) => kind == StepKind.Scout;
        public StepState Run(AiContext ai, Objective o, Step s) => Result;
        public void Release(AiContext ai, Objective o, Step s) { }
    }

    private static (AiSandbox world, CommanderManager c, OneStep method, FakeExecutor exec) Loop(ObjectiveKind kind, params IAiManager[] more)
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new IAiManager[] { c }.Concat(more).ToArray());
        world.Brain.SetDials(1f, 0f);
        var exec = new FakeExecutor();
        c.Register(exec);
        var method = new OneStep { Kind = kind };
        var lib = new MethodLibrary(); lib.Add(method);
        c.Methods = lib;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.State = GameState.Playing;
        return (world, c, method, exec);
    }

    private static int Army(AiSandbox world) =>
        world.Units.Count(u => u.OwnerId == world.Ai && u.Type != UnitType.Builder);

    // ---- F1: idle producers ----

    /// <summary>
    /// F1 with the commander (review I1, I4): twenty Barracks with money piling up and a fitted plan that reserves money (a
    /// turret's 400, paid at <c>payAt</c>) and a producer (four Flamethrowers on Barracks). Income covers the upkeep well, so
    /// the projection's lowest bank is now. A queued unit is charged when it spawns: the bank less what is queued must stay
    /// at <c>BankHigh</c> or more (before I1 each think spent the same money again, up to <c>QueueAhead</c> on every Barracks).
    /// </summary>
    [Test]
    public void IdleProducersMakeTheMixOnceMoneyPilesUpAndLeaveAFittedPlansMoneyAlone()
    {
        const double payAt = 50.0;
        var production = new ProductionManager();
        var (world, c, pay) = PlanFirst(barracks: 20, bank: 4000f, net: 400f, payAt, production);
        AiPolicyConfig policy = world.Brain.Context.Policy;
        world.Run(policy.BankSeconds - 5.0);
        Assert.That(Army(world), Is.Zero, "not banked for BankSeconds yet: no army but the plan's");
        var watch = Watch(world, c, until: 75.0);
        Assert.That(Army(world), Is.GreaterThan(5), "Barracks with money piling up make the style's mix");
        Assert.That(world.Units.Any(u => u.OwnerId == world.Ai && u.Type == UnitType.Tank), Is.True, "the Rusher's Barracks mix has Tanks");
        Assert.That(production.IdleUnits, Is.GreaterThan(0));
        Assert.That(watch.Lowest, Is.GreaterThanOrEqualTo(policy.BankHigh - 1f), $"the bank less what is queued (charged as it spawns) stays at BankHigh or more (lowest {watch.Lowest:0} at {watch.LowestAt:0.0} s)");
        AssertPlanKept(watch, pay, payAt);
    }

    [Test]
    public void AProduceStepStillGetsItsUnitsWhileTheReflexRuns()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.AddBuilding(world.Ai, BuildingType.Barracks, world.Buildings.Single(b => b.Id == hq).Anchor + new int2(9, 0));
        world.Resources = 20000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(world.Brain.Context.Policy.BankSeconds + 10.0); // the reflex is filling the Barracks
        var production = world.Brain.Manager<ProductionManager>();
        var o = new Objective { Id = 7, Kind = ObjectiveKind.Army, Value = 1f, State = ObjectiveState.Running };
        var step = new Step { Kind = StepKind.Produce, Unit = UnitType.Flamethrower, Building = BuildingType.Barracks, Count = 4 };
        StepState state = StepState.Waiting;
        int i = 0;
        for (; i < 60 && state != StepState.Done; i++)
        {
            world.Run(1.0);
            state = production.Run(world.Brain.Context, o, step);
        }
        Assert.That(state, Is.EqualTo(StepState.Done), "the step made its four");
        Assert.That(i, Is.LessThanOrEqualTo(25), "within a queue's run-out of the reflex's units and the step's own build time");
    }

    /// <summary>
    /// v0.21.3 PlayMode flake (pm-flake-report.md): an Easy AI (30 actions a minute) with money piling up spent every
    /// action on saturating Miners (placed at High, and their Builders' orders) and none on its idle Barracks: the army
    /// production it proposed waited past <c>ProposalWaitSeconds</c> and was dropped, think after think, so it kept a bank
    /// of tens of thousands and no army. While banked, a Miner beyond what the style keeps (no deficit, upkeep covered) is
    /// proposed below an idle producer's order: the Barracks get their units, and the gems still fill with what is left.
    /// </summary>
    [Test]
    public void AnEasyAiWithMoneyPilingUpQueuesItsArmyAheadOfMoreMiners()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Easy, AiStyle.Rusher, new EconomyManager(), new BuilderManager(), new ProductionManager());
        world.Brain.SetDials(0f, 0f); // Easy's speed (30 actions a minute), no mistakes
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 anchor = world.Buildings.Single(b => b.Id == hq).Anchor;
        world.AddBuilding(world.Ai, BuildingType.Barracks, anchor + new int2(9, 0));
        for (int i = 0; i < 8; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)anchor + new float2(-3f, i - 4f));
        world.Resources = 30000f;
        world.State = GameState.Playing;
        world.RevealAll();
        AiPolicyConfig policy = world.Brain.Context.Policy;
        world.Run(policy.BankSeconds + 60.0);
        Assert.That(world.Brain.Context.State.Banked, Is.True, "money piles up");
        int minersPlaced = world.Actions.Count(a => a.Kind == AiActionKind.PlaceBuilding && a.Value == (int)BuildingType.Miner);
        Assert.That(minersPlaced, Is.GreaterThan(0), "it still saturates its gems");
        Assert.That(Army(world), Is.GreaterThanOrEqualTo(3), $"its idle Barracks make an army ({minersPlaced} Miners placed, {world.Actions.Count} actions)");
    }

    /// <summary>
    /// The same fix's rules: a Miner wanted only to saturate (past the style's count, upkeep covered) while money piles up
    /// is Spare, placed just below an idle producer's order (Normal) and above a queue's top-up (Low); one the style needs,
    /// or any before money piles up, stays at High; a deficit's comes first whatever it is for.
    /// </summary>
    [Test]
    public void ASaturatingMinerWaitsForTheIdleProducersOnlyWhileMoneyPilesUp()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Easy, AiStyle.Rusher, new EconomyManager());
        AiState state = world.Brain.Context.State;
        float PriorityOf(bool beyondNeed) => BuilderManager.MinerPriority(new Want { Type = BuildingType.Miner, Urgency = EconomyManager.MinerUrgency(state, beyondNeed) });
        state.Banked = false;
        state.Deficit = false;
        Assert.That(PriorityOf(true), Is.EqualTo(AiPriority.High), "money not piling up: more income is worth an action");
        state.Banked = true;
        Assert.That(PriorityOf(false), Is.EqualTo(AiPriority.High), "a Miner the style keeps");
        Assert.That(PriorityOf(true), Is.EqualTo(AiPriority.Spare), "only to saturate, while banked");
        Assert.That(AiPriority.Spare, Is.LessThan(AiPriority.Normal).And.GreaterThan(AiPriority.Low), "below an idle producer's order, above a top-up");
        state.Deficit = true;
        Assert.That(PriorityOf(true), Is.EqualTo(AiPriority.Critical - 1f), "a deficit's Miner first");
    }

    /// <summary>
    /// The same flake: with money piling up the producer reflex placed Barracks after Barracks beside one that stood idle
    /// (Easy's queue clicks were dropped for want of actions, and each new producer took a placement and Builder orders
    /// more). No producer of a type is added while one of that type stands idle: here the Barracks never gets a queue (no
    /// Production manager), so the reflex adds the Rusher's other types and never a second Barracks.
    /// </summary>
    [Test]
    public void TheProducerReflexAddsNoProducerOfATypeWhileOneOfThatTypeStandsIdle()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, new BuilderManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 at = world.Buildings.Single(b => b.Id == hq).Anchor;
        world.AddBuilding(world.Ai, BuildingType.Barracks, at + new int2(9, 0));
        for (int i = 0; i < 6; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)at + new float2(-4 + i, -4));
        world.Resources = 50000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(world.Brain.Context.Policy.BankSeconds + 120.0);
        Assert.That(world.Count(world.Ai, BuildingType.HeavyFactory) + world.Count(world.Ai, BuildingType.SiegeWorkshop), Is.GreaterThan(0),
            "the test means something: money piling up adds producers");
        Assert.That(world.Count(world.Ai, BuildingType.Barracks), Is.EqualTo(1), "no second Barracks beside the idle one");
    }

    /// <summary>
    /// The same flake, what c26f30f6 left: the idle-producer reflex filled a Barracks to <c>QueueAhead</c> one unit a click
    /// (a queue step of 1), so every unit cost an action, and Easy's 30 actions a minute were too few for its army. It
    /// queues a whole <c>QueueBatch</c> in one click (one ChangeQueues action), as stall 1's F1 meant and the other queues
    /// do while banked.
    /// </summary>
    [Test]
    public void TheIdleReflexQueuesAWholeBatchInOneClick()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Easy, AiStyle.Rusher, new ProductionManager());
        world.Brain.SetDials(0f, 0f); // Easy's speed, no mistakes
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.AddBuilding(world.Ai, BuildingType.Barracks, world.Buildings.Single(b => b.Id == hq).Anchor + new int2(9, 0));
        world.Resources = 30000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(world.Brain.Context.Policy.BankSeconds + 10.0);
        int batch = world.Brain.Context.Config.Play.QueueBatch;
        Assume.That(SpawnerRules.IsQueueStep(batch), Is.True, "the batch is a queue button's step");
        List<AiAction> queues = world.Actions.Where(a => a.Kind == AiActionKind.ChangeQueues).ToList();
        Assert.That(queues, Is.Not.Empty, "the idle Barracks is queued");
        Assert.That(queues[0].Value, Is.EqualTo(batch), $"its first click queues a whole batch (steps {string.Join(", ", queues.Select(a => a.Value))})");
        Assert.That(world.Brain.Manager<ProductionManager>().IdleUnits, Is.GreaterThanOrEqualTo(batch));
    }

    /// <summary>
    /// The batch spends only the reflex's ledger (<see cref="AiState.ReflexBudget"/>: what is free above <c>BankHigh</c>,
    /// each unit its price and its upkeep over <c>GoalHorizonSeconds</c>): money piling up a few units over <c>BankHigh</c>
    /// buys those few, never a batch of ten.
    /// </summary>
    [Test]
    public void TheIdleReflexsBatchStaysWithinItsBudget()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Easy, AiStyle.Rusher, new ProductionManager());
        world.Brain.SetDials(0f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.AddBuilding(world.Ai, BuildingType.Barracks, world.Buildings.Single(b => b.Id == hq).Anchor + new int2(9, 0));
        AiContext ai = world.Brain.Context;
        float cheapest = float.PositiveInfinity;
        foreach (UnitType t in SpawnerRules.Produces(BuildingType.Barracks))
            cheapest = math.min(cheapest, ai.State.CostOf(t) + ai.State.UpkeepOf(t) * ai.Config.Commander.GoalHorizonSeconds);
        Assume.That(cheapest, Is.GreaterThan(0f).And.LessThan(float.PositiveInfinity), "a Barracks unit costs something");
        int batch = ai.Config.Play.QueueBatch;
        world.Resources = ai.Policy.BankHigh + cheapest * (batch - 0.5f); // a few units over BankHigh, short of a batch of the cheapest
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(ai.Policy.BankSeconds + 10.0);
        Assume.That(world.Brain.Manager<ProductionManager>().IdleUnits, Is.GreaterThan(0), "money piled up: the reflex ran");
        Assert.That(world.Actions.Where(a => a.Kind == AiActionKind.ChangeQueues).Select(a => a.Value), Has.None.GreaterThanOrEqualTo(batch),
            "no batch it can't pay for with what lies above BankHigh");
    }

    // ---- F3: an Army short of its strength ----

    [Test]
    public void AnArmyWhosePlanIsDoneButShortOfItsStrengthRebuildsItsPlan()
    {
        var (world, c, method, _) = Loop(ObjectiveKind.Army);
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, 1f, new int2(10, 10), owner: world.Enemy, strength: 500f) };
        world.Run(10.0); // rounds at 0.05, 3.05, 6.05, 9.05: its one-step plan completes each time, its army stays 0
        Assert.That(c.Finished, Is.Zero, "not Done while it holds less than the strength asked for");
        Assert.That(c.Running(ObjectiveKind.Army), Is.True, "it keeps running");
        Assert.That(method.Builds, Is.GreaterThanOrEqualTo(2), "its plan was rebuilt for the rest");
    }

    [Test]
    public void AnArmyDoneThenShortAgainStartsAgainWhileStillProposed()
    {
        var (world, c, _, _) = Loop(ObjectiveKind.Army);
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, 1f, new int2(10, 10), owner: world.Enemy, strength: 200f) };
        for (int i = 0; i < 6; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)world.Sites[0] + new float2(5 + i, 5)); // 300 of 200
        world.Run(4.0);
        Assert.That(c.Finished, Is.EqualTo(1), "Done: it holds the strength");
        world.Units.RemoveAll(u => u.OwnerId == world.Ai && u.Type == UnitType.Tank); // lost them all
        world.Run(6.0);
        Assert.That(c.StartedByKind[ObjectiveKind.Army], Is.EqualTo(2), "proposed without a gap, but short again: started again");
    }

    [Test]
    public void ADoneArmyThatStillHoldsItsStrengthIsNotRestarted()
    {
        var (world, c, _, _) = Loop(ObjectiveKind.Army);
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, 1f, new int2(10, 10), owner: world.Enemy, strength: 200f) };
        for (int i = 0; i < 6; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)world.Sites[0] + new float2(5 + i, 5));
        world.Run(12.0);
        Assert.That(c.StartedByKind[ObjectiveKind.Army], Is.EqualTo(1), "the Done rule still holds when nothing is short");
        Assert.That(c.Finished, Is.EqualTo(1));
    }

    // ---- F4: a Defend no longer proposed ----

    [Test]
    public void ADefendNoLongerProposedEndsDone()
    {
        var (world, c, _, exec) = Loop(ObjectiveKind.Defend);
        exec.Result = StepState.Running; // its beaten-wait never completes (the memory window outlasts the alarm)
        bool attacked = true;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => { if (attacked) cm.Propose(ObjectiveKind.Defend, AmbitionKind.Survive, 1f, new int2(10, 10)); } };
        world.Run(1.0);
        Assert.That(c.Running(ObjectiveKind.Defend), Is.True);
        attacked = false; // the alarm's quiet period passed: the attack is over
        world.Run(3.0);
        Assert.That(c.Running(ObjectiveKind.Defend), Is.False);
        Assert.That(c.Ends.GetValueOrDefault(ObjectiveEnd.Done), Is.EqualTo(1), "§4.2: a Defend is Done when the attack is beaten");
        Assert.That(c.Ends.GetValueOrDefault(ObjectiveEnd.NoLongerNeeded), Is.Zero);
    }

    // ---- F5: the opening Army ----

    /// <summary>
    /// F5 and review M1: the opening Army's makeup (<see cref="ArmyMakeup.For"/>, each type rounded up) comes to
    /// <c>AttackArmySize</c> units. A strength of 8 × the mix's mean worth (400) made a Rusher's 8 into 10: Scout 3, Tank 5,
    /// Flamethrower 2.
    /// </summary>
    [Test]
    public void TheOpeningArmyIsAttackArmySizeUnits()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(4.0);
        AiContext ai = world.Brain.Context;
        Objective opening = ai.Commander.All.FirstOrDefault(o => o.Kind == ObjectiveKind.Army && o.Producer == ai.Style.FirstProducer);
        Assert.That(opening, Is.Not.Null, "the opening Army was proposed and started");
        Assert.That(opening.Strength, Is.GreaterThan(StrengthEstimate.Value(world.Game, UnitType.Scout) * ai.Style.AttackArmySize),
            "worth more than as many Scouts (stall 1: the first unit listed, a Barracks' Scout, made 8 into 6)");
        var makeup = ArmyMakeup.For(ai, 0, opening.Strength, only: BuildingType.Barracks);
        Assert.That(makeup.Sum(x => x.count), Is.EqualTo(ai.Style.AttackArmySize), "AttackArmySize units, no more and no fewer");
        Assert.That(makeup.Sum(x => x.count * StrengthEstimate.Value(world.Game, x.type)), Is.GreaterThanOrEqualTo(opening.Strength - 0.01f),
            "the makeup holds the strength it is asked for (it is Done once made)");
    }

    /// <summary>
    /// Review R2-4: <see cref="ArmyMakeup.StrengthFor"/>'s makeup is never short of the units asked for. On an exact tie (two
    /// types of equal share and worth) no strength gives an odd count: 3 units came out 1 + 1, and now come out 2 + 2 (the
    /// tied types gain their next unit together). Under the mix's type count it no longer starts at one of each.
    /// </summary>
    [Test]
    public void StrengthForIsNeverShortOfItsUnits()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        AiContext ai = world.Brain.Context;
        int Units(int units) => ArmyMakeup.For(ai, 0, ArmyMakeup.StrengthFor(ai, 0, units, BuildingType.Barracks), only: BuildingType.Barracks).Sum(x => x.count);
        // The Rusher's Barracks mix (Scout 2, Tank 6, Flamethrower 2 of differing worths): no tie up to twelve.
        for (int units = 1; units <= 12; units++) Assert.That(Units(units), Is.EqualTo(units), $"{units} units of the Rusher's mix");
        // An exact tie: Scouts and Tanks of equal share and worth.
        ai.Style.ArmyMix.Clear();
        ai.Style.ArmyMix[UnitType.Scout] = 1f;
        ai.Style.ArmyMix[UnitType.Tank] = 1f;
        world.Game.Units[UnitType.Scout].UpfrontCost = world.Game.Units[UnitType.Tank].UpfrontCost;
        for (int units = 1; units <= 9; units++)
        {
            int n = Units(units);
            Assert.That(n, Is.GreaterThanOrEqualTo(units), $"{units} units on a tie: never short");
            Assert.That(n, Is.LessThanOrEqualTo(units + 1), $"{units} units on a tie: at most the tied types' next unit more");
        }
        Assert.That(Units(3), Is.EqualTo(4), "3 on a tie is 2 + 2");
    }

    // ---- F6: the expansions readout ----

    [Test]
    public void ATakeRegionEndingDoneCountsAsBuilt()
    {
        var economy = new EconomyManager();
        var (world, c, _, _) = Loop(ObjectiveKind.TakeRegion, economy);
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                int home = ai.State.RegionAt(ai.State.Home);
                int region = Enumerable.Range(0, ai.View.Regions.Length).First(r => r != home);
                cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, ai.View.Regions[region].Centre, region);
            },
        };
        world.Run(5.0);
        Assert.That(c.DoneByKind.GetValueOrDefault(ObjectiveKind.TakeRegion), Is.EqualTo(1), "the take ended Done (its one step done)");
        Assert.That(economy.ExpansionsStarted, Is.EqualTo(1));
        Assert.That(economy.ExpansionsBuilt, Is.EqualTo(1), "built: its Take region ended Done, turret or not");
        Assert.That(economy.ExpansionsDropped, Is.Zero);
    }

    // ---- N1: two turret plots a lane ----

    [Test]
    public void ALaneWithOneSideBlockedStillGetsOnlyTwoTurretPlots()
    {
        // The first site's layout, then the same with rock on lane 0's first turret plot: the k = 0 pair loses one side,
        // the k = 1 shift adds both, and before N1 the lane had three.
        BaseLayout Draw(System.Action<AiSandbox> before)
        {
            var w = new AiSandbox(256, 5);
            w.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new BuilderManager());
            w.AddBuilding(w.Ai, BuildingType.Base, w.Sites[0]);
            before?.Invoke(w);
            w.State = GameState.Playing;
            w.RevealAll();
            w.Run(5.0);
            return w.Brain.Context.Layouts.Home;
        }
        BaseLayout plain = Draw(null);
        Assert.That(plain, Is.Not.Null);
        Plot first = plain.Plots.First(p => p.Kind == PlotKind.Defence && p.Lane == 0);
        BaseLayout blocked = Draw(w => { foreach (int2 t in Footprint.Tiles(first.Anchor, first.Size)) w.SetTile(t, TileType.Wall); });
        Assert.That(blocked, Is.Not.Null);
        for (int lane = 0; lane < blocked.LaneDirs.Count; lane++)
            Assert.That(blocked.Plots.Count(p => p.Kind == PlotKind.Defence && p.Lane == lane), Is.LessThanOrEqualTo(2), $"lane {lane} has at most two turret plots");
        Assert.That(blocked.Plots.Count(p => p.Kind == PlotKind.Defence && p.Lane == 0), Is.EqualTo(2), "lane 0 still gets two, further back");
    }

    // ---- F7: producers while money piles up ----

    /// <summary>
    /// F7 with the commander (review I2, I4): eight Barracks, income just covering their upkeep (the projection's lowest bank
    /// is its last bucket), and a fitted plan that reserves money and a producer. Both reflexes run in the same think: the
    /// Builder adds a Heavy factory (charged its price and 240 s of its upkeep), then the idle Barracks are fed. Before I2
    /// the Barracks spent that same money again and the plan's later buckets went short: the plan stopped fitting.
    /// </summary>
    [Test]
    public void MoneyPilingUpAddsTheStylesProducersAndLeavesAFittedPlansMoneyAlone()
    {
        const double payAt = 60.0;
        var builder = new BuilderManager();
        var production = new ProductionManager();
        var (world, c, pay) = PlanFirst(barracks: 8, bank: 11000f, net: 0f, payAt, builder, production);
        int2 home = world.Sites[0];
        for (int i = 0; i < 4; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)home + new float2(-4 + i, -4));
        int Producers() => ArmyMakeup.ProducerTypes.Sum(t => world.Count(world.Ai, t));
        world.Run(world.Brain.Context.Policy.BankSeconds - 5.0);
        Assert.That(Producers(), Is.EqualTo(8), "not banked yet: no producer without a plan");
        var watch = Watch(world, c, until: 80.0);
        Assert.That(Producers(), Is.GreaterThan(8), "money piling up adds a producer");
        Assert.That(world.Count(world.Ai, BuildingType.HeavyFactory) + world.Count(world.Ai, BuildingType.SiegeWorkshop), Is.GreaterThan(0),
            "the type furthest under its share of the style's producers comes first (the Rusher has eight Barracks)");
        Assert.That(production.IdleUnits, Is.GreaterThan(0), "and the idle Barracks were fed");
        AssertPlanKept(watch, pay, payAt);
    }

    // ---- I3: the producer reflex's gate at each payment ----

    /// <summary>
    /// Review I3: the producer reflex's step is made while money piles up, and its search goes on over thinks (no free
    /// production plot, one placement try a think). The bank then falls under <c>BankHigh</c>: its next payment is refused
    /// by its gate, and three refusals time the step out. Before, each payment checked only what was free, the search went
    /// on, and a producer was placed with the money gone.
    /// </summary>
    [Test]
    public void TheProducerReflexChecksItsGateAtEachPaymentAndTimesOut()
    {
        var world = new AiSandbox(256, 5);
        var builder = new BuilderManager();
        world.Game.Ai.Play.PlacementTriesPerThink = 1;
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, builder, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 at = world.Buildings.Single(b => b.Id == hq).Anchor;
        world.AddBuilding(world.Ai, BuildingType.Barracks, at + new int2(9, 0));
        for (int i = 0; i < 4; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)at + new float2(-4 + i, -4));
        world.Resources = 50000f;
        world.State = GameState.Playing;
        world.RevealAll();
        int Producers() => ArmyMakeup.ProducerTypes.Sum(t => world.Count(world.Ai, t));
        world.Run(5.0);
        DropPlots(world);
        world.Run(world.Brain.Context.Policy.BankSeconds);
        Assert.That(Producers(), Is.EqualTo(1), "the test means something: the reflex's search is still going on");
        world.Resources = 900f; // under BankHigh: money no longer piles up
        world.Run(60.0);
        Assert.That(Producers(), Is.EqualTo(1), "no producer placed once the money stopped piling up");
        Assert.That(builder.PlaceStepsFailed, Is.GreaterThanOrEqualTo(1), "the refused payments timed the step out");
    }

    // ---- M2: a counted region lost and taken again ----

    [Test]
    public void ARegionTakenAgainAfterItWasLostCountsAsBuiltAgain()
    {
        var economy = new EconomyManager();
        var (world, c, _, _) = Loop(ObjectiveKind.TakeRegion, economy);
        bool propose = true;
        int taken = -1, miner = 0;
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) =>
            {
                if (!propose) return;
                int home = ai.State.RegionAt(ai.State.Home);
                int region = Enumerable.Range(0, ai.View.Regions.Length).First(r => r != home);
                if (taken < 0)
                {
                    // Review R2-3: the first take's region stands (claimed, with a Miner of its own): a counted region that
                    // stands stays counted, so a Standing that always said no fails below.
                    taken = region;
                    ai.State.PlanRegions[region] = 1;
                    miner = world.AddBuilding(world.Ai, BuildingType.Miner, ai.View.Regions[region].Centre);
                }
                cm.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, 1f, ai.View.Regions[region].Centre, region);
            },
        };
        world.Run(5.0);
        Assert.That(economy.ExpansionsBuilt, Is.EqualTo(1), "its first take ended Done");
        propose = false; // rounds without it, its region standing
        world.Run(4.0);
        Assert.That(economy.ExpansionsLost, Is.Zero, "a counted region that stands (claimed, its Miner up) is not lost");
        // Its Miner falls and its claim goes: no longer standing, the region is lost.
        world.Buildings.RemoveAll(b => b.Id == miner);
        world.Brain.Context.State.PlanRegions.Remove(taken);
        world.Run(4.0);
        Assert.That(economy.ExpansionsLost, Is.EqualTo(1), "its Miner gone and unclaimed: lost");
        propose = true;
        world.Run(7.0); // two ambition rounds: started, then Done
        Assert.That(c.StartedByKind[ObjectiveKind.TakeRegion], Is.EqualTo(2), "taken again");
        Assert.That(economy.ExpansionsStarted, Is.EqualTo(2));
        Assert.That(economy.ExpansionsBuilt, Is.EqualTo(2), "a region lost and taken again counts as built again");
    }

    // ---- M3: a step that owes units already queued ----

    [Test]
    public void IdleProducersAreFedWhileAStepsUnitsAreAllQueued()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 at = world.Buildings.Single(b => b.Id == hq).Anchor;
        for (int i = 0; i < 3; i++) world.AddBuilding(world.Ai, BuildingType.Barracks, at + new int2(9, -6 + 5 * i));
        world.Resources = 20000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(world.Brain.Context.Policy.BankSeconds + 10.0); // the reflex is filling the Barracks
        var production = world.Brain.Manager<ProductionManager>();
        var o = new Objective { Id = 7, Kind = ObjectiveKind.Army, Value = 1f, State = ObjectiveState.Running };
        var step = new Step { Kind = StepKind.Produce, Unit = UnitType.Flamethrower, Building = BuildingType.Barracks, Count = 12 };
        StepState state = StepState.Waiting;
        int fedFrom = -1, fedTo = -1;
        int Flamethrowers() => world.Units.Count(u => u.OwnerId == world.Ai && u.Type == UnitType.Flamethrower);
        int before = Flamethrowers();
        for (int i = 0; i < 60 && state != StepState.Done; i++)
        {
            world.Run(0.5);
            state = production.Run(world.Brain.Context, o, step);
            // Units the step still owes (the reflex's Flamethrowers count for it too), and what is queued of them.
            int owed = step.Count - (Flamethrowers() - before);
            int queued = world.Buildings.Where(b => b.OwnerId == world.Ai && b.Producing == UnitType.Flamethrower).Sum(b => b.Queued);
            if (owed <= 1 || state == StepState.Done) continue; // the step's last unit: it is about to end either way
            if (fedFrom < 0) { if (queued >= owed) fedFrom = production.IdleUnits; }
            else fedTo = production.IdleUnits;
        }
        Assert.That(state, Is.EqualTo(StepState.Done), "the step made its units");
        Assert.That(fedFrom, Is.GreaterThanOrEqualTo(0), "the test means something: all the step's units were queued while it still owed some");
        Assert.That(fedTo, Is.GreaterThan(fedFrom), "the other Barracks were fed while the step's units were all queued");
    }

    // ---- M4: an Army whose units only lost health ----

    [Test]
    public void ADoneArmyWhoseUnitsOnlyLostSomeHealthIsNotRestarted()
    {
        var (world, c, _, _) = Loop(ObjectiveKind.Army);
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, 1f, new int2(10, 10), owner: world.Enemy, strength: 300f) };
        for (int i = 0; i < 6; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)world.Sites[0] + new float2(5 + i, 5));
        world.Run(4.0);
        Assert.That(c.Finished, Is.EqualTo(1), "Done: it holds the strength");
        for (int i = 0; i < world.Units.Count; i++)
        {
            AiUnit u = world.Units[i];
            if (u.OwnerId != world.Ai || u.Type != UnitType.Tank) continue;
            u.Health = u.MaxHealth * 0.6f;
            world.Units[i] = u;
        }
        world.Run(9.0);
        Assert.That(c.StartedByKind[ObjectiveKind.Army], Is.EqualTo(1), "60% of its strength left is within the retreat line's margin: not started again");
    }

    // ---- M5: the placement budget, and the reflex's Builders in the projection ----

    /// <summary>A plan that waits until <c>At</c>, then places a Radar at home (no plot: a search).</summary>
    private sealed class RadarLater : IMethod
    {
        public double At;
        public string Name => "RadarLater";
        public ObjectiveKind For => ObjectiveKind.Capability;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => 1f;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            double at = At;
            p.Add(new Step { Kind = StepKind.WaitUntil, Until = a => a.Now >= at, Needs = new Needs { Seconds = (float)math.max(1.0, at - ai.Now) }, ShareKey = 401, Text = "wait" });
            Step place = MethodBase.Place(ai, BuildingType.Radar, (int2)math.floor(ai.State.Home), 1);
            place.After = 0;
            p.Add(place);
            return p;
        }
    }

    [Test]
    public void APlansPlaceStepSearchesBeforeTheProducerReflex()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.Game.Ai.Play.PlacementTriesPerThink = 1;
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, c, new BuilderManager(), new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        double planAt = world.Brain.Context.Policy.BankSeconds + 3.0;
        var lib = new MethodLibrary(); lib.Add(new RadarLater { At = planAt });
        c.Methods = lib;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => { if (cm.Finished == 0) cm.Propose(ObjectiveKind.Capability, AmbitionKind.Prosper, 1f, (int2)math.floor(ai.State.Home)); } };
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 at = world.Buildings.Single(b => b.Id == hq).Anchor;
        world.AddBuilding(world.Ai, BuildingType.Barracks, at + new int2(9, 0));
        for (int i = 0; i < 4; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)at + new float2(-4 + i, -4));
        world.Game.Resources.PassiveGenerationRate = 200f;
        world.Resources = 50000f;
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(5.0);
        DropPlots(world);
        double radarAt = double.NaN, producerAt = double.NaN;
        while (world.Time < 200.0 && (double.IsNaN(radarAt) || double.IsNaN(producerAt)))
        {
            world.Run(0.25);
            if (double.IsNaN(radarAt) && world.Count(world.Ai, BuildingType.Radar) > 0) radarAt = world.Time;
            if (double.IsNaN(producerAt) && ArmyMakeup.ProducerTypes.Sum(t => world.Count(world.Ai, t)) > 1) producerAt = world.Time;
        }
        Assert.That(radarAt, Is.Not.NaN, "the plan's Radar was placed");
        Assert.That(radarAt, Is.GreaterThan(planAt), "the test means something: the plan's step came due after the reflex started searching");
        // Review R2-2: the reflex still gets its producer after the Radar (a reflex left with no tries for good failed nothing).
        Assert.That(producerAt, Is.Not.NaN, "the producer reflex placed its producer too");
        Assert.That(radarAt, Is.LessThanOrEqualTo(producerAt),
            $"the plan's step searched first (Radar at {radarAt:0.0} s, the reflex's producer at {producerAt:0.0} s)");
    }

    [Test]
    public void TheProducerReflexsBlueprintHoldsItsBuildersInTheProjection()
    {
        var (world, c, _) = PlanFirst(barracks: 1, bank: 50000f, net: 200f, payAt: 200.0, new BuilderManager(), new ProductionManager());
        int2 home = world.Sites[0];
        for (int i = 0; i < 4; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)home + new float2(-4 + i, -4));
        int builders = world.Units.Count(u => u.OwnerId == world.Ai && u.Type == UnitType.Builder);
        int held = -1;
        while (world.Time < 90.0 && held < 0)
        {
            world.Run(world.Brain.ThinkSeconds);
            bool blueprint = world.Buildings.Any(b => b.OwnerId == world.Ai && SpawnerRules.IsProducer(b.Type) && b.Type != BuildingType.Base && b.Progress < 100 && b.Progress > 10);
            if (blueprint) held = builders - c.Projection.BuildersAt(world.Time);
        }
        Assert.That(held, Is.GreaterThanOrEqualTo(0), "the test means something: the reflex placed a producer while the plan ran");
        Assert.That(held, Is.GreaterThan(0), "the reflex's blueprint holds Builders in the projection");
    }

    // ---- R2-1: the reflex's Builders after the plans, once its blueprint exists ----

    /// <summary>
    /// Review R2-1: while the producer reflex's step searches (no free production plot, one placement try a think) no
    /// blueprint of it exists, and it holds no Builders in the projection. Before, its <c>BuildersPerBlueprint</c> Builders
    /// were held from the step's start, ahead of every plan (a Defend's turret came due a bucket late at each think).
    /// </summary>
    [Test]
    public void TheProducerReflexHoldsNoBuildersBeforeItsBlueprintExists()
    {
        var builder = new BuilderManager();
        var (world, c, _) = PlanFirst(barracks: 1, bank: 50000f, net: 200f, payAt: 200.0, builder, new ProductionManager());
        world.Game.Ai.Play.PlacementTriesPerThink = 1;
        int2 home = world.Sites[0];
        for (int i = 0; i < 4; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)home + new float2(-4 + i, -4));
        world.Run(5.0);
        DropPlots(world);
        AiState state = world.Brain.Context.State;
        int searching = 0;
        while (world.Time < 60.0)
        {
            world.Run(world.Brain.ThinkSeconds);
            if (!builder.ReflexStepExists || ReflexBlueprint(world)) continue;
            searching++;
            Assert.That(c.Projection.BuildersAt(world.Time), Is.EqualTo(state.Builders.Count), $"no Builder held at {world.Time:0.0} s: its blueprint doesn't exist yet");
        }
        Assert.That(searching, Is.GreaterThan(0), "the test means something: the reflex's step searched over thinks");
    }

    /// <summary>A plan whose one step needs every Builder it has (a Scout step the <see cref="DueExecutor"/> finishes).</summary>
    private sealed class AllBuilders : IMethod
    {
        public string Name => "AllBuilders";
        public ObjectiveKind For => ObjectiveKind.Capability;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => 1f;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int n = ai.State.Builders.Count;
            p.Add(new Step { Kind = StepKind.Scout, Needs = new Needs { Builders = n, BuilderSeconds = 20f * n, Seconds = 20f }, ShareKey = 501, Text = "every Builder" });
            return p;
        }
    }

    /// <summary>Finishes a step when it first runs and records when.</summary>
    private sealed class DueExecutor : IStepExecutor
    {
        public double RanAt = double.NaN;
        public bool Handles(StepKind kind) => kind == StepKind.Scout;
        public StepState Run(AiContext ai, Objective o, Step s)
        {
            if (double.IsNaN(RanAt)) RanAt = ai.Now;
            return StepState.Done;
        }
        public void Release(AiContext ai, Objective o, Step s) { }
    }

    /// <summary>
    /// Review R2-1: the reflex's blueprint holds its Builders after the plans are fitted. A plan proposed while the blueprint
    /// is built, whose step needs every Builder, comes due at once. Before, the reflex was reserved first and the step was
    /// put after the blueprint's estimate.
    /// </summary>
    [Test]
    public void APlansStepGetsItsBuildersBeforeTheReflexsBlueprint()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var builder = new BuilderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, c, builder, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        var due = new DueExecutor();
        c.Register(due);
        var lib = new MethodLibrary(); lib.Add(new AllBuilders());
        c.Methods = lib;
        bool go = false;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => { if (go && cm.Finished == 0) cm.Propose(ObjectiveKind.Capability, AmbitionKind.Prosper, 1f, (int2)math.floor(ai.State.Home)); } };
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 at = world.Buildings.Single(b => b.Id == hq).Anchor;
        world.AddBuilding(world.Ai, BuildingType.Barracks, at + new int2(9, 0));
        for (int i = 0; i < 4; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)at + new float2(-4 + i, -4));
        world.Game.Resources.PassiveGenerationRate = 200f;
        world.Resources = 50000f;
        world.State = GameState.Playing;
        world.RevealAll();
        double goAt = double.NaN;
        while (world.Time < 120.0 && double.IsNaN(goAt))
        {
            world.Run(world.Brain.ThinkSeconds);
            if (builder.ReflexWork(world.Brain.Context, out _)) { go = true; goAt = world.Time; }
        }
        Assert.That(goAt, Is.Not.NaN, "the reflex placed a producer");
        bool building = false;
        while (world.Time < goAt + 60.0 && double.IsNaN(due.RanAt))
        {
            world.Run(world.Brain.ThinkSeconds);
            building = ReflexBlueprint(world);
        }
        Assert.That(due.RanAt, Is.Not.NaN, "the plan's step ran");
        Assert.That(due.RanAt - goAt, Is.LessThanOrEqualTo(world.Game.Ai.Commander.AmbitionSeconds + 2.0 * world.Brain.ThinkSeconds),
            "the plan's step came due as soon as it was chosen: the plans are fitted before the reflex's blueprint");
        Assert.That(building, Is.True, "the test means something: the reflex's blueprint was still being built");
    }

    /// <summary>True while a producer blueprint of its own (not its HQ) is unfinished.</summary>
    private static bool ReflexBlueprint(AiSandbox world) =>
        world.Buildings.Any(b => b.OwnerId == world.Ai && SpawnerRules.IsProducer(b.Type) && b.Type != BuildingType.Base && b.Progress < 100);

    // ---- M7: KeepProducers is timed ----

    [Test]
    public void TheProducerReflexIsTimedInTheBuildersParts()
    {
        var world = new AiSandbox(256, 5);
        var builder = new BuilderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, builder);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(2.0);
        Assert.That(builder.PartMs.ContainsKey("producers"), Is.True, "perf.part shows the producer reflex's time");
    }

    // ---- the plans-first rig (review I4) ----

    /// <summary>Pays a step's money when it runs (standing in for a turret's Place step) and records when.</summary>
    private sealed class PayExecutor : IStepExecutor
    {
        public AiSandbox World;
        public double PaidAt = double.NaN;
        public bool Handles(StepKind kind) => kind == StepKind.Scout;
        public StepState Run(AiContext ai, Objective o, Step s)
        {
            if (!double.IsNaN(PaidAt)) return StepState.Done;
            if (!ai.State.TrySpend(s.Needs.Money, 0f)) return StepState.Running;
            World.Resources -= s.Needs.Money;
            PaidAt = ai.Now;
            return StepState.Done;
        }
        public void Release(AiContext ai, Objective o, Step s) { }
    }

    /// <summary>
    /// A plan that reserves money and a producer: a wait until <c>PayAt</c>, then a turret's 400 (a Scout step the
    /// <see cref="PayExecutor"/> pays) and a Produce step of four Flamethrowers on Barracks.
    /// </summary>
    private sealed class Reserving : IMethod
    {
        public double PayAt;
        public string Name => "Reserving";
        public ObjectiveKind For => ObjectiveKind.Capability;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => 1f;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            double at = PayAt;
            p.Add(new Step { Kind = StepKind.WaitUntil, Until = a => a.Now >= at, Needs = new Needs { Seconds = (float)math.max(1.0, at - ai.Now) }, ShareKey = 301, Text = "wait" });
            p.Add(new Step { Kind = StepKind.Scout, After = 0, Needs = new Needs { Money = 400f, Seconds = 1f }, ShareKey = 302, Text = "a turret's 400" });
            p.Add(new Step
            {
                Kind = StepKind.Produce, After = 0, Unit = UnitType.Flamethrower, Count = 4, Building = BuildingType.Barracks, ShareKey = 303, Text = "four Flamethrowers",
                Needs = new Needs { Money = 4 * ai.State.CostOf(UnitType.Flamethrower), Unit = UnitType.Flamethrower, Units = 4, Producer = BuildingType.Barracks, Seconds = 6f },
            });
            return p;
        }
    }

    /// <summary>
    /// A playing Hard Rusher (Speed 1, Mistakes 0) with the commander and the given managers, an HQ, <paramref name="barracks"/>
    /// Barracks, <paramref name="bank"/> money and income of their upkeep plus <paramref name="net"/>; its one objective's
    /// plan is <see cref="Reserving"/>.
    /// </summary>
    private static (AiSandbox world, CommanderManager c, PayExecutor pay) PlanFirst(int barracks, float bank, float net, double payAt, params IAiManager[] more)
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, new IAiManager[] { c }.Concat(more).ToArray());
        world.Brain.SetDials(1f, 0f);
        var pay = new PayExecutor { World = world };
        c.Register(pay);
        var lib = new MethodLibrary(); lib.Add(new Reserving { PayAt = payAt });
        c.Methods = lib;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => { if (cm.Finished == 0) cm.Propose(ObjectiveKind.Capability, AmbitionKind.Prosper, 1f, (int2)math.floor(ai.State.Home)); } };
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 at = world.Buildings.Single(b => b.Id == hq).Anchor;
        for (int i = 0; i < barracks; i++) world.AddBuilding(world.Ai, BuildingType.Barracks, at + new int2(10 + 4 * (i % 5), -8 + 4 * (i / 5)));
        world.Game.Resources.PassiveGenerationRate = barracks * world.Game.Buildings[BuildingType.Barracks].RunningCost + net;
        world.Resources = bank;
        world.State = GameState.Playing;
        world.RevealAll();
        return (world, c, pay);
    }

    private sealed class Watched
    {
        public float Lowest = float.MaxValue;
        public double LowestAt;
        public Objective Objective;
        public string Unfit;
    }

    /// <summary>
    /// Runs a think at a time until <paramref name="until"/>, watching the bank less what is queued on its producers and
    /// whether its objective's plan stays fitted (every step not yet under way holds its reservation).
    /// </summary>
    private static Watched Watch(AiSandbox world, CommanderManager c, double until)
    {
        var w = new Watched();
        while (world.Time < until)
        {
            world.Run(world.Brain.ThinkSeconds);
            float queued = world.Buildings.Where(b => b.OwnerId == world.Ai && b.Progress >= 100 && b.Queued > 0 && b.Producing != UnitType.None)
                .Sum(b => b.Queued * world.Game.Units[b.Producing].UpfrontCost);
            if (world.Resources - queued < w.Lowest) { w.Lowest = world.Resources - queued; w.LowestAt = world.Time; }
            w.Objective ??= c.All.FirstOrDefault(o => o.Kind == ObjectiveKind.Capability);
            Objective obj = w.Objective;
            if (w.Unfit != null || obj == null || !obj.Running || obj.Plan == null) continue;
            foreach (Step s in obj.Plan.Steps)
                if (!s.Done && s.State != StepState.Running && !s.Reserved) { w.Unfit = $"{s.Text} unreserved at {world.Time:0.0} s"; break; }
        }
        return w;
    }

    /// <summary>The plan stayed fitted, paid its 400 when due and made its four Flamethrowers.</summary>
    private static void AssertPlanKept(Watched w, PayExecutor pay, double payAt)
    {
        Assert.That(w.Objective, Is.Not.Null, "the plan's objective started");
        Assert.That(w.Unfit, Is.Null, "the reflexes left the plan's reservation alone: it stayed fitted");
        Assert.That(pay.PaidAt, Is.Not.NaN, "the plan's 400 was paid");
        Assert.That(pay.PaidAt, Is.LessThanOrEqualTo(payAt + 2.0), "the plan's 400 was there when its step came due");
        Assert.That(w.Objective.Plan == null || w.Objective.Plan.Steps.All(s => s.Done), Is.True, "its Produce step made its four");
    }

    /// <summary>Drops the home layout's plots, so a building goes where a placement search finds room.</summary>
    private static void DropPlots(AiSandbox world)
    {
        BaseLayout home = world.Brain.Context.Layouts.Home;
        Assert.That(home, Is.Not.Null, "the home layout is drawn");
        foreach (Plot p in home.Plots) p.Dropped = true;
    }
}
