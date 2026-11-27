using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>v0.21.3 stall 3, F4: the commit cap counts from the commitment, and a Destroy base's deadline is set again once its army wait passes.</summary>
public partial class StallFix3Tests
{
    private sealed class RunningExecutor : IStepExecutor
    {
        public bool Handles(StepKind kind) => true;
        public StepState Run(AiContext ai, Objective o, Step s) => StepState.Running;
        public void Release(AiContext ai, Objective o, Step s) { }
    }

    /// <summary>
    /// An objective that started long ago and committed only now (its force set off) outlives its passed deadline for
    /// <c>CommitMaxSeconds</c> from the commitment (before, from its start: a Destroy base that waited minutes for its army
    /// was dropped on its march), and then ends at its deadline: nothing runs for ever.
    /// </summary>
    [Test]
    public void TheCommitCapCountsFromTheCommitmentAndStillEnds()
    {
        var world = new AiSandbox(256, 5);
        var c = new CommanderManager();
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, c);
        world.Brain.SetDials(1f, 0f);
        c.Register(new RunningExecutor());
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.Resources = 5000f;
        world.State = GameState.Playing;
        world.RevealAll();
        int2 far = world.Sites.OrderByDescending(x => math.distancesq((float2)x, (float2)world.Sites[0])).First();
        c.Ambitions = new FakeAmbitions { Do = (ai, cm) => cm.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, 1f, far) };
        world.Run(6.0);
        Objective o = c.All.FirstOrDefault(x => x.Kind == ObjectiveKind.Know && x.Running);
        Assert.That(o, Is.Not.Null, "the objective runs");
        float cap = world.Brain.Context.Config.Commander.CommitMaxSeconds;
        o.Started = world.Time - cap - 100.0; // it waited long before it committed
        o.Deadline = world.Time - 1.0;
        o.Committed = true;
        world.Run(5.0);
        Assert.That(o.Running, Is.True, "committed just now: its commitment holds past the deadline");
        for (int t = 0; t < (int)(cap / 10f) + 2 && o.Running; t++) { o.Committed = true; world.Run(10.0); }
        Assert.That(o.Running, Is.False, "the cap ends it");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Deadline));
    }

    /// <summary>
    /// A Destroy base's deadline set at its first fit assumed the army it waits for would come in time; once its army wait
    /// passes, the deadline is estimated again from then (the march still ahead), not left at the first estimate.
    /// </summary>
    [Test]
    public void ADestroyBasesDeadlineIsEstimatedAgainWhenItsArmyWaitPasses()
    {
        var (world, ai) = Brain(AiStyle.Balanced);
        int2 at = FarSite(world, ai);
        int hq = world.AddBuilding(world.Enemy, BuildingType.Base, at);
        Units(world, world.Enemy, UnitType.Tank, 2, (float2)at + new float2(6f, 6f));
        Units(world, world.Ai, UnitType.Tank, 20, ai.State.Home + new float2(4f, 4f));
        world.SeeAll = true;
        world.Run(2.0);
        world.SeeAll = false;
        Objective o = DestroyBase(ai, world.Enemy, at, hq);
        o.Plan = Method(ai, ObjectiveKind.DestroyBase, "DestroyBase.Timing").Build(ai, o);
        ai.Commander.Track(o);
        o.Committed = true; // not proposed yet (before FirstAttackSeconds): kept by its commitment
        o.Deadline = world.Time + 3.0;
        Step wait = DestroyBaseMethod.ArmyWaitOf(o);
        Assert.That(wait.Until(ai), Is.True, "its army is there: the wait passes");
        world.Run(1.0);
        Assert.That(o.Running, Is.True);
        Assert.That(o.Deadline, Is.GreaterThan(world.Time + 10.0), "the deadline was estimated again from the march ahead");
    }
}
