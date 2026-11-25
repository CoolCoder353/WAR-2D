using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Economy (spec §5.3, plan Task 7): keeps its difficulty's Builders (plus more per expansion held), Miners facing
    /// gems at its base (the style's count), and takes expansions (the map plan's rich fields) by style and difficulty:
    /// after <c>ExpandAfterSeconds × ExpandTiming</c> of play, the nearest free one, scouted by a Builder first, then
    /// mined. Upkeep discipline lives in <see cref="AiState.MayAddUpkeep"/> (every purchase asks it); when upkeep runs
    /// ahead anyway (Normal, Hard), it cancels blueprints and then demolishes its costliest building to stay paid.
    /// </summary>
    public sealed class EconomyManager : IAiManager, IAiSections
    {
        private readonly List<int> claimed = new List<int>(4);
        private readonly Dictionary<int, double> claimedAt = new Dictionary<int, double>();
        private readonly List<int> ids = new List<int>(8);
        private readonly Dictionary<int, double> sentAt = new Dictionary<int, double>();
        private double nextEmergency;
        private int peakBuilders;
        /// <summary>Per Expand goal: how often its claimed Builders were all lost, and whether it had any.</summary>
        private readonly Dictionary<int, (int losses, bool had)> expandLosses = new Dictionary<int, (int, bool)>();
        private readonly HashSet<int> aliveIds = new HashSet<int>();
        /// <summary>How long an Expand goal's deadline keeps waiting for Builders already on site.</summary>
        private const double ExpandMaxSeconds = 600.0;
        private readonly List<int> releaseScratch = new List<int>(8);
        /// <summary>Expansions started (an Expand goal), built (its package standing) and dropped, and the seconds from start to package (dev reads).</summary>
        public int ExpansionsStarted, ExpansionsBuilt, ExpansionsDropped;
        /// <summary>2026-11-24: built expansions later wiped out (their claim let go).</summary>
        public int ExpansionsLost;
        private readonly HashSet<int> lostRegions = new HashSet<int>();
        public double StartToPackageSum;

        /// <summary>The expansions (region indices) it has claimed.</summary>
        public IReadOnlyList<int> Claimed => claimed;

        /// <summary>How many of them it holds (a Miner of its own there), as of its last think.</summary>
        public int Held { get; private set; }

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) return;
            AiPlayConfig play = ai.Config.Play;

            KeepUpkeepPaid(ai, view, state);
            // Upkeep caught up with income (every difficulty plans upkeep since the AI overhaul): more Miners, as many at once as its Builders staff (a Miner being built already counts for its income).
            int minersBuilding = state.BuildingCount[(int)BuildingType.Miner] - state.CompleteCount[(int)BuildingType.Miner];
            float incomeSoon = state.Income + minersBuilding * ai.Game.Resources.MiningRate;
            // As many Miner blueprints at once as its Builders staff (one at a time would let a far one hold up the rest).
            int minersAtOnce = math.max(1, state.Builders.Count / math.max(1, play.BuildersPerBlueprint));
            bool capped = ai.Difficulty.KeepsUpkeepPaid && incomeSoon * play.UpkeepIncomeShare - state.Upkeep < play.UpkeepHeadroom && minersBuilding < minersAtOnce;
            // Saturating (Ambition from SaturateAmbition): Miners on every gem it can reach, as many at once as its Builders staff (they cost no upkeep
            // and pay for themselves in seconds); an area whose search found no spot is full for a while.
            // Banked (owner, 2026-11-23: expansions used and developed): every difficulty fills its gems too, money in hand
            // is better spent on Miners that pay for themselves than kept.
            bool more = (ai.Difficulty.SaturatesMiners || state.Banked) && minersBuilding < minersAtOnce;
            int baseKey = AiKeys.Of(AiKeys.Place, (int)BuildingType.Miner, -1);
            bool baseFull = state.IsSaturated(baseKey);
            int held = UpdateExpansions(ai, view, state, capped, baseFull);
            SyncExpandGoals(ai, view, state);
            Held = held;
            state.Claimed.Clear();
            state.Claimed.AddRange(claimed);
            state.HeldExpansions.Clear();
            foreach (int index in claimed)
                if (state.FinishedNear(BuildingType.Miner, view.Regions[index].Centre, view.Regions[index].Radius + 4f) > 0) state.HeldExpansions.Add(index);

            // v0.21 part 3 §5: the Builders its work needs (the timeline's count from last think), a lost one replaced first.
            int builders = state.BuilderTarget > 0 ? state.BuilderTarget : ai.Difficulty.Builders;
            int alive = state.UnitCount[(int)UnitType.Builder];
            bool lost = alive < peakBuilders;
            peakBuilders = math.min(math.max(peakBuilders, alive), builders);
            if (alive + state.QueuedCount[(int)UnitType.Builder] < builders)
                state.RequestUnit(UnitType.Builder, lost ? AiPriority.Critical - 3f : AiPriority.High - 1f);

            // The style's Miners, and more while its income barely covers its upkeep (it builds Miners before anything else that costs upkeep).
            float baseRadius = play.BaseRadius;
            // v0.21 part 2 §6: Miners are timeline wants (Economy), most urgent in a deficit.
            int homeMiners = state.CountNear(BuildingType.Miner, state.Home, baseRadius + 4f);
            if (homeMiners < ai.Style.Miners || ((capped || more || state.Deficit) && !baseFull))
                state.Want(WantCategory.Economy, BuildingType.Miner, state.Hq.Anchor, baseRadius,
                    homeMiners < ai.Style.Miners ? 1f - 0.5f * homeMiners / math.max(1, ai.Style.Miners) : 0.5f, baseKey, urgency: state.Deficit ? 3f : 0f);

            foreach (int index in claimed)
            {
                AiRegion region = view.Regions[index];
                Goal goal = ai.Goals.Find(GoalKind.Expand, index);
                if (goal != null) ExpandStep(ai, view, state, goal);
                else if (!state.PackagedExpansions.Contains(index)) KeepUnfinished(ai, view, state, index);
                // 2026-11-24: a built expansion whose Miners are all gone is lost: un-packaged, so its claim is let go (and the
                // region can be taken again with a goal and an escort).
                else if (state.FinishedNear(BuildingType.Miner, region.Centre, region.Radius + 4f) == 0) { state.PackagedExpansions.Remove(index); lostRegions.Add(index); }
                if (!state.Placement.Explored(region.Centre)) { if (goal == null || !HasClaimed(state, goal.Id)) SendBuilder(ai, state, region.Centre, index); continue; }
                int key = AiKeys.Of(AiKeys.Place, (int)BuildingType.Miner, index);
                int there = state.CountNear(BuildingType.Miner, region.Centre, region.Radius + 4f);
                if (there < ai.Style.MinersPerExpansion || ((capped || more) && !state.IsSaturated(key)))
                    state.Want(WantCategory.Expansion, BuildingType.Miner, region.Centre, region.Radius + 4f,
                        there < ai.Style.MinersPerExpansion ? 1f - 0.5f * there / math.max(1, ai.Style.MinersPerExpansion) : 0.5f, key, urgency: state.Deficit ? 3f : 0f, goal: goal?.Id ?? 0);
            }
        }

        /// <summary>Claims and drops expansions; returns how many it holds (a Miner of its own there).</summary>
        private int UpdateExpansions(AiContext ai, TeamView view, AiState state, bool capped, bool baseFull)
        {
            AiRegion[] regions = view.Regions;
            for (int i = claimed.Count - 1; i >= 0; i--)
            {
                AiRegion r = regions[claimed[i]];
                if (EnemyBuildingNear(ai, r.Centre, r.Radius) && state.CountNear(BuildingType.Miner, r.Centre, r.Radius + 4f) == 0)
                {
                    // v0.21 part 3 §4: the region was taken: its Expand goal is dropped (its assumption broke).
                    ai.Goals.Drop(ai.Goals.Find(GoalKind.Expand, claimed[i]), GoalDrop.Assumption, "an enemy built there", ai.Policy.AvoidSeconds);
                    { claimedAt.Remove(claimed[i]); state.PackagedExpansions.Remove(claimed[i]); lostRegions.Remove(claimed[i]); claimed.RemoveAt(i); ExpansionsDropped++; }
                }
            }
            int held = 0;
            foreach (int index in claimed)
                if (state.FinishedNear(BuildingType.Miner, regions[index].Centre, regions[index].Radius + 4f) > 0) held++;

            int wanted = math.min(ai.Style.Expansions, ai.Difficulty.MaxExpansions);
            // On time (by difficulty and style), or sooner when its upkeep has caught up with its income and it has money to spare.
            bool onTime = state.PlayingSeconds >= ai.Difficulty.ExpandAfterSeconds * ai.Style.ExpandTiming;
            // Money piling up with no upkeep room for more units (AI overhaul §3.3) is a squeeze too: more income makes room.
            bool squeezed = capped && (state.Free >= ai.Config.Play.CappedExpandResources || state.Banked);
            // Upkeep-capped with money to spare, it takes more than its style's (up to its difficulty's most): money banked is wasted.
            if (squeezed && onTime) wanted = ai.Difficulty.MaxExpansions;
            // v0.21 §7.1: money piling up, it takes more still (rung 3 of the spending ladder).
            if (state.Overflowing && onTime) wanted = ai.Difficulty.MaxExpansions + ai.Config.Warpath.BankedExpansions;
            // Saturating: its base and every expansion it holds full of Miners, it takes the next one (up to its difficulty's most).
            bool full = ai.Difficulty.SaturatesMiners && baseFull && AllHeldFull(state);
            if (full) wanted = ai.Difficulty.MaxExpansions;
            // Playtest 2026-11-10: a base where no Miner fits (no gem in reach) never reached its style's Miner count, so it never
            // expanded either, and sat with idle Builders for the whole match. With its base full and nothing held, it expands now.
            bool starved = baseFull && held == 0;
            if (starved) wanted = math.max(wanted, 1);
            if (claimed.Count >= wanted || !(onTime || squeezed || full || starved)) return held;
            if ((state.BuildingCount[(int)BuildingType.Miner] < ai.Style.Miners && !baseFull) || state.Free < 2f * state.CostOf(BuildingType.Miner)) return held;
            // v0.17: the best by gem worth over distance (rich central areas too), not simply the nearest.
            int best = -1;
            float bestScore = 0f;
            for (int i = 0; i < regions.Length; i++)
            {
                if (!regions[i].Expandable || claimed.Contains(i)) continue;
                // v0.21 part 3 §12.3: a region an ally claimed (or mines) is theirs.
                if (state.AllyClaims.Contains(i)) continue;
                if (EnemyBuildingNear(ai, regions[i].Centre, regions[i].Radius)) continue;
                float score = ExpansionScore(regions[i], math.distance(regions[i].Centre, state.Home), ai.Game.Resources.RichGemMultiplier, ai.Config.Play.ExpansionDistanceScale);
                // v0.21 §7.3: less where enemies are (a Turtle cares twice as much).
                score /= 1f + ai.Config.Warpath.SafetyWeight * (ai.Style.HoldsChokes ? 2f : 1f) * Pressure(ai, regions[i]);
                if (score > bestScore) { bestScore = score; best = i; }
            }
            // v0.21 part 3 §4: the best region becomes an Expand goal; it is claimed once the goal runs (SyncExpandGoals).
            if (best >= 0)
            {
                float speed = ai.Game.Units.TryGetValue(UnitType.Builder, out UnitConfig bc) ? math.max(0.5f, bc.MoveSpeed) : 4f;
                float build = ai.Style.MinersPerExpansion * (state.BuildingOf(BuildingType.Miner)?.BuildSeconds ?? 10f) + (state.BuildingOf(BuildingType.GunTurret)?.BuildSeconds ?? 20f);
                float seconds = math.distance(state.Home, (float2)regions[best].Centre) / speed + build / math.max(1, ai.Difficulty.ExpansionBuilders) + 30f;
                float lean = ai.Style.Lean != null && (int)WantCategory.Expansion < ai.Style.Lean.Length ? ai.Style.Lean[(int)WantCategory.Expansion] : 1f;
                ai.Goals.Propose(GoalKind.Expand, regions[best].Centre, 1.2f * lean, seconds, best, detail: $"gems worth {bestScore:0.0}");
            }
            return held;
        }

        /// <summary>
        /// v0.21 part 3 §4, §6: a running Expand goal's region is claimed; a claim whose goal ended without a Miner there is
        /// let go. Running goals not yet packaged are proposed again (so they keep running), and Builders claimed by a goal
        /// that ended (or that died) are released.
        /// </summary>
        private void SyncExpandGoals(AiContext ai, TeamView view, AiState state)
        {
            foreach (Goal g in ai.Goals.All)
            {
                if (g.Kind != GoalKind.Expand || g.Region < 0) continue;
                if (g.Running)
                {
                    // A start is a region newly claimed (a goal restarted for a region it still claims is not a new start).
                    if (!claimed.Contains(g.Region)) { claimed.Add(g.Region); claimedAt[g.Region] = ai.Now; ExpansionsStarted++; }
                    if (!state.PackagedExpansions.Contains(g.Region)) ai.Goals.Propose(GoalKind.Expand, g.At, g.Score, 0f, g.Region, detail: g.Detail);
                }
            }
            for (int i = claimed.Count - 1; i >= 0; i--)
            {
                int r = claimed[i];
                if (ai.Goals.Find(GoalKind.Expand, r) != null || state.PackagedExpansions.Contains(r)) continue;
                AiRegion region = view.Regions[r];
                // Held (a Miner there, or one going up: KeepUnfinished proposes its goal again) and not lost: kept.
                if (!lostRegions.Contains(r) && state.CountNear(BuildingType.Miner, region.Centre, region.Radius + 4f) > 0) continue;
                claimed.RemoveAt(i);
                claimedAt.Remove(r);
                if (lostRegions.Remove(r)) ExpansionsLost++; else ExpansionsDropped++;
            }
            // Claims of ended goals and dead Builders go.
            aliveIds.Clear();
            foreach (int i in state.Builders) aliveIds.Add(view.OwnUnits[i].Id);
            releaseScratch.Clear();
            foreach (KeyValuePair<int, int> c in state.ClaimedBuilders)
                if (!aliveIds.Contains(c.Key) || ai.Goals.ById(c.Value) == null) releaseScratch.Add(c.Key);
            foreach (int id in releaseScratch) state.ClaimedBuilders.Remove(id);
            releaseScratch.Clear();
            foreach (int goal in state.ClaimAreas.Keys) if (ai.Goals.ById(goal) == null) releaseScratch.Add(goal);
            foreach (int goal in releaseScratch) { state.ClaimAreas.Remove(goal); expandLosses.Remove(goal); }
        }

        /// <summary>v0.21 part 3 §14: the panel's Expansions section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            foreach (Goal g in ai.Goals.All) if (g.Running && g.Kind == GoalKind.Expand) into.Add($"region {g.Region}: {g.StepText}");
            into.Add($"started {ExpansionsStarted}, built {ExpansionsBuilt}{(ExpansionsBuilt > 0 ? $" (mean {StartToPackageSum / ExpansionsBuilt:0} s to package)" : "")}, dropped {ExpansionsDropped}, held {Held}");
            return "Expansions";
        }

        private static bool HasClaimed(AiState state, int goal)
        {
            foreach (int g in state.ClaimedBuilders.Values) if (g == goal) return true;
            return false;
        }

        /// <summary>
        /// v0.21 part 3 §6: an Expand goal's Builders. It claims its <c>ExpansionBuilders</c> (idle ones, nearest first), walks
        /// them there together, asks for an escort when an enemy force it knows is near the route, and counts losses: all its
        /// Builders lost twice drops the goal and rests the region. Done when its package stands (Miners, turret).
        /// </summary>
        private void ExpandStep(AiContext ai, TeamView view, AiState state, Goal g)
        {
            AiRegion region = view.Regions[g.Region];
            // Already built (a goal proposed again before its last step was seen): done, not counted twice.
            if (state.PackagedExpansions.Contains(g.Region)) { ai.Goals.Done(g, "its package already stands"); return; }
            float2 centre = (float2)region.Centre + 0.5f;
            float area = region.Radius + 10f;
            state.ClaimAreas[g.Id] = (centre, area);
            int want = ai.Difficulty.ExpansionBuilders, have = 0, there = 0;
            ids.Clear();
            foreach (int i in state.Builders)
            {
                AiUnit u = view.OwnUnits[i];
                if (!state.ClaimedBuilders.TryGetValue(u.Id, out int goal) || goal != g.Id) continue;
                have++;
                if (math.distancesq(u.Position, centre) <= area * area) there++;
                else if (!u.HasOrder && u.Work == 0) ids.Add(u.Id);
            }
            // Losses: it had Builders and has none now.
            expandLosses.TryGetValue(g.Id, out var loss);
            if (have > 0) loss.had = true;
            else if (loss.had)
            {
                loss.losses++;
                loss.had = false;
                ai.Log.Add(ai.Now, AiLogKind.Goal, "Economy", g.Id, region.Centre, () => $"{g}: its Builders were lost");
                if (loss.losses >= 2)
                {
                    expandLosses.Remove(g.Id);
                    ai.Goals.Drop(g, GoalDrop.StepFailed, "its Builders were lost twice", ai.Policy.AvoidSeconds);
                    return;
                }
            }
            expandLosses[g.Id] = loss;
            // Claim more: idle ones, nearest first.
            while (have < want)
            {
                int best = -1;
                float bestD = float.MaxValue;
                for (int k = 0; k < state.IdleBuilders.Count; k++)
                {
                    AiUnit u = view.OwnUnits[state.IdleBuilders[k]];
                    if (state.ClaimedBuilders.ContainsKey(u.Id)) continue;
                    float d = math.distancesq(u.Position, centre);
                    if (d < bestD) { bestD = d; best = k; }
                }
                if (best < 0) break;
                AiUnit chosen = view.OwnUnits[state.IdleBuilders[best]];
                state.ClaimedBuilders[chosen.Id] = g.Id;
                state.IdleBuilders.RemoveAt(best);
                ids.Add(chosen.Id);
                have++;
            }
            // Walk the ones not there yet, together.
            if (ids.Count > 0 && (!sentAt.TryGetValue(-g.Id, out double at) || ai.Now - at >= ai.Config.Play.AssignSeconds))
            {
                int2 goalTile = state.GroundNear(centre, 4);
                ai.Propose(AiPriority.Normal + 3f, AiAction.OrderUnits(ids, OrderKind.Move, goalTile), AiKeys.Of(AiKeys.Expand, g.Region, 77));
                sentAt[-g.Id] = ai.Now;
            }
            // An escort while its Builders are on their way and an enemy force it knows is near the route.
            // Builders on site are progress: the deadline waits for them (up to ExpandMaxSeconds from the start).
            // 2026-11-23: Builders on their way count too (a third of expansions were dropped with Builders walking there),
            // and such a goal can't be outscored.
            // 2026-11-24: a goal already mining waits for its turret too (its goal was dropped while the turret went up).
            g.Committed = have > 0 || g.Step >= 1;
            if ((have > 0 || g.Step >= 1) && ai.Now - g.Started < ExpandMaxSeconds) g.Deadline = math.max(g.Deadline, ai.Now + 60.0);
            if (there < have && EnemyNearRoute(ai, state.Home, centre, ai.Config.Commander.EscortRadius)) state.EscortWanted[g.Id] = centre;
            else state.EscortWanted.Remove(g.Id);

            (bool mining, int turrets) = Package(ai, view, region);
            g.Step = !mining ? 0 : turrets == 0 ? 1 : 2;
            g.StepText = $"Builders {there} there of {have}/{want}, {(mining ? "mining" : "no Miner yet")}, {(turrets > 0 ? "turret standing" : "no turret yet")}";
            if (mining && turrets > 0)
            {
                Packaged(ai, state, g.Region);
                ai.Goals.Done(g, "its package stands");
            }
        }

        /// <summary>Whether its own finished Miner stands in a region, and its finished turrets there.</summary>
        private static (bool mining, int turrets) Package(AiContext ai, TeamView view, AiRegion region)
        {
            bool mining = false;
            int turrets = 0;
            foreach (AiBuilding b in view.Buildings)
            {
                if (b.OwnerId != ai.Owner || b.Ghost || b.Progress < 100 || math.cmax(math.abs((float2)b.Anchor - (float2)region.Centre)) > region.Radius + 4f) continue;
                if (b.Type == BuildingType.Miner) mining = true;
                else if (b.Type == BuildingType.GunTurret) turrets++;
            }
            return (mining, turrets);
        }

        private void Packaged(AiContext ai, AiState state, int region)
        {
            state.PackagedExpansions.Add(region);
            ExpansionsBuilt++;
            if (claimedAt.TryGetValue(region, out double at)) StartToPackageSum += ai.Now - at;
        }

        /// <summary>
        /// 2026-11-24: a claimed expansion whose goal ended before its package stood (it is held: a Miner is there). Its
        /// package is counted when it stands; a held one still short of its turret gets its goal again (resting allowing).
        /// </summary>
        private void KeepUnfinished(AiContext ai, TeamView view, AiState state, int index)
        {
            AiRegion region = view.Regions[index];
            (bool mining, int turrets) = Package(ai, view, region);
            if (mining && turrets > 0) { Packaged(ai, state, index); return; }
            // Not even a Miner going up: SyncExpandGoals lets the claim go.
            if (!mining && state.CountNear(BuildingType.Miner, region.Centre, region.Radius + 4f) == 0) return;
            float lean = ai.Style.Lean != null && (int)WantCategory.Expansion < ai.Style.Lean.Length ? ai.Style.Lean[(int)WantCategory.Expansion] : 1f;
            float seconds = (state.BuildingOf(BuildingType.GunTurret)?.BuildSeconds ?? 20f) + 60f;
            ai.Goals.Propose(GoalKind.Expand, region.Centre, 1.2f * lean, seconds, index, detail: "held, its turret still missing");
        }

        /// <summary>An enemy army it knows within <paramref name="radius"/> of the straight route from <paramref name="a"/> to <paramref name="b"/>.</summary>
        private static bool EnemyNearRoute(AiContext ai, float2 a, float2 b, float radius)
        {
            float2 ab = b - a;
            float len2 = math.max(1e-3f, math.lengthsq(ab));
            foreach (ArmySighting s in ai.Board.Armies.Values)
            {
                if (!ai.View.IsEnemy(s.OwnerId)) continue;
                float t = math.saturate(math.dot(s.Centre - a, ab) / len2);
                if (math.distancesq(s.Centre, a + ab * t) <= radius * radius) return true;
            }
            return false;
        }

        /// <summary>
        /// An expansion candidate's score (v0.17): its gem worth in ordinary-gem units (a rich tile counts
        /// <c>RichGemMultiplier</c>) over (1 + distance / <c>ExpansionDistanceScale</c>). 0 for a region with no gems.
        /// </summary>
        internal static float ExpansionScore(AiRegion region, float distance, float richMultiplier, float distanceScale) =>
            region.Worth(richMultiplier) / (1f + distance / math.max(1f, distanceScale));

        /// <summary>
        /// v0.21 §7.3: how much enemy is near a region, as it knows it: each known enemy base counts e^(-distance /
        /// <c>ExpansionDistanceScale</c>), and each enemy army it remembers there twice as much.
        /// </summary>
        internal static float Pressure(AiContext ai, in AiRegion region)
        {
            float scale = math.max(1f, ai.Config.Play.ExpansionDistanceScale);
            float p = 0f;
            foreach (EnemyBase b in ai.Board.EnemyBases.Values)
                if (ai.View.IsEnemy(b.OwnerId)) p += math.exp(-math.distance((float2)b.Anchor, (float2)region.Centre) / scale);
            foreach (ArmySighting a in ai.Board.Armies.Values)
                if (ai.View.IsEnemy(a.OwnerId)) p += 2f * math.exp(-math.distance(a.Centre, (float2)region.Centre) / scale);
            return p;
        }

        private bool AllHeldFull(AiState state)
        {
            foreach (int index in claimed)
                if (!state.IsSaturated(AiKeys.Of(AiKeys.Place, (int)BuildingType.Miner, index))) return false;
            return true;
        }

        private static bool EnemyBuildingNear(AiContext ai, int2 at, float radius)
        {
            float r2 = (radius + 4f) * (radius + 4f);
            foreach (AiBuilding b in ai.Board.EnemyBuildings.Values)
                if (math.distancesq((float2)b.Anchor, at) <= r2) return true;
            return false;
        }

        /// <summary>Sends its nearest idle Builder to see an expansion (it may only build on ground its side has seen).</summary>
        private void SendBuilder(AiContext ai, AiState state, int2 to, int index)
        {
            if (sentAt.TryGetValue(index, out double at) && ai.Now - at < ai.Config.Play.AssignSeconds) return;
            int best = -1;
            float bestD = float.MaxValue;
            foreach (int i in state.IdleBuilders)
            {
                if (state.ClaimedBuilders.ContainsKey(ai.View.OwnUnits[i].Id)) continue;
                float d = math.distancesq(ai.View.OwnUnits[i].Position, to);
                if (d < bestD) { bestD = d; best = i; }
            }
            if (best < 0) return;
            ids.Clear();
            ids.Add(ai.View.OwnUnits[best].Id);
            state.IdleBuilders.Remove(best);
            ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.Move, to), AiKeys.Of(AiKeys.Expand, index));
            sentAt[index] = ai.Now;
        }

        /// <summary>Upkeep ahead of income with a short balance cancels blueprints, then demolishes the costliest building.</summary>
        private void KeepUpkeepPaid(AiContext ai, TeamView view, AiState state)
        {
            if (!ai.Difficulty.KeepsUpkeepPaid || !state.UpkeepTight || ai.Now < nextEmergency) return;
            nextEmergency = ai.Now + ai.Config.Play.AssignSeconds;
            ids.Clear();
            // v0.21 part 2 §4: the newest blueprints first (the last ones it placed), never a defence where it was just attacked.
            for (int k = state.Blueprints.Count - 1; k >= 0 && ids.Count < SpawnerRules.MaxSpawnersPerCommand; k--)
            {
                AiBuilding b = view.Buildings[state.Blueprints[k]];
                if (b.Type == BuildingType.Miner || state.UpkeepOf(b.Type) <= 0f) continue;
                if (IsDefence(b.Type) && (UnderAttackNear(ai, (float2)b.Anchor) || AlarmManager.Near(ai, (float2)b.Anchor, ai.Config.Play.BaseRadius))) continue;
                ids.Add(b.Id);
            }
            if (ids.Count == 0)
            {
                int worst = -1;
                float most = 0f;
                for (int i = 0; i < view.Buildings.Count; i++)
                {
                    AiBuilding b = view.Buildings[i];
                    if (b.OwnerId != ai.Owner || b.Ghost || b.Type == BuildingType.Base || b.Type == BuildingType.Miner) continue;
                    float upkeep = state.UpkeepOf(b.Type);
                    if (upkeep > most) { most = upkeep; worst = i; }
                }
                if (worst < 0) return;
                ids.Add(view.Buildings[worst].Id);
            }
            ai.Cancel(ids, AiCancelReason.Upkeep, AiPriority.Critical, AiKeys.Of(AiKeys.Cancel));
        }

        private static bool IsDefence(BuildingType t) => t == BuildingType.GunTurret || t == BuildingType.Mine || t == BuildingType.Jammer;

        /// <summary>An enemy it has seen near <paramref name="at"/> lately (its base radius, three assign periods).</summary>
        private static bool UnderAttackNear(AiContext ai, float2 at)
        {
            float r = ai.Config.Play.BaseRadius;
            double recent = ai.Config.Play.AssignSeconds * 3f;
            foreach (Threat t in ai.Board.Threats.Values)
                if (ai.Now - t.LastSeen <= recent && math.distancesq(t.Position, at) <= r * r) return true;
            return false;
        }
    }
}
