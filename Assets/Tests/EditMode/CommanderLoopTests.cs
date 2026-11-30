using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;

/// <summary>v0.21.3 §6: objectives start, plan, run, repair, switch method and end with a reason.</summary>
public class CommanderLoopTests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    private sealed class FakeAmbitions : Ambitions
    {
        public System.Action<AiContext, CommanderManager> Do;
        public override void Think(AiContext ai, CommanderManager c) => Do?.Invoke(ai, c);
    }

    private sealed class Flag : IAssumption
    {
        public bool Value = true;
        public string Name => "flag";
        public bool Holds(AiContext ai, Objective o) => Value;
    }

    private sealed class FakeMethod : IMethod
    {
        public string Name { get; set; } = "A";
        public float W = 1f;
        public int Steps = 2;
        public float Money = 0f;
        public float Seconds = 5f;
        public readonly Flag Flag = new Flag();
        public ObjectiveKind Kind = ObjectiveKind.Know;
        public ObjectiveKind For => Kind;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => W;
        public Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            for (int i = 0; i < Steps; i++) p.Add(new Step { Kind = StepKind.Scout, After = i - 1, Needs = new Needs { Money = Money, Seconds = Seconds }, ShareKey = 100 + i, Text = $"step {i}" });
            return p;
        }
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[] { Flag };
    }

    private sealed class FakeExecutor : IStepExecutor
    {
        public StepState Result = StepState.Done;
        public int Runs, Releases;
        public bool Handles(StepKind kind) => kind == StepKind.Scout;
        public StepState Run(AiContext ai, Objective o, Step s) { Runs++; return Result; }
        public void Release(AiContext ai, Objective o, Step s) => Releases++;
    }

    private static (AiSandbox world, CommanderManager c, FakeExecutor exec, FakeMethod a, FakeMethod b) Setup(float speed = 1f, float mistakes = 0f)
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c);
        world.Brain.SetDials(speed, mistakes);
        var exec = new FakeExecutor();
        c.Register(exec);
        var a = new FakeMethod { Name = "A", W = 2f };
        var b = new FakeMethod { Name = "B", W = 1f };
        var lib = new MethodLibrary(); lib.Add(a); lib.Add(b);
        c.Methods = lib;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, new int2(10, 10)) };
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.State = GameState.Playing;
        return (world, c, exec, a, b);
    }

    [Test]
    public void AnObjectiveStartsWithItsBestMethodAndFinishes()
    {
        var (world, c, exec, a, _) = Setup();
        world.Run(10.0);
        Assert.AreEqual(1, c.Started);
        Assert.AreEqual(1, c.Finished);
        Assert.AreEqual(2, exec.Runs);
        Assert.AreEqual(ObjectiveEnd.Done, c.All[0].End);
        Assert.AreEqual("A", c.All[0].Plan.Method.Name);
    }

    [Test]
    public void ABrokenAssumptionSwitchesMethodKeepingDoneSteps()
    {
        var (world, c, exec, a, b) = Setup();
        exec.Result = StepState.Running;
        world.Run(4.0);
        Objective o = c.Find(ObjectiveKind.Know);
        o.Plan.Steps[0].State = StepState.Done;
        a.Flag.Value = false;
        world.Run(4.0);
        Assert.AreEqual("B", o.Plan.Method.Name);
        Assert.True(o.Plan.Steps[0].Done, "step 0 shares its key: kept across the switch");
        Assert.AreEqual(1, c.Switches);
    }

    [Test]
    public void WhenNoMethodHoldsTheObjectiveDrops()
    {
        var (world, c, exec, a, b) = Setup();
        exec.Result = StepState.Running;
        world.Run(4.0);
        a.Flag.Value = false; b.Flag.Value = false;
        world.Run(8.0);
        Assert.AreEqual(1, c.Dropped);
        Assert.That(c.Ends.TryGetValue(ObjectiveEnd.NoMethod, out int n) && n == 1, "dropped for NoMethod");
    }

    [Test]
    public void AFailedStepIsRetriedThenTreatedAsBroken()
    {
        var (world, c, exec, _, _) = Setup();
        exec.Result = StepState.Failed;
        world.Run(10.0);
        Assert.GreaterOrEqual(c.Repairs, 2);
        Assert.GreaterOrEqual(c.Switches, 1);
    }

    [Test]
    public void PlanStepsLimitTheWorkAThink()
    {
        var (world, c, _, _, _) = Setup(speed: -10f); // PlanSteps resolves to 1
        c.Ambitions = new FakeAmbitions
        {
            Do = (ai, cm) => { for (int i = 0; i < 6; i++) cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f + i, new int2(10 + i, 10), target: i + 1); },
        };
        world.Run(2.0); // one think (a think every 10 s at this speed)
        Assert.AreEqual(6, c.Started, "the think happened and started all six");
        int planned = 0;
        foreach (Objective o in c.All) if (o.Plan != null) planned++;
        Assert.AreEqual(1, planned, "one plan step: one method tried, for one objective");
        Assert.LessOrEqual(c.StepsSpentLastThink, 1);
    }

    [Test]
    public void ADefendProposedAgainStartsAtOnceAfterEnding()
    {
        var (world, c, exec, _, _) = Setup();
        exec.Result = StepState.Running; // its plan never completes: not proposed, it ends Done (stall 1: its attack is over)
        c.Methods.Add(new FakeMethod { Name = "D", Kind = ObjectiveKind.Defend });
        bool attacked = true;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => { if (attacked) cm.Propose(ObjectiveKind.Defend, AmbitionKind.Survive, 1f, new int2(10, 10)); } };
        world.Run(1.0); // round at 0.05: Defend starts
        Assert.True(c.Running(ObjectiveKind.Defend));
        attacked = false;
        world.Run(3.0); // round at 3.05: not proposed, ends
        Assert.False(c.Running(ObjectiveKind.Defend));
        Assert.AreEqual(1, c.Ends.GetValueOrDefault(ObjectiveEnd.Done));
        attacked = true;
        world.Run(3.0); // round at 6.05: proposed again, well inside RestSeconds
        Assert.True(c.Running(ObjectiveKind.Defend), "Defend always runs: its key never rests");
        Assert.AreEqual(2, c.StartedByKind[ObjectiveKind.Defend]);
    }

    [Test]
    public void AnUnaffordablePlanWaitsInsteadOfStarting()
    {
        var (world, c, exec, a, b) = Setup();
        a.Money = 1e9f; b.Money = 1e9f;
        world.Resources = 0f;
        world.Run(6.0);
        Assert.AreEqual(0, exec.Runs);
        Assert.Greater(c.Projection.Failures, 0);
    }

    [Test]
    public void APlanLongerThanTheHorizonStarts()
    {
        var (world, c, exec, a, _) = Setup();
        exec.Result = StepState.Running;
        a.Steps = 3; a.Seconds = 120f; // 360 s against a 240 s horizon
        world.Run(1.0);
        Objective o = c.Find(ObjectiveKind.Know);
        Assert.NotNull(o);
        Assert.NotNull(o.Plan, "a plan whose last step starts past the horizon still fits");
        Assert.AreEqual("A", o.Plan.Method.Name);
        Assert.AreEqual(StepState.Running, o.Plan.Steps[0].State, "its first step was dispatched");
        Assert.Greater(exec.Runs, 0);
        Assert.AreEqual(0, c.Projection.Failures, "a step past the horizon is not a fit failure");
        Assert.That(o.Deadline - o.Started, Is.GreaterThan(360.0), "the deadline counts the estimated last step");
    }

    [Test]
    public void AStepPastTheHorizonIsEstimatedThenReserved()
    {
        var (world, c, exec, a, _) = Setup();
        exec.Result = StepState.Running;
        a.Steps = 3; a.Seconds = 120f;
        world.Run(1.0);
        Plan plan = c.Find(ObjectiveKind.Know).Plan;
        Step second = plan.Steps[1], third = plan.Steps[2];
        Assert.True(second.Reserved, "the second step starts inside the horizon");
        Assert.False(third.Reserved, "the third starts past it: estimated only");
        Assert.AreEqual(second.Finish, third.Start, 1e-6, "estimated right after the step it follows");
        Assert.AreEqual(third.Start + 120.0, third.Finish, 1e-6);
        world.Run(20.0); // its start comes inside the horizon
        Assert.True(third.Reserved, "reserved once it falls inside the horizon");
        Assert.AreEqual(StepState.Running, plan.Steps[0].State);
        Assert.AreSame(plan, c.Find(ObjectiveKind.Know).Plan);
    }

    // ---- v0.21.3 Task 3.4: ambitions (need phase 4's methods: Task 4.9 removes the ignores) ----

    [Test]
    public void TheStyleAmbitionNamesFollowAmbitionKind()
    {
        Assert.That(AiStyleConfig.AmbitionNames, Is.EqualTo(System.Enum.GetNames(typeof(AmbitionKind))));
    }

    [Test]
    public void EliminateStaysUnderTwiceItsWeightWithAnHqAndNoArmy()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher);
        world.ThinkNow(); world.Run(2.0);
        world.State = GameState.Playing;
        world.AddBuilding(world.Enemy, BuildingType.Base, world.Sites[1]);
        for (int i = 0; i < 10; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)world.Sites[0] + new float2(4 + i % 5, 4 + i / 5));
        world.RevealAll();
        world.SeeAll = true; // its side sees their HQ (RevealAll only explores): an enemy it knows nothing of counts as its equal
        world.Run(6.0);
        AiStyleConfig style = world.Brain.Context.Style;
        float weight = world.Game.Ai.Commander.Ambitions.Eliminate.Base * style.AmbitionLeanOf((int)AmbitionKind.Eliminate) * style.OpeningOf((int)AmbitionKind.Eliminate);
        float value = world.Brain.Context.Commander.AmbitionValue(AmbitionKind.Eliminate);
        Assert.Less(value, 2f * weight, "2r / (1 + r) stays under 2 however weak the enemy");
        Assert.Greater(value, weight, "ten Tanks against an HQ with no army is better than parity");
    }

    [Test]
    public void AFarScoutInTheOpeningHoldsNoLane()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced);
        world.ThinkNow(); world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        world.AddUnit(world.Enemy, UnitType.Scout, (float2)world.Sites[1]);
        world.Run(10.0);
        Assert.AreEqual(0, world.Brain.Context.Commander.StartedByKind.GetValueOrDefault(ObjectiveKind.HoldLane));
        Assert.AreEqual(0f, world.Brain.Context.Commander.AmbitionValue(AmbitionKind.Survive) - world.Game.Ai.Commander.Ambitions.Survive.Base * world.Brain.Context.Style.AmbitionLeanOf((int)AmbitionKind.Survive), 1e-4f,
            "one Scout is under ThreatMin: no lane threat");
    }

    [Test]
    public void ThreatOnALaneRaisesSurviveAndProposesHoldLane()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced);
        world.ThinkNow(); world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(5.0);
        float calm = world.Brain.Context.Commander.AmbitionValue(AmbitionKind.Survive);
        // Its HQ stands at the start option it chose (not always the first site): the enemy comes at that one.
        float2 home = world.Brain.Context.State.Home;
        int2 far = world.Sites.OrderByDescending(s => math.distancesq((float2)s, home)).First();
        world.AddBuilding(world.Enemy, BuildingType.Base, far);
        for (int i = 0; i < 20; i++) world.AddUnit(world.Enemy, UnitType.Tank, home + new float2(18 + i % 5, 4 + i / 5));
        world.SeeAll = true; // its side sees them (RevealAll only explores; its HQ alone doesn't see 18 tiles out)
        world.Run(6.0);
        Assert.Greater(world.Brain.Context.Commander.AmbitionValue(AmbitionKind.Survive), calm);
        Assert.True(world.Brain.Context.Commander.Running(ObjectiveKind.Defend) || world.Brain.Context.Commander.Running(ObjectiveKind.HoldLane));
    }

    [Test]
    public void LowIncomeEarlyRaisesProsperAndProposesTakeRegion()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Expander);
        world.ThinkNow(); world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(60.0);
        Assert.Greater(world.Brain.Context.Commander.StartedByKind.GetValueOrDefault(ObjectiveKind.TakeRegion), 0);
    }

    /// <summary>
    /// Ambition values (a Hard Rusher with a 2M bank never started a Destroy base in 40 minutes): Prosper's bank term
    /// saturates, <c>BankWeight × bank / (bank + BankRef)</c>, so Prosper stays under its leaning × (Base + BankWeight)
    /// however large the bank, comparable with Eliminate's (under 2 × Base). Unbounded (bank / BankRef) a 2M bank made it
    /// about 200, and its Take regions took every objective slot.
    /// </summary>
    [Test]
    public void ProsperStaysBoundedWithAHugeBank()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher);
        world.ThinkNow(); world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        world.Resources = 2000000f;
        AiAmbitionsConfig cfg = world.Game.Ai.Commander.Ambitions;
        world.Run(cfg.OpeningSeconds + 5.0); // past the opening's factors
        float lean = world.Brain.Context.Style.AmbitionLeanOf((int)AmbitionKind.Prosper);
        float value = world.Brain.Context.Commander.AmbitionValue(AmbitionKind.Prosper);
        Assert.That(world.Resources, Is.GreaterThan(1000000f), "the test means something: the bank is still huge");
        Assert.That(value, Is.LessThanOrEqualTo(lean * (cfg.Prosper.Base + cfg.Prosper.BankWeight) + 1e-4f), "the bank term is bounded by BankWeight");
        Assert.That(value, Is.GreaterThanOrEqualTo(lean * cfg.Prosper.BankWeight * 0.99f), "a huge bank brings the bank term to its bound");
    }

    [Test]
    public void AStyleLeansOnItsAmbitions()
    {
        float Eliminate(AiStyle style)
        {
            var world = new AiSandbox(256, 5);
            world.MakeBrain(AiDifficulty.Hard, style);
            world.ThinkNow(); world.Run(2.0);
            world.State = GameState.Playing;
            world.AddBuilding(world.Enemy, BuildingType.Base, world.Sites[1]);
            // An army of its own, and their HQ in sight: with no army Eliminate is 0 for every style (2r / (1 + r)).
            for (int i = 0; i < 6; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)world.Sites[0] + new float2(4 + i % 3, 4 + i / 3));
            world.RevealAll();
            world.SeeAll = true;
            world.Run(10.0);
            return world.Brain.Context.Commander.AmbitionValue(AmbitionKind.Eliminate);
        }
        Assert.Greater(Eliminate(AiStyle.Rusher), Eliminate(AiStyle.Turtle));
    }

    [Test]
    public void AWaitUntilStepIsDoneOnlyOnceItsConditionHolds()
    {
        var (world, c, exec, a, b) = Setup();
        bool flip = false;
        var wait = new WaitMethod { Flag = () => flip };
        var lib = new MethodLibrary(); lib.Add(wait);
        c.Methods = lib;
        world.Run(10.0);
        Objective o = c.All[0];
        Assert.That(o.Plan, Is.Not.Null);
        Step w = o.Plan.Steps[1];
        Assert.That(w.Kind, Is.EqualTo(StepKind.WaitUntil));
        Assert.That(w.State, Is.EqualTo(StepState.Running), "the first step is done, the wait is under way");
        Assert.That(o.Plan.Steps[0].Done, Is.True);
        Assert.That(c.Finished, Is.EqualTo(0));
        flip = true;
        world.Run(3.0);
        Assert.That(w.Done, Is.True, "done once the flag flipped");
        Assert.That(c.Finished, Is.EqualTo(1));
    }

    private sealed class WaitMethod : IMethod
    {
        public System.Func<bool> Flag;
        public string Name => "W";
        public ObjectiveKind For => ObjectiveKind.Know;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => 1f;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            p.Add(new Step { Kind = StepKind.Scout, After = -1, Needs = new Needs { Seconds = 1f }, ShareKey = 1, Text = "go" });
            p.Add(new Step { Kind = StepKind.WaitUntil, After = 0, Needs = new Needs { Seconds = 1f }, ShareKey = 2, Until = ai2 => Flag(), Text = "wait" });
            return p;
        }
    }

    // ---------- alarms start a Defend (v0.21.3 §6.4, Task 5.5) ----------

    private static (AiSandbox world, CommanderManager c, AlarmManager alarms) AlarmSetup(float mistakes, bool realAmbitions = false)
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var alarms = new AlarmManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, alarms);
        world.Brain.SetDials(1f, mistakes);
        c.Register(new FakeExecutor { Result = StepState.Running }); // a Defend's plan never completes
        var lib = new MethodLibrary();
        lib.Add(new FakeMethod { Name = "D", Kind = ObjectiveKind.Defend });
        c.Methods = lib;
        if (!realAmbitions) c.Ambitions = new FakeAmbitions(); // proposes nothing: only the alarm can start the Defend
        world.SeeAll = true;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.State = GameState.Playing;
        world.Run(2.0);
        world.AddUnit(world.Enemy, UnitType.Scout, (float2)world.Sites[0] + new float2(6f, 2f));
        return (world, c, alarms);
    }

    /// <summary>Runs until a Defend runs (or the limit); returns the game time it started at, NaN when it never did.</summary>
    private static double UntilDefend(AiSandbox world, CommanderManager c, double limit)
    {
        double end = world.Time + limit;
        while (world.Time < end)
        {
            world.Run(0.05);
            if (c.Running(ObjectiveKind.Defend)) return world.Time;
        }
        return double.NaN;
    }

    [Test]
    public void AnAlarmOpeningStartsADefendWithinAThink()
    {
        var (world, c, alarms) = AlarmSetup(0f);
        double opened = double.NaN;
        double end = world.Time + 30.0;
        while (world.Time < end && double.IsNaN(opened))
        {
            world.Run(0.05);
            if (alarms.Open.Count > 0) opened = alarms.Open[0].Opened;
        }
        Assert.That(opened, Is.Not.NaN, "an alarm opened for the enemy in its base");
        double started = UntilDefend(world, c, 5.0);
        Assert.That(started, Is.Not.NaN, "a Defend started");
        Assert.That(started - opened, Is.LessThanOrEqualTo(world.Brain.ThinkSeconds * 2 + 0.1), "at once, not at the next ambition round");
        Assert.That(alarms.Open[0].Late, Is.False, "no mistake at Mistakes 0");
    }

    [Test]
    public void ALateAlarmStartsItsDefendOnlyAfterTheReactionTime()
    {
        var (world, c, alarms) = AlarmSetup(100f);
        double opened = double.NaN;
        double end = world.Time + 30.0;
        while (world.Time < end && double.IsNaN(opened))
        {
            world.Run(0.05);
            if (alarms.Open.Count > 0) opened = alarms.Open[0].Opened;
        }
        Assert.That(opened, Is.Not.NaN, "an alarm opened");
        Assert.That(alarms.Open[0].Late, Is.True, "Mistakes 100: the Late mistake always hits");
        float reaction = world.Brain.Context.Board.ReactionSeconds;
        double started = UntilDefend(world, c, reaction + 30.0);
        Assert.That(started, Is.Not.NaN, "the Defend starts in the end");
        Assert.That(started, Is.GreaterThanOrEqualTo(opened + reaction - 1e-6), "no earlier than ReactionSeconds after the alarm");
    }

    [Test]
    public void SurviveDoesNotStartADefendBeforeALateAlarmActs()
    {
        var (world, c, alarms) = AlarmSetup(100f, realAmbitions: true);
        double opened = double.NaN;
        double end = world.Time + 30.0;
        // A fresh threat by its Base: until its alarm opens (about a second) Survive proposes nothing, then not before ActAt.
        while (world.Time < end && double.IsNaN(opened))
        {
            world.Run(0.05);
            Assert.That(c.Running(ObjectiveKind.Defend), Is.False, "no Defend from Survive before the alarm");
            if (alarms.Open.Count > 0) opened = alarms.Open[0].Opened;
        }
        Assert.That(opened, Is.Not.NaN, "an alarm opened");
        float reaction = world.Brain.Context.Board.ReactionSeconds;
        double started = UntilDefend(world, c, reaction + 30.0);
        Assert.That(started, Is.Not.NaN, "the Defend starts in the end");
        Assert.That(started, Is.GreaterThanOrEqualTo(opened + reaction - 1e-6), "Survive waited for the alarm's Late delay");
    }

    private static Projection WithWork(int plans, float builderSeconds)
    {
        var p = new Projection(240f, 10f);
        p.Reset(0, 100000f, 10f, 0f, 0f, 40, new Dictionary<BuildingType, int>(), 0f);
        for (int i = 0; i < plans; i++) p.TryReserve(new Needs { Builders = 2, BuilderSeconds = builderSeconds, Seconds = 40f }, 0);
        return p;
    }

    /// <summary>v0.21.3 §5: the Builder target follows the plans' Builder work between the policy's count and MaxBuilders.</summary>
    [Test]
    public void BuilderNeedFollowsTheReservedWorkWithinTheClamp()
    {
        var (world, c, exec, a, b) = Setup();
        AiContext ai = world.Brain.Context;
        int floor = ai.Difficulty.Builders, ceiling = System.Math.Max(floor, ai.Difficulty.MaxBuilders);
        Assert.That(BuilderNeed.Builders(ai, WithWork(0, 0f), 0f, 0), Is.EqualTo(floor), "no plans: the policy's Builders");
        Assert.That(BuilderNeed.Builders(ai, null, 0f, 0), Is.EqualTo(floor), "no projection: the policy's Builders");
        Assert.That(BuilderNeed.Builders(ai, WithWork(2, 400f), 0f, 0), Is.GreaterThan(floor), "two Take region plans' work raises it");
        Assert.That(BuilderNeed.Builders(ai, WithWork(2, 1e7f), 0f, 500), Is.EqualTo(ceiling), "never past MaxBuilders");
    }

    // ---------- final review I2: a throwing step fails, nothing else stops ----------

    private sealed class ThrowingExecutor : IStepExecutor
    {
        public int Runs, Releases;
        public bool Handles(StepKind kind) => kind == StepKind.Produce;
        public StepState Run(AiContext ai, Objective o, Step s) { Runs++; throw new System.InvalidOperationException("a bug in an executor"); }
        public void Release(AiContext ai, Objective o, Step s) => Releases++;
    }

    /// <summary>A method of independent steps, one per kind given (none follows another).</summary>
    private sealed class KindsMethod : IMethod
    {
        public string Name { get; set; } = "K";
        public float W = 1f;
        public StepKind[] Kinds = { StepKind.Produce, StepKind.Scout };
        public System.Func<AiContext, bool> Until;
        public ObjectiveKind For => ObjectiveKind.Know;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => W;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            for (int i = 0; i < Kinds.Length; i++)
                p.Add(new Step { Kind = Kinds[i], After = -1, Needs = new Needs { Seconds = 5f }, ShareKey = 200 + i, Until = Kinds[i] == StepKind.WaitUntil ? Until : null, Text = $"step {i}" });
            return p;
        }
    }

    /// <summary>A manager after the commander: counts its thinks and proposes an action each think.</summary>
    private sealed class AfterManager : IAiManager
    {
        public int Thinks;
        public void Think(AiContext ai)
        {
            Thinks++;
            ai.Propose(AiPriority.Normal, AiAction.Surrender(), 7);
        }
    }

    private static int CommanderErrorsAfter(long seq) =>
        WAR2D.Dev.Logging.WarLog.Tail(1000, WAR2D.Dev.Logging.LogCategory.Match, WAR2D.Dev.Logging.LogLevel.Error, seq).Count(e => e.Message.Contains("Commander step"));

    [Test]
    public void AThrowingExecutorFailsItsStepAndTheRestStillRun()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var after = new AfterManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, after);
        world.Brain.SetDials(1f, 0f);
        var exec = new FakeExecutor { Result = StepState.Running };
        var thrower = new ThrowingExecutor();
        c.Register(thrower);
        c.Register(exec);
        var lib = new MethodLibrary();
        lib.Add(new KindsMethod { Name = "K1", W = 2f });
        lib.Add(new KindsMethod { Name = "K2", W = 1f });
        c.Methods = lib;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, new int2(10, 10)) };
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.State = GameState.Playing;
        int taken = 0;
        world.Brain.Execute = a => { taken++; return true; };
        UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true; // the throws are logged as errors
        long seq = WAR2D.Dev.Logging.WarLog.LastSeq;

        while (thrower.Runs == 0 && world.Time < 5.0) world.Run(0.05); // to the first think that dispatched the step
        Objective o = c.Find(ObjectiveKind.Know);
        Assert.That(o, Is.Not.Null);
        Assert.That(o.Plan, Is.Not.Null);
        Assert.That(o.Plan.Steps[0].State, Is.EqualTo(StepState.Failed), "the throwing step failed");
        Assert.That(o.Plan.Steps[0].Fails, Is.EqualTo(1), "a failure that counts toward StepFailLimit");
        Assert.That(o.Plan.Steps[1].State, Is.EqualTo(StepState.Running), "the step after it in the dispatch still ran");
        Assert.That(exec.Runs, Is.GreaterThan(0));

        world.Run(10.0);
        Assert.That(c.Switches, Is.GreaterThanOrEqualTo(1), "after StepFailLimit failures the method was switched");
        Assert.That(c.Ends.GetValueOrDefault(ObjectiveEnd.NoMethod), Is.GreaterThanOrEqualTo(1), "and with every method failed the objective dropped");
        Assert.That(thrower.Releases, Is.EqualTo(thrower.Runs), "each throw let go of the step's work");
        Assert.That(c.StepThrows, Is.EqualTo(thrower.Runs));
        Assert.That(after.Thinks, Is.EqualTo(world.Brain.Thinks), "the manager after the commander thought every think");
        Assert.That(taken, Is.GreaterThan(0), "the brain still spent its budget");
        Assert.That(world.Brain.ManagerThrows, Is.EqualTo(0), "nothing escaped the commander's think");
        int lines = CommanderErrorsAfter(seq);
        Assert.That(lines, Is.GreaterThanOrEqualTo(1), "the throw was logged");
        Assert.That(lines, Is.LessThan(c.StepThrows), "rate-limited: not one line a throw");
    }

    [Test]
    public void AThrowingWaitConditionFailsItsStep()
    {
        var (world, c, exec, _, _) = Setup();
        exec.Result = StepState.Running;
        var lib = new MethodLibrary();
        lib.Add(new KindsMethod { Kinds = new[] { StepKind.WaitUntil, StepKind.Scout }, Until = ai => throw new System.InvalidOperationException("a bug in a wait") });
        c.Methods = lib;
        UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
        while (c.StepThrows == 0 && world.Time < 5.0) world.Run(0.05);
        Objective o = c.Find(ObjectiveKind.Know);
        Assert.That(o, Is.Not.Null);
        Assert.That(o.Plan.Steps[0].State, Is.EqualTo(StepState.Failed), "the wait failed");
        Assert.That(o.Plan.Steps[0].Fails, Is.EqualTo(1));
        Assert.That(o.Plan.Steps[1].State, Is.EqualTo(StepState.Running), "the next step still ran");
        Assert.That(c.StepThrows, Is.GreaterThanOrEqualTo(1));
        world.Run(10.0);
        Assert.That(c.Ends.GetValueOrDefault(ObjectiveEnd.NoMethod), Is.GreaterThanOrEqualTo(1), "after StepFailLimit failures it is a broken plan");
    }

    // ---------- final review M1: a running Place still adds its producer ----------

    private sealed class PlaceExecutor : IStepExecutor
    {
        public bool Handles(StepKind kind) => kind == StepKind.Place || kind == StepKind.Produce;
        public StepState Run(AiContext ai, Objective o, Step s) => StepState.Running;
        public void Release(AiContext ai, Objective o, Step s) { }
    }

    private sealed class FirstBarracksMethod : IMethod
    {
        public string Name => "Barracks then Scouts";
        public ObjectiveKind For => ObjectiveKind.Know;
        public bool Applies(AiContext ai, Objective o) => true;
        public float Weight(AiContext ai, Objective o) => 1f;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            p.Add(new Step { Kind = StepKind.Place, Building = BuildingType.Barracks, After = -1, Needs = new Needs { Seconds = 30f }, ShareKey = 300, Text = "Barracks" });
            p.Add(new Step { Kind = StepKind.Produce, Unit = UnitType.Scout, After = 0, Needs = new Needs { Producer = BuildingType.Barracks, Unit = UnitType.Scout, Units = 2, Seconds = 10f }, ShareKey = 301, Text = "Scouts" });
            return p;
        }
    }

    [Test]
    public void ARunningPlaceOfTheFirstProducerKeepsItsPlanFitted()
    {
        var (world, c, _, _, _) = Setup();
        c.Register(new PlaceExecutor());
        var lib = new MethodLibrary(); lib.Add(new FirstBarracksMethod());
        c.Methods = lib;
        world.Run(1.0);
        Objective o = c.Find(ObjectiveKind.Know);
        Assert.That(o, Is.Not.Null);
        Assert.That(o.Plan, Is.Not.Null);
        Step place = o.Plan.Steps[0], produce = o.Plan.Steps[1];
        Assert.That(place.State, Is.EqualTo(StepState.Running), "its first Barracks is under way");
        Assert.That(world.Count(world.Ai, BuildingType.Barracks), Is.EqualTo(0), "no Barracks stands: the Produce step needs the one being built");
        world.Run(2.0); // thinks with the Place running
        Assert.That(produce.Reserved, Is.True, "the Produce step is reserved on the Barracks the running Place builds");
        Assert.That(double.IsNaN(produce.Start), Is.False, "and has an estimate");
        Assert.That(produce.Start, Is.GreaterThanOrEqualTo(place.Finish - 1e-6), "no earlier than the Barracks' finish");
        Assert.That(c.Projection.Failures, Is.EqualTo(0), "the plan fits: no fit failure each think");
    }

    // ---------- v0.21.4: Develop region in the loop (final review C1, I4) ----------

    /// <summary>The loop with both fake methods for Develop region and the ambitions proposing one Develop region every round.</summary>
    private static (AiSandbox world, CommanderManager c, FakeExecutor exec, FakeMethod a, FakeMethod b) DevelopSetup()
    {
        var (world, c, exec, a, b) = Setup();
        a.Kind = b.Kind = ObjectiveKind.DevelopRegion;
        var lib = new MethodLibrary(); lib.Add(a); lib.Add(b);
        c.Methods = lib;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.DevelopRegion, AmbitionKind.Survive, 1f, new int2(10, 10), 3, upgrade: UpgradeKind.Defences) };
        return (world, c, exec, a, b);
    }

    /// <summary>
    /// Final review C1: a Develop region that ends Done while still proposed starts again in a later round (its need is read
    /// from the world each round); a Know proposed the same way stays held by the Done-block.
    /// </summary>
    [Test]
    public void ADevelopRegionDoneWhileProposedStartsAgainButAKnowIsHeld()
    {
        var (world, c, _, _, _) = DevelopSetup();
        world.Run(20.0);
        Assert.That(c.Finished, Is.GreaterThanOrEqualTo(2), "it finished more than once");
        Assert.That(c.Started, Is.GreaterThanOrEqualTo(2), "and was started again while proposed");
        Assert.That(c.All.All(o => o.Kind == ObjectiveKind.DevelopRegion), Is.True);

        var (know, k, _, _, _) = Setup();
        know.Run(20.0);
        Assert.That(k.Started, Is.EqualTo(1), "a Know done while proposed is held");
    }

    /// <summary>Final review I4: a Develop region whose claim gave up for its lost Builders avoids its region, as Take region does.</summary>
    [Test]
    public void ADevelopRegionWhoseClaimWasLostAvoidsItsRegion()
    {
        var (world, c, exec, a, b) = DevelopSetup();
        exec.Result = StepState.Running;
        world.Run(4.0);
        Objective o = c.Find(ObjectiveKind.DevelopRegion);
        Assert.That(o, Is.Not.Null);
        o.ClaimLost = true;
        a.Flag.Value = false; b.Flag.Value = false;
        world.Run(8.0);
        Assert.That(o.Running, Is.False, "dropped");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.NoMethod));
        Assert.That(world.Brain.Context.State.AvoidRegions.ContainsKey(3), Is.True, "its region is avoided");

        var (other, c2, exec2, a2, b2) = DevelopSetup();
        exec2.Result = StepState.Running;
        other.Run(4.0);
        a2.Flag.Value = false; b2.Flag.Value = false;
        other.Run(8.0);
        Assert.That(c2.Dropped, Is.GreaterThanOrEqualTo(1));
        Assert.That(other.Brain.Context.State.AvoidRegions.ContainsKey(3), Is.False, "a Develop region dropped for want of a method alone isn't");
    }
}
