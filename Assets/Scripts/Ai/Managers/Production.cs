using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Production (spec §5.3, §5.5, plan Task 7): keeps <c>QueueAhead</c> units queued on each finished producer (a whole
    /// <c>QueueBatch</c> while money piles up, AI overhaul §3.3). The HQ makes the Builders the Economy asks for; the
    /// others first make what the managers request (opening steps, a Scout) and, once the opening is done, the army: the
    /// type furthest below its share of the army mix. The mix is the style's (Diggers and Bombers scaled by
    /// <c>SpecialUse</c>), moved by <c>CounterShift</c> towards counters of the enemy units its enemy models remember
    /// (by its <c>CounterWeight</c>) and of the enemy buildings it has seen (by its <c>BuildingCounterWeight</c>), then
    /// scaled by the strategy's <c>MixBias</c>. A producer switches type only with an empty queue (switching clears the
    /// queue). Every unit asks the economy first (cost and upkeep). New units rally at the army's gathering point. A
    /// production slip (AI overhaul §2.3) leaves one producer unrefilled for a think.
    /// </summary>
    public sealed class ProductionManager : IAiManager, IAiSections
    {
        private static readonly int Types = System.Enum.GetValues(typeof(UnitType)).Length + 1;
        private readonly float[] mix = new float[Types];
        private readonly float[] counter = new float[Types];
        private readonly System.Collections.Generic.List<int> ids = new System.Collections.Generic.List<int>(16);

        /// <summary>The army mix it last produced towards (shares by <see cref="UnitType"/> value; tests read it).</summary>
        public float[] Mix => mix;

        /// <summary>The queue steps a producer takes (<see cref="SpawnerRules.QueueSteps"/>' additions), smallest first.</summary>
        private static readonly int[] BatchSteps = { 1, 10, 50 };

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) return;
            if (state.OpeningDone) { BuildMix(ai, state); Expect(ai, state); }
            int army = 0;
            for (int t = 0; t < Types && t < state.UnitCount.Length; t++)
                if ((UnitType)t != UnitType.Builder) army += state.UnitCount[t] + state.QueuedCount[t];

            bool slipped = false;
            foreach (int index in state.Producers)
            {
                AiBuilding p = view.Buildings[index];
                // Money piling up: army producers keep a whole batch queued (production capacity it already has).
                int ahead = state.Banked && p.Type != BuildingType.Base ? ai.Config.Play.QueueBatch : ai.Config.Play.QueueAhead;
                if (p.Queued >= ahead) continue;
                if (!slipped && ai.Mistake(AiMistake.Idle, "producer not refilled")) { slipped = true; continue; }
                UnitType want = Requested(state, p.Type);
                bool forArmy = false, modelPick = false;
                if (want == UnitType.None && state.OpeningDone && p.Type != BuildingType.Base)
                {
                    // v0.21 part 3 §8: the fight model's pick, else (a mistake, or nothing expected) the style's mix.
                    want = hasExpected && !ai.Mistake(AiMistake.Choice, "style mix instead of the model pick", windowed: false) ? FightChoice(ai, state, p.Type) : UnitType.None;
                    if (want == UnitType.None) want = ArmyChoice(state, p.Type, army);
                    else modelPick = true;
                    forArmy = true;
                }
                if (want == UnitType.None) continue;
                if (p.Producing != want && p.Queued > 0) continue; // let the queue run out before switching (a switch clears it)
                // An empty army producer takes a batch when it can pay for all of it (fewer clicks); upkeep-planning difficulties (all, since the overhaul) claim the whole
                // batch's cost, so its units spawn from money in hand beyond their upkeep floor. Else one at a time.
                int batch = ai.Config.Play.QueueBatch;
                int step = 1;
                float cost = state.CostOf(want), upkeep = state.UpkeepOf(want);
                if (p.Queued == 0 && forArmy && batch > 1 && state.Free >= cost * batch && state.TrySpend(ai.Difficulty.KeepsUpkeepPaid ? cost * batch : cost, upkeep * batch)) step = batch;
                else
                {
                    // v0.21: as many as it can pay for up to its queue's depth in one action (one at a time, a rich AI spent its
                    // whole action budget on queue clicks and none on placing buildings).
                    // Queue steps are the UI's (1, 10, 50): the largest that fits its queue and money.
                    step = 0;
                    int room = math.max(1, ahead - p.Queued);
                    for (int k = BatchSteps.Length - 1; k >= 0 && step == 0; k--)
                    {
                        int n = BatchSteps[k];
                        if (n <= room && state.Free >= cost * n && state.TrySpend(cost * n, upkeep * n)) step = n;
                    }
                    if (step == 0) continue;
                }
                // v0.21: topping up a queue that still runs can wait behind placements (Low); an empty one can't.
                float priority = want == UnitType.Builder ? AiPriority.High : p.Queued > 0 ? AiPriority.Low : AiPriority.Normal;
                orders.Add(new QueueOrder { Producer = p.Id, Want = want, Step = step, Priority = priority, Switch = p.Producing != want });
                state.QueuedCount[(int)want] += step;
                if (modelPick) ModelPicks += step;
                if (want != UnitType.Builder) army += step;
            }
            ProposeOrders(ai);
            Rally(ai, view, state);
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

        // ---- v0.21 part 3 §8: production chosen with the fight model ----
        private Force expected, ours;
        private bool hasExpected;
        private string expectedFrom = "";
        private readonly List<(UnitType type, float gain)> gains = new List<(UnitType, float)>(12);
        /// <summary>Army units chosen by the fight model so far (dev reads).</summary>
        public int ModelPicks { get; private set; }

        /// <summary>
        /// The force it expects to meet: at a running Push goal, that enemy's army it remembers plus the turrets it knows there;
        /// else (a Defend goal, or none) the strongest enemy army it remembers. Also its gains per type for the panel, and a
        /// Tech goal's producer when a type it can't make yet gains <c>TechGain</c> times the best it can.
        /// </summary>
        private void Expect(AiContext ai, AiState state)
        {
            hasExpected = false;
            Goal push = ai.Goals.Find(GoalKind.Push);
            if (push != null && push.Owner != 0)
            {
                expected = AiForces.EnemyArmy(ai, push.Owner);
                Force turrets = AiForces.KnownTurrets(ai, (float2)push.At + 0.5f, ai.Config.Play.ArmyRadius, push.Owner);
                expected.Add(turrets);
                expectedFrom = $"the push at {push.At.x},{push.At.y}";
            }
            else
            {
                expected = default;
                foreach (EnemyModel m in ai.Board.Models.Values)
                {
                    if (!ai.View.IsEnemy(m.Owner)) continue;
                    Force f = AiForces.EnemyArmy(ai, m.Owner);
                    if (f.Value > expected.Value) { expected = f; expectedFrom = $"enemy {m.Owner}'s army"; }
                }
            }
            hasExpected = !expected.Empty;
            state.TechWanted = BuildingType.None;
            gains.Clear();
            if (!hasExpected) return;
            ours = AiForces.Own(ai);
            float bestOwned = 0f, bestMissing = 0f;
            BuildingType missingProducer = BuildingType.None;
            foreach (KeyValuePair<UnitType, float> w in ai.Style.ArmyMix)
            {
                float g = Gain(ai, state, w.Key);
                if (g <= 0f) continue;
                gains.Add((w.Key, g));
                BuildingType producer = ProducerOf(w.Key);
                bool have = producer != BuildingType.None && state.CompleteCount[(int)producer] > 0;
                if (have) bestOwned = math.max(bestOwned, g);
                else if (g > bestMissing) { bestMissing = g; missingProducer = producer; }
            }
            gains.Sort((a, b) => b.gain.CompareTo(a.gain));
            if (missingProducer != BuildingType.None && bestMissing >= ai.Config.Commander.TechGain * math.max(1e-6f, bestOwned)) state.TechWanted = missingProducer;
        }

        /// <summary>The fight-model gain of one more unit of a type per cost (§8), lifted by the style's share of it.</summary>
        private float Gain(AiContext ai, AiState state, UnitType t)
        {
            float cost = state.CostOf(t);
            if (cost <= 0f) return 0f;
            Force more = ours;
            FightModel.AddUnit(ref more, ai.Game, t, 1f, ai.Policy);
            float before = FightModel.Advantage(ours, expected, ai.Policy.RangeWeight);
            float after = FightModel.Advantage(more, expected, ai.Policy.RangeWeight);
            if (float.IsInfinity(before) || float.IsInfinity(after)) return 0f;
            float share = (int)t < mix.Length ? mix[(int)t] : 0f;
            return (after - before) / cost * 1000f * (1f + ai.Config.Commander.StyleLean * share);
        }

        /// <summary>The type this producer makes with the best fight-model gain (only types its style's mix has), or None.</summary>
        private UnitType FightChoice(AiContext ai, AiState state, BuildingType producer)
        {
            UnitType best = UnitType.None;
            float bestGain = 0f;
            foreach (UnitType t in SpawnerRules.Produces(producer))
            {
                if ((int)t >= mix.Length || mix[(int)t] <= 0f) continue;
                float g = Gain(ai, state, t);
                if (g > bestGain) { bestGain = g; best = t; }
            }
            return best;
        }

        private static BuildingType ProducerOf(UnitType t)
        {
            foreach (BuildingType p in new[] { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop })
                foreach (UnitType u in SpawnerRules.Produces(p)) if (u == t) return p;
            return BuildingType.None;
        }

        /// <summary>v0.21 part 3 §14: the panel's Production section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            if (!hasExpected) { into.Add("no enemy army known: the style's mix"); return "Production"; }
            into.Add($"expects {expected.Value:0} ({expectedFrom}); model picks {ModelPicks} (Mistakes {ai.Difficulty.Mistakes:0.00})");
            var top = new System.Text.StringBuilder();
            for (int i = 0; i < gains.Count && i < 3; i++) top.Append(i > 0 ? ", " : "").Append($"{gains[i].type} {gains[i].gain:0.00}/k");
            into.Add(top.ToString());
            if (ai.State.TechWanted != BuildingType.None) into.Add($"its best counter needs a {ai.State.TechWanted}");
            if (ai.State.SiegeWanted) into.Add("turrets stopped its last attack: siege first");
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

        /// <summary>The type this producer makes that is furthest below its share of the mix, or None (nothing it makes is wanted).</summary>
        private UnitType ArmyChoice(AiState state, BuildingType producer, int army)
        {
            UnitType best = UnitType.None;
            float bestGap = float.MinValue;
            foreach (UnitType t in SpawnerRules.Produces(producer))
            {
                float share = mix[(int)t];
                if (share <= 0f) continue;
                float have = army > 0 ? (state.UnitCount[(int)t] + state.QueuedCount[(int)t]) / (float)army : 0f;
                float gap = share - have;
                if (gap > bestGap) { bestGap = gap; best = t; }
            }
            return best;
        }

        /// <summary>The army mix (shares summing to 1): the style's, moved towards counters of what it knows (by its insight), scaled by the strategy's bias.</summary>
        internal void BuildMix(AiContext ai, AiState state)
        {
            System.Array.Clear(mix, 0, mix.Length);
            float sum = 0f;
            foreach (System.Collections.Generic.KeyValuePair<UnitType, float> w in ai.Style.ArmyMix)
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
                foreach (EnemyModel model in ai.Board.Models.Values)
                {
                    if (!ai.View.IsEnemy(model.Owner)) continue;
                    // v0.21.3 §7: its makeup as believed (a Misread moves a share between types it has seen).
                    foreach (System.Collections.Generic.KeyValuePair<UnitType, float> seen in ai.Beliefs.MakeupOf(model.Owner))
                    {
                        float n = seen.Value;
                        if (n <= 0f || !ai.Config.SeenCounters.TryGetValue(seen.Key, out var against)) continue;
                        foreach (System.Collections.Generic.KeyValuePair<UnitType, float> c in against) { counter[(int)c.Key] += n * c.Value; unitTotal += n * c.Value; }
                    }
                }
                // ... and of what the enemy buildings it has seen will make (a Heavy Factory ghost: anti-Heavy), weighed
                // against the unit counters by BuildingCounterWeight.
                float buildingTotal = 0f;
                System.Array.Clear(scratch, 0, scratch.Length);
                foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
                {
                    if (!ai.Config.BuildingCounters.TryGetValue(b.Type, out var against)) continue;
                    float boost = b.Type == BuildingType.GunTurret ? state.TurretCounterBoost : 1f;
                    foreach (System.Collections.Generic.KeyValuePair<UnitType, float> c in against) { scratch[(int)c.Key] += c.Value * boost; buildingTotal += c.Value * boost; }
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
                foreach (UnitType t in new[] { UnitType.Artillery, UnitType.Bomber, UnitType.Digger })
                    if ((int)t < mix.Length) mix[(int)t] *= 1.5f;
            // The strategy's bias (AI overhaul §4.3), only on types the mix already has (a style's roster is kept).
            float biased = 0f;
            for (int t = 0; t < mix.Length && t < state.MixBias.Length; t++) { mix[t] *= state.MixBias[t]; biased += mix[t]; }
            if (biased > 0f) for (int t = 0; t < mix.Length; t++) mix[t] /= biased;
        }

        private readonly float[] scratch = new float[Types];

        private static bool IsSpecial(UnitType t) => t == UnitType.Digger || t == UnitType.Bomber;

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
