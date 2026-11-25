using System.Collections.Generic;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>v0.21.3 §3.2: mistakes scale with one open dial; none at 0; chances never pass 1.</summary>
public class MistakeTests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    private static Dictionary<AiMistake, AiMistakeConfig> Kinds() => ConfigLoader.LoadConfig().Ai.Policy.Mistakes;

    [Test]
    public void EveryKindHasARate()
    {
        foreach (AiMistake k in System.Enum.GetValues(typeof(AiMistake)))
            Assert.That(Kinds().ContainsKey(k), $"<Policy><Mistakes><{k}> missing");
    }

    [Test]
    public void ChanceIsZeroAtZeroAndUnderOneAnywhere()
    {
        foreach (float m in new[] { 0f, 0.1f, 0.25f, 1f, 10f, 100f, 1e6f })
        {
            var dice = new AiDice(5, m, 10f, Kinds());
            foreach (AiMistake k in System.Enum.GetValues(typeof(AiMistake)))
            {
                float p = dice.Chance(k);
                if (m == 0f) Assert.AreEqual(0f, p, k.ToString());
                Assert.That(p, Is.InRange(0f, 1f), $"{k} at {m}");
            }
        }
    }

    [Test]
    public void ChanceRisesWithMistakes()
    {
        float prev = -1f;
        foreach (float m in new[] { 0f, 0.05f, 0.1f, 0.25f, 0.5f, 1f, 5f })
        {
            float p = new AiDice(5, m, 10f, Kinds()).Chance(AiMistake.Timing);
            Assert.Greater(p + 1e-6f, prev, $"at {m}");
            prev = p;
        }
    }

    [Test]
    public void PresetsSlipAboutAsOftenAsBefore()
    {
        // Before v0.21.3 a slip fired with chance = Mistakes: Easy 0.25, Normal 0.1.
        Assert.AreEqual(0.25f, new AiDice(5, 0.25f, 10f, Kinds()).Chance(AiMistake.Timing), 0.02f);
        Assert.AreEqual(0.10f, new AiDice(5, 0.10f, 10f, Kinds()).Chance(AiMistake.Timing), 0.02f);
    }

    [Test]
    public void NothingRollsAtZero()
    {
        var dice = new AiDice(5, 0f, 0f, Kinds());
        for (int i = 0; i < 1000; i++)
            foreach (AiMistake k in System.Enum.GetValues(typeof(AiMistake)))
                Assert.False(dice.Roll(k, i), k.ToString());
        Assert.AreEqual(0, dice.Total);
    }

    [Test]
    public void NoAlarmOrDefendStartsWithoutASighting()
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Easy, AiStyle.Balanced);
        world.Brain.SetDials(speed: 1f, mistakes: 100f);
        world.ThinkNow();
        world.Run(2.0);
        world.State = GameState.Playing;
        world.Run(120.0); // no enemy ever comes near
        Assert.AreEqual(0, world.Brain.Manager<AlarmManager>().Opened);
        Assert.False(world.Brain.Context.Commander.Running(ObjectiveKind.Defend), "a Defend with nothing seen");
    }

    // ---------- v0.21.3 §7: beliefs (Task 2.2) ----------

    /// <summary>A playing match whose brain runs at Speed 1 and these Mistakes.</summary>
    private static AiSandbox PlayingAt(float mistakes)
    {
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Easy, AiStyle.Balanced);
        world.Brain.SetDials(speed: 1f, mistakes: mistakes);
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "the HQ is placed while HQs are placed");
        world.State = GameState.Playing;
        world.ThinkNow();
        return world;
    }

    private static int2 HqOf(AiSandbox world) => world.Buildings.Find(b => b.OwnerId == world.Ai && b.Type == BuildingType.Base).Anchor;

    /// <summary>The start site farthest from the AI's HQ.</summary>
    private static int2 FarSite(AiSandbox world)
    {
        int2 hq = HqOf(world), best = hq;
        foreach (int2 s in world.Sites) if (math.distancesq((float2)s, (float2)hq) > math.distancesq((float2)best, (float2)hq)) best = s;
        return best;
    }

    [Test]
    public void StaleHoldsOnlyWhatItSawUntilItLooksAgain()
    {
        AiSandbox world = PlayingAt(100f);
        AiContext ai = world.Brain.Context;
        int2 far = FarSite(world);
        int id = world.AddBuilding(world.Enemy, BuildingType.Barracks, far);
        world.SeeAll = true;
        world.ThinkNow();
        Assert.That(ai.Board.EnemyBuildings.ContainsKey(id), "it sees the Barracks");
        world.Buildings.RemoveAll(b => b.Id == id); // destroyed while in sight
        world.ThinkNow();
        Assert.False(ai.Board.EnemyBuildings.ContainsKey(id), "the records stay true: it is gone");
        Assert.That(ai.Beliefs.IsHallucinated(id), "at Mistakes 100 the loss goes unregistered (Stale)");
        Assert.That(ai.Beliefs.Knows(id));
        var seen = new HashSet<int>(ai.Board.EverSeenIds());
        int stale = 0;
        foreach (BelievedBuilding b in ai.Beliefs.Buildings)
        {
            Assert.That(seen.Contains(b.Id), $"building {b.Id} believed but never seen");
            if (b.Stale) stale++;
        }
        Assert.AreEqual(1, stale, "only the lost Barracks is Stale");
        world.ThinkNow();
        Assert.That(ai.Beliefs.IsHallucinated(id), "still in sight since the loss: it hasn't looked again");
        world.SeeAll = false;
        world.Blind.Add(far);
        world.ThinkNow();
        Assert.That(ai.Beliefs.IsHallucinated(id), "out of sight it still believes the Barracks there");
        world.Blind.Remove(far);
        world.SeeAll = true;
        world.ThinkNow();
        Assert.False(ai.Beliefs.IsHallucinated(id), "it looked again: the Stale belief ends");
        Assert.False(ai.Beliefs.Knows(id));
    }

    [Test]
    public void MisreadOnlyMovesBetweenTypesItSaw()
    {
        AiSandbox world = PlayingAt(100f);
        AiContext ai = world.Brain.Context;
        int2 far = FarSite(world);
        for (int i = 0; i < 6; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)far + new float2(i, 3));
        for (int i = 0; i < 2; i++) world.AddUnit(world.Enemy, UnitType.Scout, (float2)far + new float2(i, 5));
        world.SeeAll = true;
        bool misread = false;
        for (int k = 0; k < 4; k++)
        {
            world.Run(ai.Policy.SlipSeconds + 0.5);
            EnemyModel model = ai.Board.Models[world.Enemy];
            Assert.AreEqual(6f, model.Peak[(int)UnitType.Tank], 1e-3f, "the records stay true");
            float believed = 0f, truth = 0f;
            foreach (KeyValuePair<UnitType, float> e in ai.Beliefs.MakeupOf(world.Enemy))
            {
                Assert.Greater(model.Peak[(int)e.Key], 0f, $"{e.Key} believed but never seen from that enemy");
                believed += e.Value;
                if (math.abs(e.Value - model.Peak[(int)e.Key]) > 1e-3f) misread = true;
            }
            for (int t = 0; t < model.Peak.Length; t++) truth += model.Peak[t];
            Assert.AreEqual(truth, believed, 1e-3f, "a misread moves a share between seen types; it adds nothing");
        }
        Assert.That(misread, "at Mistakes 100 its makeup is misread");
        Assert.Greater(ai.Dice.Mistakes(AiMistake.Misread), 0);
    }

    [Test]
    public void AnArmyInItsBaseIsNeverForgotten()
    {
        AiSandbox world = PlayingAt(100f);
        AiContext ai = world.Brain.Context;
        int other = world.AddPlayer(8, 2); // a second enemy, its army far away
        int2 hq = HqOf(world), far = FarSite(world);
        for (int i = 0; i < 3; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)hq + new float2(4 + i, 4));
        for (int i = 0; i < 3; i++) world.AddUnit(other, UnitType.Tank, (float2)far + new float2(i, 3));
        world.SeeAll = true;
        world.ThinkNow();
        Assert.That(ai.Board.Armies.ContainsKey(world.Enemy) && ai.Board.Armies.ContainsKey(other), "both armies seen");
        world.Units.RemoveAll(u => u.OwnerId == world.Enemy || u.OwnerId == other); // both out of sight
        world.SeeAll = false;
        bool otherForgotten = false;
        for (int k = 0; k < 6; k++)
        {
            world.Run(ai.Policy.SlipSeconds);
            if (ai.Board.Armies.ContainsKey(world.Enemy)) Assert.That(ai.Beliefs.TryGetArmy(world.Enemy, out _), "an army inside its base is never forgotten");
            if (ai.Board.Armies.ContainsKey(other) && !ai.Beliefs.TryGetArmy(other, out _)) otherForgotten = true;
        }
        Assert.That(ai.Board.Armies.ContainsKey(world.Enemy), "the record is kept (ArmyMemorySeconds)");
        Assert.That(otherForgotten, "at Mistakes 100 an army out of sight away from its bases is forgotten");
    }

    [Test]
    public void BelievedStrengthIsNeverBelowTheCheapestUnitSeen()
    {
        AiSandbox world = PlayingAt(100f);
        AiContext ai = world.Brain.Context;
        int2 far = FarSite(world);
        world.AddUnit(world.Enemy, UnitType.Scout, (float2)far + new float2(0, 4)); // a lone Scout: misjudged low, it would go below one Scout
        world.SeeAll = true;
        float scout = StrengthEstimate.Value(world.Game, UnitType.Scout);
        bool under = false;
        int checks = 0;
        for (int k = 0; k < 24; k++)
        {
            world.Run(ai.Policy.SlipSeconds * 0.5);
            if (!ai.Beliefs.TryGetArmy(world.Enemy, out ArmySighting s)) continue;
            checks++;
            Assert.GreaterOrEqual(ai.Beliefs.StrengthOf(s), scout - 1e-3f, "its army");
            Assert.GreaterOrEqual(ai.Beliefs.StrengthOf(world.Enemy), scout - 1e-3f, "the enemy");
            foreach (BelievedForce f in ai.Beliefs.Forces) Assert.GreaterOrEqual(f.Strength, scout - 1e-3f, "a believed force");
            Assert.GreaterOrEqual(scout * ai.Beliefs.TheirFactor(world.Enemy, scout), scout - 1e-3f, "the advantage paths' factor");
            if (ai.Beliefs.Misjudge(world.Enemy) < 1f) under = true;
        }
        Assert.Greater(checks, 0, "the Scout was believed");
        Assert.That(under, "it judged them weaker at least once (so the floor was needed)");
    }

    [Test]
    public void AtZeroBeliefsAreTheTruth()
    {
        AiSandbox world = PlayingAt(0f);
        AiContext ai = world.Brain.Context;
        int2 far = FarSite(world);
        world.AddBuilding(world.Enemy, BuildingType.Base, far);
        int barracks = world.AddBuilding(world.Enemy, BuildingType.Barracks, far + new int2(-8, 0));
        world.AddBuilding(world.Enemy, BuildingType.GunTurret, far + new int2(0, -6));
        for (int i = 0; i < 4; i++) world.AddUnit(world.Enemy, UnitType.Tank, (float2)far + new float2(i - 2, 6));
        for (int i = 0; i < 2; i++) world.AddUnit(world.Enemy, UnitType.Scout, (float2)far + new float2(i, 8));
        world.SeeAll = true;
        world.Run(5.0);
        world.Buildings.RemoveAll(b => b.Id == barracks); // destroyed while in sight
        world.Run(2.0);
        world.Units.RemoveAll(u => u.OwnerId == world.Enemy); // its army leaves sight
        world.SeeAll = false;
        world.Run(15.0);

        // Buildings: exactly the records.
        IReadOnlyList<BelievedBuilding> believed = ai.Beliefs.Buildings;
        Assert.AreEqual(ai.Board.EnemyBuildings.Count, believed.Count);
        Assert.Greater(believed.Count, 0);
        foreach (BelievedBuilding b in believed)
        {
            Assert.That(ai.Board.EnemyBuildings.TryGetValue(b.Id, out AiBuilding r), $"building {b.Id} believed, not in the records");
            Assert.AreEqual(r.OwnerId, b.Owner);
            Assert.AreEqual(r.Type, b.Type);
            Assert.AreEqual(r.Anchor, b.Anchor);
            Assert.False(b.Stale);
        }
        Assert.False(ai.Beliefs.Knows(barracks), "the lost Barracks is registered");

        // Forces: exactly the sightings with strength.
        int armies = 0;
        foreach (ArmySighting s in ai.Board.Armies.Values) if (StrengthEstimate.Of(world.Game, s) > 0f) armies++;
        Assert.Greater(armies, 0);
        Assert.AreEqual(armies, ai.Beliefs.Forces.Count);
        foreach (BelievedForce f in ai.Beliefs.Forces)
        {
            ArmySighting s = ai.Board.Armies[f.Owner];
            Assert.AreEqual(s.Centre, f.Centre);
            Assert.AreEqual(s.Time, f.LastSeen);
            Assert.AreEqual(StrengthEstimate.Of(world.Game, s), f.Strength);
            Assert.AreEqual(StrengthEstimate.Of(world.Game, s), ai.Beliefs.StrengthOf(s));
            Assert.False(f.Misjudged);
        }
        Assert.AreEqual(StrengthEstimate.Enemy(world.Game, ai.Board, world.Enemy, ai.State.Home, 1e6f, ai.Config.Play.TurretStrength), ai.Beliefs.StrengthOf(world.Enemy));

        // Makeup: exactly the model's peaks.
        EnemyModel m = ai.Board.Models[world.Enemy];
        Dictionary<UnitType, float> makeup = ai.Beliefs.MakeupOf(world.Enemy);
        int types = 0;
        for (int t = 0; t < m.Peak.Length; t++)
        {
            if (m.Peak[t] <= 0f) { Assert.False(makeup.ContainsKey((UnitType)t)); continue; }
            types++;
            Assert.AreEqual(m.Peak[t], makeup[(UnitType)t]);
        }
        Assert.AreEqual(types, makeup.Count);

        Assert.AreEqual(1f, ai.Beliefs.Misjudge(world.Enemy));
        Assert.AreEqual(0, ai.Beliefs.Hallucinated);
        Assert.AreEqual(0, ai.Dice.Total);
    }
}
