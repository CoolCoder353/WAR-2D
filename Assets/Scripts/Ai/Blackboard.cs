using System.Collections.Generic;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Events with the AI clock time they arrived, actionable only after the reaction delay (spec §5.2: Easy reacts late,
    /// Hard quickly) and forgotten after the memory window.
    /// </summary>
    public sealed class ReactionQueue<T> where T : struct
    {
        private struct Item
        {
            public T Value;
            public double At;
        }

        private readonly List<Item> items = new List<Item>();

        public ReactionQueue(float delaySeconds, float memorySeconds)
        {
            Delay = delaySeconds;
            Memory = memorySeconds;
        }

        /// <summary>Seconds before an event may be acted on.</summary>
        public float Delay { get; }

        /// <summary>Seconds an event is kept.</summary>
        public float Memory { get; }

        /// <summary>Events held (actionable or not).</summary>
        public int Count => items.Count;

        /// <summary>Records an event that arrived at <paramref name="at"/>.</summary>
        public void Add(in T value, double at) => items.Add(new Item { Value = value, At = at });

        /// <summary>Fills <paramref name="into"/> with the events old enough to act on; returns how many.</summary>
        public int Ready(double now, List<T> into)
        {
            into.Clear();
            foreach (Item item in items) if (now - item.At >= Delay) into.Add(item.Value);
            return into.Count;
        }

        /// <summary>True when any event may be acted on.</summary>
        public bool AnyReady(double now)
        {
            foreach (Item item in items) if (now - item.At >= Delay) return true;
            return false;
        }

        /// <summary>Forgets events older than the memory window.</summary>
        public void Expire(double now)
        {
            for (int i = items.Count - 1; i >= 0; i--) if (now - items[i].At > Memory) items.RemoveAt(i);
        }

        public void Clear() => items.Clear();
    }

    /// <summary>The last sighting of one enemy's army: how many units, of which types, where and when.</summary>
    public struct ArmySighting
    {
        public int OwnerId;
        public int Count;
        public float2 Centre;
        public double Time;
        /// <summary>Units seen by <see cref="UnitType"/> value (index), at that sighting.</summary>
        public int[] ByType;
    }

    /// <summary>An enemy base the AI knows of: the enemy's HQ when it has seen one (else its first building seen), maybe only as a ghost.</summary>
    public struct EnemyBase
    {
        public int OwnerId;
        public int2 Anchor;
        public bool IsHq;
        /// <summary>Only known as a last-seen ghost (it may be gone).</summary>
        public bool Ghost;
        public double LastSeen;
    }

    /// <summary>Enemy units seen near one of the AI's own buildings.</summary>
    public struct Threat
    {
        public int BuildingId;
        public int2 Near;
        public float2 Position;
        public int Count;
        /// <summary>When it was first seen (it is actionable once the reaction delay passed) and last seen.</summary>
        public double FirstSeen, LastSeen;
    }

    /// <summary>What a plan is for.</summary>
    public enum AiPlanKind : byte
    {
        Opening,
        Expand,
        Defend,
        Attack,
        Scout,
        Retreat,
    }

    /// <summary>Something the AI is in the middle of doing (managers start and finish them).</summary>
    public sealed class AiPlan
    {
        public AiPlanKind Kind;
        public int2 Target;
        public int TargetOwner;
        public double Started;
        public readonly List<int> Units = new List<int>();
    }

    /// <summary>
    /// The AI's memory between thinks (spec §5.3), learned only from its <see cref="TeamView"/>: known enemy bases (from
    /// buildings and ghosts), the last-seen army size and mix per enemy, threats near its own buildings, alerts and newly
    /// seen armies behind the reaction delay, and its active plans.
    /// </summary>
    public sealed class Blackboard
    {
        private readonly float threatRadius, armyMemory;
        private readonly int typeCount = System.Enum.GetValues(typeof(UnitType)).Length + 1;
        private readonly Dictionary<int, int> seenNow = new Dictionary<int, int>();
        private readonly HashSet<int> seenLastThink = new HashSet<int>();
        private readonly List<int> scratch = new List<int>();

        /// <param name="armyMemorySeconds">How long a last-seen army is remembered (its difficulty's share of <c>ArmyMemorySeconds</c>); 0: the brain config's.</param>
        public Blackboard(int owner, float reactionSeconds, global::Config.AiBrainConfig brain, float armyMemorySeconds = 0f)
        {
            Owner = owner;
            ReactionSeconds = reactionSeconds;
            threatRadius = brain.ThreatRadius;
            armyMemory = armyMemorySeconds > 0f ? armyMemorySeconds : brain.ArmyMemorySeconds;
            Alerts = new ReactionQueue<AiAlert>(reactionSeconds, brain.EventMemorySeconds);
            NewArmies = new ReactionQueue<ArmySighting>(reactionSeconds, brain.EventMemorySeconds);
            EventMemorySeconds = brain.EventMemorySeconds;
        }

        public int Owner { get; }

        /// <summary>Seconds before an event may be acted on (its difficulty's <c>ReactionSeconds</c>).</summary>
        public float ReactionSeconds { get; }

        public float EventMemorySeconds { get; }

        /// <summary>The AI clock at the last think.</summary>
        public double Now { get; private set; }

        /// <summary>The view of the last think.</summary>
        public TeamView View { get; private set; }

        /// <summary>Alerts its owner was sent, actionable after the reaction delay.</summary>
        public readonly ReactionQueue<AiAlert> Alerts;

        /// <summary>An enemy's army coming into sight (not seen at the previous think), actionable after the reaction delay.</summary>
        public readonly ReactionQueue<ArmySighting> NewArmies;

        /// <summary>Enemy buildings it knows of (seen now or ghosts), by building id.</summary>
        public readonly Dictionary<int, AiBuilding> EnemyBuildings = new Dictionary<int, AiBuilding>();

        /// <summary>Known enemy bases, by enemy owner.</summary>
        public readonly Dictionary<int, EnemyBase> EnemyBases = new Dictionary<int, EnemyBase>();

        /// <summary>Last-seen army per enemy owner (forgotten after <c>ArmyMemorySeconds</c>).</summary>
        public readonly Dictionary<int, ArmySighting> Armies = new Dictionary<int, ArmySighting>();

        /// <summary>
        /// Where it last saw each enemy's HQ (a building or ghost it saw), kept while the view no longer shows it (a Jammer
        /// can hide a base it has seen): forgotten when its units stand by that spot and see no HQ there, or the owner is
        /// no longer an enemy.
        /// </summary>
        public readonly Dictionary<int, int2> KnownHqs = new Dictionary<int, int2>();

        /// <summary>Threats near its own buildings, by building id.</summary>
        public readonly Dictionary<int, Threat> Threats = new Dictionary<int, Threat>();

        /// <summary>v0.21 §5: the lanes into its bases and how much it expects (and has seen) attacks come through each.</summary>
        public readonly ThreatAxes Axes = new ThreatAxes();

        /// <summary>Its active plans.</summary>
        public readonly List<AiPlan> Plans = new List<AiPlan>();

        private readonly HashSet<int> everSeen = new HashSet<int>();

        /// <summary>v0.21.3 §7: the ids of every enemy building and unit it has ever recorded (tests: beliefs hold nothing else).</summary>
        public IReadOnlyCollection<int> EverSeenIds() => everSeen;

        // ---- AI overhaul §4: what it learns ----

        /// <summary>
        /// The kill ledger (AI overhaul §4.1): the worth of enemy units and buildings it saw die (vanish from a cell it
        /// still sees), and of its own it lost, since the match started.
        /// </summary>
        public float EnemyLost { get; private set; }
        public float OwnLost { get; private set; }

        /// <summary>Its picture of each enemy (AI overhaul §4.2), by owner.</summary>
        public readonly Dictionary<int, EnemyModel> Models = new Dictionary<int, EnemyModel>();

        /// <summary>The AI clock when it last met a threat at its base (the home guard's clock), or -infinity.</summary>
        public double LastBaseThreat = double.NegativeInfinity;

        /// <summary>The model of an enemy (made on first use).</summary>
        public EnemyModel Model(int owner)
        {
            if (!Models.TryGetValue(owner, out EnemyModel m)) Models[owner] = m = new EnemyModel(owner, typeCount, buildingTypeCount);
            return m;
        }

        private readonly int buildingTypeCount = System.Enum.GetValues(typeof(BuildingType)).Length + 1;
        private Dictionary<int, (UnitType Type, float2 At)> lastEnemyUnits = new Dictionary<int, (UnitType, float2)>(), enemyUnitsNow = new Dictionary<int, (UnitType, float2)>();
        private Dictionary<int, (BuildingType Type, int2 At)> lastEnemyBuildings = new Dictionary<int, (BuildingType, int2)>(), enemyBuildingsNow = new Dictionary<int, (BuildingType, int2)>();
        private Dictionary<int, UnitType> lastOwnUnits = new Dictionary<int, UnitType>(), ownUnitsNow = new Dictionary<int, UnitType>();
        private Dictionary<int, BuildingType> lastOwnBuildings = new Dictionary<int, BuildingType>(), ownBuildingsNow = new Dictionary<int, BuildingType>();
        private readonly HashSet<int> buildingIdsNow = new HashSet<int>();
        private double lastModelUpdate = double.NaN;

        /// <summary>
        /// Learns this think's kills and losses and updates the enemy models (AI overhaul §4.1, §4.2). Call once per think
        /// after <see cref="Observe"/>, with the seconds of play so far.
        /// </summary>
        public void UpdateModels(TeamView view, double playing, global::Config.AiPolicyConfig policy, global::Config.GameConfigData game)
        {
            // ---- the kill ledger: what vanished since the last think (and, in the same pass, the army near a place) ----
            enemyUnitsNow.Clear();
            nearNow.Clear();
            foreach (AiUnit u in view.OtherUnits)
            {
                if (!view.IsEnemy(u.OwnerId)) continue;
                enemyUnitsNow[u.Id] = (u.Type, u.Position);
                if (u.Type != UnitType.Builder) AddNear(game, u);
            }
            KeepEnemyNear(view);
            // A unit that vanished counts as dead only when everywhere it could have walked since is in sight (else it left).
            float since = double.IsNaN(lastModelUpdate) ? 0f : (float)System.Math.Max(0.0, Now - lastModelUpdate);
            foreach (KeyValuePair<int, (UnitType Type, float2 At)> e in lastEnemyUnits)
            {
                if (enemyUnitsNow.ContainsKey(e.Key)) continue;
                float speed = game.Units.TryGetValue(e.Value.Type, out global::Config.UnitConfig uc) ? uc.MoveSpeed : 0f;
                if (SeenAround(view, e.Value.At, speed * since + 1f)) EnemyLost += UnitCost(game, e.Value.Type);
            }
            buildingIdsNow.Clear();
            enemyBuildingsNow.Clear();
            ownBuildingsNow.Clear();
            foreach (AiBuilding b in view.Buildings)
            {
                buildingIdsNow.Add(b.Id);
                if (b.OwnerId == Owner) { if (!b.Ghost && b.Progress >= 100) ownBuildingsNow[b.Id] = b.Type; }
                else if (!b.Ghost && view.IsEnemy(b.OwnerId)) enemyBuildingsNow[b.Id] = (b.Type, b.Anchor);
            }
            foreach (KeyValuePair<int, (BuildingType Type, int2 At)> e in lastEnemyBuildings)
                if (!buildingIdsNow.Contains(e.Key) && view.FogAt((float2)e.Value.At + 0.5f) == 2) EnemyLost += BuildingCost(game, e.Value.Type);
            ownUnitsNow.Clear();
            foreach (AiUnit u in view.OwnUnits) ownUnitsNow[u.Id] = u.Type;
            foreach (KeyValuePair<int, UnitType> e in lastOwnUnits) if (!ownUnitsNow.ContainsKey(e.Key)) OwnLost += UnitCost(game, e.Value);
            foreach (KeyValuePair<int, BuildingType> e in lastOwnBuildings) if (!ownBuildingsNow.ContainsKey(e.Key)) OwnLost += BuildingCost(game, e.Value);
            (lastEnemyUnits, enemyUnitsNow) = (enemyUnitsNow, lastEnemyUnits);
            (lastEnemyBuildings, enemyBuildingsNow) = (enemyBuildingsNow, lastEnemyBuildings);
            (lastOwnUnits, ownUnitsNow) = (ownUnitsNow, lastOwnUnits);
            (lastOwnBuildings, ownBuildingsNow) = (ownBuildingsNow, lastOwnBuildings);

            // ---- the enemy models ----
            bool inPlay = view.State == GameState.Playing;
            float decay = double.IsNaN(lastModelUpdate) ? 1f : (float)System.Math.Pow(0.5, System.Math.Max(0.0, Now - lastModelUpdate) / System.Math.Max(1f, policy.ModelHalfLife));
            lastModelUpdate = Now;
            foreach (EnemyModel m in Models.Values)
            {
                for (int t = 0; t < m.Peak.Length; t++) m.Peak[t] *= decay;
                System.Array.Clear(m.SeenNow, 0, m.SeenNow.Length);
                System.Array.Clear(m.Buildings, 0, m.Buildings.Length);
            }
            foreach (AiUnit u in view.OtherUnits)
            {
                if (!view.IsEnemy(u.OwnerId)) continue;
                EnemyModel m = Model(u.OwnerId);
                int t = (int)u.Type;
                if ((uint)t < (uint)m.SeenNow.Length) m.SeenNow[t]++;
                if (u.Type != UnitType.Builder && double.IsNaN(m.FirstCombatSeen) && inPlay) m.FirstCombatSeen = playing;
            }
            foreach (EnemyModel m in Models.Values)
            {
                int combat = 0;
                for (int t = 0; t < m.Peak.Length; t++)
                {
                    if (m.SeenNow[t] > m.Peak[t]) m.Peak[t] = m.SeenNow[t];
                    if ((UnitType)t != UnitType.Builder) combat += m.SeenNow[t];
                }
                if (inPlay && playing < policy.RushSeconds && combat > m.EarlyArmy) m.EarlyArmy = combat;
            }
            foreach (AiBuilding b in EnemyBuildings.Values)
            {
                EnemyModel m = Model(b.OwnerId);
                int t = (int)b.Type;
                if ((uint)t >= (uint)m.Buildings.Length) continue;
                m.Buildings[t]++;
                if (double.IsNaN(m.FirstBuildingSeen[t]) && inPlay) m.FirstBuildingSeen[t] = playing;
                if (double.IsNaN(m.FirstExpansionSeen) && inPlay && AtExpansion(view, b.Anchor)) m.FirstExpansionSeen = playing;
            }
            foreach (KeyValuePair<int, AiWall> w in view.Walls)
                if (w.Value.OwnerId != Owner && view.IsEnemy(w.Value.OwnerId)) Model(w.Value.OwnerId).Walls = true;
            foreach (EnemyModel m in Models.Values) m.UpdateGuess(policy);
        }

        /// <summary>True when a point and the four points <paramref name="reach"/> away from it are all in sight now.</summary>
        private static bool SeenAround(TeamView view, float2 at, float reach) =>
            view.FogAt(at) == 2 && view.FogAt(at + new float2(reach, 0f)) == 2 && view.FogAt(at - new float2(reach, 0f)) == 2
            && view.FogAt(at + new float2(0f, reach)) == 2 && view.FogAt(at - new float2(0f, reach)) == 2;

        private static bool AtExpansion(TeamView view, int2 at)
        {
            foreach (AiRegion r in view.Regions)
                if (r.Expandable && math.distancesq((float2)r.Centre, (float2)at) <= (r.Radius + 4f) * (r.Radius + 4f)) return true;
            return false;
        }

        private static float UnitCost(global::Config.GameConfigData game, UnitType t) => game.Units.TryGetValue(t, out global::Config.UnitConfig c) ? c.UpfrontCost : 0f;
        private static float BuildingCost(global::Config.GameConfigData game, BuildingType t) => game.Buildings.TryGetValue(t, out global::Config.BuildingConfig c) ? c.UpfrontCost : 0f;

        /// <summary>True when the threat has been known long enough to act on.</summary>
        public bool IsActionable(in Threat threat) => Now - threat.FirstSeen >= ReactionSeconds;

        /// <summary>Learns this think's view.</summary>
        public void Observe(TeamView view)
        {
            View = view;
            Now = view.Time;
            foreach (AiAlert alert in view.Alerts) Alerts.Add(alert, alert.Time);
            Alerts.Expire(Now);
            NewArmies.Expire(Now);
            ObserveArmies(view);
            ObserveBuildings(view);
            ObserveThreats(view);
            ObserveWatched(view);
            ObserveSites(view);
        }

        private sealed class Watched { public double Seen = double.NegativeInfinity, Touched; }

        private readonly Dictionary<int2, Watched> watched = new Dictionary<int2, Watched>();
        private readonly List<int2> watchKeys = new List<int2>();

        /// <summary>Tiles around a watched point whose fog cell counts as seeing it.</summary>
        private const float WatchReach = 3f;

        /// <summary>Seconds after its last <see cref="Watch"/> or <see cref="LastSeenAt"/> a watch is dropped.</summary>
        public const double WatchExpirySeconds = 120.0;

        /// <summary>
        /// v0.21.3 §4.3: starts (or keeps) watching a tile: from now on each think records the newest time one of five fog
        /// cells around it (the tile and 3 tiles to each side) was visible. A Know method calls it when it builds its plan,
        /// so a sighting made before its last step is first evaluated is not lost. A watch expires
        /// <see cref="WatchExpirySeconds"/> after it was last touched.
        /// </summary>
        /// <param name="at">The tile.</param>
        public void Watch(int2 at)
        {
            if (!watched.TryGetValue(at, out Watched w))
            {
                w = new Watched();
                watched[at] = w;
                if (View != null && VisibleAround(View, at)) w.Seen = Now;
            }
            w.Touched = Now;
        }

        /// <summary>
        /// The newest time the fog around a tile was visible since it was watched (negative infinity: never; a tile not yet
        /// watched is watched from this call on). A Know objective's done test.
        /// </summary>
        /// <param name="at">The tile.</param>
        public double LastSeenAt(int2 at)
        {
            Watch(at);
            return watched[at].Seen;
        }

        private void ObserveWatched(TeamView view)
        {
            if (watched.Count == 0) return;
            watchKeys.Clear();
            foreach (int2 k in watched.Keys) watchKeys.Add(k);
            foreach (int2 k in watchKeys)
            {
                Watched w = watched[k];
                if (Now - w.Touched > WatchExpirySeconds) { watched.Remove(k); continue; }
                if (VisibleAround(view, k)) w.Seen = Now;
            }
        }

        // ---- v0.21.3 stall fix 3 (F5): the enemy army seen near a place ----

        /// <summary>Tiles a side of the cells the enemy army seen near a place is kept by.</summary>
        private const float NearCell = 16f;
        private readonly Dictionary<(int Owner, long Cell), (float Strength, double Time)> enemyNear = new Dictionary<(int, long), (float, double)>();
        private readonly Dictionary<(int Owner, long Cell), float> nearNow = new Dictionary<(int, long), float>();
        private readonly List<(int Owner, long Cell)> nearScratch = new List<(int, long)>();
        private readonly Dictionary<long, bool> cellSeenNow = new Dictionary<long, bool>();
        /// <summary>A fighting unit's worth by type (the config's, read once; <see cref="StrengthEstimate.Value"/>).</summary>
        private float[] unitWorth;

        private static long NearKey(float2 p)
        {
            int2 c = (int2)math.floor(p / NearCell);
            return ((long)c.x << 32) | (uint)c.y;
        }

        private static float2 NearCentre(long key) => (new float2((int)(key >> 32), (int)(uint)key) + 0.5f) * NearCell;

        /// <summary>
        /// Stall fix 3 (F5): adds an enemy fighting unit seen now to its owner's sum in its cell of <see cref="NearCell"/>
        /// tiles, by strength (<see cref="StrengthEstimate"/>: worth by health share, its type's worth read once).
        /// Review minor 2: in the kill ledger's pass over the units it sees, not a second pass with a config lookup per unit.
        /// </summary>
        private void AddNear(global::Config.GameConfigData game, in AiUnit u)
        {
            if (unitWorth == null)
            {
                unitWorth = new float[typeCount];
                for (int t = 0; t < unitWorth.Length; t++) unitWorth[t] = StrengthEstimate.Value(game, (UnitType)t);
            }
            int type = (int)u.Type;
            float worth = (uint)type < (uint)unitWorth.Length ? unitWorth[type] : StrengthEstimate.Value(game, u.Type);
            float share = u.MaxHealth > 0f ? math.saturate(u.Health / u.MaxHealth) : 1f;
            var k = (u.OwnerId, NearKey(u.Position));
            nearNow.TryGetValue(k, out float v);
            nearNow[k] = v + worth * share;
        }

        /// <summary>
        /// Stall fix 3 (F5): the enemy fighting units it sees now, summed by strength per owner and cell of
        /// <see cref="NearCell"/> tiles (<see cref="AddNear"/>); a cell keeps an owner's last sum until
        /// <see cref="EventMemorySeconds"/> pass or the whole cell is seen with none of theirs there (review minor 4: its centre
        /// in sight is not enough, the army may stand in the part not seen). The army sighting keeps one centre per enemy, so an
        /// army spread between home and its expansions was nowhere near a strike's target.
        /// </summary>
        private void KeepEnemyNear(TeamView view)
        {
            foreach (KeyValuePair<(int Owner, long Cell), float> e in nearNow) enemyNear[e.Key] = (e.Value, Now);
            nearScratch.Clear();
            cellSeenNow.Clear();
            foreach (KeyValuePair<(int Owner, long Cell), (float Strength, double Time)> e in enemyNear)
            {
                if (nearNow.ContainsKey(e.Key)) continue;
                if (Now - e.Value.Time > EventMemorySeconds) { nearScratch.Add(e.Key); continue; }
                long cell = e.Key.Cell;
                if (!cellSeenNow.TryGetValue(cell, out bool seen)) cellSeenNow[cell] = seen = CellSeen(view, cell);
                if (seen) nearScratch.Add(e.Key);
            }
            foreach ((int, long) k in nearScratch) enemyNear.Remove(k);
        }

        /// <summary>True when every fog cell of a <see cref="NearCell"/>-tile cell (on the map) is in sight now; its centre first.</summary>
        private static bool CellSeen(TeamView view, long cell)
        {
            float2 c = NearCentre(cell);
            if (view.FogAt(c) != 2) return false;
            float f = view.FogCellSize;
            if (f <= 0f) return true;
            float2 lo = c - NearCell * 0.5f;
            for (float y = lo.y + f * 0.5f; y < lo.y + NearCell; y += f)
                for (float x = lo.x + f * 0.5f; x < lo.x + NearCell; x += f)
                {
                    if (x < 0f || y < 0f || x >= view.Width || y >= view.Height) continue;
                    if (view.FogAt(new float2(x, y)) != 2) return false;
                }
            return true;
        }

        /// <summary>
        /// Stall fix 3 (F5): the strength of the enemy fighting units it saw within <paramref name="radius"/> of
        /// <paramref name="at"/> in the last <paramref name="memory"/> seconds (by cells of <see cref="NearCell"/> tiles, each as
        /// last seen): <paramref name="owner"/>'s only (review minor 3: in a free-for-all a third player's army passing by is
        /// not the target's defence), every enemy's with 0.
        /// </summary>
        public float EnemySeenNear(float2 at, float radius, double memory, int owner = 0)
        {
            float reach = radius + NearCell * 0.71f, sum = 0f;
            foreach (KeyValuePair<(int Owner, long Cell), (float Strength, double Time)> e in enemyNear)
                if ((owner == 0 || e.Key.Owner == owner) && Now - e.Value.Time <= memory && math.distancesq(NearCentre(e.Key.Cell), at) <= reach * reach) sum += e.Value.Strength;
            return sum;
        }

        // ---- v0.21.3 stall fix 3 (F2): a start site is seen when its whole clearing is ----

        /// <summary>Per start site (<see cref="TeamView.HqSites"/>), the newest time its whole clearing was in sight (negative infinity: never).</summary>
        private double[] siteSeen = System.Array.Empty<double>();

        /// <summary>
        /// Stall fix 3 (F2): true when every fog cell within a start clearing of <paramref name="centre"/>
        /// (<see cref="TeamView.HqClearRadius"/> + 1 tiles, where an HQ's footprint must stand) is in sight now. A site's centre
        /// in sight is not enough: a Scout sees 21 tiles, and an HQ may stand 12 tiles beyond the centre on the far side.
        /// </summary>
        public static bool ClearingSeen(TeamView view, int2 centre)
        {
            if (view == null || view.FogCellSize <= 0) return false;
            float2 c = (float2)centre + 0.5f;
            if (view.FogAt(c) != 2) return false;
            float r = view.HqClearRadius + 1f, cell = view.FogCellSize;
            int2 lo = (int2)math.floor((c - r) / cell), hi = (int2)math.floor((c + r) / cell);
            for (int y = lo.y; y <= hi.y; y++)
                for (int x = lo.x; x <= hi.x; x++)
                {
                    float2 at = (new float2(x, y) + 0.5f) * cell;
                    if (at.x < 0f || at.y < 0f || at.x >= view.Width || at.y >= view.Height) continue;
                    if (math.distancesq(at, c) > r * r) continue;
                    if (view.FogAt(at) != 2) return false;
                }
            return true;
        }

        /// <summary>Records, per start site, when its whole clearing is in sight (<see cref="ClearingSeen"/>).</summary>
        private void ObserveSites(TeamView view)
        {
            int2[] sites = view.HqSites;
            if (sites == null) return;
            if (siteSeen.Length != sites.Length)
            {
                siteSeen = new double[sites.Length];
                for (int i = 0; i < siteSeen.Length; i++) siteSeen[i] = double.NegativeInfinity;
            }
            for (int i = 0; i < sites.Length; i++)
                if (ClearingSeen(view, sites[i])) siteSeen[i] = Now;
        }

        /// <summary>Stall fix 3 (F1, F2): when start site <paramref name="index"/>'s whole clearing was last in sight (negative infinity: never).</summary>
        public double SiteSeenAt(int index) => index >= 0 && index < siteSeen.Length ? siteSeen[index] : double.NegativeInfinity;

        /// <summary>When the start site at <paramref name="site"/> had its whole clearing in sight last (negative infinity: never, or not a site).</summary>
        public double SiteSeenAt(int2 site)
        {
            int2[] sites = View?.HqSites;
            if (sites != null) for (int i = 0; i < sites.Length; i++) if (sites[i].Equals(site)) return SiteSeenAt(i);
            return double.NegativeInfinity;
        }

        /// <summary>
        /// Stall fix 3 (F2): the newest time the whole clearing of the start site at a tile was in sight
        /// (<see cref="SiteSeenAt(int2)"/>; negative infinity: never, or not a start site); a Know of a guessed start site,
        /// whose tile is the site's, is done by this. It keeps the tile watched, as <see cref="LastSeenAt"/>. Review minor 1:
        /// the site's record only; before, every watched tile in sight also tested its clearing at every think.
        /// </summary>
        public double ClearSeenAt(int2 at)
        {
            Watch(at);
            return SiteSeenAt(at);
        }

        private static bool VisibleAround(TeamView view, int2 at)
        {
            float2 p = (float2)at + 0.5f;
            return view.FogAt(p) == 2 || view.FogAt(p + new float2(WatchReach, 0f)) == 2 || view.FogAt(p - new float2(WatchReach, 0f)) == 2
                || view.FogAt(p + new float2(0f, WatchReach)) == 2 || view.FogAt(p - new float2(0f, WatchReach)) == 2;
        }

        private void ObserveArmies(TeamView view)
        {
            seenNow.Clear();
            foreach (AiUnit unit in view.OtherUnits)
                if (view.IsEnemy(unit.OwnerId)) { seenNow.TryGetValue(unit.OwnerId, out int n); seenNow[unit.OwnerId] = n + 1; everSeen.Add(unit.Id); }
            foreach (KeyValuePair<int, int> seen in seenNow)
            {
                int enemy = seen.Key;
                Armies.TryGetValue(enemy, out ArmySighting sighting);
                if (sighting.ByType == null) sighting.ByType = new int[typeCount];
                else System.Array.Clear(sighting.ByType, 0, sighting.ByType.Length);
                float2 sum = 0;
                foreach (AiUnit unit in view.OtherUnits)
                {
                    if (unit.OwnerId != enemy) continue;
                    sum += unit.Position;
                    int type = (int)unit.Type;
                    if ((uint)type < (uint)sighting.ByType.Length) sighting.ByType[type]++;
                }
                sighting.OwnerId = enemy;
                sighting.Count = seen.Value;
                sighting.Centre = sum / seen.Value;
                sighting.Time = Now;
                Armies[enemy] = sighting;
                if (!seenLastThink.Contains(enemy)) NewArmies.Add(sighting, Now);
            }
            seenLastThink.Clear();
            foreach (int enemy in seenNow.Keys) seenLastThink.Add(enemy);
            scratch.Clear();
            foreach (KeyValuePair<int, ArmySighting> army in Armies) if (Now - army.Value.Time > armyMemory) scratch.Add(army.Key);
            foreach (int enemy in scratch) Armies.Remove(enemy);
        }

        private void ObserveBuildings(TeamView view)
        {
            EnemyBuildings.Clear();
            EnemyBases.Clear();
            ForgetHqs(view);
            foreach (AiBuilding b in view.Buildings)
            {
                if (b.OwnerId == Owner || !view.IsEnemy(b.OwnerId)) continue;
                EnemyBuildings[b.Id] = b;
                everSeen.Add(b.Id);
                bool hq = b.Type == BuildingType.Base;
                if (hq) KnownHqs[b.OwnerId] = b.Anchor;
                if (EnemyBases.TryGetValue(b.OwnerId, out EnemyBase known) && (known.IsHq || !hq)) continue;
                EnemyBases[b.OwnerId] = new EnemyBase { OwnerId = b.OwnerId, Anchor = b.Anchor, IsHq = hq, Ghost = b.Ghost, LastSeen = Now };
            }
        }

        private readonly List<int> forget = new List<int>(4);

        /// <summary>Drops remembered HQs of owners no longer enemies, and those its own units stand by and see no HQ at.</summary>
        private void ForgetHqs(TeamView view)
        {
            if (KnownHqs.Count == 0) return;
            forget.Clear();
            foreach (KeyValuePair<int, int2> hq in KnownHqs)
            {
                if (!view.IsEnemy(hq.Key)) { forget.Add(hq.Key); continue; }
                float2 centre = Footprint.VisualCenter(hq.Value, Config.ConfigLoader.LoadConfig().GetBuilding(BuildingType.Base).Size); // the anchor is the HQ's middle tile, not its corner
                bool near = false;
                foreach (AiUnit u in view.OwnUnits) if (math.distancesq(u.Position, centre) < 9f) { near = true; break; }
                if (!near) continue;
                bool there = false;
                foreach (AiBuilding b in view.Buildings) if (b.OwnerId == hq.Key && b.Type == BuildingType.Base && b.Anchor.Equals(hq.Value)) { there = true; break; }
                if (!there) forget.Add(hq.Key);
            }
            foreach (int owner in forget) KnownHqs.Remove(owner);
        }

        // Enemy units seen now, bucketed by threat-radius cells (sorted by cell), so each own building looks only at
        // the 3x3 cells around it: a big army in sight never costs buildings x units per think.
        private long[] cellKeys = new long[64];
        private float2[] cellPositions = new float2[64];

        private long CellKey(float2 p)
        {
            int2 c = (int2)math.floor(p / math.max(1f, threatRadius));
            return ((long)c.x << 32) | (uint)c.y;
        }

        private void ObserveThreats(TeamView view)
        {
            float r2 = threatRadius * threatRadius;
            int n = 0;
            foreach (AiUnit unit in view.OtherUnits)
            {
                if (!view.IsEnemy(unit.OwnerId)) continue;
                if (n == cellKeys.Length)
                {
                    System.Array.Resize(ref cellKeys, n * 2);
                    System.Array.Resize(ref cellPositions, n * 2);
                }
                cellKeys[n] = CellKey(unit.Position);
                cellPositions[n] = unit.Position;
                n++;
            }
            if (n > 1) System.Array.Sort(cellKeys, cellPositions, 0, n);
            foreach (AiBuilding own in view.Buildings)
            {
                if (n == 0) break;
                if (own.OwnerId != Owner) continue;
                float2 at = own.Anchor;
                int count = 0;
                float2 sum = 0;
                int2 c = (int2)math.floor(at / math.max(1f, threatRadius));
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        long key = ((long)(c.x + dx) << 32) | (uint)(c.y + dy);
                        int i = System.Array.BinarySearch(cellKeys, 0, n, key);
                        if (i < 0) continue;
                        while (i > 0 && cellKeys[i - 1] == key) i--;
                        for (; i < n && cellKeys[i] == key; i++)
                        {
                            if (math.distancesq(cellPositions[i], at) > r2) continue;
                            count++;
                            sum += cellPositions[i];
                        }
                    }
                if (count == 0) continue;
                Threats.TryGetValue(own.Id, out Threat threat);
                if (threat.Count == 0) threat.FirstSeen = Now;
                threat.BuildingId = own.Id;
                threat.Near = own.Anchor;
                threat.Position = sum / count;
                threat.Count = count;
                threat.LastSeen = Now;
                Threats[own.Id] = threat;
            }
            scratch.Clear();
            foreach (KeyValuePair<int, Threat> threat in Threats) if (Now - threat.Value.LastSeen > EventMemorySeconds) scratch.Add(threat.Key);
            foreach (int id in scratch) Threats.Remove(id);
        }
    }
}
