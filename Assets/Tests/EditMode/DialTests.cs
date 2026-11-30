using System;
using System.Linq;
using Config;
using NUnit.Framework;

/// <summary>v0.21.3 §3: a difficulty is two open dials, Speed and Mistakes, resolved inside the game's limits.</summary>
public class DialTests
{
    [TearDown] public void TearDown() => ConfigLoader.ResetForTests();

    private static AiConfig Ai => ConfigLoader.LoadConfig().Ai;

    private static AiDifficultyConfig At(float speed, float mistakes) =>
        AiPolicy.Resolve(Ai.Policy, new AiDialsConfig { Speed = speed, Mistakes = mistakes }, Ai.Brain, Ai.Commander);

    [Test]
    public void PresetsResolveToTheSpecTable()
    {
        AiDifficultyConfig easy = At(0f, 0.25f), normal = At(0.5f, 0.1f), hard = At(1f, 0f);
        Assert.AreEqual(1.0f, easy.ThinkSeconds, 1e-4f);
        Assert.AreEqual(0.5f, normal.ThinkSeconds, 1e-4f);
        Assert.AreEqual(0.25f, hard.ThinkSeconds, 1e-4f);
        Assert.AreEqual(30, easy.ActionsPerMinute);
        Assert.AreEqual(95, normal.ActionsPerMinute);
        Assert.AreEqual(300, hard.ActionsPerMinute);
        Assert.AreEqual(6f, easy.ReactionSeconds, 1e-4f);
        Assert.AreEqual(1.732f, normal.ReactionSeconds, 1e-3f);
        Assert.AreEqual(0.5f, hard.ReactionSeconds, 1e-4f);
        Assert.AreEqual(8, easy.PlanSteps);
        Assert.AreEqual(23, normal.PlanSteps);
        Assert.AreEqual(64, hard.PlanSteps);
    }

    [Test]
    public void AnySpeedResolvesInsideItsLimits()
    {
        var speeds = Enumerable.Range(-20, 41).Select(i => i * 0.25f).Concat(new[] { -100f, 100f, -1e6f, 1e6f });
        foreach (float s in speeds)
        {
            AiDifficultyConfig d = At(s, 0f);
            Assert.That(d.ThinkSeconds, Is.InRange(0.05f, 10f), $"speed {s}");
            Assert.That(d.ActionsPerMinute, Is.InRange(1, 3000), $"speed {s}");
            Assert.That(d.ReactionSeconds, Is.InRange(0f, 60f), $"speed {s}");
            Assert.That(d.PlanSteps, Is.InRange(1, 256), $"speed {s}");
            Assert.False(float.IsNaN(d.ThinkSeconds) || float.IsNaN(d.ReactionSeconds), $"speed {s}");
        }
    }

    [Test]
    public void FasterNeverMeansSlower()
    {
        AiDifficultyConfig prev = At(-5f, 0f);
        for (float s = -4.75f; s <= 5f; s += 0.25f)
        {
            AiDifficultyConfig d = At(s, 0f);
            Assert.LessOrEqual(d.ThinkSeconds, prev.ThinkSeconds, $"speed {s}");
            Assert.GreaterOrEqual(d.ActionsPerMinute, prev.ActionsPerMinute, $"speed {s}");
            Assert.LessOrEqual(d.ReactionSeconds, prev.ReactionSeconds, $"speed {s}");
            Assert.GreaterOrEqual(d.PlanSteps, prev.PlanSteps, $"speed {s}");
            prev = d;
        }
    }

    [Test]
    public void AnyMistakesIsAcceptedAndNegativeIsNone()
    {
        Assert.AreEqual(0f, At(1f, -3f).Mistakes);
        Assert.AreEqual(100f, At(1f, 100f).Mistakes);
    }

    [Test]
    public void DifficultiesDifferOnlyInTheirDials()
    {
        AiDifficultyConfig a = At(-2f, 7f), b = At(3f, 0f);
        foreach (var f in typeof(AiDifficultyConfig).GetFields())
        {
            if (AiPolicy.DifficultyFields.Contains(f.Name)) continue;
            Assert.AreEqual(f.GetValue(a), f.GetValue(b), f.Name);
        }
    }

    [TestCase("NaN")]
    [TestCase("Infinity")]
    [TestCase("-Infinity")]
    public void NonFiniteDialsAreConfigErrors(string bad)
    {
        string xml = ConfigTestXml.WithHardSpeed($"<Speed>{bad}</Speed>");
        var errors = new System.Collections.Generic.List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains("Speed"));
    }

    [Test]
    public void TheOldHandsBlockIsRefused()
    {
        string xml = ConfigTestXml.WithHardSpeed("<Hands><ThinkSeconds>0.25</ThinkSeconds></Hands>$0");
        var errors = new System.Collections.Generic.List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains("<Hands> is gone"));
    }
}

internal static class ConfigTestXml
{
    /// <summary>
    /// The shipped GameConfig.xml text with Hard's <c>&lt;Speed&gt;</c> element replaced by <paramref name="to"/>
    /// (<c>$0</c> in it is the original element), whatever Hard's speed is set to.
    /// </summary>
    public static string WithHardSpeed(string to)
    {
        string text = System.IO.File.ReadAllText("Assets/Resources/GameConfig.xml");
        int hard = text.IndexOf("<Difficulty name=\"Hard\">", StringComparison.Ordinal);
        Assert.Greater(hard, 0, "no Hard difficulty");
        var speed = new System.Text.RegularExpressions.Regex("<Speed>[^<]*</Speed>");
        System.Text.RegularExpressions.Match m = speed.Match(text, hard);
        Assert.That(m.Success, Is.True, "no <Speed> after Hard");
        return text.Substring(0, m.Index) + m.Result(to) + text.Substring(m.Index + m.Length);
    }
}
