using System.Collections.Generic;
using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall 2 (stall-2-diagnosis.md): the fixes for two big armies that sat in Defend until the cap and a Destroy base
/// that never pushed. G1 the attack need is part 3's (the style's ratio, caution and the idle clock; no parity floor); G2
/// Starve and Strike hit whole expansions with at least a threat's worth; G3 a Destroy base whose enemy outgrows it before
/// its force forms keeps its method, resized; G4 an unseen army counts as an equal and the first push waits for
/// FirstAttackSeconds; G6 who destroyed each HQ and objective ends by kind; G7 the Know and Army deadline drops.
/// </summary>
public class StallFix2Tests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    private sealed class FakeAmbitions : Ambitions
    {
        public System.Action<AiContext, CommanderManager> Do;
        public override void Think(AiContext ai, CommanderManager c) => Do?.Invoke(ai, c);
    }

    /// <summary>A playing full brain of a style with its HQ placed and the home layout drawn.</summary>
    private static (AiSandbox world, AiContext ai) Brain(AiStyle style)
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, style);
        world.Brain.SetDials(1f, 0f);
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "the HQ is placed");
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(3.0);
        return (world, world.Brain.Context);
    }

    private static int2 FarSite(AiSandbox world, AiContext ai)
    {
        int2 far = world.Sites[0];
        foreach (int2 s in world.Sites) if (math.distancesq((float2)s, ai.State.Home) > math.distancesq((float2)far, ai.State.Home)) far = s;
        return far;
    }

    private static Objective DestroyBase(AiContext ai, int owner, int2 at, int target, int id = 9012) =>
        new Objective
        {
            Id = id, Kind = ObjectiveKind.DestroyBase, Ambition = AmbitionKind.Eliminate, Owner = owner, Target = target, At = at,
            Region = ai.State.RegionAt((float2)at + 0.5f, 8f), Value = 1f, State = ObjectiveState.Running, Started = ai.Now,
        };

    private static IMethod Method(AiContext ai, ObjectiveKind kind, string name) => ai.Commander.Methods.For(kind).Single(m => m.Name == name);

    private static string Shape(Plan p) => string.Join(", ", p.Steps.Select(s => s.Kind.ToString()));

    private static void Units(AiSandbox world, int owner, UnitType type, int n, float2 at)
    {
        for (int i = 0; i < n; i++) world.AddUnit(owner, type, at + new float2(i % 5, i / 5));
    }

    private static Dictionary<string, object> Part3(AiSandbox world) => (Dictionary<string, object>)world.Brain.Status()["part3"];

    // ---- G1: part 3's attack need ----

    /// <summary>
    /// The advantage an attack wants is <c>AttackAdvantage × AttackRatioScale × Caution × idle factor</c> (part 3's
    /// <c>ArmyManager.Need</c>): a Rusher (ratio 0.8) wants 1.04, not 1.3, and a cautious one twice that. It is a fight-model
    /// advantage (review I2: the square law, (own / theirs)² for like armies), so the worth it needs is their 500 × √ of it.
    /// </summary>
    [Test]
    public void AnAttacksNeedIsTheStylesRatioTimesItsCaution()
    {
        var (world, ai) = Brain(AiStyle.Rusher);
        world.Units.RemoveAll(u => u.OwnerId == world.Ai && u.Type != UnitType.Builder);
        Units(world, world.Ai, UnitType.Tank, 10, ai.State.Home + new float2(4f, 4f)); // like armies
        int2 at = FarSite(world, ai);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, at);
        Units(world, world.Enemy, UnitType.Tank, 10, (float2)at + new float2(6f, 6f));
        world.SeeAll = true;
        world.Run(3.0);
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        float theirs = 10 * StrengthEstimate.Value(ai.Game, UnitType.Tank);
        float factor = ai.Policy.AttackAdvantage * ai.Style.AttackRatioScale;
        float want = theirs * math.sqrt(factor);
        Assert.That(DestroyBaseMethod.Needed(ai, o), Is.EqualTo(want).Within(want * 0.02f), "AttackAdvantage × the style's AttackRatioScale (no parity floor), on the square law");

        ArmyManager army = world.Brain.Manager<ArmyManager>();
        typeof(ArmyManager).GetProperty(nameof(ArmyManager.Caution)).SetValue(army, 2f);
        Assert.That(DestroyBaseMethod.Needed(ai, o), Is.EqualTo(theirs * math.sqrt(2f * factor)).Within(want * 0.04f), "its caution (learned from its trades) scales it");
    }

    /// <summary>
    /// The idle clock (part 3 §6.1): two equal armies, a Destroy base waiting for 1.3 × theirs. Its army idles at the wait
    /// (big enough, past its first attack time) and the need falls to <c>IdleFloor</c> of itself over
    /// <c>IdlePatienceSeconds</c>, under its own strength: the main force forms. Before, the wait never ended.
    /// </summary>
    [Test]
    public void AnArmyIdlingAtItsArmyWaitLowersTheAdvantageItWantsAndForms()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 at = FarSite(world, ai);
        world.AddBuilding(world.Enemy, BuildingType.Base, at);
        float2 towards = math.normalize(ai.State.Home - (float2)at);
        Units(world, world.Enemy, UnitType.Tank, 20, (float2)at + towards * 8f);
        Units(world, world.Ai, UnitType.Tank, 20, ai.State.Home + new float2(4f, 4f));
        world.SeeAll = true;
        var forces = world.Brain.Manager<ForceCommander>();
        double end = world.Time + ai.Style.FirstAttackSeconds + 4.0 * ai.Style.IdlePatienceSeconds;
        while (world.Time < end && forces.Formed.GetValueOrDefault(ForceKind.Main) == 0)
        {
            world.Resources = 0f; // no new units: the two armies stay equal
            world.Run(1.0);
        }
        Assert.That(forces.Formed.GetValueOrDefault(ForceKind.Main), Is.GreaterThanOrEqualTo(1), "idling lowered the need under its own strength: the main force formed");
    }

    // ---- G4: an unseen army, the first push ----

    [Test]
    public void AnEnemyWhoseArmyItHasNotSeenCountsAsItsEqualWhenSizingTheAttack()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 at = FarSite(world, ai);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, at);
        Units(world, world.Ai, UnitType.Tank, 10, ai.State.Home + new float2(4f, 4f));
        world.SeeAll = true;
        world.Run(3.0);
        Assume.That(ai.Beliefs.Knows(hq), Is.True);
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        float own = StrengthEstimate.Own(ai.Game, ai.View, float2.zero, 0f);
        Assert.That(DestroyBaseMethod.Needed(ai, o), Is.GreaterThanOrEqualTo(own * 0.99f), "their army, never seen, is taken as its own (not 0: a one-unit push)");
    }

    [Test]
    public void NoDestroyBaseIsProposedBeforeTheStylesFirstAttackSeconds()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 at = FarSite(world, ai);
        world.AddBuilding(world.Enemy, BuildingType.Base, at);
        Units(world, world.Ai, UnitType.Tank, 10, ai.State.Home + new float2(4f, 4f));
        world.SeeAll = true;
        world.Run(3.0);
        Assume.That(ai.State.PlayingSeconds, Is.LessThan(ai.Style.FirstAttackSeconds));
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Assert.That(ai.Commander.Proposals.Any(p => p.Kind == ObjectiveKind.DestroyBase), Is.False, "no push before FirstAttackSeconds");
        Assert.That(ai.Commander.Running(ObjectiveKind.DestroyBase), Is.False);
        while (ai.State.PlayingSeconds < ai.Style.FirstAttackSeconds + 1.0) { world.Resources = 0f; world.Run(5.0); }
        ai.Commander.Ambitions.Think(ai, ai.Commander);
        Assert.That(ai.Commander.Proposals.Any(p => p.Kind == ObjectiveKind.DestroyBase) || ai.Commander.Running(ObjectiveKind.DestroyBase), Is.True, "proposed once its first attack time has come");
    }

    // ---- G2: whole expansions, a threat's worth ----

    private static float Floor(AiContext ai) => ai.Config.Commander.Ambitions.Survive.ThreatMin * ai.Policy.AttackAdvantage;

    [Test]
    public void StarveStrikesEachExpansionOnceWithAtLeastAThreatsWorth()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 at = FarSite(world, ai);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, at);
        float baseR = ai.Config.Play.BaseRadius;
        int2[] away = world.Sites.Where(s => math.distance((float2)s, (float2)at) > baseR + 8f && math.distance((float2)s, ai.State.Home) > baseR + 8f).ToArray();
        Assume.That(away.Length, Is.GreaterThan(0), "a site away from both bases");
        for (int i = 0; i < 3; i++) world.AddBuilding(world.Enemy, BuildingType.Miner, away[0] + new int2(3 * i, 0));
        world.SeeAll = true;
        world.Run(3.0);
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        Plan p = Method(ai, ObjectiveKind.DestroyBase, "DestroyBase.Starve").Build(ai, o);
        Assert.That(Shape(p), Is.EqualTo("FormForce, Attack, WaitUntil, FormForce, Move, Attack, Attack, WaitUntil"), "one strike for the expansion's three Miners, then Timing");
        Assert.That(p.Steps[0].Needs.Strength, Is.GreaterThanOrEqualTo(Floor(ai) - 0.01f), "at least a threat's worth × AttackAdvantage (not one Scout)");
        Assert.That(p.Steps[1].Target, Is.EqualTo(0), "the whole expansion, not one Miner");
        Assert.That(math.distance((float2)p.Steps[1].At, (float2)away[0]), Is.LessThan(12f), "at the expansion");
    }

    [Test]
    public void AStrikeWantsAtLeastAThreatsWorthAndThenClearsTheExpansion()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 far = FarSite(world, ai);
        int miner = world.AddBuilding(world.Enemy, BuildingType.Miner, far);
        world.SeeAll = true;
        world.Run(3.0);
        var o = new Objective { Id = 11, Kind = ObjectiveKind.Strike, Ambition = AmbitionKind.Eliminate, At = far, Target = miner, Owner = world.Enemy, Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        Plan raid = Method(ai, ObjectiveKind.Strike, "Strike.Raid").Build(ai, o);
        Assert.That(raid.Steps[0].Needs.Strength, Is.GreaterThanOrEqualTo(Floor(ai) - 0.01f), "nothing seen there still wants a threat's worth");
        Assert.That(Shape(raid), Is.EqualTo("FormForce, Move, Attack, Attack, Move"), "the Miner, then the rest of its expansion, then home");
        Assert.That(raid.Steps[2].Target, Is.EqualTo(miner));
        Assert.That(raid.Steps[3].Target, Is.EqualTo(0));
        Plan post = Method(ai, ObjectiveKind.Strike, "Strike.Post").Build(ai, o);
        Assert.That(post.Steps[0].Needs.Strength, Is.GreaterThanOrEqualTo(Floor(ai) - 0.01f));
    }

    [Test]
    public void ARaidWithTooFewFastUnitsTakesSlowerOnes()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var forces = new ForceCommander();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, forces, new ArmyManager());
        world.Brain.SetDials(1f, 0f);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        float2 home = (float2)world.Sites[0];
        world.AddUnit(world.Ai, UnitType.Scout, home + new float2(6f, 6f));
        Units(world, world.Ai, UnitType.Tank, 8, home + new float2(8f, 6f));
        world.State = GameState.Playing;
        world.RevealAll();
        world.Run(2.0);
        AiContext ai = world.Brain.Context;
        var o = new Objective { Id = 21, Kind = ObjectiveKind.Strike, At = world.Sites[1], Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        var form = new Step { Kind = StepKind.FormForce, At = (int2)math.floor(home), Needs = new Needs { Strength = Floor(ai) }, ShareKey = ShareKeys.Force(o.Id) };
        o.Plan = new Plan(new StrikeRaid());
        o.Plan.Add(form);
        StepState r = forces.Run(ai, o, form);
        Assert.That(r, Is.EqualTo(StepState.Done));
        ForceGroup f = forces.ById(form.Handle);
        Assert.That(f.Strength, Is.GreaterThanOrEqualTo(Floor(ai) - 0.01f), $"one Scout isn't enough: it took Tanks too ({f.Units.Count} units, {f.Strength:0})");
    }

    // ---- G3: resized, not failed, before its force forms ----

    [Test]
    public void ADestroyBaseWhoseEnemyOutgrowsItBeforeItFormsKeepsItsMethodResized()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, new ForceCommander(), new ArmyManager());
        world.Brain.SetDials(1f, 0f);
        var lib = new MethodLibrary(); lib.Add(new DestroyBaseTiming());
        c.Methods = lib;
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        float2 home = (float2)world.Sites[0];
        world.AddUnit(world.Ai, UnitType.Tank, home + new float2(6f, 6f)); // short of the force it wants: it waits for its army
        int2 at = world.Sites.OrderByDescending(s => math.distancesq((float2)s, home)).First();
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, at);
        Units(world, world.Enemy, UnitType.Tank, 2, (float2)at + new float2(4f, 4f));
        world.State = GameState.Playing;
        world.RevealAll();
        world.SeeAll = true;
        AiContext ai = world.Brain.Context;
        world.Brain.DebugEnabled = true;
        c.Ambitions = new FakeAmbitions
        {
            Do = (ctx, cm) =>
            {
                if (ctx.Beliefs.Knows(hq)) cm.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, 1f, at, ctx.State.RegionAt((float2)at + 0.5f, 8f), owner: world.Enemy, target: hq);
            },
        };
        world.Run(12.0);
        Objective o = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.DestroyBase && x.Running);
        Assert.That(o, Is.Not.Null, "the Destroy base started");
        Assume.That(o.Plan, Is.Not.Null);
        float before = Assumptions.FormStep(o).Needs.Strength;
        Units(world, world.Enemy, UnitType.Tank, 30, (float2)at + new float2(6f, 2f));
        world.Run(12.0);
        var lines = new List<AiLogLine>();
        ai.Log.Read(0, null, 200, lines);
        Assert.That(o.Running, Is.True, $"still running ({o.End}; {string.Join(" | ", lines.Where(l => l.Kind != AiLogKind.Order).Select(l => l.Text))})");
        Assert.That(o.Failed, Is.Empty, "a break before its force forms isn't a failed method");
        Assert.That(o.Plan, Is.Not.Null);
        Assert.That(o.Plan.Method.Name, Is.EqualTo("DestroyBase.Timing"));
        Assert.That(Assumptions.FormStep(o).Needs.Strength, Is.GreaterThan(before * 5f), "its force is sized for the enemy it believes in now");
    }

    // ---- G6: readouts ----

    [Test]
    public void ObjectiveEndsAreCountedByKindAndReason()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        world.Run(60.0);
        var byKind = Part3(world)["objectiveEndsByKind"] as Dictionary<string, Dictionary<string, int>>;
        Assert.That(byKind, Is.Not.Null, "part3.objectiveEndsByKind");
        var ends = (Dictionary<string, int>)Part3(world)["objectiveEnds"];
        foreach (KeyValuePair<string, int> e in ends)
            Assert.That(byKind.Values.Sum(k => k.GetValueOrDefault(e.Key)), Is.EqualTo(e.Value), $"{e.Key}: the kinds add up to the total");
        Assert.That(byKind.Values.Sum(k => k.Values.Sum()), Is.GreaterThan(0), "something ended in a minute");
    }

    [Test]
    public void AnEnemyHqDestroyedIsCreditedToWhatStoodNearIt()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        var forces = new ForceCommander();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, forces, new ArmyManager());
        world.Brain.SetDials(1f, 0f);
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        float2 home = (float2)world.Sites[0];
        int2 at = world.Sites.OrderByDescending(s => math.distancesq((float2)s, home)).First();
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, at);
        Units(world, world.Ai, UnitType.Tank, 6, (float2)at + new float2(3f, 3f));
        world.State = GameState.Playing;
        world.RevealAll();
        world.SeeAll = true;
        world.Run(3.0);
        var near = Part3(world)["hqNear"] as Dictionary<string, string>;
        Assert.That(near, Is.Not.Null, "part3.hqNear");
        Assert.That(near.GetValueOrDefault(world.Enemy.ToString()), Is.EqualTo("reflex"), "units in no force near their HQ: a reflex");
        world.Buildings.RemoveAll(b => b.Id == hq);
        world.Eliminate(world.Enemy);
        world.Run(3.0);
        var kills = Part3(world)["hqKills"] as Dictionary<string, int>;
        Assert.That(kills, Is.Not.Null, "part3.hqKills");
        Assert.That(kills.GetValueOrDefault("reflex"), Is.EqualTo(1), "the HQ it saw fall is credited to what stood by it");
    }

    // ---- G7: the Army and Know deadline drops ----

    /// <summary>
    /// An Army on producers whose queues the idle reflex filled: the queued units run out before the step's start, which the
    /// estimate didn't count (a 4-Heavy queue on a Heavy factory is 20 s), so the Army was dropped at a deadline a few
    /// seconds past its bare build time (the bench's deadlineDrops: Armies of every size dropped 12 to 16 s after starting).
    /// </summary>
    [Test]
    public void AnArmyOnProducersWithFullQueuesFinishesBeforeItsDeadline()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c, new ProductionManager());
        world.Brain.SetDials(1f, 0f);
        int hq = world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        int2 at = world.Buildings.Single(b => b.Id == hq).Anchor;
        for (int i = 0; i < 12; i++) world.AddBuilding(world.Ai, BuildingType.Barracks, at + new int2(-30 + 5 * (i % 6), 10 + 5 * (i / 6)));
        for (int i = 0; i < 6; i++) world.AddBuilding(world.Ai, BuildingType.HeavyFactory, at + new int2(-30 + 6 * i, 22));
        world.Resources = 500000f;
        world.State = GameState.Playing;
        world.RevealAll();
        bool propose = false;
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => { if (propose) cm.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, 1f, at, owner: world.Enemy, strength: 5000f); } };
        world.Run(60.0); // money piles up: the idle reflex fills every producer's queue
        Assume.That(world.Buildings.Count(b => b.OwnerId == world.Ai && b.Type == BuildingType.HeavyFactory && b.Queued > 0), Is.GreaterThan(0), "the reflex queued units on the Heavy factories");
        propose = true;
        Objective o = null;
        var seen = new List<string>();
        for (int t = 0; t < 120 && (o == null || o.Running); t++)
        {
            world.Run(1.0);
            o ??= c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.Army);
            if (o?.Plan != null && t % 4 == 0)
                seen.Add($"{t}s deadline {o.Deadline - world.Brain.Context.Now:0}: " + string.Join(", ", o.Plan.Steps.Select(st => $"{st.Text} {st.State} est {st.Finish - world.Brain.Context.Now:0}")));
        }
        Assert.That(o, Is.Not.Null, "the Army started");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Done), "its units were made before its deadline: " + string.Join(" | ", seen));
    }

    /// <summary>A Scout step doesn't take a Scout a force holds (its force's orders kept it from the area, and the Know was dropped at its deadline).</summary>
    [Test]
    public void AScoutStepDoesNotTakeAScoutAForceHolds()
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
        world.Run(150.0); // past the opening sweep
        AiContext ai = world.Brain.Context;
        var raid = new Objective { Id = 31, Kind = ObjectiveKind.Strike, At = world.Sites[1], Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        var form = new Step { Kind = StepKind.FormForce, At = (int2)math.floor(home), Needs = new Needs { Strength = 20f }, ShareKey = ShareKeys.Force(raid.Id) };
        raid.Plan = new Plan(new StrikeRaid());
        raid.Plan.Add(form);
        Assume.That(forces.Run(ai, raid, form), Is.EqualTo(StepState.Done));
        Assume.That(forces.Of(scout), Is.Not.Null, "the raid holds the Scout");
        var know = new Objective { Id = 32, Kind = ObjectiveKind.Know, At = world.Sites[2], Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        var look = new Step { Kind = StepKind.Scout, At = world.Sites[2], Unit = UnitType.Scout, Count = 1 };
        know.Plan = new Plan(new KnowScout());
        know.Plan.Add(look);
        scouting.Run(ai, know, look);
        Assert.That(ai.State.Scouts.Contains(scout), Is.False, "the raid's Scout isn't sent to look");
    }

    /// <summary>A Know.Scout with no Scout to send counts making one, and the walk over ground (× MarchSlack), in its estimate.</summary>
    [Test]
    public void AKnowScoutsEstimateCountsMakingAScoutAndTheWalkOverGround()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        world.Units.RemoveAll(u => u.OwnerId == world.Ai && u.Type == UnitType.Scout);
        world.Run(1.0);
        int2 far = FarSite(world, ai);
        var o = new Objective { Id = 41, Kind = ObjectiveKind.Know, At = far, Value = 1f, State = ObjectiveState.Running, Started = ai.Now };
        Plan p = Method(ai, ObjectiveKind.Know, "Know.Scout").Build(ai, o);
        UnitConfig scout = ai.State.UnitOf(UnitType.Scout);
        float walk = math.distance(ai.State.Home, (float2)far + 0.5f) / scout.MoveSpeed;
        Assert.That(p.Steps[0].Needs.Seconds, Is.GreaterThanOrEqualTo(scout.BuildSeconds + walk * ai.Config.Play.MarchSlack - 0.01f), "making a Scout, then its walk over ground");
    }
}
