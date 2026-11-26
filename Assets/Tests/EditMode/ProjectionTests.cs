using System.Collections.Generic;
using NUnit.Framework;
using WAR2D.Ai;

/// <summary>v0.21.3 §6.2: plans see ahead: money, Builders, production and strength over the horizon.</summary>
public class ProjectionTests
{
    private static Projection Fresh(float bank = 0f, float income = 10f, int builders = 2)
    {
        var p = new Projection(240f, 10f);
        p.Reset(0, bank, income, 0f, 0f, builders, new Dictionary<BuildingType, int> { [BuildingType.Barracks] = 1 }, 0f);
        return p;
    }

    [Test]
    public void AffordableNowStartsNow()
    {
        Projection p = Fresh(bank: 500f);
        Assert.AreEqual(0, p.TryReserve(new Needs { Money = 400f, Seconds = 10f }, 0), 1e-6);
    }

    [Test]
    public void UnaffordableWaitsForIncome()
    {
        Projection p = Fresh(bank: 0f, income: 10f);
        double t = p.TryReserve(new Needs { Money = 300f, Seconds = 10f }, 0);
        Assert.AreEqual(30, t, 1e-6); // 10/s → 300 after 30 s
    }

    [Test]
    public void ASecondSpendSeesTheFirst()
    {
        Projection p = Fresh(bank: 0f, income: 10f);
        p.TryReserve(new Needs { Money = 300f, Seconds = 10f }, 0);
        double t = p.TryReserve(new Needs { Money = 300f, Seconds = 10f }, 0);
        Assert.AreEqual(60, t, 1e-6);
    }

    [Test]
    public void BuildersAreHeldForTheStepsSpan()
    {
        Projection p = Fresh(bank: 10000f, builders: 1);
        Assert.AreEqual(0, p.TryReserve(new Needs { Builders = 1, Seconds = 30f }, 0), 1e-6);
        Assert.AreEqual(30, p.TryReserve(new Needs { Builders = 1, Seconds = 10f }, 0), 1e-6);
    }

    [Test]
    public void AStepRunningPastTheHorizonHoldsTheBucketsInsideIt()
    {
        Projection p = Fresh(bank: 10000f, builders: 1);
        Assert.AreEqual(200, p.TryReserve(new Needs { Builders = 1, Seconds = 60f }, 200), 1e-6); // 200–260 against a 240 s horizon
        Assert.AreEqual(0, p.BuildersAt(230));
        Assert.AreEqual(0, p.Failures);
        Assert.False(p.Within(240));
        Assert.True(p.Within(230));
    }

    [Test]
    public void BeyondTheHorizonDoesNotFit()
    {
        Projection p = Fresh(bank: 0f, income: 1f);
        Assert.IsNaN(p.TryReserve(new Needs { Money = 1e6f, Seconds = 10f }, 0));
        Assert.AreEqual(1, p.Failures);
    }

    [Test]
    public void PlannedIncomeCounts()
    {
        Projection p = Fresh(bank: 0f, income: 0f);
        p.AddIncome(0, 20f);
        Assert.AreEqual(10, p.TryReserve(new Needs { Money = 200f, Seconds = 10f }, 0), 1e-6);
    }

    [Test]
    public void BuilderWorkSumsReservations()
    {
        Projection p = Fresh(bank: 10000f, builders: 4);
        p.TryReserve(new Needs { Builders = 2, BuilderSeconds = 60f, Seconds = 30f }, 0);
        p.TryReserve(new Needs { Builders = 1, BuilderSeconds = 20f, Seconds = 20f }, 100);
        Assert.AreEqual(60f, p.BuilderWork(90f), 1e-3f);
        Assert.AreEqual(80f, p.BuilderWork(240f), 1e-3f);
    }
}
