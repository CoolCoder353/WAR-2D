using System.Collections.Generic;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;

/// <summary>v0.21 part 2 §3.1: the AI's decision log, dropped proposals and cancels with a reason.</summary>
public class AiLogTests
{
    [TearDown]
    public void TearDown() => ConfigLoader.ResetForTests();

    [Test]
    public void ADisabledLogKeepsNothingAndBuildsNoText()
    {
        var log = new AiLog(4);
        bool built = false;
        log.Add(1.0, AiLogKind.Place, "Builder", 1, int2.zero, () => { built = true; return "x"; });
        Assert.That(log.Count, Is.Zero);
        Assert.That(built, Is.False, "text is built only while the log is on");
    }

    [Test]
    public void TheLogKeepsTheNewestLinesUpToItsSize()
    {
        var log = new AiLog(3) { Enabled = true };
        for (int i = 0; i < 5; i++) log.Add(i, AiLogKind.Order, "Army", i, int2.zero, "line " + i);
        var lines = new List<AiLogLine>();
        log.Read(0, null, 100, lines);
        Assert.That(lines.ConvertAll(l => l.Text), Is.EqualTo(new[] { "line 2", "line 3", "line 4" }), "oldest first, the oldest two dropped");
    }

    [Test]
    public void ReadingFiltersByTimeKindAndLimit()
    {
        var log = new AiLog(16) { Enabled = true };
        log.Add(1, AiLogKind.Cancel, "Builder", 1, int2.zero, "a");
        log.Add(2, AiLogKind.Place, "Builder", 2, int2.zero, "b");
        log.Add(3, AiLogKind.Cancel, "Economy", 3, int2.zero, "c");
        log.Add(4, AiLogKind.Cancel, "Builder", 4, int2.zero, "d");
        var lines = new List<AiLogLine>();
        log.Read(2, AiLogKind.Cancel, 1, lines);
        Assert.That(lines.ConvertAll(l => l.Text), Is.EqualTo(new[] { "d" }), "from 2 s, Cancels only, the newest one when limited");
    }

    [Test]
    public void AnExpiredProposalIsReportedAsDropped()
    {
        var budget = new ActionBudget(actionsPerMinute: 0, burstSeconds: 0, waitSeconds: 5);
        var dropped = new List<int>();
        budget.Dropped = (action, key, priority) => dropped.Add(key);
        budget.Propose(1f, AiAction.CancelBuildings(new[] { 1 }), key: 42, now: 0);
        budget.Spend(10, _ => true); // first spend at 10 s: it waited past 5 s, so it is dropped before any token goes on it
        Assert.That(dropped, Is.EqualTo(new[] { 42 }));
    }

    [Test]
    public void EveryCancelIsCountedAndLoggedWithItsReason()
    {
        var world = new AiSandbox(256, 5);
        AiBrain brain = world.MakeBrain(AiDifficulty.Normal, AiStyle.Balanced);
        var debug = (IAiBrainDebug)brain;
        debug.DebugEnabled = true;
        brain.Context.Cancel(new[] { 7 }, AiCancelReason.Upkeep, AiPriority.Critical, AiKeys.Of(AiKeys.Cancel));
        Assert.That(debug.Cancels[AiCancelReason.Upkeep], Is.EqualTo(1));
        var lines = new List<AiLogLine>();
        debug.ReadLog(0, AiLogKind.Cancel, 10, lines);
        Assert.That(lines, Has.Count.EqualTo(1));
        StringAssert.Contains("Upkeep", lines[0].Text);
    }
}
