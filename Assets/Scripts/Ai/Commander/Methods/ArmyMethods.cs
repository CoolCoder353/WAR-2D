using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: the makeup of an army against an enemy. Part 3's counter logic, moved out of the Production manager: the
    /// style's army mix (Diggers and Bombers scaled by <c>SpecialUse</c>), moved by <c>CounterShift</c> towards counters of the
    /// enemy units it believes in (<see cref="Beliefs.MakeupOf"/>, so a Misread acts here) and of the enemy buildings it has
    /// seen, then by the strategy's bias. The Production manager keeps its shares as they were (<see cref="Shares"/> with owner
    /// 0); the Army methods turn them into unit counts (<see cref="For"/>).
    /// </summary>
    public static class ArmyMakeup
    {
        /// <summary>The producer buildings that make army units.</summary>
        public static readonly BuildingType[] ProducerTypes = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };

        private static readonly UnitType[] SiegeTypes = { UnitType.Artillery, UnitType.Bomber, UnitType.Digger };
        [System.ThreadStatic] private static float[] mixScratch, counterScratch, buildingScratch;

        /// <summary>The length of the share arrays (indexed by <see cref="UnitType"/> value).</summary>
        public static readonly int Types = System.Enum.GetValues(typeof(UnitType)).Length + 1;

        /// <summary>The producer building that makes a unit type (Barracks, Heavy factory, Siege workshop), or None (Builders, the HQ's).</summary>
        public static BuildingType ProducerOf(UnitType t)
        {
            foreach (BuildingType p in ProducerTypes)
                foreach (UnitType u in SpawnerRules.Produces(p)) if (u == t) return p;
            return BuildingType.None;
        }

        /// <summary>
        /// The army mix (shares summing to 1, by <see cref="UnitType"/> value) into <paramref name="mix"/>: the style's, moved
        /// towards counters of what it believes (by its insight), scaled by the strategy's bias. <paramref name="owner"/> is
        /// the enemy it counters; 0 counters every enemy it has a model of (and with none known, the style's mix). The enemy
        /// buildings it has seen count towards the shift either way. <paramref name="counter"/> and <paramref name="scratch"/>
        /// are scratch arrays of the same length.
        /// </summary>
        public static void Shares(AiContext ai, int owner, float[] mix, float[] counter, float[] scratch)
        {
            AiState state = ai.State;
            System.Array.Clear(mix, 0, mix.Length);
            float sum = 0f;
            foreach (KeyValuePair<UnitType, float> w in ai.Style.ArmyMix)
            {
                float weight = w.Value * (IsSpecial(w.Key) ? ai.Difficulty.SpecialUse : 1f);
                mix[(int)w.Key] += weight;
                sum += weight;
            }
            if (sum > 0f) for (int t = 0; t < mix.Length; t++) mix[t] /= sum;

            float unitWeight = ai.Difficulty.CounterWeight, buildingWeight = ai.Difficulty.BuildingCounterWeight;
            if (unitWeight > 0f || buildingWeight > 0f)
            {
                // Counters of the enemy units its models remember (AI overhaul §4.2) ...
                System.Array.Clear(counter, 0, counter.Length);
                float unitTotal = 0f;
                if (owner != 0) unitTotal += AddCounters(ai, owner, counter);
                else
                    foreach (EnemyModel model in ai.Board.Models.Values)
                        if (ai.View.IsEnemy(model.Owner)) unitTotal += AddCounters(ai, model.Owner, counter);
                // ... and of what the enemy buildings it has seen will make (a Heavy Factory ghost: anti-Heavy), weighed
                // against the unit counters by BuildingCounterWeight.
                float buildingTotal = 0f;
                System.Array.Clear(scratch, 0, scratch.Length);
                foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
                {
                    if (!ai.Config.BuildingCounters.TryGetValue(b.Type, out var against)) continue;
                    float boost = b.Type == BuildingType.GunTurret ? state.TurretCounterBoost : 1f;
                    foreach (KeyValuePair<UnitType, float> c in against) { scratch[(int)c.Key] += c.Value * boost; buildingTotal += c.Value * boost; }
                }
                float buildingScale = buildingTotal > 0f ? (unitTotal > 0f ? unitTotal : 1f) * ai.Config.Play.BuildingCounterWeight / buildingTotal : 0f;
                float unitPart = unitTotal, buildingPart = buildingTotal * buildingScale;
                // Each part counts by its weight (its insight): the shift is CounterShift times the parts' weighted share.
                float weighted = unitPart * unitWeight + buildingPart * buildingWeight;
                if (weighted > 0f)
                {
                    float shift = ai.Config.Play.CounterShift * weighted / (unitPart + buildingPart);
                    for (int t = 0; t < mix.Length; t++)
                    {
                        float c = (counter[t] * unitWeight + scratch[t] * buildingScale * buildingWeight) / weighted;
                        mix[t] = (1f - shift) * mix[t] + shift * c;
                    }
                }
            }

            // v0.21 part 3 §11: turrets stopped its last attack there: its siege types weigh more.
            if (state.SiegeWanted)
                foreach (UnitType t in SiegeTypes)
                    if ((int)t < mix.Length) mix[(int)t] *= 1.5f;
            // Shares summing to 1 again.
            float total = 0f;
            for (int t = 0; t < mix.Length; t++) total += mix[t];
            if (total > 0f) for (int t = 0; t < mix.Length; t++) mix[t] /= total;
        }

        /// <summary>Adds the counters of one enemy's believed makeup (v0.21.3 §7: a Misread moves a share between the types it has seen) and returns their weight.</summary>
        private static float AddCounters(AiContext ai, int owner, float[] counter)
        {
            float total = 0f;
            foreach (KeyValuePair<UnitType, float> seen in ai.Beliefs.MakeupOf(owner))
            {
                float n = seen.Value;
                if (n <= 0f || !ai.Config.SeenCounters.TryGetValue(seen.Key, out var against)) continue;
                foreach (KeyValuePair<UnitType, float> c in against) { counter[(int)c.Key] += n * c.Value; total += n * c.Value; }
            }
            return total;
        }

        private static bool IsSpecial(UnitType t) => t == UnitType.Digger || t == UnitType.Bomber;

        /// <summary>
        /// The units an army of <paramref name="strength"/> against <paramref name="owner"/> is made of: one entry per unit
        /// type (in type order) with the count that carries its share of the mix (<see cref="Shares"/>); each count rounds up,
        /// so the strengths of the counts sum to at least <paramref name="strength"/>. Types with no producer (Builders) and
        /// no worth are left out; with <paramref name="producibleOnly"/> so are types whose producer it hasn't finished yet
        /// (except <paramref name="extra"/>, a producer about to stand), and the rest carry the strength; with
        /// <paramref name="only"/> (an Army's <see cref="Objective.Producer"/>) only that producer's types count. Fills and
        /// returns <paramref name="into"/> (a new list when null); empty when nothing qualifies.
        /// </summary>
        public static List<(UnitType type, int count)> For(AiContext ai, int owner, float strength, List<(UnitType type, int count)> into = null,
            bool producibleOnly = false, BuildingType extra = BuildingType.None, BuildingType only = BuildingType.None)
        {
            List<(UnitType type, int count)> result = into ?? new List<(UnitType type, int count)>(4);
            result.Clear();
            if (!(strength > 0f)) return result;
            float[] mix = mixScratch ??= new float[Types];
            Shares(ai, owner, mix, counterScratch ??= new float[Types], buildingScratch ??= new float[Types]);
            float total = 0f;
            for (int t = 0; t < mix.Length; t++)
            {
                if (!Eligible(ai, (UnitType)t, producibleOnly, extra) || (only != BuildingType.None && ProducerOf((UnitType)t) != only)) mix[t] = 0f;
                total += mix[t];
            }
            if (total <= 0f) return result;
            for (int t = 0; t < mix.Length; t++)
            {
                if (mix[t] <= 0f) continue;
                float value = StrengthEstimate.Value(ai.Game, (UnitType)t);
                int n = (int)math.ceil(mix[t] / total * strength / value - 1e-4f);
                if (n > 0) result.Add(((UnitType)t, n));
            }
            return result;
        }

        [System.ThreadStatic] private static int[] countScratch;

        /// <summary>
        /// The largest strength whose makeup (<see cref="For"/> against <paramref name="owner"/>, with <paramref name="only"/>:
        /// the same mix and the same rounding up) comes to <paramref name="units"/> units (stall 1 review M1: the opening Army's
        /// <c>AttackArmySize</c>; a strength of that many units at the mix's mean worth made a Rusher's 8 into 10, each type's
        /// count rounding up). For gives a type of worth w and share s the count ceil(strength × s / w − 1e-4): it gains its
        /// (k+1)th unit once the strength passes (k + 1e-4) × w / s, so the makeup's size is the number of those thresholds
        /// under the strength, taken here in order. On a tie (types reaching their next unit at the same strength) no strength
        /// gives exactly <paramref name="units"/>: the tied types gain their next unit together and the makeup comes to more,
        /// never fewer (review R2-4: two types of equal share and worth asked for 3 came out 1 + 1, now 2 + 2). Under the mix's
        /// type count it is the types reaching their first unit soonest, not one of each. 0 when nothing qualifies.
        /// </summary>
        public static float StrengthFor(AiContext ai, int owner, int units, BuildingType only = BuildingType.None)
        {
            float[] mix = mixScratch ??= new float[Types];
            int[] n = countScratch ??= new int[Types];
            Shares(ai, owner, mix, counterScratch ??= new float[Types], buildingScratch ??= new float[Types]);
            float total = 0f;
            for (int t = 0; t < mix.Length; t++)
            {
                if (!Eligible(ai, (UnitType)t, false, BuildingType.None) || (only != BuildingType.None && ProducerOf((UnitType)t) != only)) mix[t] = 0f;
                total += mix[t];
            }
            if (total <= 0f || units <= 0) return 0f;
            System.Array.Clear(n, 0, n.Length);
            float last = 0f, next = 0f;
            for (int i = 0; i <= units; i++)
            {
                // The next threshold: the strength at which a type gains its next unit, lowest first.
                int pick = -1;
                next = float.PositiveInfinity;
                for (int t = 0; t < mix.Length; t++)
                {
                    if (mix[t] <= 0f) continue;
                    float at = (n[t] + 1e-4f) * StrengthEstimate.Value(ai.Game, (UnitType)t) / (mix[t] / total);
                    if (at < next) { next = at; pick = t; }
                }
                if (pick < 0) return 0f;
                if (i == units) break;
                n[pick]++;
                last = next;
            }
            // Just under the next threshold, so the makeup is the units counted; on a tie (next at last) just over the last,
            // so the tied types gain their next unit together rather than the makeup coming out short.
            float under = next * (1f - 1e-5f), over = last * (1f + 1e-5f);
            return under > over ? under : over;
        }

        private static bool Eligible(AiContext ai, UnitType t, bool producibleOnly, BuildingType extra)
        {
            if (t == UnitType.None || t == UnitType.Builder || StrengthEstimate.Value(ai.Game, t) <= 0f) return false;
            BuildingType p = ProducerOf(t);
            return p != BuildingType.None && (!producibleOnly || p == extra || ai.State.CompleteCount[(int)p] > 0);
        }
    }

    /// <summary>
    /// v0.21.3 §4.3: what the Army methods share. An Army objective's plan produces the units of its makeup
    /// (<see cref="ArmyMakeup.For"/> against <c>o.Owner</c>, the style's mix when that is 0 or unknown). A Produce step
    /// holds the money of its units, the producer's seconds (build seconds × units over the producers of that type) and adds
    /// the strength of its units once finished (Strength &lt; 0 in the projection). Share key: the unit type and objective.
    /// An Army depends on nothing but its parent objective, which the commander checks (an Army whose parent isn't running
    /// ends NoLongerNeeded).
    /// </summary>
    public abstract class ArmyMethod : MethodBase
    {
        private static readonly IAssumption[] None = new IAssumption[0];

        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.Army;

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => None;

        /// <summary>
        /// A Produce step for <paramref name="n"/> units of a type; <paramref name="extraProducers"/> counts a producer of its
        /// type the plan places first (it makes units as well once it stands). Its seconds are the units' build seconds over
        /// the producers, after the units of other types already queued on them run out (<see cref="QueuedSeconds"/>).
        /// </summary>
        protected static Step ProduceStep(AiContext ai, Objective o, UnitType type, int n, int extraProducers = 0)
        {
            BuildingType producer = ArmyMakeup.ProducerOf(type);
            float cost = ai.State.CostOf(type);
            UnitConfig c = ai.State.UnitOf(type);
            int producers = math.max(1, ai.State.CompleteCount[(int)producer] + extraProducers);
            return new Step
            {
                Kind = StepKind.Produce, Unit = type, Building = producer, Count = n,
                Needs = new Needs
                {
                    Money = cost * n, Unit = type, Units = n, Producer = producer,
                    Seconds = QueuedSeconds(ai, producer, type, producers) + (c != null ? c.BuildSeconds : 0f) * n / producers,
                    Strength = -StrengthEstimate.Value(ai.Game, type) * n,
                },
                ShareKey = ShareKeys.Produce(type, o.Id), Text = $"{n} {type}",
            };
        }

        /// <summary>
        /// Stall 2 (G7): the seconds before a producer of <paramref name="producer"/>'s type starts on <paramref name="type"/>:
        /// the units of other types queued on them (the idle reflex keeps their queues full; a producer runs its queue out
        /// before it switches type) in build seconds, over <paramref name="producers"/>. The step's estimate, and its
        /// deadline, missed them: Armies were dropped at deadlines a few seconds past their bare build time.
        /// </summary>
        public static float QueuedSeconds(AiContext ai, BuildingType producer, UnitType type, int producers)
        {
            float seconds = 0f;
            TeamView view = ai.View;
            if (view == null) return 0f;
            foreach (int i in ai.State.Producers)
            {
                if (i < 0 || i >= view.Buildings.Count) continue;
                AiBuilding b = view.Buildings[i];
                if (b.Type != producer || b.Queued <= 0 || b.Producing == type || b.Producing == UnitType.None) continue;
                UnitConfig u = ai.State.UnitOf(b.Producing);
                if (u != null) seconds += b.Queued * u.BuildSeconds;
            }
            return seconds / math.max(1, producers);
        }
    }

    /// <summary>
    /// Army, Produce: one Produce step per unit type of the makeup that a finished producer makes, all at once (each step
    /// after none), the strengths of the counts summing to at least <c>o.Strength</c>. Applies while some type of the
    /// makeup has a producer finished.
    /// </summary>
    public sealed class ArmyProduce : ArmyMethod
    {
        private readonly List<(UnitType type, int count)> makeup = new List<(UnitType type, int count)>(4);

        /// <inheritdoc/>
        public override string Name => "Army.Produce";

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => ArmyMakeup.For(ai, o.Owner, o.Strength, makeup, producibleOnly: true, only: o.Producer).Count > 0;

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            foreach ((UnitType type, int count) in ArmyMakeup.For(ai, o.Owner, o.Strength, makeup, producibleOnly: true, only: o.Producer))
                Then(p, ProduceStep(ai, o, type, count), -1);
            return p;
        }
    }

    /// <summary>
    /// Army, Expand production: <c>Place</c> a producer (the type of the makeup that needs one most: the most strength to
    /// make per finished producer of its kind, so a missing one first), then the Produce steps of the whole makeup after
    /// it (the new producer counted in their seconds). It applies only when the producers it has can't make
    /// <c>o.Strength</c> by <c>o.By</c>: a producer-seconds estimate (<see cref="Capacity"/>), not the projection (which
    /// holds money and the other objectives; the commander's fit checks those). The producer goes on a free production plot
    /// of the home layout, else at home.
    /// </summary>
    public sealed class ArmyExpandProduction : ArmyMethod
    {
        private readonly List<(UnitType type, int count)> makeup = new List<(UnitType type, int count)>(4);

        /// <inheritdoc/>
        public override string Name => "Army.ExpandProduction";

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o)
        {
            ArmyMakeup.For(ai, o.Owner, o.Strength, makeup, only: o.Producer);
            return makeup.Count > 0 && Capacity(ai, o, makeup) < o.Strength;
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            ArmyMakeup.For(ai, o.Owner, o.Strength, makeup, only: o.Producer);
            BuildingType producer = Needed(ai, makeup);
            if (producer == BuildingType.None) return p;
            // Only types whose producer stands or is the one placed (or already being built) get a Produce step.
            ArmyMakeup.For(ai, o.Owner, o.Strength, makeup, producibleOnly: true, extra: producer, only: o.Producer);
            int place = -1;
            if (ai.State.BuildingCount[(int)producer] <= ai.State.CompleteCount[(int)producer])
            {
                int2 home = (int2)math.floor(ai.State.Home);
                int2 at = FreePlot(ai, ai.Layouts.Home, PlotKind.Production, home);
                place = Then(p, Place(ai, producer, at, 1, TravelSeconds(ai, at)), -1);
            }
            foreach ((UnitType type, int count) in makeup)
                Then(p, ProduceStep(ai, o, type, count, ArmyMakeup.ProducerOf(type) == producer ? 1 : 0), place);
            return p;
        }

        /// <summary>The producer the makeup needs most: the most strength to make over (1 + its producers of that type, finished or being built).</summary>
        private static BuildingType Needed(AiContext ai, List<(UnitType type, int count)> makeup)
        {
            BuildingType best = BuildingType.None;
            float bestLoad = -1f;
            foreach ((UnitType type, int count) in makeup)
            {
                BuildingType p = ArmyMakeup.ProducerOf(type);
                float load = 0f;
                foreach ((UnitType t2, int n2) in makeup)
                    if (ArmyMakeup.ProducerOf(t2) == p) load += StrengthEstimate.Value(ai.Game, t2) * n2;
                load /= 1 + ai.State.BuildingCount[(int)p]; // one being built counts as covering (not as capacity)
                if (load > bestLoad) { bestLoad = load; best = p; }
            }
            return best;
        }

        /// <summary>
        /// The strength its finished producers make of the makeup by <c>o.By</c> (at most <c>GoalHorizonSeconds</c> ahead):
        /// per producer type, the makeup's strength of its units × the share of their build seconds its producers, running
        /// the whole window, get through (at most all).
        /// </summary>
        public static float Capacity(AiContext ai, Objective o, List<(UnitType type, int count)> makeup)
        {
            float window = (float)math.min(math.max(0.0, o.By - ai.Now), ai.Config.Commander.GoalHorizonSeconds);
            float capacity = 0f;
            foreach (BuildingType producer in ArmyMakeup.ProducerTypes)
            {
                float strength = 0f, seconds = 0f;
                foreach ((UnitType type, int count) in makeup)
                {
                    if (ArmyMakeup.ProducerOf(type) != producer) continue;
                    strength += StrengthEstimate.Value(ai.Game, type) * count;
                    UnitConfig c = ai.State.UnitOf(type);
                    seconds += (c != null ? c.BuildSeconds : 0f) * count;
                }
                if (strength <= 0f) continue;
                float done = seconds > 0f ? math.min(1f, ai.State.CompleteCount[(int)producer] * window / seconds) : (ai.State.CompleteCount[(int)producer] > 0 ? 1f : 0f);
                capacity += strength * done;
            }
            return capacity;
        }
    }
}
