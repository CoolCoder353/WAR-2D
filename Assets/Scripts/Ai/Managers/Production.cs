using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Production (v0.21.3 §6.4): the executor of the commander's Produce steps, and the reflexes that make what the other
    /// managers ask for (the Builders the Economy wants, a Scout) and put idle army producers to work while money piles up
    /// (<see cref="FeedIdle"/>). The plans' armies are the steps' (the commander's methods pick the makeup,
    /// <see cref="ArmyMakeup"/>); the idle reflex only spends what the plans leave. A Produce step keeps its outstanding units queued
    /// across the producers of its type (the queue target of a type is the sum of its running steps' outstanding counts,
    /// each producer up to <c>QueueAhead</c>, a whole <c>QueueBatch</c> while money piles up), counts the units made since
    /// the step started by the new own unit ids of its type, and is done once it made them all. Queue clicks are batched as
    /// a player would: one SetProduction per unit type and one ChangeQueues per type and step size, not one per producer.
    /// A producer switches type only with an empty queue (switching clears the queue). Every unit asks the economy first
    /// (cost and upkeep). New units rally at the army's gathering point. A production slip (AI overhaul §2.3, the Idle
    /// mistake) leaves a producer unrefilled for a think.
    /// </summary>
    public sealed class ProductionManager : IAiManager, IAiSections, IStepExecutor
    {
        private static readonly int Types = System.Enum.GetValues(typeof(UnitType)).Length + 1;
        private readonly float[] mix = new float[Types];
        private readonly float[] counter = new float[Types];
        private readonly List<int> ids = new List<int>(16);

        /// <summary>The army mix last worked out by <see cref="BuildMix"/> (shares by <see cref="UnitType"/> value; tests read it).</summary>
        public float[] Mix => mix;

        /// <summary>The queue steps a producer takes (<see cref="SpawnerRules.QueueSteps"/>' additions), smallest first.</summary>
        private static readonly int[] BatchSteps = { 1, 10, 50 };

        /// <summary>One running Produce step's account: what it makes, how many it still owes, and since when no producer exists.</summary>
        private sealed class ProduceRun
        {
            public UnitType Type;
            public int Count, Made;
            public double NoProducerSince = double.NaN;
            public int Seq;
        }

        private readonly Dictionary<int, ProduceRun> runs = new Dictionary<int, ProduceRun>(8);
        private HashSet<int> seen = new HashSet<int>(256), seenNow = new HashSet<int>(256);
        private int runSeq;
        private double refreshedAt = double.NaN, slippedAt = double.NaN, touchedAt = double.NaN;
        private bool haveSeen;
        private readonly HashSet<int> touched = new HashSet<int>();

        /// <summary>Produce steps that failed: no producer of their type stood, was being built or planned in time (dev reads: AiBrain's <c>produceStepsFailed</c>).</summary>
        public int ProduceStepsFailed { get; private set; }

        /// <summary>Units the idle-producer reflex queued (dev reads: AiBrain's <c>idleUnits</c>).</summary>
        public int IdleUnits { get; private set; }

        /// <summary>v0.21.3 §6.4: it carries out Produce steps.</summary>
        public bool Handles(StepKind kind) => kind == StepKind.Produce;

        /// <summary>
        /// Carries a Produce step one think further: counts the units made since it started, is Done when it made them all,
        /// Failed when no producer of the type exists, is being built or is planned for <c>ProducerWaitSeconds</c>, else
        /// queues towards the type's target.
        /// </summary>
        public StepState Run(AiContext ai, Objective o, Step s)
        {
            if (ai.View == null || ai.State == null) return StepState.Running;
            if (ai.View.State != GameState.Playing || !ai.State.HasHq) return StepState.Running;
            Refresh(ai);
            if (s.Handle == 0) s.Handle = HandleOf(o, s);
            if (!runs.TryGetValue(s.Handle, out ProduceRun r))
            {
                r = new ProduceRun { Type = s.Unit, Count = s.Count, Seq = runSeq++ };
                runs[s.Handle] = r;
                if (double.IsNaN(s.Start)) s.Start = ai.Now;
            }
            if (r.Made >= r.Count)
            {
                runs.Remove(s.Handle);
                s.Finish = ai.Now;
                return StepState.Done;
            }
            BuildingType producer = ArmyMakeup.ProducerOf(r.Type);
            if (producer == BuildingType.None) { runs.Remove(s.Handle); ProduceStepsFailed++; return StepState.Failed; }
            if (!ProducerExists(ai, o, producer))
            {
                if (double.IsNaN(r.NoProducerSince)) r.NoProducerSince = ai.Now;
                if (ai.Now - r.NoProducerSince >= ai.Config.Commander.ProducerWaitSeconds)
                {
                    runs.Remove(s.Handle);
                    ProduceStepsFailed++;
                    ai.Log.Add(ai.Now, AiLogKind.Order, "Production", s.Handle, default, () => $"no {producer} for {r.Type}: step failed");
                    return StepState.Failed;
                }
                return StepState.Running;
            }
            r.NoProducerSince = double.NaN;
            QueueFor(ai, r.Type, producer);
            return StepState.Running;
        }

        /// <summary>Lets go of a step: its units no longer count towards the type's queue target (units already queued run on).</summary>
        public void Release(AiContext ai, Objective o, Step s)
        {
            if (s.Handle != 0) runs.Remove(s.Handle);
        }

        private static int HandleOf(Objective o, Step s)
        {
            int index = o.Plan != null ? o.Plan.Steps.IndexOf(s) : -1;
            return AiKeys.Of(AiKeys.Produce, o.Id, 0x100000 | (index & 0xFFFFF));
        }

        /// <summary>
        /// True when a producer of the type is finished, is being built (a blueprint, or one just proposed), or is a Place step,
        /// not failed or done, of the plan of any running objective (another's Expand production often places it).
        /// </summary>
        private bool ProducerExists(AiContext ai, Objective o, BuildingType producer)
        {
            if (ai.State.BuildingCount[(int)producer] > 0) return true;
            if (Plans(o.Plan, producer)) return true;
            IReadOnlyList<Objective> all = ai.Commander?.All;
            if (all != null)
                for (int i = 0; i < all.Count; i++)
                    if (all[i].Running && Plans(all[i].Plan, producer)) return true;
            return false;
        }

        private static bool Plans(Plan plan, BuildingType producer)
        {
            if (plan == null) return false;
            foreach (Step p in plan.Steps)
                if (p.Kind == StepKind.Place && p.Building == producer && p.State != StepState.Failed && !p.Done) return true;
            return false;
        }

        /// <summary>
        /// Once a think: finds the own units that are new (ids not in last think's set; the first think only seeds the set) and
        /// credits each to the oldest running step of its type that still owes units. The count doesn't depend on how often
        /// <see cref="Run"/> is called.
        /// </summary>
        private void Refresh(AiContext ai)
        {
            if (refreshedAt == ai.Now) return;
            refreshedAt = ai.Now;
            (seen, seenNow) = (seenNow, seen);
            seenNow.Clear();
            ViewList<AiUnit> own = ai.View.OwnUnits;
            for (int i = 0; i < own.Count; i++)
            {
                AiUnit u = own[i];
                seenNow.Add(u.Id);
                if (haveSeen && !seen.Contains(u.Id)) Credit(u.Type);
            }
            haveSeen = true;
        }

        private void Credit(UnitType type)
        {
            ProduceRun best = null;
            foreach (ProduceRun r in runs.Values)
                if (r.Type == type && r.Made < r.Count && (best == null || r.Seq < best.Seq)) best = r;
            if (best != null) best.Made++;
        }

        /// <summary>Marks a producer as ordered this think (so the reflex and the steps don't both click it).</summary>
        private bool Touch(AiContext ai, int producerId)
        {
            if (touchedAt != ai.Now) { touched.Clear(); touchedAt = ai.Now; }
            return touched.Add(producerId);
        }

        private bool WasTouched(AiContext ai, int producerId) => touchedAt == ai.Now && touched.Contains(producerId);

        /// <summary>
        /// Queues a type towards its target: the outstanding counts of every running step of the type, less what is queued,
        /// over the producers that make it (each up to its queue's depth), the orders flushed as few actions as a player would click.
        /// </summary>
        private void QueueFor(AiContext ai, UnitType type, BuildingType producer)
        {
            AiState state = ai.State;
            TeamView view = ai.View;
            int target = 0;
            float share = 0f, mine = Share(type);
            foreach (ProduceRun r in runs.Values)
            {
                if (r.Type == type) target += math.max(0, r.Count - r.Made);
                else if (r.Made < r.Count && ArmyMakeup.ProducerOf(r.Type) == producer)
                {
                    // Another type waits on the same producers: the one furthest behind (made over asked) is served, so a
                    // topped-up Tank queue doesn't starve a Scout step.
                    share = (float)r.Made / math.max(1, r.Count);
                    if (share < mine || (share == mine && (int)r.Type < (int)type)) return;
                }
            }
            int remaining = target - state.QueuedCount[(int)type];
            if (remaining <= 0) return;
            foreach (int index in state.Producers)
            {
                if (remaining <= 0) break;
                AiBuilding p = view.Buildings[index];
                if (p.Type != producer || !SpawnerRules.MayProduce(p.Type, type) || WasTouched(ai, p.Id)) continue;
                int ahead = state.Banked ? ai.Config.Play.QueueBatch : ai.Config.Play.QueueAhead;
                if (p.Queued >= ahead) continue;
                if (p.Producing != type && p.Queued > 0) continue; // let the queue run out before switching (a switch clears it)
                if (Slips(ai)) continue;
                remaining -= AddOrder(ai, state, p, type, ahead, remaining);
            }
            ProposeOrders(ai);
        }

        /// <summary>The fraction made of the running steps of a type (made over asked, summed).</summary>
        private float Share(UnitType type)
        {
            int made = 0, count = 0;
            foreach (ProduceRun r in runs.Values) if (r.Type == type) { made += r.Made; count += r.Count; }
            return count > 0 ? (float)made / count : 0f;
        }

        /// <summary>The Idle mistake: at most one producer a think is left unrefilled.</summary>
        private bool Slips(AiContext ai)
        {
            if (slippedAt == ai.Now || !ai.Mistake(AiMistake.Idle, "producer not refilled")) return false;
            slippedAt = ai.Now;
            return true;
        }

        /// <summary>
        /// Orders the largest queue step (1, 10, 50) that fits the producer's room, the cap and the money, claims its cost, and
        /// returns the units ordered (0: none).
        /// </summary>
        private int AddOrder(AiContext ai, AiState state, AiBuilding p, UnitType want, int ahead, int cap)
        {
            float cost = state.CostOf(want), upkeep = state.UpkeepOf(want);
            int room = math.min(math.max(1, ahead - p.Queued), cap);
            int step = 0;
            for (int k = BatchSteps.Length - 1; k >= 0 && step == 0; k--)
            {
                int n = BatchSteps[k];
                if (n <= room && state.Free >= cost * n && state.TrySpend(cost * n, upkeep * n)) step = n;
            }
            if (step == 0 || !Touch(ai, p.Id)) return 0;
            float priority = want == UnitType.Builder ? AiPriority.High : p.Queued > 0 ? AiPriority.Low : AiPriority.Normal;
            orders.Add(new QueueOrder { Producer = p.Id, Want = want, Step = step, Priority = priority, Switch = p.Producing != want });
            state.QueuedCount[(int)want] += step;
            return step;
        }

        /// <summary>
        /// The reflexes: producers make what the managers asked for (the Builders the Economy wants, a Scout), a producer at a
        /// time; idle army producers make the mix while money piles up (<see cref="FeedIdle"/>); the plans' armies are the
        /// Produce steps' (<see cref="Run"/>). Then new units rally.
        /// </summary>
        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) return;
            Refresh(ai);
            foreach (int index in state.Producers)
            {
                AiBuilding p = view.Buildings[index];
                int ahead = state.Banked && p.Type != BuildingType.Base ? ai.Config.Play.QueueBatch : ai.Config.Play.QueueAhead;
                if (p.Queued >= ahead || WasTouched(ai, p.Id)) continue;
                if (Slips(ai)) continue;
                UnitType want = Requested(state, p.Type);
                if (want == UnitType.None) continue;
                if (p.Producing != want && p.Queued > 0) continue; // let the queue run out before switching (a switch clears it)
                AddOrder(ai, state, p, want, ahead, int.MaxValue);
            }
            FeedIdle(ai, view, state);
            ProposeOrders(ai);
            Rally(ai, view, state);
        }

        /// <summary>
        /// v0.21.3 §6.4 reflex (stall 1): while money piles up (<see cref="AiState.Banked"/>: over <c>BankHigh</c> for
        /// <c>BankSeconds</c>), each army producer with room in its queue (<c>QueueBatch</c>, as every queue keeps while
        /// banked) makes the type of the army mix (<see cref="ArmyMakeup.Shares"/> against every enemy it knows, part 3's mix)
        /// furthest below its share of the army, or carries on with the type it is making. An empty producer it can pay for
        /// gets a whole <c>QueueBatch</c> in one click (one ChangeQueues action, a queue button's step): at
        /// <c>QueueAhead</c> each unit cost a click, and at Easy's 30 actions a minute its Barracks stood idle while the bank
        /// grew (the v0.21.3 PlayMode flake). It spends only the money no plan needs (the projection's lowest bank
        /// over the horizon, and what is free less what is committed) above <c>BankHigh</c>, kept in hand, from the think's
        /// one ledger (<see cref="AiState.ReflexBudget"/>, after the producer reflex's charge), each unit charged its price and
        /// its upkeep over <c>GoalHorizonSeconds</c> (which lowers the plans' later buckets);
        /// every unit asks the economy first (cost and upkeep, under <c>UpkeepIncomeShare</c>). While the running Produce steps
        /// owe more units of a type than are queued, the producers of that type are the steps': the plans get their units first.
        /// </summary>
        private void FeedIdle(AiContext ai, TeamView view, AiState state)
        {
            if (!state.Banked) return;
            // The think's one ledger (review I1, I2): free less committed, at most what the plans leave, above BankHigh, less
            // what the producer reflex charged before it.
            float budget = state.ReflexBudget;
            if (!(budget > 0f)) return;
            BuildMix(ai, state);
            int army = 0;
            for (int t = 0; t < Types && t < state.UnitCount.Length; t++)
                if ((UnitType)t != UnitType.Builder) army += state.UnitCount[t] + state.QueuedCount[t];
            int ahead = ai.Config.Play.QueueBatch; // a whole batch a click, as the other queues while banked
            float horizon = ai.Config.Commander.GoalHorizonSeconds;
            CountOwed();
            foreach (int index in state.Producers)
            {
                AiBuilding p = view.Buildings[index];
                if (p.Type == BuildingType.Base || p.Queued >= ahead || WasTouched(ai, p.Id) || StepsOwe(state, p.Type)) continue;
                UnitType want = p.Queued > 0 ? (MixShare(p.Producing) > 0f ? p.Producing : UnitType.None) : ArmyChoice(state, p.Type, army);
                if (want == UnitType.None || !SpawnerRules.MayProduce(p.Type, want)) continue;
                // A unit costs the budget its price and its upkeep over the horizon (the plans' projection counts that upkeep).
                float cost = state.CostOf(want), charge = cost + state.UpkeepOf(want) * horizon;
                int cap = charge > 0f ? (int)(budget / charge) : ahead;
                if (cap <= 0) continue;
                if (Slips(ai)) continue;
                int n = AddOrder(ai, state, p, want, ahead, cap);
                if (n <= 0) continue;
                state.ChargeReflex(n * cost, n * charge);
                budget = state.ReflexBudget;
                army += n;
                IdleUnits += n;
                if (!(budget > 0f)) break;
            }
        }

        private readonly int[] owed = new int[Types];

        /// <summary>Fills <see cref="owed"/>: the units the running Produce steps still owe, by type.</summary>
        private void CountOwed()
        {
            System.Array.Clear(owed, 0, owed.Length);
            foreach (ProduceRun r in runs.Values)
                if (r.Made < r.Count && (int)r.Type >= 0 && (int)r.Type < owed.Length) owed[(int)r.Type] += r.Count - r.Made;
        }

        /// <summary>
        /// Stall 1 review I1: the price of the units the running Produce steps still owe that aren't queued (a type's owed
        /// units less what is queued of it; the queued ones are <see cref="AiState.Committed"/>'s already). The commander's fit
        /// treats a running step's money as spent, so the projection's bank must not hold it either.
        /// </summary>
        internal float UnqueuedCost(AiContext ai)
        {
            if (runs.Count == 0 || ai.View == null || ai.State == null) return 0f;
            Refresh(ai); // this think's new units credited first
            CountOwed();
            AiState state = ai.State;
            float sum = 0f;
            for (int t = 0; t < owed.Length; t++)
            {
                if (owed[t] <= 0) continue;
                int queued = t < state.QueuedCount.Length ? state.QueuedCount[t] : 0;
                if (owed[t] > queued) sum += (owed[t] - queued) * state.CostOf((UnitType)t);
            }
            return sum;
        }

        /// <summary>
        /// True while the running Produce steps owe more units of a type this producer type makes than are queued (read
        /// after <see cref="CountOwed"/>): the type's producers are left to the steps until their units are all queued
        /// (review M3: one owed unit already queued on one Barracks kept the reflex off every Barracks).
        /// </summary>
        private bool StepsOwe(AiState state, BuildingType producer)
        {
            foreach (UnitType t in SpawnerRules.Produces(producer))
            {
                int i = (int)t;
                if (i >= 0 && i < owed.Length && owed[i] > (i < state.QueuedCount.Length ? state.QueuedCount[i] : 0)) return true;
            }
            return false;
        }

        private float MixShare(UnitType t) => (int)t >= 0 && (int)t < mix.Length ? mix[(int)t] : 0f;

        /// <summary>The type this producer makes that is furthest below its share of the mix (part 3's choice), or None.</summary>
        private UnitType ArmyChoice(AiState state, BuildingType producer, int army)
        {
            UnitType best = UnitType.None;
            float bestGap = float.MinValue;
            foreach (UnitType t in SpawnerRules.Produces(producer))
            {
                float share = MixShare(t);
                if (share <= 0f) continue;
                float have = army > 0 ? (state.UnitCount[(int)t] + state.QueuedCount[(int)t]) / (float)army : 0f;
                float gap = share - have;
                if (gap > bestGap) { bestGap = gap; best = t; }
            }
            return best;
        }

        private struct QueueOrder { public int Producer, Step; public UnitType Want; public float Priority; public bool Switch; }
        private readonly List<QueueOrder> orders = new List<QueueOrder>(32);
        private readonly List<int> groupIds = new List<int>(32);

        /// <summary>
        /// The queue orders of this think as few actions as a player would click: producers that switch to one unit type in
        /// one action, and producers that queue the same unit by the same step in one more (a player selects them together).
        /// One action per producer spent most of a big base's action budget on queue clicks.
        /// </summary>
        private void ProposeOrders(AiContext ai)
        {
            // Switches: one action per unit type.
            for (int i = 0; i < orders.Count; i++)
            {
                if (!orders[i].Switch || !Leads(i, true)) continue;
                groupIds.Clear();
                float priority = 0f;
                for (int k = i; k < orders.Count; k++)
                    if (orders[k].Switch && orders[k].Want == orders[i].Want) { groupIds.Add(orders[k].Producer); priority = math.max(priority, orders[k].Priority); }
                ai.Propose(priority, AiAction.SetProduction(groupIds, orders[i].Want), AiKeys.Of(AiKeys.Produce, (int)orders[i].Want, 0x51));
            }
            // Queue steps: one action per unit type and step.
            for (int i = 0; i < orders.Count; i++)
            {
                if (!Leads(i, false)) continue;
                groupIds.Clear();
                float priority = 0f;
                for (int k = i; k < orders.Count; k++)
                    if (orders[k].Want == orders[i].Want && orders[k].Step == orders[i].Step) { groupIds.Add(orders[k].Producer); priority = math.max(priority, orders[k].Priority); }
                ai.Propose(priority, AiAction.ChangeQueues(groupIds, orders[i].Step), AiKeys.Of(AiKeys.Queue, (int)orders[i].Want, orders[i].Step));
            }
            orders.Clear();
        }

        /// <summary>True when order <paramref name="i"/> is the first of its group (switches: same unit; queues: same unit and step).</summary>
        private bool Leads(int i, bool switches)
        {
            for (int k = 0; k < i; k++)
            {
                if (orders[k].Want != orders[i].Want) continue;
                if (switches ? orders[k].Switch : orders[k].Step == orders[i].Step) return false;
            }
            return true;
        }

        /// <summary>v0.21 part 3 §14: the panel's Production section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            int outstanding = 0;
            foreach (ProduceRun r in runs.Values) outstanding += math.max(0, r.Count - r.Made);
            into.Add($"{runs.Count} Produce steps running, {outstanding} units outstanding");
            return "Production";
        }

        /// <summary>A unit some manager asked for that this producer makes (taken off the requests), or None.</summary>
        private static UnitType Requested(AiState state, BuildingType producer)
        {
            for (int i = 0; i < state.UnitRequests.Count; i++)
            {
                UnitType t = state.UnitRequests[i].Type;
                if (!SpawnerRules.MayProduce(producer, t)) continue;
                state.UnitRequests.RemoveAt(i);
                return t;
            }
            return UnitType.None;
        }

        /// <summary>The army mix (shares summing to 1): the style's, moved towards counters of what it knows (by its insight), scaled by the strategy's bias.</summary>
        internal void BuildMix(AiContext ai, AiState state) => ArmyMakeup.Shares(ai, 0, mix, counter, scratch);

        private readonly float[] scratch = new float[Types];

        /// <summary>Sends every producer's new units to the army's gathering point (one action for all that rally elsewhere).</summary>
        private void Rally(AiContext ai, TeamView view, AiState state)
        {
            if (!state.HasGatherPoint) return;
            ids.Clear();
            foreach (int index in state.Producers)
            {
                AiBuilding p = view.Buildings[index];
                if (p.Type == BuildingType.Base) continue;
                if (p.HasRally && math.distancesq((float2)p.Rally, state.GatherPoint) < ai.Config.Play.ArmyRadius) continue;
                if (ids.Count < SpawnerRules.MaxSpawnersPerCommand) ids.Add(p.Id);
            }
            if (ids.Count > 0) ai.Propose(AiPriority.Low, AiAction.SetRally(ids, state.GatherPoint), AiKeys.Of(AiKeys.Rally));
        }
    }
}
