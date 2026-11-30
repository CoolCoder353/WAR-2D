using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §6.4: a Miner the Economy manager wants (its home, or a region it holds); the Builder manager's Miner reflex
    /// finds it a spot on free gems and places it.
    /// </summary>
    public struct Want
    {
        public BuildingType Type;
        /// <summary>Where it should go (the search starts here) and how far from there it may go.</summary>
        public int2 Near;
        public float Radius;
        /// <summary>
        /// <see cref="Deficit"/> or more in a deficit (it is placed ahead of nearly everything); <see cref="Spare"/> (below 0)
        /// for a Miner that only saturates while money piles up (placed below an idle producer's order); else 0.
        /// </summary>
        public float Urgency;
        /// <summary>The <see cref="Urgency"/> of a Miner wanted in a deficit.</summary>
        public const float Deficit = 3f;
        /// <summary>The <see cref="Urgency"/> of a Miner wanted only to saturate while money piles up.</summary>
        public const float Spare = -1f;
        /// <summary>Names the want (stable across thinks: its placement search goes on under it), free tiles kept around it, and its lane (-1 any).</summary>
        public int Key, Gap, Lane;
    }

    /// <summary>A unit a manager wants made (plan Task 7): the Production manager queues it on a producer that makes it.</summary>
    public struct UnitRequest
    {
        public UnitType Type;
        public float Priority;
    }

    /// <summary>A building the AI placed that its view doesn't show yet: its footprint stays reserved and it counts as built.</summary>
    public struct PendingBuilding
    {
        public BuildingType Type;
        public int2 Anchor;
        public double Until;
    }

    /// <summary>Stable proposal and request keys (never 0).</summary>
    public static class AiKeys
    {
        public static int Of(int kind, int a = 0, int b = 0)
        {
            unchecked
            {
                int h = (kind + 1) * 486187739;
                h = (h ^ a) * 16777619;
                h = (h ^ b) * 16777619;
                return h == 0 ? 1 : h;
            }
        }

        public const int Hq = 1, Place = 2, Build = 3, Repair = 4, Produce = 5, Queue = 6, Rally = 7, Army = 8, Scout = 9,
            Expand = 10, Cancel = 11, Wall = 12, Dig = 13, Detonate = 14, Backline = 15, Hold = 16, Defend = 17,
            Attack = 18, Share = 19, Gift = 20, Surrender = 21, Focus = 22, Raid = 23, Siege = 24, Post = 25, Forward = 26;
    }

    /// <summary>
    /// What the managers share within a think (plan Task 7), all derived from the <see cref="TeamView"/> and the AI's own
    /// earlier choices: its HQ, counts of its units and buildings, its economy (income and upkeep worked out from what it
    /// owns and the game's public numbers), the money the managers have claimed this think, the buildings it placed that
    /// its view doesn't show yet, the building and unit requests, the army's gathering point and the placement search.
    /// </summary>
    public sealed class AiState
    {
        private readonly AiContext ai;
        private static readonly int UnitTypes = System.Enum.GetValues(typeof(UnitType)).Length + 1;
        private static readonly int BuildingTypes = System.Enum.GetValues(typeof(BuildingType)).Length + 1;

        internal AiState(AiContext ai)
        {
            this.ai = ai;
            Placement = new Placement(this);
            UnitCount = new int[UnitTypes];
            QueuedCount = new int[UnitTypes];
            BuildingCount = new int[BuildingTypes];
            CompleteCount = new int[BuildingTypes];
        }

        public AiContext Context => ai;
        public TeamView View => ai.View;
        public GameConfigData Game => ai.Game;
        public AiPlayConfig Play => ai.Config.Play;

        // ---- its base ----
        /// <summary>True once its HQ is in its view.</summary>
        public bool HasHq;
        public AiBuilding Hq;
        /// <summary>The HQ's centre (world), or the map's centre before it has one.</summary>
        public float2 Home;
        /// <summary>v0.21.3 §5: the Builders it wants (set by the commander each think from the plans' work; 0 until its first think).</summary>
        public int BuilderTarget;
        /// <summary>v0.21.3 §5: the workable gem tiles in the regions it holds (readout; the Miner reflex places the Miners).</summary>
        public int MinerTarget;
        /// <summary>True from its HQ placement until its view shows the HQ (it never places two).</summary>
        public bool HqPending => pendingHq;
        private bool pendingHq;

        /// <summary>The AI clock when the match started playing (NaN before), and seconds of play since.</summary>
        public double PlayingSince = double.NaN;
        public double PlayingSeconds;

        /// <summary>
        /// True once its opening is over (set by <see cref="Update"/>): its first producer and its style's Miners stand, or
        /// <c>OpenSeconds</c> of play passed. Until then its buildings' upkeep isn't held to <c>BuildingUpkeepShare</c>.
        /// </summary>
        public bool OpeningDone;

        // ---- counts this think ----
        /// <summary>Own living units by <see cref="UnitType"/> value.</summary>
        public readonly int[] UnitCount;
        /// <summary>Units queued on its producers, by type.</summary>
        public readonly int[] QueuedCount;
        /// <summary>Own buildings by <see cref="BuildingType"/> value, blueprints and pending placements included.</summary>
        public readonly int[] BuildingCount;
        /// <summary>Own finished buildings by type.</summary>
        public readonly int[] CompleteCount;
        /// <summary>Indices into <see cref="TeamView.Buildings"/>: its finished producers, its blueprints.</summary>
        public readonly List<int> Producers = new List<int>(16), Blueprints = new List<int>(16);
        /// <summary>Indices into <see cref="TeamView.OwnUnits"/>: its Builders, and those with nothing to do.</summary>
        public readonly List<int> Builders = new List<int>(16), IdleBuilders = new List<int>(16);
        /// <summary>Indices into <see cref="TeamView.OwnUnits"/>: every unit that fights (not Builders).</summary>
        public readonly List<int> Combat = new List<int>(256);
        /// <summary>Its units' index in <c>View.OwnUnits</c> by id, this think.</summary>
        public readonly Dictionary<int, int> UnitIndex = new Dictionary<int, int>(256);

        // ---- economy ----
        /// <summary>Income and upkeep per second, worked out from what it owns (its own records and the public numbers).</summary>
        public float Income, Upkeep;
        /// <summary>Money the managers may still claim this think (its balance less what it keeps back and what is claimed).</summary>
        public float Free;
        /// <summary>Money it keeps back this think for its upkeep (Normal, Hard).</summary>
        public float UpkeepReserve;
        /// <summary>Upkeep the managers added this think.</summary>
        public float UpkeepAdded;
        /// <summary>True while its upkeep runs ahead of its income and its balance is short (it stops adding upkeep).</summary>
        public bool UpkeepTight;
        /// <summary>Income per second once the Miners it is building are done (AI overhaul §3.2).</summary>
        public float IncomeSoon;
        /// <summary>Upkeep of its buildings (blueprints and pending placements included), and what the managers added this think.</summary>
        public float BuildingUpkeep, BuildingUpkeepAdded;
        /// <summary>True while its projected upkeep runs ahead of its projected income: Miners first (AI overhaul §3.2).</summary>
        public bool Deficit;
        /// <summary>True while its balance has stayed above <c>BankHigh</c> for <c>BankSeconds</c>: money piling up (AI overhaul §3.3).</summary>
        public bool Banked;
        private double bankSince = double.NaN;

        // ---- its army (set by the Army manager) ----
        /// <summary>Factor on its building counters against Gun turrets (raised when turrets beat an attack).</summary>
        public float TurretCounterBoost = 1f;
        /// <summary>True while its army is attacking.</summary>
        public bool Attacking;

        // ---- shared plans ----
        public readonly List<UnitRequest> UnitRequests = new List<UnitRequest>(8);
        public readonly List<PendingBuilding> Pending = new List<PendingBuilding>(16);
        /// <summary>Anchors its placements were refused at, kept out of the search for a while (it learns from a refused click).</summary>
        public readonly Dictionary<long, double> Blocked = new Dictionary<long, double>();
        /// <summary>Where the army gathers and producers rally (set by the Army manager).</summary>
        public int2 GatherPoint;
        public bool HasGatherPoint;
        /// <summary>Chokepoint (or front) spots it defends, and the direction out of its base at each (set by the Builder manager).</summary>
        public readonly List<float2> DefenceSpots = new List<float2>(4), DefenceDirs = new List<float2>(4);
        /// <summary>v0.21 §5: each defended spot's threat score over the top one's (1 for the top; its defences scale by it).</summary>
        public readonly List<float> DefenceWeights = new List<float>(4);
        /// <summary>v0.21 §5, §7.2: the regions of its bases (its HQ's first, then its forward bases).</summary>
        public readonly List<int> BaseRegions = new List<int>(4);
        /// <summary>v0.21 §7.2: the expansions (regions) it holds, a Miner of its own there (set by the Economy manager).</summary>
        public readonly List<int> HeldExpansions = new List<int>(4);
        /// <summary>v0.21 part 2: the expansions (regions) it has claimed, held or not (set by the Economy manager).</summary>
        public readonly List<int> Claimed = new List<int>(4);
        /// <summary>v0.21 part 3 §6: expansions whose package stands (Miners, turret, wall where it walls).</summary>
        public readonly HashSet<int> PackagedExpansions = new HashSet<int>();
        /// <summary>
        /// v0.21.3 §6.4: Builders an objective's ClaimBuilders step claimed (unit id → its claim, the objective's id negated),
        /// and each claim's area (centre, radius). A claimed Builder takes no work outside its claim's area (<see cref="MayWork"/>).
        /// </summary>
        public readonly Dictionary<int, int> ClaimedBuilders = new Dictionary<int, int>();
        /// <summary>Stall fix 3 (F6): claimed Builders that died, by claim (the objective's id negated), and in all (dev reads).</summary>
        public readonly Dictionary<int, int> ClaimDeaths = new Dictionary<int, int>();
        public int ClaimDeathsTotal;
        /// <summary>
        /// Stall fix 3 (F6): regions whose Take region ended at its deadline or for want of a method, until when they score 0
        /// (<c>AvoidSeconds</c> after: the same region was tried again a minute later, and failed the same way).
        /// </summary>
        public readonly Dictionary<int, double> AvoidRegions = new Dictionary<int, double>();
        public readonly Dictionary<int, (float2 centre, float radius)> ClaimAreas = new Dictionary<int, (float2, float)>();
        /// <summary>
        /// v0.21.3 §6.4: regions a commander objective took (region → its objective id; 0 once that ended with the region
        /// held). The Builder executor keeps it; they count in <see cref="Claimed"/> and, once a Miner of its own stands there,
        /// in <see cref="HeldExpansions"/>, like the Economy manager's expansions.
        /// </summary>
        public readonly Dictionary<int, int> PlanRegions = new Dictionary<int, int>();
        /// <summary>v0.21 part 3 §12.3: regions its allies claimed or mine (it doesn't expand there).</summary>
        public readonly HashSet<int> AllyClaims = new HashSet<int>();
        /// <summary>v0.21 part 3 §12.3: its defended spots (indices) an ally nearer them fortifies.</summary>
        public readonly HashSet<int> CoveredSpots = new HashSet<int>();
        /// <summary>v0.21 part 3 §12.1: the enemy its allies fight (its attacks prefer it), -1 none.</summary>
        public int AllyTargetOwner = -1;
        /// <summary>v0.21 part 3 §11: turrets stopped its last attack at its target: siege types first.</summary>
        public bool SiegeWanted;

        /// <summary>True when Builder <paramref name="unitId"/> may take work at <paramref name="at"/>: it is unclaimed, or the work is in its goal's area.</summary>
        public bool MayWork(int unitId, float2 at)
        {
            if (!ClaimedBuilders.TryGetValue(unitId, out int goal)) return true;
            if (!ClaimAreas.TryGetValue(goal, out var area)) return true;
            return math.distancesq(at, area.centre) <= area.radius * area.radius;
        }
        /// <summary>v0.21.3 §6.4: the Miners the Economy manager wants this think (cleared each think; the Builder manager's Miner reflex places them).</summary>
        public readonly List<Want> Wants = new List<Want>(32);
        /// <summary>v0.21 part 2 §8.3: unit ids answering an alarm (the army leaves them alone).</summary>
        public readonly HashSet<int> Responding = new HashSet<int>();
        /// <summary>
        /// v0.21 §7.2, v0.21.3 §6.4: its forward bases: the regions it holds with a producer of its own (a Take region
        /// objective's Forward method put it there; set by the Economy manager). Their lanes join its threat axes.
        /// </summary>
        public readonly List<int> ForwardRegions = new List<int>(4);
        /// <summary>v0.21 §6.2: its army defends its base now (posts come home).</summary>
        public bool Defending;
        /// <summary>v0.21 §6: its attack group's unit ids and target, as of the army's last think (posts and raids leave them alone).</summary>
        public readonly HashSet<int> InAttack = new HashSet<int>();
        public int2 AttackTarget;
        /// <summary>v0.21 part 3 §10: the sure forecast it defends against: its lane, where it comes in, until when, how strong (set by the forecast manager).</summary>
        public int ForecastLane = -1;
        public float2 ForecastSpot;
        public double ForecastUntil = double.NegativeInfinity;
        public float ForecastStrength;
        /// <summary>v0.21 part 3 §9: unit-control actions it proposed so far (dev reads).</summary>
        public int ControlActions;
        /// <summary>v0.21.4 §6: backline orders given (Backline.Keep).</summary>
        public int BacklineOrders;
        /// <summary>v0.21.4 §6: the sum and count of backline units' distance to the nearest enemy they see over their range, sampled in fights.</summary>
        public double BacklineGapSum;
        /// <summary>See <see cref="BacklineGapSum"/>.</summary>
        public int BacklineGapCount;
        /// <summary>v0.21.4 §6: backline units it had (made or given) and lost.</summary>
        public int BacklineMade, BacklineLost;
        /// <summary>v0.21.4: when each group's backline type was last ordered (Backline.Keep's rate limit).</summary>
        public readonly Dictionary<long, double> BacklineOrderedAt = new Dictionary<long, double>();
        /// <summary>The backline units alive at the last <c>Backline.Track</c>.</summary>
        public readonly HashSet<int> BacklineSeen = new HashSet<int>();
        /// <summary>v0.21.3: human allies' armies it sees heading for a known enemy base, as unposted pushes (ally → post; <see cref="SeenPush"/>).</summary>
        public readonly Dictionary<int, TeamPost> SeenPushes = new Dictionary<int, TeamPost>();
        /// <summary>The transient push of a human ally seen heading for an enemy base, or null (none, or not seen lately).</summary>
        public TeamPost SeenPush(int ally, double now) =>
            SeenPushes.TryGetValue(ally, out TeamPost p) && p.Time <= now + 1.0 && now - p.Time <= TeamBoard.Expiry ? p : null;
        /// <summary>v0.21 part 3 §7: unit ids in a force the force commander runs (every other manager leaves them alone).</summary>
        public readonly HashSet<int> Tasked = new HashSet<int>();
        /// <summary>Unit ids the Scouting manager uses (the army leaves them alone).</summary>
        public readonly HashSet<int> Scouts = new HashSet<int>();

        /// <summary>The placement search over what it knows of the map.</summary>
        public readonly Placement Placement;

        private readonly List<long> expired = new List<long>();

        /// <summary>Learns this think's view (call once per think, before the managers).</summary>
        public void Update(TeamView view)
        {
            double now = view.Time;
            if (view.State == GameState.Playing && double.IsNaN(PlayingSince)) PlayingSince = now;
            PlayingSeconds = double.IsNaN(PlayingSince) ? 0 : now - PlayingSince;

            System.Array.Clear(UnitCount, 0, UnitCount.Length);
            System.Array.Clear(QueuedCount, 0, QueuedCount.Length);
            System.Array.Clear(BuildingCount, 0, BuildingCount.Length);
            System.Array.Clear(CompleteCount, 0, CompleteCount.Length);
            Producers.Clear();
            Blueprints.Clear();
            Builders.Clear();
            IdleBuilders.Clear();
            Combat.Clear();
            UnitIndex.Clear();
            UnitRequests.Clear();
            Wants.Clear();

            HasHq = false;
            queuedCost = 0f;
            committedAt = double.NaN;
            PlansLeave = float.PositiveInfinity;
            reflexPaid = reflexCharged = 0f;
            float upkeep = 0f, income = 0f, buildingUpkeep = 0f;
            int minersBuilding = 0;
            int owner = ai.Owner;
            for (int i = 0; i < view.Buildings.Count; i++)
            {
                AiBuilding b = view.Buildings[i];
                if (b.OwnerId != owner || b.Ghost) continue;
                BuildingCount[(int)b.Type]++;
                BuildingConfig config = BuildingOf(b.Type);
                if (config != null) { upkeep += config.RunningCost; buildingUpkeep += config.RunningCost; }
                if (b.Progress < 100 && b.Type == BuildingType.Miner) minersBuilding++;
                if (b.Progress >= 100)
                {
                    CompleteCount[(int)b.Type]++;
                    if (SpawnerRules.IsProducer(b.Type))
                    {
                        Producers.Add(i);
                        if ((uint)b.Producing < (uint)QueuedCount.Length) QueuedCount[(int)b.Producing] += b.Queued;
                        // Queued units are upkeep it has already chosen, and money (they are charged as they spawn).
                        UnitConfig queued = UnitOf(b.Producing);
                        if (queued != null) { upkeep += queued.RunningCost * b.Queued; queuedCost += queued.UpfrontCost * b.Queued; }
                    }
                    if (b.Type == BuildingType.Miner)
                        income += Game.Resources.MiningRate * MinerRules.RateOf(view.TileAt(b.Anchor + MinerRules.FacingOffset(b.Rotation * 90f)), Game.Resources.RichGemMultiplier);
                }
                else Blueprints.Add(i);
                if (b.Type == BuildingType.Base)
                {
                    HasHq = true;
                    Hq = b;
                }
            }
            if (HasHq) pendingHq = false;
            Home = HasHq ? Footprint.VisualCenter(Hq.Anchor, SizeOf(BuildingType.Base)) : new float2(view.Width, view.Height) * 0.5f;

            for (int i = 0; i < view.OwnUnits.Count; i++)
            {
                AiUnit u = view.OwnUnits[i];
                UnitIndex[u.Id] = i;
                if ((uint)u.Type < (uint)UnitCount.Length) UnitCount[(int)u.Type]++;
                UnitConfig config = UnitOf(u.Type);
                if (config != null) upkeep += config.RunningCost;
                if (u.Type == UnitType.Builder)
                {
                    Builders.Add(i);
                    if (!u.HasOrder && u.Work == 0) IdleBuilders.Add(i);
                }
                else Combat.Add(i);
            }

            // Placements its view doesn't show yet count as built (and reserve their ground) until they appear or expire.
            for (int i = Pending.Count - 1; i >= 0; i--)
            {
                PendingBuilding p = Pending[i];
                bool shown = false;
                for (int k = 0; k < view.Buildings.Count && !shown; k++)
                {
                    AiBuilding b = view.Buildings[k];
                    shown = b.OwnerId == owner && b.Type == p.Type && b.Anchor.Equals(p.Anchor);
                }
                if (shown) { Pending.RemoveAt(i); continue; }
                if (now > p.Until)
                {
                    // Never showed up: the ground was not free after all (something it couldn't see). Keep off it for a while.
                    Block(p.Anchor, now);
                    Pending.RemoveAt(i);
                    if (p.Type == BuildingType.Base) pendingHq = false;
                    continue;
                }
                BuildingCount[(int)p.Type]++;
                BuildingConfig config = BuildingOf(p.Type);
                if (config != null) { upkeep += config.RunningCost; buildingUpkeep += config.RunningCost; }
                if (p.Type == BuildingType.Miner) minersBuilding++;
            }

            expired.Clear();
            foreach (KeyValuePair<long, double> b in Blocked) if (now > b.Value) expired.Add(b.Key);
            foreach (long key in expired) Blocked.Remove(key);

            if (view.State == GameState.Playing) income += Game.Resources.PassiveGenerationRate;
            Income = income;
            Upkeep = upkeep;
            UpkeepAdded = 0f;
            IncomeSoon = income + minersBuilding * Game.Resources.MiningRate;
            BuildingUpkeep = buildingUpkeep;
            BuildingUpkeepAdded = 0f;
            Deficit = view.State == GameState.Playing && Upkeep > IncomeSoon * Play.UpkeepIncomeShare;
            AiPolicyConfig policy = ai.Config.Policy;
            if (view.Resources > policy.BankHigh) { if (double.IsNaN(bankSince)) bankSince = now; }
            else bankSince = double.NaN;
            Banked = !double.IsNaN(bankSince) && now - bankSince >= policy.BankSeconds;
            AiDifficultyConfig d = ai.Difficulty;
            float shortfall = math.max(0f, Upkeep - Income * Play.UpkeepIncomeShare);
            // Every difficulty keeps a few seconds of upkeep in hand at all times (upkeep is charged entity by entity through
            // the second, so an empty balance leaves some unpaid), more while their upkeep runs ahead of their income.
            float reserve = d.KeepsUpkeepPaid ? math.max(d.UpkeepReserveSeconds * shortfall, Play.UpkeepFloorSeconds * Upkeep) : 0f;
            Free = view.Resources - reserve;
            UpkeepReserve = reserve;
            UpkeepTight = d.KeepsUpkeepPaid && Upkeep > Income && view.Resources < (Upkeep - Income) * math.max(1f, d.UpkeepReserveSeconds);
            UpdateOpening(view);

            Placement.Refresh(view);
        }

        private static readonly BuildingType[] ProducerTypes = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };

        /// <summary>The opening ends (once) when its first producer and its style's Miners stand, or after <c>OpenSeconds</c> of play.</summary>
        private void UpdateOpening(TeamView view)
        {
            if (OpeningDone || view.State != GameState.Playing || !HasHq) return;
            int producers = 0;
            foreach (BuildingType t in ProducerTypes) producers += CompleteCount[(int)t];
            bool timeUp = PlayingSeconds >= ai.Config.Planner.OpenSeconds;
            if (!timeUp && (producers == 0 || CompleteCount[(int)BuildingType.Miner] < ai.Style.Miners)) return;
            OpeningDone = true;
            ai.Log.Add(view.Time, AiLogKind.Plan, "State", 0, (int2)math.floor(Home), () => timeUp ? "opening over (time)" : "opening done");
        }

        // ---- money ----

        /// <summary>True when it may add this much upkeep (an upkeep slip skips the check once): only while its income covers it, or its balance covers the deficit for <c>UpkeepBankSeconds</c>.</summary>
        public bool MayAddUpkeep(float upkeep)
        {
            if (!ai.Difficulty.KeepsUpkeepPaid || upkeep <= 0f) return true;
            if (ai.Mistake(AiMistake.Upkeep)) return true; // a slip: this purchase skips the check
            if (UpkeepTight) return false;
            float after = Upkeep + UpkeepAdded + upkeep;
            float shortfall = after - Income * Play.UpkeepIncomeShare;
            return shortfall <= 0f || Free >= shortfall * Play.UpkeepBankSeconds;
        }

        /// <summary>
        /// True when a building costing <paramref name="upkeep"/> keeps its buildings' upkeep within <c>BuildingUpkeepShare</c>
        /// of its projected income (AI overhaul §3.2: producers leave room for an army). The opening's steps are exempt.
        /// </summary>
        public bool MayAddBuildingUpkeep(float upkeep)
        {
            if (upkeep <= 0f || !OpeningDone) return true;
            return BuildingUpkeep + BuildingUpkeepAdded + upkeep <= IncomeSoon * ai.Config.Policy.BuildingUpkeepShare;
        }

        /// <summary>Claims money and upkeep for a building (the building upkeep share first); false (nothing claimed) when it can't.</summary>
        public bool TrySpendBuilding(float cost, float upkeep)
        {
            if (!MayAddBuildingUpkeep(upkeep) || !TrySpend(cost, upkeep)) return false;
            BuildingUpkeepAdded += upkeep;
            return true;
        }

        /// <summary>Claims money and upkeep for something it is about to buy; false (nothing claimed) when it can't.</summary>
        public bool TrySpend(float cost, float upkeep)
        {
            if (Free < cost || !MayAddUpkeep(upkeep)) return false;
            Free -= cost;
            UpkeepAdded += upkeep;
            return true;
        }

        /// <summary>
        /// Claims money for something that adds no upkeep and earns (a Miner): it may dip into the upkeep reserve, since
        /// it adds nothing to pay and pays itself back in seconds. False (nothing claimed) when even that can't cover it.
        /// </summary>
        public bool TrySpendEarner(float cost)
        {
            if (Free < cost && Free + UpkeepReserve < cost) return false;
            Free -= cost;
            return true;
        }

        // ---- money committed, not yet charged (stall 1 review I1) ----

        private float queuedCost, committed;
        private double committedAt = double.NaN;
        private ProductionManager production;

        /// <summary>
        /// Money it has committed that the server hasn't charged yet (stall 1 review I1): the units queued on its producers
        /// (a unit is charged when it spawns, not when it is queued) and the units its running Produce steps still owe that
        /// aren't queued yet (<see cref="ProductionManager.UnqueuedCost"/>). The projection's bank and the reflexes' budget
        /// (<see cref="ReflexBudget"/>) both take it off what they may spend, so neither spends the same money again on the
        /// next think. Worked out once a think, on its first read (the commander's, before anything is queued).
        /// </summary>
        public float Committed
        {
            get
            {
                if (committedAt == ai.Now) return committed;
                committedAt = ai.Now;
                if (production == null && ai.Brain != null) production = ai.Brain.Manager<ProductionManager>();
                committed = queuedCost + (production != null ? production.UnqueuedCost(ai) : 0f);
                return committed;
            }
        }

        // ---- the reflexes' ledger (stall 1 review I2) ----

        /// <summary>
        /// The money the running plans leave this think: the projection's lowest bank over the horizon after the fit (its
        /// committed money and upkeep reserve held back), set by the commander after its fit; infinite with no plan running.
        /// </summary>
        public float PlansLeave = float.PositiveInfinity;
        private float reflexPaid, reflexCharged;

        /// <summary>
        /// One ledger a think for the reflexes that spend while money piles up (the producer reflex, then the idle producers):
        /// what is free less <see cref="Committed"/>, at most what the plans leave, above <c>BankHigh</c>, less everything the
        /// reflexes charged this think (a purchase's price and its upkeep over <c>GoalHorizonSeconds</c>,
        /// <see cref="ChargeReflex"/>). Each reflex sees what the one before it charged, upkeep included.
        /// </summary>
        public float ReflexBudget => math.min(Free + reflexPaid - Committed, PlansLeave) - ai.Config.Policy.BankHigh - reflexCharged;

        /// <summary>
        /// A reflex's purchase this think: <paramref name="paid"/> is what it claimed from <see cref="Free"/> (its price),
        /// <paramref name="charge"/> its whole charge (price and upkeep over the horizon). Negative gives a claim back.
        /// </summary>
        public void ChargeReflex(float paid, float charge)
        {
            reflexPaid += paid;
            reflexCharged += charge;
        }

        // ---- full areas ----
        /// <summary>Request keys whose Miner search found no spot and nothing to explore, with when that stops counting (set by the Builder manager).</summary>
        public readonly Dictionary<int, double> SaturatedUntil = new Dictionary<int, double>();

        /// <summary>True while the Miner request under this key has found its area full.</summary>
        public bool IsSaturated(int key) => SaturatedUntil.TryGetValue(key, out double until) && ai.Now < until;

        /// <summary>Holds money back for something it saves up for (nothing cheaper is bought before it).</summary>
        public void Reserve(float cost) => Free -= cost;

        /// <summary>Gives back money claimed this think (<paramref name="building"/>: claimed with <see cref="TrySpendBuilding"/>).</summary>
        public void Release(float cost, float upkeep, bool building = false)
        {
            Free += cost;
            UpkeepAdded -= upkeep;
            if (building) BuildingUpkeepAdded -= upkeep;
        }

        // ---- requests ----

        /// <summary>
        /// v0.21.3 §6.4: a Miner the Economy manager wants near a tile (the Builder manager's Miner reflex searches, pays and
        /// places it this think or a later one). <paramref name="urgency"/> 3 or more: a deficit.
        /// </summary>
        public void Want(BuildingType type, int2 near, float radius, int key, int gap = 0, int lane = -1, float urgency = 0f) =>
            Wants.Add(new Want { Type = type, Near = near, Radius = radius, Key = key, Gap = gap, Lane = lane, Urgency = urgency });

        /// <summary>
        /// Its own buildings of a type within a square of half-side <paramref name="radius"/> around a point (blueprints and
        /// pending placements included): the same square a placement search with that radius covers.
        /// </summary>
        public int CountNear(BuildingType type, float2 at, float radius)
        {
            int n = 0;
            foreach (AiBuilding b in View.Buildings)
                if (b.OwnerId == ai.Owner && !b.Ghost && b.Type == type && math.cmax(math.abs((float2)b.Anchor - at)) <= radius) n++;
            foreach (PendingBuilding p in Pending)
                if (p.Type == type && math.cmax(math.abs((float2)p.Anchor - at)) <= radius) n++;
            return n;
        }

        /// <summary>2026-11-24: its own finished buildings of a type in the same square as <see cref="CountNear"/> (no blueprints or pending).</summary>
        public int FinishedNear(BuildingType type, float2 at, float radius)
        {
            int n = 0;
            foreach (AiBuilding b in View.Buildings)
                if (b.OwnerId == ai.Owner && !b.Ghost && b.Type == type && b.Progress >= 100 && math.cmax(math.abs((float2)b.Anchor - at)) <= radius) n++;
            return n;
        }

        public void RequestUnit(UnitType type, float priority)
        {
            for (int i = 0; i < UnitRequests.Count; i++) if (UnitRequests[i].Type == type) return;
            UnitRequests.Add(new UnitRequest { Type = type, Priority = priority });
        }

        /// <summary>Remembers a placement it proposed: its ground is reserved and it counts as built until its view shows it.</summary>
        public void AddPending(BuildingType type, int2 anchor)
        {
            Pending.Add(new PendingBuilding { Type = type, Anchor = anchor, Until = ai.Now + math.max(Play.PendingSeconds, ai.Config.Brain.ProposalWaitSeconds) });
            BuildingCount[(int)type]++;
            if (type == BuildingType.Base) pendingHq = true;
            Placement.Reserve(type, anchor);
        }

        /// <summary>A refused click: a placement it proposed was refused, so that ground is kept out of its search for a while.</summary>
        internal void OnExecuted(in AiAction action, bool accepted)
        {
            if (accepted) return;
            if (action.Kind != AiActionKind.PlaceBuilding && action.Kind != AiActionKind.PlaceHq) return;
            for (int i = Pending.Count - 1; i >= 0; i--)
                if (Pending[i].Anchor.Equals(action.Tile))
                {
                    if (Pending[i].Type == BuildingType.Base) pendingHq = false;
                    Pending.RemoveAt(i);
                }
            Block(action.Tile, ai.Now);
        }

        internal void Block(int2 anchor, double now) => Blocked[Pack(anchor)] = now + Play.BlockedSeconds;

        public bool IsBlocked(int2 anchor) => Blocked.Count > 0 && Blocked.ContainsKey(Pack(anchor));

        private static long Pack(int2 t) => ((long)t.x << 32) | (uint)t.y;

        // ---- public numbers ----

        public BuildingConfig BuildingOf(BuildingType type) => Game.Buildings.TryGetValue(type, out BuildingConfig c) ? c : null;
        public UnitConfig UnitOf(UnitType type) => Game.Units.TryGetValue(type, out UnitConfig c) ? c : null;
        public int2 SizeOf(BuildingType type) => BuildingOf(type)?.Size ?? new int2(1, 1);
        public float CostOf(BuildingType type) => BuildingOf(type)?.UpfrontCost ?? 0f;
        public float UpkeepOf(BuildingType type) => BuildingOf(type)?.RunningCost ?? 0f;
        public float CostOf(UnitType type) => UnitOf(type)?.UpfrontCost ?? 0f;
        public float UpkeepOf(UnitType type) => UnitOf(type)?.RunningCost ?? 0f;

        /// <summary>A building's centre in world units.</summary>
        public float2 CentreOf(in AiBuilding b) => Footprint.VisualCenter(b.Anchor, SizeOf(b.Type));

        /// <summary>The nearest ground tile it knows within <paramref name="radius"/> of a point, not under a building (or the point itself).</summary>
        public int2 GroundNear(float2 point, int radius)
        {
            int2 c = (int2)math.floor(point);
            for (int r = 0; r <= radius; r++)
                for (int i = 0, n = r == 0 ? 1 : 8 * r; i < n; i++)
                {
                    int2 t = c + Placement.RingOffset(r, i);
                    if (View.TileAt(t) == TileType.Ground && !Placement.IsUsed(t)) return t;
                }
            return math.clamp(c, 0, new int2(math.max(0, View.Width - 1), math.max(0, View.Height - 1)));
        }

        /// <summary>The region of the map's plan that holds a point (the nearest whose radius covers it), or -1.</summary>
        public int RegionAt(float2 point, float slack = 4f)
        {
            int best = -1;
            float bestD = float.MaxValue;
            AiRegion[] regions = View.Regions;
            for (int i = 0; i < regions.Length; i++)
            {
                float d = math.distance(point, regions[i].Centre);
                if (d <= regions[i].Radius + slack && d < bestD) { bestD = d; best = i; }
            }
            return best;
        }
    }
}
