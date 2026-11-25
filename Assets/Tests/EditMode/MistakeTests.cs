using System.Collections.Generic;
using Config;
using NUnit.Framework;
using WAR2D.Ai;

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
}
