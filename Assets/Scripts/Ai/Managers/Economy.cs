using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Economy (spec §5.3, plan Task 7; v0.21.3 §6.4): keeps its difficulty's Builders (plus more per region held) and
    /// saturates Miners (the style's count at its base, more while income barely covers upkeep or money piles up): the wants
    /// the Builder manager's reflex places, and the Miner need the commander reads. It chooses no expansion: the commander's
    /// Take region objectives do, and the regions they took are registered here as claimed, held and packaged. Upkeep
    /// discipline lives in <see cref="AiState.MayAddUpkeep"/> (every purchase asks it); when upkeep runs ahead anyway
    /// (Normal, Hard), it cancels blueprints and then demolishes its costliest building to stay paid.
    /// </summary>
    public sealed class EconomyManager : IAiManager, IAiSections
    {
        private readonly List<int> ids = new List<int>(8);
        private double nextEmergency;
        private int peakBuilders;
        private readonly HashSet<int> aliveIds = new HashSet<int>();
        private readonly List<int> releaseScratch = new List<int>(8);
        /// <summary>Dev reads (AiBrain's readouts), counted from the commander's Take region objectives: started, built (its Take region ended Done, or Miner and turret standing; stall 1) and dropped (ended not Done).</summary>
        public int ExpansionsStarted, ExpansionsBuilt, ExpansionsDropped;
        /// <summary>Built expansions later lost (no longer claimed, or no Miner of its own there), so they may be counted again.</summary>
        public int ExpansionsLost;
        public double StartToPackageSum;
        private readonly HashSet<int> counted = new HashSet<int>();
        private readonly List<int> packagedScratch = new List<int>(4);
        /// <summary>A Take region objective being followed: when it started, and whether its first Miner stood yet.</summary>
        private struct Take { public double Started; public int Region; public bool Mined; }
        private readonly Dictionary<int, Take> takes = new Dictionary<int, Take>();
        private readonly List<int> takeScratch = new List<int>(4), takeKeys = new List<int>(4);

        /// <summary>The regions the commander's plans have claimed (region indices; <see cref="AiState.Claimed"/>, as of its last think).</summary>
        public IReadOnlyList<int> Claimed => claimedView;
        private readonly List<int> claimedView = new List<int>(4);

        /// <summary>How many of them it holds (a Miner of its own there), as of its last think.</summary>
        public int Held { get; private set; }

        /// <summary>Forward bases so far: held regions where a producer of its own first stood (dev reads).</summary>
        public int ForwardBasesStarted { get; private set; }
        private readonly HashSet<int> forwardSeen = new HashSet<int>();
        private static readonly BuildingType[] ProducerTypes = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };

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
            ReleaseDeadClaims(view, state);
            // v0.21.3 §6.4: the regions the commander's Take region plans took are the claimed ones (held once a Miner of its
            // own stands there, packaged once its turret does too).
            state.Claimed.Clear();
            foreach (int r in state.PlanRegions.Keys) if (r >= 0 && r < view.Regions.Length) state.Claimed.Add(r);
            claimedView.Clear();
            claimedView.AddRange(state.Claimed);
            state.HeldExpansions.Clear();
            foreach (int index in state.Claimed)
            {
                AiRegion region = view.Regions[index];
                if (state.FinishedNear(BuildingType.Miner, region.Centre, region.Radius + 4f) > 0) state.HeldExpansions.Add(index);
                (bool mining, int turrets) = Package(ai, view, region);
                if (mining && turrets > 0 && state.PackagedExpansions.Add(index) && counted.Add(index)) ExpansionsBuilt++;
            }
            // A packaged region no longer claimed, or with no Miner standing, is lost: un-packaged (it may be taken again).
            packagedScratch.Clear();
            foreach (int index in state.PackagedExpansions) if (!Standing(view, state, index)) packagedScratch.Add(index);
            foreach (int index in packagedScratch)
            {
                state.PackagedExpansions.Remove(index);
                counted.Remove(index);
                ExpansionsLost++;
            }
            // Review M2: so is a region counted as built because its take ended Done (a Quick take has no turret, so it is
            // never packaged): taken again, it counts again.
            packagedScratch.Clear();
            foreach (int index in counted) if (!Standing(view, state, index)) packagedScratch.Add(index);
            foreach (int index in packagedScratch)
            {
                counted.Remove(index);
                ExpansionsLost++;
            }
            CountTakes(ai, state);
            Held = state.HeldExpansions.Count;
            UpdateForwardBases(view, state);

            // v0.21.3 §5: the Builders the commander's plans want (its policy's count until it has thought), a lost one replaced first.
            int builders = state.BuilderTarget > 0 ? state.BuilderTarget : ai.Difficulty.Builders;
            int alive = state.UnitCount[(int)UnitType.Builder];
            bool lost = alive < peakBuilders;
            peakBuilders = math.min(math.max(peakBuilders, alive), builders);
            if (alive + state.QueuedCount[(int)UnitType.Builder] < builders)
                state.RequestUnit(UnitType.Builder, lost ? AiPriority.Critical - 3f : AiPriority.High - 1f);

            // The style's Miners, and more while its income barely covers its upkeep (it builds Miners before anything else that costs upkeep).
            float baseRadius = play.BaseRadius;
            // v0.21.3 §6.4: Miners are wants the Builder manager's Miner reflex places, most urgent in a deficit.
            int homeMiners = state.CountNear(BuildingType.Miner, state.Home, baseRadius + 4f);
            if (homeMiners < ai.Style.Miners || ((capped || more || state.Deficit) && !baseFull))
                state.Want(BuildingType.Miner, state.Hq.Anchor, baseRadius, baseKey, urgency: MinerUrgency(state, homeMiners >= ai.Style.Miners && !capped));

            // v0.21.3 §6.4: a region a commander plan took is mined once held (its first Miner is
            // the plan's step, so none is wanted before one stands).
            foreach (int index in state.HeldExpansions)
            {
                AiRegion region = view.Regions[index];
                int key = AiKeys.Of(AiKeys.Place, (int)BuildingType.Miner, index);
                int there = state.CountNear(BuildingType.Miner, region.Centre, region.Radius + 4f);
                if (there < ai.Style.MinersPerExpansion || ((capped || more) && !state.IsSaturated(key)))
                    state.Want(BuildingType.Miner, region.Centre, region.Radius + 4f, key, urgency: MinerUrgency(state, there >= ai.Style.MinersPerExpansion && !capped));
            }
        }

        /// <summary>
        /// A Miner want's urgency: <see cref="Want.Deficit"/> in a deficit; <see cref="Want.Spare"/> for one that only
        /// saturates (<paramref name="beyondNeed"/>: past the style's count there, upkeep covered) while money piles up, when
        /// more income is worth less than the actions it costs (pm-flake-report.md: an Easy AI's every action went on Miners
        /// while its Barracks stood idle on a bank of tens of thousands); else 0.
        /// </summary>
        internal static float MinerUrgency(AiState state, bool beyondNeed) =>
            state.Deficit ? Want.Deficit : beyondNeed && state.Banked ? Want.Spare : 0f;

        /// <summary>
        /// The readouts' counts, from the commander's Take region objectives: started (one began running), dropped (one ended
        /// not Done) and the seconds from start to its Miner finished (<see cref="StartToPackageSum"/>, over those counted in
        /// <see cref="ExpansionsBuilt"/>' sense: a Miner stood).
        /// </summary>
        private void CountTakes(AiContext ai, AiState state)
        {
            IReadOnlyList<Objective> all = ai.Commander?.All;
            if (all == null) return;
            for (int i = 0; i < all.Count; i++)
            {
                Objective o = all[i];
                if (o.Kind != ObjectiveKind.TakeRegion) continue;
                if (o.Running && !takes.ContainsKey(o.Id)) { takes[o.Id] = new Take { Started = double.IsNaN(o.Started) ? ai.Now : o.Started, Region = o.Region }; ExpansionsStarted++; }
            }
            takeScratch.Clear();
            takeKeys.Clear();
            foreach (int id in takes.Keys) takeKeys.Add(id);
            foreach (int id in takeKeys)
            {
                Objective o = null;
                for (int i = 0; i < all.Count; i++) if (all[i].Id == id) { o = all[i]; break; }
                Take t = takes[id];
                if (!t.Mined && t.Region >= 0 && t.Region < ai.View.Regions.Length && state.HeldExpansions.Contains(t.Region))
                {
                    t.Mined = true;
                    StartToPackageSum += ai.Now - t.Started;
                    takes[id] = t;
                }
                if (o == null || !o.Running)
                {
                    if (o != null && o.End != ObjectiveEnd.Done) ExpansionsDropped++;
                    // Stall 1: a Take region ending Done is an expansion built, turret or not (Quick has none; Full's may stand
                    // past the region's edge), once per region until it is lost.
                    else if (o != null && t.Region >= 0 && counted.Add(t.Region)) ExpansionsBuilt++;
                    takeScratch.Add(id);
                }
            }
            foreach (int id in takeScratch) takes.Remove(id);
        }

        /// <summary>True while a region is claimed and a Miner of its own stands (or is placed) there.</summary>
        private static bool Standing(TeamView view, AiState state, int index) =>
            index >= 0 && index < view.Regions.Length && state.Claimed.Contains(index)
            && state.CountNear(BuildingType.Miner, view.Regions[index].Centre, view.Regions[index].Radius + 4f) > 0;

        /// <summary>Claims of Builders that died are let go (the rest are the Builder executor's: it lets an objective's go when it ends).</summary>
        private void ReleaseDeadClaims(TeamView view, AiState state)
        {
            aliveIds.Clear();
            foreach (int i in state.Builders) aliveIds.Add(view.OwnUnits[i].Id);
            releaseScratch.Clear();
            foreach (KeyValuePair<int, int> c in state.ClaimedBuilders)
                if (!aliveIds.Contains(c.Key)) releaseScratch.Add(c.Key);
            foreach (int id in releaseScratch)
            {
                // Stall fix 3 (F6): counted by claim for the deadline note, and in all.
                int claim = state.ClaimedBuilders[id];
                state.ClaimDeaths.TryGetValue(claim, out int n);
                state.ClaimDeaths[claim] = n + 1;
                state.ClaimDeathsTotal++;
                state.ClaimedBuilders.Remove(id);
            }
            // Review minor 7: a safety net that shouldn't fire; when it does, only the counts of claims no longer live go
            // (clearing them all zeroed the "died" of live claims' deadline notes).
            if (state.ClaimDeaths.Count > 64)
            {
                releaseScratch.Clear();
                foreach (int claim in state.ClaimDeaths.Keys)
                    if (!state.ClaimAreas.ContainsKey(claim) && !state.ClaimedBuilders.ContainsValue(claim)) releaseScratch.Add(claim);
                foreach (int claim in releaseScratch) state.ClaimDeaths.Remove(claim);
            }
        }

        /// <summary>
        /// v0.21.3 §6.4: its forward bases are the regions it holds with a producer of its own (placed, building or standing)
        /// within the region's radius + 8: a Take region objective's Forward method put it there.
        /// </summary>
        private void UpdateForwardBases(TeamView view, AiState state)
        {
            state.ForwardRegions.Clear();
            foreach (int r in state.HeldExpansions)
            {
                if (r < 0 || r >= view.Regions.Length) continue;
                AiRegion region = view.Regions[r];
                int producers = 0;
                foreach (BuildingType t in ProducerTypes) producers += state.CountNear(t, region.Centre, region.Radius + 8f);
                if (producers == 0) continue;
                state.ForwardRegions.Add(r);
                if (forwardSeen.Add(r)) ForwardBasesStarted++;
            }
        }

        /// <summary>v0.21 part 3 §14: the panel's Expansions section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            into.Add($"regions claimed {ai.State.Claimed.Count}, held {Held}, packaged {ai.State.PackagedExpansions.Count}");
            return "Expansions";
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

        /// <summary>An expansion candidate's score (v0.17): see <see cref="RegionScore.Gems"/>.</summary>
        internal static float ExpansionScore(AiRegion region, float distance, float richMultiplier, float distanceScale) =>
            RegionScore.Gems(region, distance, richMultiplier, distanceScale);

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
