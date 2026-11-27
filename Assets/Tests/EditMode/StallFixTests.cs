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
/// proposed ends Done; F5 the opening Army counts its mix's worth; F6 a Take region ending Done counts as built; N1 a lane
/// never gets three turret plots.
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

    [Test]
    public void IdleProducersMakeTheMixOnceMoneyPilesUpAndKeepBankHighInHand()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.AddBuilding(world.Ai, BuildingType.Barracks, world.Buildings.Single(b => b.Id == hq).Anchor + new int2(9, 0));
        world.Resources = 6000f;
        world.State = GameState.Playing;
        world.RevealAll();
        AiPolicyConfig policy = world.Brain.Context.Policy;
        world.Run(policy.BankSeconds - 5.0);
        Assert.That(Army(world), Is.Zero, "not banked for BankSeconds yet: no army without an objective");
        world.Run(40.0);
        Assert.That(Army(world), Is.GreaterThan(5), "a Barracks with money piling up makes the style's mix");
        Assert.That(world.Units.Any(u => u.OwnerId == world.Ai && u.Type == UnitType.Tank), Is.True, "the Rusher's Barracks mix has Tanks");
        float cost = world.Game.Units[UnitType.Flamethrower].UpfrontCost * world.Game.Ai.Play.QueueAhead;
        Assert.That(world.Resources, Is.GreaterThanOrEqualTo(policy.BankHigh - cost), "it keeps BankHigh in hand (give or take one queue)");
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

    [Test]
    public void TheOpeningArmyIsAttackArmySizeUnitsOfItsMixsMeanWorth()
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
        // The Rusher's Barracks share of its mix: Scout 2, Tank 6, Flamethrower 2 (no enemy known: no counter shift).
        float weight = 0f, worth = 0f;
        foreach (UnitType t in SpawnerRules.Produces(BuildingType.Barracks))
            if (ai.Style.ArmyMix.TryGetValue(t, out float w)) { weight += w; worth += w * StrengthEstimate.Value(world.Game, t); }
        float mean = worth / weight;
        Assert.That(mean, Is.GreaterThan(StrengthEstimate.Value(world.Game, UnitType.Scout)), "the test means something: the mix is worth more than a Scout");
        Assert.That(opening.Strength, Is.EqualTo(mean * ai.Style.AttackArmySize).Within(0.01f));
        int units = ArmyMakeup.For(ai, 0, opening.Strength, only: BuildingType.Barracks).Sum(x => x.count);
        Assert.That(units, Is.GreaterThanOrEqualTo(ai.Style.AttackArmySize), "about AttackArmySize units");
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

    [Test]
    public void MoneyPilingUpAddsTheStylesProducersAndExtra()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Rusher, new BuilderManager(), new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 at = world.Buildings.Single(b => b.Id == hq).Anchor;
        world.AddBuilding(world.Ai, BuildingType.Barracks, at + new int2(9, 0));
        for (int i = 0; i < 4; i++) world.AddUnit(world.Ai, UnitType.Builder, (float2)at + new float2(-4 + i, -4));
        world.Resources = 50000f;
        world.State = GameState.Playing;
        world.RevealAll();
        int Producers() => ArmyMakeup.ProducerTypes.Sum(t => world.Count(world.Ai, t));
        world.Run(world.Brain.Context.Policy.BankSeconds - 5.0);
        Assert.That(Producers(), Is.EqualTo(1), "not banked yet: no producer without a plan");
        world.Run(150.0);
        AiStyleConfig style = world.Brain.Context.Style;
        Assert.That(Producers(), Is.GreaterThanOrEqualTo(3), "money piling up adds producers (one at a time) towards the style's and its extra");
        Assert.That(world.Count(world.Ai, BuildingType.HeavyFactory) + world.Count(world.Ai, BuildingType.SiegeWorkshop), Is.GreaterThan(0),
            "the type furthest under its share of the style's producers comes first (the Rusher has a Barracks already)");
    }
}
