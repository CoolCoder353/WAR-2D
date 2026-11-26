using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>A building a manager wants (plan Task 7): the Builder manager finds it a spot and places it.</summary>
    public struct BuildRequest
    {
        public BuildingType Type;
        /// <summary>Where it should go (the search starts here) and how far from there it may go.</summary>
        public int2 Near;
        public float Radius;
        public float Priority;
        /// <summary>Names the request (stable across thinks): its placement search goes on under this key.</summary>
        public int Key;
        /// <summary>Free tiles kept around it (paths between buildings).</summary>
        public int Gap;
        /// <summary>True when it saves up for it: while it can't afford it, nothing requested after it is bought.</summary>
        public bool Save;
        /// <summary>v0.21 part 2: the lane whose defence plot it takes (-1 any).</summary>
        public int Lane;
    }

    /// <summary>v0.21 part 2 §6.1: a building a manager wants; the timeline decides when it becomes a request.</summary>
    public struct Want
    {
        public WantCategory Category;
        public BuildingType Type;
        public int2 Near;
        public float Radius;
        /// <summary>0 to 1: how far below its target (1: none of it yet).</summary>
        public float Need;
        /// <summary>Extra weight on top of the strategy's (a deficit for Miners, an alarm for defences).</summary>
        public float Urgency;
        public int Key, Gap, Lane;
        /// <summary>v0.21 part 3 §4: the goal it is a step of (0: matched by kind and place, or none).</summary>
        public int GoalId;
        /// <summary>Its score this think (set by the timeline).</summary>
        public float Score;
    }

    /// <summary>v0.21 part 3 §12: a force the ally manager asks for.</summary>
    public struct ForceAsk
    {
        public ForceKind Kind;
        public int GoalId, TargetId, TargetOwner;
        public int2 Target;
        public float Strength;
        public float2 Stage;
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
            MixBias = new float[UnitTypes];
            for (int i = 0; i < MixBias.Length; i++) MixBias[i] = 1f;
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
        /// <summary>True from its HQ placement until its view shows the HQ (it never places two).</summary>
        public bool HqPending => pendingHq;
        private bool pendingHq;

        /// <summary>The AI clock when the match started playing (NaN before), and seconds of play since.</summary>
        public double PlayingSince = double.NaN;
        public double PlayingSeconds;

        /// <summary>True once the planner leaves Open (its first producer and home Miners stand, or <c>OpenSeconds</c> pass): defences, raids and posts start then.</summary>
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

        // ---- strategy (AI overhaul §4.3; set by the Strategy manager, kept across thinks) ----
        /// <summary>True while it expects an enemy rush.</summary>
        public bool RushExpected;
        /// <summary>True while its first attack waits (a rush expected and not yet seen off).</summary>
        public bool HoldFirstAttack;
        /// <summary>Factor on its style's first attack time (below 1 against a greedy enemy).</summary>
        public float FirstAttackFactor = 1f;
        /// <summary>Gun turrets in front of its HQ beyond its early ones (against a rush).</summary>
        public int ExtraTurrets;
        /// <summary>Multipliers on its army mix by unit type (1: none).</summary>
        public readonly float[] MixBias;
        /// <summary>Factor on its building counters against Gun turrets (raised when turrets beat an attack).</summary>
        public float TurretCounterBoost = 1f;
        /// <summary>True while its army is attacking, once it has attacked at all, and its bad trades in a row (set by the Army manager).</summary>
        public bool Attacking, AttackedOnce;
        /// <summary>v0.21 §4.1: its attack has walls to break (set by the Army manager; the Strategy manager leans its mix to Diggers and Artillery).</summary>
        public bool BreachWanted;
        public int BadTradeStreak;
        /// <summary>Factor on the wait between two raids (below 1 against a Turtle: it raids more).</summary>
        public float RaidCooldownFactor = 1f;
        /// <summary>Unit ids on a raid (the Raid manager's; the army leaves them alone).</summary>
        public readonly HashSet<int> Raiders = new HashSet<int>();

        // ---- shared plans ----
        public readonly List<BuildRequest> BuildRequests = new List<BuildRequest>(16);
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
        /// <summary>v0.21 part 3 §4 (set by the goal planner each think): a Defend or Recover goal runs (defences first), and the producer a Tech goal wants (None).</summary>
        public bool Holding;
        public BuildingType TechProducer = BuildingType.None;
        /// <summary>v0.21 part 3 §8: a producer its best counter needs (set by Production; the planner proposes Tech for it).</summary>
        public BuildingType TechWanted = BuildingType.None;
        /// <summary>v0.21 part 3 §6: expansions whose package stands (Miners, turret, wall where it walls).</summary>
        public readonly HashSet<int> PackagedExpansions = new HashSet<int>();
        /// <summary>v0.21 part 3 §5: the Builders its work needs (set by the timeline after every want is in; the Economy queues to it next think).</summary>
        public int BuilderTarget;
        /// <summary>v0.21 part 3 §5: the Staff goal's line for the panel.</summary>
        public string StaffText = "";
        /// <summary>
        /// v0.21 part 3 §6: Builders an Expand goal claimed (unit id → goal id), and each claiming goal's area (centre, radius).
        /// A claimed Builder takes no work outside its goal's area (<see cref="MayWork"/>).
        /// </summary>
        public readonly Dictionary<int, int> ClaimedBuilders = new Dictionary<int, int>();
        public readonly Dictionary<int, (float2 centre, float radius)> ClaimAreas = new Dictionary<int, (float2, float)>();
        /// <summary>
        /// v0.21.3 §6.4: regions a commander objective took (region → its objective id; 0 once that ended with the region
        /// held). The Builder executor keeps it; they count in <see cref="Claimed"/> and, once a Miner of its own stands there,
        /// in <see cref="HeldExpansions"/>, like the Economy manager's expansions.
        /// </summary>
        public readonly Dictionary<int, int> PlanRegions = new Dictionary<int, int>();
        /// <summary>v0.21 part 3 §6: Expand goals (id → where) whose Builders want an escort (the force commander sends one).</summary>
        public readonly Dictionary<int, float2> EscortWanted = new Dictionary<int, float2>();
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
        /// <summary>v0.21 part 2 §6: what the managers want built this think (cleared each think; the timeline picks from them).</summary>
        public readonly List<Want> Wants = new List<Want>(32);
        /// <summary>v0.21 part 2 §8.3: unit ids answering an alarm (the army leaves them alone).</summary>
        public readonly HashSet<int> Responding = new HashSet<int>();
        /// <summary>v0.21 §7.2: the regions it grows into forward bases (set by the Spending manager).</summary>
        public readonly List<int> ForwardRegions = new List<int>(4);
        /// <summary>v0.21 §7.1: money piles up past every other way to spend it: it fortifies (more Mines, wall layers).</summary>
        public bool Fortify;
        /// <summary>
        /// v0.21 §7.1: banked well past its needs (set by the Spending manager): its opening done, and <c>OverflowSeconds</c> of
        /// income and four times <c>BankHigh</c> in hand. The late rungs of the ladder (more expansions, forward bases,
        /// fortifying) wait for it: an early bank of a few thousand mustn't send its Builders across the map.
        /// </summary>
        public bool Overflowing;
        /// <summary>v0.21 §6.2: unit ids holding posts (the army leaves them alone).</summary>
        public readonly HashSet<int> Posted = new HashSet<int>();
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
        /// <summary>v0.21 part 3 §12: forces the ally manager asks the force commander for this think (help, a joint push).</summary>
        public readonly List<ForceAsk> ForceAsks = new List<ForceAsk>(2);
        /// <summary>v0.21.3: human allies' armies it sees heading for a known enemy base, as unposted pushes (ally → post; <see cref="SeenPush"/>).</summary>
        public readonly Dictionary<int, TeamPost> SeenPushes = new Dictionary<int, TeamPost>();
        /// <summary>The transient push of a human ally seen heading for an enemy base, or null (none, or not seen lately).</summary>
        public TeamPost SeenPush(int ally, double now) =>
            SeenPushes.TryGetValue(ally, out TeamPost p) && p.Time <= now + 1.0 && now - p.Time <= TeamBoard.Expiry ? p : null;
        /// <summary>v0.21 part 3 §12: set by the ally manager: whether an ally task is still live, and whether a joint push may go now.</summary>
        public System.Func<ForceGroup, bool> AllyLive, AllyReady;
        public bool AllyTaskLive(ForceGroup f) => AllyLive != null && AllyLive(f);
        public bool AllyGo(ForceGroup f) => AllyReady == null || AllyReady(f);
        /// <summary>v0.21 part 3 §7: unit ids in a force the force commander runs (escort, clear, pincer, ally help, joint push; every other manager leaves them alone).</summary>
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
            BuildRequests.Clear();
            UnitRequests.Clear();
            Wants.Clear();

            HasHq = false;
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
                        // Queued units are upkeep it has already chosen (they are charged as they spawn).
                        UnitConfig queued = UnitOf(b.Producing);
                        if (queued != null) upkeep += queued.RunningCost * b.Queued;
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

            Placement.Refresh(view);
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

        /// <summary>Asks the Builder manager for a building near a tile (it searches, pays and places it this think or a later one).</summary>
        public void RequestBuilding(BuildingType type, int2 near, float radius, float priority, int key, int gap = 0, bool save = false, int lane = -1) =>
            BuildRequests.Add(new BuildRequest { Type = type, Near = near, Radius = radius, Priority = priority, Key = key, Gap = gap, Save = save, Lane = lane });

        /// <summary>
        /// v0.21 part 2 §6.1: something a manager wants built. The timeline scores it by the strategy and style, budgets money
        /// and Builders, and turns the best into requests (<see cref="RequestBuilding"/>) when they can start soon.
        /// <paramref name="need"/>: 0 to 1, how far below its target; <paramref name="urgency"/>: extra weight (a deficit, an alarm).
        /// </summary>
        public void Want(WantCategory category, BuildingType type, int2 near, float radius, float need, int key, int gap = 0, int lane = -1, float urgency = 0f, int goal = 0) =>
            Wants.Add(new Want { Category = category, Type = type, Near = near, Radius = radius, Need = need, Key = key, Gap = gap, Lane = lane, Urgency = urgency, GoalId = goal });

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
