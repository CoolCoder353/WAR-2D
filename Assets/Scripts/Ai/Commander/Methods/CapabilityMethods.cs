using System.Collections.Generic;
using Config;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: Capability, Tech: get the capability by building what it needs, then proving it with units. The unit
    /// (and its producer) by capability: Breach, the unit with the most <c>DamageTable</c> Wall damage per cost among the
    /// types the game has (a Digger's or Bomber's blast counts at its damage); AntiHeavy, the best counter to the heaviest
    /// enemy unit type it has seen (the most worthy of its <c>SeenCounters</c> row that it can make; else the most damage
    /// per cost against heavy units); Vision, a Radar and nothing else. Plan: <c>Place</c> the producer (skipped when one
    /// stands or is being built) → <c>Produce</c> <c>CapabilityFirstUnits</c> of the unit after it. The objective is done when both
    /// are. It depends on nothing beyond the objective's parent.
    /// </summary>
    public sealed class CapabilityTech : MethodBase
    {
        private static readonly IAssumption[] None = new IAssumption[0];

        /// <inheritdoc/>
        public override string Name => "Capability.Tech";

        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.Capability;

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => None;

        /// <summary>True for a Capability objective with an aim, when there is a unit to make it with (for Vision: no Radar stands or is being built).</summary>
        public override bool Applies(AiContext ai, Objective o)
        {
            if (o.Capability == CapabilityKind.Vision) return ai.State.BuildingOf(BuildingType.Radar) != null && ai.State.BuildingCount[(int)BuildingType.Radar] == 0;
            return o.Capability != CapabilityKind.None && UnitFor(ai, o) != UnitType.None;
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            int2 home = (int2)math.floor(ai.State.Home);
            BaseLayout layout = ai.Layouts.Home;
            if (o.Capability == CapabilityKind.Vision)
            {
                if (ai.State.BuildingCount[(int)BuildingType.Radar] > 0) return p; // one stands or is being built
                Then(p, Place(ai, BuildingType.Radar, FreePlot(ai, layout, PlotKind.Intel, home), 1, TravelSeconds(ai, home)), -1);
                return p;
            }
            UnitType unit = UnitFor(ai, o);
            if (unit == UnitType.None) return p;
            BuildingType producer = ArmyMakeup.ProducerOf(unit);
            int after = -1;
            if (ai.State.BuildingCount[(int)producer] == 0) // none standing or being built
            {
                int2 at = FreePlot(ai, layout, PlotKind.Production, home);
                after = Then(p, Place(ai, producer, at, 1, TravelSeconds(ai, at)), -1);
            }
            int n = math.max(1, ai.Config.Commander.CapabilityFirstUnits);
            UnitConfig c = ai.State.UnitOf(unit);
            var produce = new Step
            {
                Kind = StepKind.Produce, Unit = unit, Building = producer, Count = n,
                Needs = new Needs
                {
                    Money = ai.State.CostOf(unit) * n, Unit = unit, Units = n, Producer = producer,
                    Seconds = (c != null ? c.BuildSeconds : 0f) * n / math.max(1, ai.State.CompleteCount[(int)producer]),
                    Strength = -StrengthEstimate.Value(ai.Game, unit) * n,
                },
                ShareKey = ShareKeys.Produce(unit, o.Id), Text = $"{n} {unit} ({o.Capability})",
            };
            Then(p, produce, after);
            return p;
        }

        /// <summary>The unit type that gives the capability (None when none does, or for Vision).</summary>
        public static UnitType UnitFor(AiContext ai, Objective o) => o.Capability switch
        {
            CapabilityKind.Breach => BestBreacher(ai),
            CapabilityKind.AntiHeavy => BestAgainstHeavy(ai),
            _ => UnitType.None,
        };

        /// <summary>The unit type a Breach capability makes (the producible unit with the most Wall damage per cost), or None.</summary>
        public static UnitType Breacher(AiContext ai) => BestBreacher(ai);

        /// <summary>The producible unit with the most Wall damage per cost (damage × the damage table's Wall multiplier over its cost).</summary>
        private static UnitType BestBreacher(AiContext ai)
        {
            UnitType best = UnitType.None;
            float bestRate = 0f;
            foreach (BuildingType prod in ArmyMakeup.ProducerTypes)
            foreach (UnitType t in SpawnerRules.Produces(prod))
            {
                if (!ai.Game.Units.TryGetValue(t, out UnitConfig c)) continue;
                if (c.UpfrontCost <= 0f) continue;
                float damage = (c.IsBomber ? c.BlastDamage : c.Damage) * ai.Game.Damage.Multiplier(t, TargetClass.Wall);
                float rate = damage / c.UpfrontCost;
                if (rate > bestRate) { bestRate = rate; best = t; }
            }
            return best;
        }

        /// <summary>
        /// The best counter to the heaviest (costliest) heavy-armoured unit type it believes the enemies have (else the
        /// game's heaviest): the highest weight in its <c>SeenCounters</c> row among types it can produce, else the unit with
        /// the most damage per cost against heavy units.
        /// </summary>
        private static UnitType BestAgainstHeavy(AiContext ai)
        {
            UnitType heaviest = UnitType.None;
            float worth = 0f;
            foreach (EnemyModel m in ai.Board.Models.Values)
            {
                if (!ai.View.IsEnemy(m.Owner)) continue;
                foreach (KeyValuePair<UnitType, float> seen in ai.Beliefs.MakeupOf(m.Owner))
                    Heavier(ai, seen.Key, seen.Value, ref heaviest, ref worth);
            }
            if (heaviest == UnitType.None)
                foreach (KeyValuePair<UnitType, UnitConfig> u in ai.Game.Units) Heavier(ai, u.Key, 1f, ref heaviest, ref worth);
            UnitType best = UnitType.None;
            float bestWeight = 0f;
            if (heaviest != UnitType.None && ai.Config.SeenCounters.TryGetValue(heaviest, out Dictionary<UnitType, float> row))
                foreach (KeyValuePair<UnitType, float> c in row)
                    if (c.Value > bestWeight && ArmyMakeup.ProducerOf(c.Key) != BuildingType.None && ai.Game.Units.ContainsKey(c.Key)) { bestWeight = c.Value; best = c.Key; }
            if (best != UnitType.None) return best;
            float bestRate = 0f;
            foreach (BuildingType prod in ArmyMakeup.ProducerTypes)
            foreach (UnitType t in SpawnerRules.Produces(prod))
            {
                if (!ai.Game.Units.TryGetValue(t, out UnitConfig c)) continue;
                if (c.UpfrontCost <= 0f) continue;
                float rate = FightModel.Rate(ai.Game, t, c, TargetClass.HeavyUnit, ai.Policy) / c.UpfrontCost;
                if (rate > bestRate) { bestRate = rate; best = t; }
            }
            return best;
        }

        private static void Heavier(AiContext ai, UnitType t, float n, ref UnitType heaviest, ref float worth)
        {
            if (n <= 0f || !ai.Game.Units.TryGetValue(t, out UnitConfig c) || c.Armour != TargetClass.HeavyUnit) return;
            if (c.UpfrontCost > worth) { worth = c.UpfrontCost; heaviest = t; }
        }
    }
}
