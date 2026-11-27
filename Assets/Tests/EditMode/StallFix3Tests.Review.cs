using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;

/// <summary>
/// v0.21.3 stall fix 3, review fixes (review-stall3.md): I1 a Destroy base whose refit fails once its army wait passes
/// keeps its deadline, I2 the Done-block exemption is only for a guessed site's Know, and the Minors' test gaps.
/// </summary>
public partial class StallFix3Tests
{
    /// <summary>A method that is never searched for (the tests give its plan by hand).</summary>
    private sealed class HandPlan : IMethod
    {
        public string Name => "HandPlan";
        public ObjectiveKind For => ObjectiveKind.Know;
        public bool Applies(AiContext ai, Objective o) => false;
        public float Weight(AiContext ai, Objective o) => 0f;
        public IReadOnlyList<IAssumption> Assumptions => new IAssumption[0];
        public Plan Build(AiContext ai, Objective o) => null;
    }

    // ---- I1 (F4): a refit that doesn't fit keeps the deadline ----

    /// <summary>
    /// Review I1: once a Destroy base's army wait passes, its force is the whole free army; when another running plan fitted
    /// before it (a Defend's, here a higher-valued one) holds that strength, the refit doesn't fit. The deadline it had still
    /// stands (before, it was cleared to none until a refit fitted, and nothing ended the objective), and it ends by it.
    /// </summary>
    [Test]
    public void ADestroyBaseWhoseRefitDoesNotFitKeepsItsDeadlineAndEndsByIt()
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

        // A running plan worth more (fitted first) holds all but a sliver of its army's strength past the horizon.
        float own = StrengthEstimate.Own(ai.Game, ai.View, float2.zero, 0f);
        var hold = new Objective
        {
            Id = 9313, Kind = ObjectiveKind.Know, Ambition = AmbitionKind.Survive, Owner = world.Enemy, Target = hq,
            At = (int2)math.floor(ai.State.Home), Value = 100f, State = ObjectiveState.Running, Started = ai.Now,
        };
        hold.Plan = new Plan(new HandPlan());
        hold.Plan.Add(new Step
        {
            Kind = StepKind.WaitUntil, Until = _ => false, State = StepState.Running, Start = ai.Now, Finish = ai.Now + 1e5,
            Needs = new Needs { Strength = own * 0.999f }, Text = "holds the army",
        });
        ai.Commander.Track(hold);
        int region = o.Region;
        ai.Commander.Ambitions = new FakeAmbitions
        {
            Do = (x, cm) =>
            {
                cm.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, 1f, at, region, owner: world.Enemy, target: hq);
                cm.Propose(ObjectiveKind.Know, AmbitionKind.Survive, 100f, hold.At, owner: world.Enemy, target: hq);
            },
        };

        double deadline = world.Time + 4.0;
        o.Deadline = deadline;
        Step wait = DestroyBaseMethod.ArmyWaitOf(o);
        Assert.That(wait.Until(ai), Is.True, "its army is there: the wait passes");
        world.Run(1.0);
        Assert.That(o.Running, Is.True);
        Assert.That(Assumptions.FormStep(o).Start, Is.NaN, "the refit doesn't fit: its force waits");
        Assert.That(o.Deadline, Is.EqualTo(deadline), "the deadline it had stands");
        world.Run(6.0);
        Assert.That(o.Running, Is.False, "the deadline ends it");
        Assert.That(o.End, Is.EqualTo(ObjectiveEnd.Deadline));
    }
}
