using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall fix 2's review (review-stall2.md): I1 a push takes its whole free army (the idle clock and caution lower
/// only the go/no-go bar); I2 the bar is part 3's square-law advantage (FightModel), not a worth ratio; I3 a sighting of
/// only Builders or Scouts is no army seen, and a push needs AttackArmySize free units; M1 to M9.
/// </summary>
public class StallFix2ReviewTests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    private sealed class FakeAmbitions : Ambitions
    {
        public System.Action<AiContext, CommanderManager> Do;
        public override void Think(AiContext ai, CommanderManager c) => Do?.Invoke(ai, c);
    }

    private sealed class Rig
    {
        public AiSandbox World;
        public AiContext Ai;
        public CommanderManager C;
        public ForceCommander Forces;
        public ArmyManager Army;
        public int2 At;
        public int Hq;
        public float2 Home;
    }

    /// <summary>
    /// A commander, force commander and Army manager (Destroy base by Timing only) of a style: its HQ at the first site,
    /// <paramref name="own"/> units of <paramref name="type"/> at home, the enemy's HQ at the farthest site, all seen.
    /// </summary>
    private static Rig Make(AiStyle style, int own, UnitType type = UnitType.Tank)
    {
        var r = new Rig { World = new AiSandbox(256, 5), C = new CommanderManager(), Forces = new ForceCommander(), Army = new ArmyManager() };
        AiSandbox world = r.World;
        world.MakeBrain(AiDifficulty.Hard, style, r.C, r.Forces, r.Army);
        world.Brain.SetDials(1f, 0f);
        var lib = new MethodLibrary(); lib.Add(new DestroyBaseTiming());
        r.C.Methods = lib;
        r.C.Ambitions = new FakeAmbitions();
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        r.Home = (float2)world.Sites[0];
        Units(world, world.Ai, type, own, r.Home + new float2(6f, 6f));
        r.At = world.Sites.OrderByDescending(s => math.distancesq((float2)s, r.Home)).First();
        r.Hq = world.AddBuilding(world.Enemy, BuildingType.Base, r.At);
        world.State = GameState.Playing;
        world.RevealAll();
        world.SeeAll = true;
        world.Run(1.0);
        r.Ai = world.Brain.Context;
        Assume.That(r.Ai.Beliefs.Knows(r.Hq), Is.True, "their HQ is believed");
        return r;
    }

    private static void Units(AiSandbox world, int owner, UnitType type, int n, float2 at)
    {
        for (int i = 0; i < n; i++) world.AddUnit(owner, type, at + new float2(i % 5, i / 5));
    }

    /// <summary>Their units of a type near their HQ, seen for two seconds, then gone (the sighting and their model remember them).</summary>
    private static void SeenThenGone(Rig r, UnitType type, int n)
    {
        var ids = new List<int>();
        for (int i = 0; i < n; i++) ids.Add(r.World.AddUnit(r.World.Enemy, type, (float2)r.At + new float2(-4f - i % 5, -4f - i / 5)));
        r.World.Run(2.0);
        r.World.Units.RemoveAll(u => ids.Contains(u.Id));
        r.World.Run(0.5);
    }

    /// <summary>Their units of a type standing near their HQ, seen.</summary>
    private static void TheirsStanding(Rig r, UnitType type, int n)
    {
        for (int i = 0; i < n; i++) r.World.AddUnit(r.World.Enemy, type, (float2)r.At + new float2(-4f - i % 5, -4f - i / 5));
        r.World.Run(2.0);
    }

    private static Objective DestroyBase(Rig r, int id = 9101) =>
        new Objective
        {
            Id = id, Kind = ObjectiveKind.DestroyBase, Ambition = AmbitionKind.Eliminate, Owner = r.World.Enemy, Target = r.Hq, At = r.At,
            Region = r.Ai.State.RegionAt((float2)r.At + 0.5f, 8f), Value = 1f, State = ObjectiveState.Running, Started = r.Ai.Now,
        };

    private static void ProposeTheirBase(Rig r) =>
        ((FakeAmbitions)r.C.Ambitions).Do = (ctx, cm) =>
        {
            if (ctx.Beliefs.Knows(r.Hq)) cm.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, 1f, r.At, ctx.State.RegionAt((float2)r.At + 0.5f, 8f), owner: r.World.Enemy, target: r.Hq);
        };

    private static void SetIdle(ArmyManager army, double seconds) => typeof(ArmyManager).GetProperty(nameof(ArmyManager.Idle)).SetValue(army, seconds);

    private static float Own(Rig r) => StrengthEstimate.Own(r.Ai.Game, r.Ai.View, float2.zero, 0f);

    private static IMethod Method(AiContext ai, ObjectiveKind kind, string name) => ai.Commander.Methods.For(kind).Single(m => m.Name == name);

    // ---- I1: the push takes its whole free army ----

    /// <summary>
    /// Review I1: a Balanced AI whose idle clock is at its floor holds 3 × the enemy army it believes in. The idle clock
    /// lowers only the go/no-go bar (part 3): once the army wait passes, the main force is its whole free army, not a force
    /// sized at the lowered need (just under theirs) with two thirds of the army left home.
    /// </summary>
    [Test]
    public void AnIdleArmysPushTakesItsWholeFreeArmy()
    {
        Rig r = Make(AiStyle.Balanced, 30);
        SeenThenGone(r, UnitType.Tank, 10);
        SetIdle(r.Army, 1e6);
        ProposeTheirBase(r);
        Objective o = null;
        for (int t = 0; t < 40 && (o == null || !(Assumptions.FormStep(o)?.Done ?? false)); t++)
        {
            r.World.Run(1.0);
            o ??= r.C.All.FirstOrDefault(x => x.Kind == ObjectiveKind.DestroyBase && x.Running);
        }
        Assert.That(o, Is.Not.Null, "the Destroy base started");
        Step form = Assumptions.FormStep(o);
        Assert.That(form.Done, Is.True, "its main force formed");
        ForceGroup f = r.Forces.ById(form.Handle);
        float whole = 30 * StrengthEstimate.Value(r.Ai.Game, UnitType.Tank);
        Assert.That(f.Strength, Is.GreaterThanOrEqualTo(whole * 0.95f), $"the whole free army goes ({f.Units.Count} units, {f.Strength:0} of {whole:0})");
    }

    // ---- I2: part 3's square-law advantage ----

    /// <summary>
    /// Review I2: a Rusher with its idle clock at the floor wants an advantage of 1.3 × 0.8 × 0.6 = 0.62 on part 3's fight
    /// model (Lanchester's square law: (own / theirs)² for like armies), so a worth of √0.62 = 0.79 × theirs. Seven Tanks
    /// against ten (0.49) don't go; on a linear worth ratio (0.7 ≥ 0.62) they did.
    /// </summary>
    [Test]
    public void AnAttacksNeedIsPart3sSquareLawAdvantage()
    {
        Rig r = Make(AiStyle.Rusher, 7);
        SeenThenGone(r, UnitType.Tank, 10);
        SetIdle(r.Army, 1e6);
        Objective o = DestroyBase(r);
        float factor = r.Ai.Policy.AttackAdvantage * r.Ai.Style.AttackRatioScale * r.Ai.Style.IdleFloor;
        Assert.That(DestroyBaseMethod.AttackFactor(r.Ai), Is.EqualTo(factor).Within(1e-3f), "the advantage it wants: part 3's need");
        float theirs = 10 * StrengthEstimate.Value(r.Ai.Game, UnitType.Tank);
        float need = DestroyBaseMethod.Needed(r.Ai, o);
        Assert.That(need, Is.EqualTo(theirs * math.sqrt(factor)).Within(theirs * 0.02f), "the worth at which the fight model's advantage reaches it");
        Assert.That(need, Is.GreaterThan(Own(r)), "seven Tanks against ten are under the bar");
    }

    // ---- I3: a seen army is combat units; a push needs AttackArmySize free units ----

    /// <summary>Review I3: a sighting of only Builders or a Scout is no army seen: their army is taken as its equal.</summary>
    [TestCase(UnitType.Builder, 3)]
    [TestCase(UnitType.Scout, 1)]
    public void ASightingOfOnlyBuildersOrScoutsCountsAsAnUnseenArmy(UnitType type, int n)
    {
        Rig r = Make(AiStyle.Balanced, 10);
        SeenThenGone(r, type, n);
        Assume.That(r.Ai.Beliefs.TryGetArmy(r.World.Enemy, out _), Is.True, "the sighting is remembered");
        float need = DestroyBaseMethod.Needed(r.Ai, DestroyBase(r));
        Assert.That(need, Is.GreaterThanOrEqualTo(Own(r) * 0.99f), $"{n} {type} seen is no army: theirs is taken as its own (need {need:0})");
    }

    /// <summary>
    /// Review I3 (part 3's <c>TryStartAttack</c>: <c>army &lt; AttackArmySize</c> free combat units, no attack): three
    /// Tanks beat the one Tank it saw, but the army wait passes only with the style's AttackArmySize free units.
    /// </summary>
    [Test]
    public void APushWaitsForTheStylesAttackArmySizeOfFreeUnits()
    {
        Rig r = Make(AiStyle.Balanced, 3);
        SeenThenGone(r, UnitType.Tank, 1);
        ProposeTheirBase(r);
        r.World.Run(20.0);
        Objective o = r.C.All.FirstOrDefault(x => x.Kind == ObjectiveKind.DestroyBase && x.Running);
        Assume.That(o, Is.Not.Null, "the Destroy base started");
        Assume.That(Own(r), Is.GreaterThanOrEqualTo(DestroyBaseMethod.Needed(r.Ai, o)), "three Tanks are worth what it needs");
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Main), Is.EqualTo(0), "three units are under AttackArmySize: no push");
        Units(r.World, r.World.Ai, UnitType.Tank, r.Ai.Style.AttackArmySize, r.Home + new float2(6f, 12f));
        r.World.Run(20.0);
        Assert.That(r.Forces.Formed.GetValueOrDefault(ForceKind.Main), Is.GreaterThanOrEqualTo(1), "with AttackArmySize free units it goes");
    }

    // ---- M1: the idle clock ----

    /// <summary>Review M1: the idle clock counts free units (part 3's CountArmy), not units in a force, an alarm or scouting.</summary>
    [Test]
    public void TheIdleClockCountsOnlyFreeUnits()
    {
        Rig r = Make(AiStyle.Rusher, 8);
        TheirsStanding(r, UnitType.Tank, 30); // their army is far bigger: the army wait holds
        ProposeTheirBase(r);
        r.World.Run(5.0);
        r.Ai.State.PlayingSince = r.Ai.Now - r.Ai.Style.FirstAttackSeconds - 10.0;
        Assume.That(DestroyBaseMethod.Waiting(r.Ai), Is.True, "a Destroy base waits at its army wait");
        // Half its units are busy (scouting: no Scouting manager in this brain clears the set).
        int k = 0;
        foreach (AiUnit u in r.Ai.View.OwnUnits) if (u.Type == UnitType.Tank && k++ < 4) r.Ai.State.Scouts.Add(u.Id);
        r.World.Run(10.0);
        Assert.That(r.Army.Idle, Is.EqualTo(0.0), "four free units are under AttackArmySize: its army isn't idling");
        r.Ai.State.Scouts.Clear();
        r.World.Run(5.0);
        Assert.That(r.Army.Idle, Is.GreaterThan(0.0), "with all eight free it idles");
    }

    /// <summary>Review M1: a Starve plan still on its expansion strikes isn't waiting at its army wait (the idle clock doesn't run).</summary>
    [Test]
    public void AStarvePlanOnItsStrikesIsNotWaitingAtItsArmyWait()
    {
        Rig r = Make(AiStyle.Balanced, 10);
        int2[] away = ExpansionSites(r);
        for (int i = 0; i < 3; i++) r.World.AddBuilding(r.World.Enemy, BuildingType.Miner, away[0] + new int2(3 * i, 0));
        r.World.Run(2.0);
        Objective o = DestroyBase(r);
        Plan p = new DestroyBaseStarve().Build(r.Ai, o);
        Assume.That(p.Steps[2].Kind, Is.EqualTo(StepKind.WaitUntil), "strike, then the army wait");
        o.Plan = p;
        p.Steps[0].State = StepState.Running;
        r.C.Track(o);
        Assert.That(DestroyBaseMethod.Waiting(r.Ai), Is.False, "its strike is forming: not waiting for the push");
        p.Steps[0].State = StepState.Done;
        p.Steps[1].State = StepState.Done;
        p.Steps[2].State = StepState.Running;
        Assert.That(DestroyBaseMethod.Waiting(r.Ai), Is.True, "at its army wait");
    }

    // ---- M2: resize only on a real change ----

    /// <summary>Review M2: a need that moves a little (one second of idling) doesn't resize (and refit) the plan; a real change does.</summary>
    [Test]
    public void AResizeWaitsForARealChangeInSize()
    {
        Rig r = Make(AiStyle.Balanced, 10);
        TheirsStanding(r, UnitType.Tank, 60);
        Objective o = DestroyBase(r);
        o.Plan = new DestroyBaseTiming().Build(r.Ai, o);
        Assert.That(DestroyBaseMethod.Resize(r.Ai, o), Is.False, "nothing changed");
        SetIdle(r.Army, 1.0);
        Assert.That(DestroyBaseMethod.Resize(r.Ai, o), Is.False, "one second of idling is no new size");
        SetIdle(r.Army, 1e6);
        Assert.That(DestroyBaseMethod.Resize(r.Ai, o), Is.True, "at its idle floor it is");
    }

    // ---- M3: no dead pre-form branch ----

    /// <summary>Review M3: before its force forms, "stronger there (projected)" holds (the commander resizes the plan then); it judges the formed force.</summary>
    [Test]
    public void StrongerProjectedHoldsBeforeTheForceForms()
    {
        Rig r = Make(AiStyle.Balanced, 5);
        SeenThenGone(r, UnitType.Tank, 2);
        Objective o = DestroyBase(r);
        o.Plan = new DestroyBaseTiming().Build(r.Ai, o);
        TheirsStanding(r, UnitType.Tank, 40);
        Assert.That(Assumptions.StrongerProjected.Holds(r.Ai, o), Is.True, "before forming, a bigger enemy resizes the plan; the assumption doesn't break");
    }

    // ---- M4: IdleFloor above 0 ----

    [Test]
    public void AnIdleFloorOfZeroIsRefused()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ConfigParserTests.ValidXml.Replace("<IdleFloor>0.75</IdleFloor>", "<IdleFloor>0</IdleFloor>"), errors);
        Assert.That(errors.Any(e => e.Contains("IdleFloor")), Is.True, "IdleFloor 0 would let a push go with no army: " + string.Join(" | ", errors));
    }

    // ---- M5: Eliminate's Army against an unseen enemy ----

    /// <summary>Review M5: before it has seen their army, Eliminate's Army asks for no more than it holds (it doesn't chase its own army's growth).</summary>
    [Test]
    public void EliminatesArmyAgainstAnUnseenArmyAsksNoMoreThanItHolds()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        AiContext ai = world.Brain.Context;
        Units(world, world.Ai, UnitType.Tank, 10, ai.State.Home + new float2(4f, 4f));
        int2 far = world.Sites.OrderByDescending(s => math.distancesq((float2)s, ai.State.Home)).First();
        world.AddBuilding(world.Enemy, BuildingType.Base, far);
        world.SeeAll = true;
        world.Run(3.0);
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Objective army = ai.Commander.Proposals.FirstOrDefault(p => p.Kind == ObjectiveKind.Army && p.Owner == world.Enemy);
        Assert.That(army, Is.Not.Null, "Eliminate proposes its Army");
        float own = StrengthEstimate.Own(ai.Game, ai.View, float2.zero, 0f);
        Assert.That(army.Strength, Is.LessThanOrEqualTo(own + 0.5f), "an army it hasn't seen is its equal: no more than it holds");
    }

    // ---- M6: who destroyed the HQ ----

    private static Rig HqRig()
    {
        Rig r = Make(AiStyle.Balanced, 0);
        Units(r.World, r.World.Ai, UnitType.Tank, 6, (float2)r.At + new float2(3f, 3f));
        r.World.Run(3.0);
        return r;
    }

    private static Dictionary<string, object> Part3(AiSandbox world) => (Dictionary<string, object>)world.Brain.Status()["part3"];

    /// <summary>Review M6: an HQ that falls long after its units stood by it (past EventMemorySeconds) isn't credited to them.</summary>
    [Test]
    public void AnHqThatFallsLongAfterItsUnitsLeftIsNotCreditedToThem()
    {
        Rig r = HqRig();
        r.World.Units.RemoveAll(u => u.OwnerId == r.World.Ai);
        r.World.Run(r.Ai.Board.EventMemorySeconds + 5.0);
        r.World.Buildings.RemoveAll(b => b.Id == r.Hq);
        r.World.Eliminate(r.World.Enemy);
        r.World.Run(3.0);
        var kills = (Dictionary<string, int>)Part3(r.World)["hqKills"];
        Assert.That(kills.GetValueOrDefault("reflex"), Is.EqualTo(0), "its units left long before");
        Assert.That(kills.GetValueOrDefault("unknown"), Is.EqualTo(1));
    }

    /// <summary>Review M6: a belief in their HQ dropped without the owner out of the match is no kill.</summary>
    [Test]
    public void AnHqBeliefDroppedWithoutAKillIsNotCredited()
    {
        Rig r = HqRig();
        r.World.Buildings.RemoveAll(b => b.Id == r.Hq);
        r.World.Run(3.0);
        Assume.That(r.Ai.Beliefs.Knows(r.Hq), Is.False, "the belief is gone");
        var kills = (Dictionary<string, int>)Part3(r.World)["hqKills"];
        Assert.That(kills.Values.Sum(), Is.EqualTo(0), "their player is still in: no HQ was destroyed");
    }

    /// <summary>Review M6: the brain says per loser what destroyed its HQ; the bench takes the seat whose brain says so, not the last seat's running total.</summary>
    [Test]
    public void TheBenchCreditsAnHqToTheSeatThatSawItFall()
    {
        Rig r = HqRig();
        r.World.Buildings.RemoveAll(b => b.Id == r.Hq);
        r.World.Eliminate(r.World.Enemy);
        r.World.Run(3.0);
        var by = Part3(r.World)["hqKilledBy"] as Dictionary<string, string>;
        Assert.That(by, Is.Not.Null, "part3.hqKilledBy");
        Assert.That(by.GetValueOrDefault(r.World.Enemy.ToString()), Is.EqualTo("reflex"));

        var others = new List<(int owner, Dictionary<string, object> part3)>
        {
            (11, new Dictionary<string, object> { ["hqNear"] = new Dictionary<string, string>(), ["hqKilledBy"] = new Dictionary<string, string> { ["7"] = "planned" }, ["hqKills"] = new Dictionary<string, int> { ["planned"] = 1 } }),
            (12, new Dictionary<string, object> { ["hqNear"] = new Dictionary<string, string>(), ["hqKilledBy"] = new Dictionary<string, string> { ["9"] = "raid" }, ["hqKills"] = new Dictionary<string, int> { ["raid"] = 3 } }),
        };
        Assert.That(AiBench.HqKiller(7, 0, others, out int seat), Is.EqualTo("planned"), "the seat that saw 7's HQ fall");
        Assert.That(seat, Is.EqualTo(11));
    }

    /// <summary>
    /// Review R2-4: the bench takes an HQ's killer from the server's last hit on it (GameCore.HqLastHitBy), and the kill from
    /// that seat's brain only, not the first seat whose units stood by it.
    /// </summary>
    [Test]
    public void TheBenchTakesAnHqsKillerFromItsLastHit()
    {
        Dictionary<string, object> Part(Dictionary<string, string> near) =>
            new Dictionary<string, object> { ["hqNear"] = near, ["hqKilledBy"] = new Dictionary<string, string>() };
        var others = new List<(int owner, Dictionary<string, object> part3)>
        {
            (11, Part(new Dictionary<string, string> { ["7"] = "raid" })),
            (12, Part(new Dictionary<string, string> { ["7"] = "planned" })),
            (13, Part(new Dictionary<string, string>())),
        };
        Assert.That(AiBench.HqKiller(7, 12, others, out int by), Is.EqualTo("planned"), "the seat that last hit it: its Main force stood by it");
        Assert.That(by, Is.EqualTo(12));
        Assert.That(AiBench.HqKiller(7, 13, others, out by), Is.EqualTo("unknown"), "its killer's brain had none of its units by it: not another seat's");
        Assert.That(by, Is.EqualTo(13));
    }

    // ---- M7: the bench's last sample ----

    /// <summary>Review M7: the bench's last sample of an eliminated seat (no units left) keeps its units from before.</summary>
    [Test]
    public void TheBenchsLastSampleKeepsAnEliminatedSeatsUnits()
    {
        var finalUnits = new Dictionary<string, int> { ["Tank"] = 5 };
        var status = new Dictionary<string, object> { ["units"] = new Dictionary<string, int>() };
        AiBench.ReadUnits(finalUnits, status, playing: false);
        Assert.That(finalUnits.GetValueOrDefault("Tank"), Is.EqualTo(5), "out of the match: its last units stay");
        AiBench.ReadUnits(finalUnits, new Dictionary<string, object> { ["units"] = new Dictionary<string, int> { ["Heavy"] = 2 } }, playing: true);
        Assert.That(finalUnits.GetValueOrDefault("Heavy"), Is.EqualTo(2));
        Assert.That(finalUnits.ContainsKey("Tank"), Is.False);
    }

    // ---- M8: Starve's expansions ----

    private static int2[] ExpansionSites(Rig r)
    {
        float baseR = r.Ai.Config.Play.BaseRadius;
        int2[] away = r.World.Sites.Where(s => math.distance((float2)s, (float2)r.At) > baseR + 8f && math.distance((float2)s, r.Home) > baseR + 8f
            && r.Ai.State.RegionAt((float2)s + 0.5f, 8f) >= 0).ToArray();
        Assume.That(away.Length, Is.GreaterThan(0), "a site in a region away from both bases");
        return away;
    }

    /// <summary>Review M8: an expansion they rebuild gets a strike of its own (its share keys aren't the old, done ones).</summary>
    [Test]
    public void ARebuiltExpansionIsStruckAgain()
    {
        Rig r = Make(AiStyle.Balanced, 10);
        int2[] away = ExpansionSites(r);
        var first = new List<int>();
        for (int i = 0; i < 3; i++) first.Add(r.World.AddBuilding(r.World.Enemy, BuildingType.Miner, away[0] + new int2(3 * i, 0)));
        r.World.Run(2.0);
        Objective o = DestroyBase(r);
        Plan before = new DestroyBaseStarve().Build(r.Ai, o);
        r.World.Buildings.RemoveAll(b => first.Contains(b.Id));
        r.World.Run(2.0);
        for (int i = 0; i < 3; i++) r.World.AddBuilding(r.World.Enemy, BuildingType.Miner, away[0] + new int2(3 * i, 0));
        r.World.Run(2.0);
        Plan after = new DestroyBaseStarve().Build(r.Ai, o);
        Assert.That(after.Steps[0].ShareKey, Is.Not.EqualTo(before.Steps[0].ShareKey), "a new force for the rebuilt expansion");
        Assert.That(after.Steps[1].ShareKey, Is.Not.EqualTo(before.Steps[1].ShareKey), "a new strike on it (the old one is done)");
    }

    /// <summary>Review M8: an expansion strike is sized on the defence in the whole area it attacks (the region's radius + 4), not ArmyRadius of its centre.</summary>
    [Test]
    public void AnExpansionStrikeIsSizedOnTheDefenceInItsWholeArea()
    {
        Rig r = Make(AiStyle.Balanced, 10);
        int2[] away = ExpansionSites(r);
        r.World.AddBuilding(r.World.Enemy, BuildingType.Miner, away[0]);
        int region = r.Ai.State.RegionAt((float2)away[0] + 0.5f, 8f);
        AiRegion g = r.Ai.View.Regions[region];
        float armyR = r.Ai.Config.Play.ArmyRadius;
        Assume.That(g.Radius + 4f, Is.GreaterThan(armyR + 2f), "the area reaches past ArmyRadius");
        float d = (armyR + g.Radius + 4f) * 0.5f;
        int2 turret = (int2)math.floor((float2)g.Centre + new float2(d, 0f));
        r.World.AddBuilding(r.World.Enemy, BuildingType.GunTurret, turret);
        r.World.Run(2.0);
        Objective o = DestroyBase(r);
        Plan p = new DestroyBaseStarve().Build(r.Ai, o);
        Assume.That(p.Steps[1].Radius, Is.GreaterThan(0f), "an area strike");
        float cost = r.Ai.Game.Buildings[BuildingType.GunTurret].UpfrontCost;
        Assert.That(p.Steps[0].Needs.Strength, Is.GreaterThanOrEqualTo(cost * r.Ai.Policy.AttackAdvantage - 0.01f), "the turret it will meet counts");
    }

    // ---- M9: Know, the Raid's area step, PickScout ----

    /// <summary>Review M9 (G7 for Know): a Know.Scout that must make its Scout counts the units already queued on its Barracks.</summary>
    [Test]
    public void AKnowScoutsEstimateCountsTheBarracksQueue()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(1.0);
        AiContext ai = world.Brain.Context;
        world.Units.RemoveAll(u => u.OwnerId == world.Ai && u.Type == UnitType.Scout);
        int barracks = world.AddBuilding(world.Ai, BuildingType.Barracks, (int2)math.floor(ai.State.Home) + new int2(-12, 8));
        int i = world.Buildings.FindIndex(b => b.Id == barracks);
        AiBuilding q = world.Buildings[i];
        q.Producing = UnitType.Tank;
        q.Queued = 20;
        world.Buildings[i] = q;
        world.Run(0.5);
        int queued = world.Buildings.Single(b => b.Id == barracks).Queued;
        Assume.That(queued, Is.GreaterThan(10));
        int2 far = world.Sites.OrderByDescending(s => math.distancesq((float2)s, ai.State.Home)).First();
        var o = new Objective { Id = 51, Kind = ObjectiveKind.Know, At = far, Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        Plan p = Method(ai, ObjectiveKind.Know, "Know.Scout").Build(ai, o);
        UnitConfig scout = ai.State.UnitOf(UnitType.Scout), tank = ai.State.UnitOf(UnitType.Tank);
        float walk = math.distance(ai.State.Home, (float2)far + 0.5f) / scout.MoveSpeed * ai.Config.Play.MarchSlack;
        int count = ai.State.CompleteCount[(int)BuildingType.Barracks];
        float wait = queued * tank.BuildSeconds / math.max(1, count);
        Assert.That(p.Steps[0].Needs.Seconds, Is.GreaterThanOrEqualTo(wait + scout.BuildSeconds + walk - 0.5f), "the queue first, then the Scout, then its walk");
    }

    /// <summary>Review M9 (test gap): Strike.Raid's step after the target clears an area (Radius above 0), not a Base aim on the HQ.</summary>
    [Test]
    public void ARaidsClearStepIsAnArea()
    {
        Rig r = Make(AiStyle.Balanced, 10);
        int2[] away = ExpansionSites(r);
        int miner = r.World.AddBuilding(r.World.Enemy, BuildingType.Miner, away[0]);
        r.World.Run(2.0);
        var o = new Objective { Id = 61, Kind = ObjectiveKind.Strike, Ambition = AmbitionKind.Eliminate, At = away[0], Target = miner, Owner = r.World.Enemy, Value = 1f, State = ObjectiveState.Running, Started = r.Ai.Now };
        Plan raid = new StrikeRaid().Build(r.Ai, o);
        Assume.That(raid.Steps.Count, Is.EqualTo(5));
        Assert.That(raid.Steps[3].Target, Is.EqualTo(0));
        Assert.That(raid.Steps[3].Radius, Is.GreaterThan(0f), "an area, not a Base aim at Target 0");
    }

    /// <summary>Review M9: a Scout that joined a force this think (before Tasked is refilled) isn't taken to look.</summary>
    [Test]
    public void AScoutAForceTookThisThinkIsNotFree()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var forces = new ForceCommander();
        var scouting = new ScoutingManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, forces, new ArmyManager(), scouting);
        world.Brain.SetDials(1f, 0f);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        float2 home = (float2)world.Sites[0];
        int scout = world.AddUnit(world.Ai, UnitType.Scout, home + new float2(6f, 6f));
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(150.0);
        AiContext ai = world.Brain.Context;
        var raid = new Objective { Id = 71, Kind = ObjectiveKind.Strike, At = world.Sites[1], Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        var form = new Step { Kind = StepKind.FormForce, At = (int2)math.floor(home), Needs = new Needs { Strength = 20f }, ShareKey = ShareKeys.Force(raid.Id) };
        raid.Plan = new Plan(new StrikeRaid());
        raid.Plan.Add(form);
        Assume.That(forces.Run(ai, raid, form), Is.EqualTo(StepState.Done));
        Assume.That(forces.Of(scout), Is.Not.Null, "the raid holds the Scout");
        ai.State.Tasked.Clear(); // as before the force commander's next think refills it
        Assert.That(scouting.FreeScout(ai, (float2)world.Sites[2], out _), Is.False, "the force's Scout isn't free");
    }

    // ---- Round 2 (review-stall2.md "Round 2") ----

    /// <summary>
    /// Review R2-1: once the army wait passes, only the FormForce takes the whole free army. The Move and the Attacks after it
    /// hold what the attack needs, so the projection keeps the slack between the army and the need (a Defend whose Response
    /// formed short of its need still holds that need, and a formed main force isn't fitted a bucket later every think). A
    /// later change in the need (the idle clock) moves the Move and the Attacks, not the FormForce.
    /// </summary>
    [Test]
    public void APassedArmyWaitResizesOnlyTheFormForce()
    {
        Rig r = Make(AiStyle.Balanced, 30);
        SeenThenGone(r, UnitType.Tank, 10);
        Objective o = DestroyBase(r);
        o.Plan = new DestroyBaseTiming().Build(r.Ai, o);
        float need = DestroyBaseMethod.Needed(r.Ai, o);
        float free = DestroyBaseMethod.Free(r.Ai, o, out _);
        Assume.That(free, Is.GreaterThan(need * 1.5f), "its free army is well above the need");
        Assert.That(DestroyBaseMethod.Resize(r.Ai, o, passed: true), Is.True, "the wait passed: the FormForce takes the free army");
        Step form = Assumptions.FormStep(o);
        Assert.That(form.Needs.Strength, Is.EqualTo(free).Within(free * 1e-3f), "the FormForce: the whole free army");
        AssertHeld(o, form, need, "after the wait passed");
        Assert.That(DestroyBaseMethod.Resize(r.Ai, o, passed: true), Is.False, "nothing changed: no new size");

        SetIdle(r.Army, 1e6); // the idle clock lowers the advantage it wants: the need falls
        float lower = DestroyBaseMethod.Needed(r.Ai, o);
        Assume.That(lower, Is.LessThan(need * 0.95f), "the idle clock lowered the need");
        Assert.That(DestroyBaseMethod.Resize(r.Ai, o, passed: true), Is.True, "the need moved");
        Assert.That(form.Needs.Strength, Is.EqualTo(free).Within(free * 1e-3f), "the FormForce still takes the whole free army");
        AssertHeld(o, form, lower, "after the need fell");
    }

    /// <summary>
    /// v0.21.3 batch report: a check just before the army wait passed sized the FormForce to a need a misjudged enemy put a
    /// little above its army (27472 against 27170); the wait passed a think later, and its whole free army was within
    /// <see cref="DestroyBaseMethod.ResizeShare"/> of that, so the FormForce kept asking for more than its army. The
    /// projection has only the army it holds now, so the FormForce was fitted a bucket later at every think (on the child
    /// Army's units still to come), never started, and the objective was dropped at its deadline: with its army at its cap
    /// (batched production filled it), a Rusher of 425 units never attacked. Once the wait passed the FormForce is its whole
    /// free army, never more.
    /// </summary>
    [Test]
    public void APassedArmyWaitNeverLeavesTheFormForceAboveItsFreeArmy()
    {
        Rig r = Make(AiStyle.Balanced, 30);
        SeenThenGone(r, UnitType.Tank, 10);
        Objective o = DestroyBase(r);
        o.Plan = new DestroyBaseTiming().Build(r.Ai, o);
        float free = DestroyBaseMethod.Free(r.Ai, o, out _);
        Assume.That(DestroyBaseMethod.Needed(r.Ai, o), Is.LessThan(free), "the wait passes: its army is above the need");
        Step form = Assumptions.FormStep(o);
        form.Needs.Strength = free * (1f + DestroyBaseMethod.ResizeShare / 2f); // the check before sized it just above the army
        DestroyBaseMethod.Resize(r.Ai, o, passed: true);
        Assert.That(form.Needs.Strength, Is.LessThanOrEqualTo(free * (1f + 1e-4f)), "the FormForce asks no more than its whole free army");
        Assert.That(form.Needs.Strength, Is.EqualTo(free).Within(free * 1e-3f), "it is its whole free army");
    }

    /// <summary>
    /// The same: a need that rises above its army after the army wait passed (the enemy believed bigger at a later check)
    /// holds neither the FormForce nor the steps after it above the army it has, or none of them would ever start; the wait
    /// was the go/no-go, and the formed force is judged by its retreat line from then.
    /// </summary>
    [Test]
    public void ANeedThatRisesAfterTheArmyWaitPassedHoldsNoStepAboveTheFreeArmy()
    {
        Rig r = Make(AiStyle.Balanced, 10);
        Objective o = DestroyBase(r);
        o.Plan = new DestroyBaseTiming().Build(r.Ai, o);
        DestroyBaseMethod.ArmyWaitOf(o).State = StepState.Done; // it passed
        TheirsStanding(r, UnitType.Tank, 60); // then their army was seen much bigger
        float free = DestroyBaseMethod.Free(r.Ai, o, out _);
        Assume.That(DestroyBaseMethod.Needed(r.Ai, o), Is.GreaterThan(free * 1.5f), "the need is now well above its army");
        DestroyBaseMethod.Resize(r.Ai, o);
        Step form = Assumptions.FormStep(o);
        Assert.That(form.Needs.Strength, Is.EqualTo(free).Within(free * 1e-3f), "the FormForce: its whole free army");
        AssertHeld(o, form, free, "with the need above its army");
    }

    private static void AssertHeld(Objective o, Step form, float need, string when)
    {
        int index = o.Plan.Steps.IndexOf(form);
        int held = 0;
        for (int i = index + 1; i < o.Plan.Steps.Count; i++)
        {
            Step s = o.Plan.Steps[i];
            if (s.Kind != StepKind.Move && s.Kind != StepKind.Attack) continue;
            held++;
            Assert.That(s.Needs.Strength, Is.EqualTo(need).Within(need * 1e-3f), $"{s.Kind} \"{s.Text}\" holds what the attack needs, {when}");
        }
        Assert.That(held, Is.GreaterThanOrEqualTo(3), "the Move and the two Attacks");
    }

    /// <summary>
    /// Review R2-4 (bench readout): Artillery (range 36) that fire on their HQ from beyond <c>ArmyRadius</c> (14) are what
    /// stood by it: the snapshot counts its units within the longest weapon range, so the fall isn't "unknown".
    /// </summary>
    [Test]
    public void AnHqShelledFromBeyondTheArmyRadiusIsCreditedToTheShooters()
    {
        Rig r = Make(AiStyle.Balanced, 0);
        float far = r.Ai.Config.Play.ArmyRadius + 8f;
        Assume.That(r.Ai.Game.GetUnit(UnitType.Artillery).Range, Is.GreaterThan(far + 6f), "Artillery out-range the army radius");
        float2 hq = (float2)r.At + 0.5f;
        float2 away = math.normalize(r.Home - hq);
        Units(r.World, r.World.Ai, UnitType.Artillery, 4, hq + away * far);
        r.World.Run(3.0);
        r.World.Buildings.RemoveAll(b => b.Id == r.Hq);
        r.World.Eliminate(r.World.Enemy);
        r.World.Run(3.0);
        var by = Part3(r.World)["hqKilledBy"] as Dictionary<string, string>;
        Assert.That(by?.GetValueOrDefault(r.World.Enemy.ToString()), Is.EqualTo("reflex"), "its Artillery in range of the HQ, in no force");
    }
}
