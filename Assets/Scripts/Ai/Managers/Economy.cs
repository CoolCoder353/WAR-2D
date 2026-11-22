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
    public sealed class EconomyManager : IAiManager
    {
        private readonly List<int> claimed = new List<int>(4);
        private readonly List<int> ids = new List<int>(8);
        private readonly Dictionary<int, double> sentAt = new Dictionary<int, double>();
        private double nextEmergency;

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
            bool more = ai.Difficulty.SaturatesMiners && minersBuilding < minersAtOnce;
            int baseKey = AiKeys.Of(AiKeys.Place, (int)BuildingType.Miner, -1);
            bool baseFull = state.IsSaturated(baseKey);
            int held = UpdateExpansions(ai, view, state, capped, baseFull);
            Held = held;
            state.Claimed.Clear();
            state.Claimed.AddRange(claimed);
            state.HeldExpansions.Clear();
            foreach (int index in claimed)
                if (state.CountNear(BuildingType.Miner, view.Regions[index].Centre, view.Regions[index].Radius + 4f) > 0) state.HeldExpansions.Add(index);

            int builders = ai.Difficulty.Builders + ai.Difficulty.BuildersPerExpansion * held + state.ExtraBuilders; // v0.21 part 2 §6.3: plus any its backlog asked for
            if (state.UnitCount[(int)UnitType.Builder] + state.QueuedCount[(int)UnitType.Builder] < builders)
                state.RequestUnit(UnitType.Builder, AiPriority.High - 1f);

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
                if (!state.Placement.Explored(region.Centre)) { SendBuilder(ai, state, region.Centre, index); continue; }
                int key = AiKeys.Of(AiKeys.Place, (int)BuildingType.Miner, index);
                int there = state.CountNear(BuildingType.Miner, region.Centre, region.Radius + 4f);
                if (there < ai.Style.MinersPerExpansion || ((capped || more) && !state.IsSaturated(key)))
                    state.Want(WantCategory.Expansion, BuildingType.Miner, region.Centre, region.Radius + 4f,
                        there < ai.Style.MinersPerExpansion ? 1f - 0.5f * there / math.max(1, ai.Style.MinersPerExpansion) : 0.5f, key, urgency: state.Deficit ? 3f : 0f);
            }
        }

        /// <summary>Claims and drops expansions; returns how many it holds (a Miner of its own there).</summary>
        private int UpdateExpansions(AiContext ai, TeamView view, AiState state, bool capped, bool baseFull)
        {
            AiRegion[] regions = view.Regions;
            for (int i = claimed.Count - 1; i >= 0; i--)
            {
                AiRegion r = regions[claimed[i]];
                if (EnemyBuildingNear(ai, r.Centre, r.Radius) && state.CountNear(BuildingType.Miner, r.Centre, r.Radius + 4f) == 0) claimed.RemoveAt(i);
            }
            int held = 0;
            foreach (int index in claimed)
                if (state.CountNear(BuildingType.Miner, regions[index].Centre, regions[index].Radius + 4f) > 0) held++;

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
                if (EnemyBuildingNear(ai, regions[i].Centre, regions[i].Radius)) continue;
                float score = ExpansionScore(regions[i], math.distance(regions[i].Centre, state.Home), ai.Game.Resources.RichGemMultiplier, ai.Config.Play.ExpansionDistanceScale);
                // v0.21 §7.3: less where enemies are (a Turtle cares twice as much).
                score /= 1f + ai.Config.Warpath.SafetyWeight * (ai.Style.HoldsChokes ? 2f : 1f) * Pressure(ai, regions[i]);
                if (score > bestScore) { bestScore = score; best = i; }
            }
            if (best >= 0) claimed.Add(best);
            return held;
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
