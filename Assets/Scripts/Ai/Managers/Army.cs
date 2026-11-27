using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>What the army is doing.</summary>
    public enum ArmyMode : byte
    {
        /// <summary>At its gathering point, building up.</summary>
        Gather,
        /// <summary>Home units fight a threat near its base.</summary>
        Defend,
        /// <summary>Its main force attacks (an objective's Attack step).</summary>
        Attack,
        /// <summary>Its main force pulls back to the gathering point.</summary>
        Retreat,
    }

    /// <summary>
    /// Army (spec §5.3, plan Task 7, AI overhaul §3 and §4.1; v0.21.3 §6.4). It no longer chooses targets or starts
    /// attacks: it carries out the commander's <c>Attack</c> steps with the forces the force commander formed for them
    /// (<c>ArmyManager.Attack.cs</c>: staging, <c>StageMinShare</c>, <c>MarchSlack</c>, stragglers, breaches, sieges,
    /// regroups, retreats from a losing fight or a bleeding trade (<c>RetreatLossShare</c>), and unit control), and learns
    /// from them (caution, its attack memory, bad trades avoided). Its reflexes, every think: it keeps a gathering point in
    /// front of its HQ towards the enemy it knows, turned by its variation's angle (Turtle: at its chokepoint, holding it;
    /// a forward base with a producer when it has one), moved towards a trusted forecast's lane; its units in no force (the
    /// home guard) gather there; and a threat near its base (enemies seen by its buildings, or Under-attack alerts, both
    /// after the reaction delay) is met by them. Pulling the main force home for a threat is the Defend objective's Recall.
    /// Scouts and units in forces are left alone.
    /// </summary>
    public sealed partial class ArmyManager : IAiManager, IAiSections, IStepExecutor
    {
        private static readonly HashSet<int> NoUnits = new HashSet<int>();
        private static readonly List<int2> NoTiles = new List<int2>();
        private readonly HashSet<int> alive = new HashSet<int>();
        private readonly HashSet<int> holding = new HashSet<int>();
        private readonly List<int> ids = new List<int>(256), back = new List<int>(32), stale = new List<int>(32);
        private readonly List<AiAlert> alerts = new List<AiAlert>(8);
        private readonly Dictionary<int, double> orderedAt = new Dictionary<int, double>();
        private double nextGather = double.NegativeInfinity;
        private bool hasThreat;

        /// <summary>What the army did (dev reads: the bench and <c>aistate</c>), newest last, at most 40 lines.</summary>
        public readonly List<string> Log = new List<string>(40);

        private void Note(AiContext ai, string what)
        {
            if (Log.Count >= 40) Log.RemoveAt(0);
            Log.Add($"{ai.State.PlayingSeconds / 60.0:F1}m {what}");
        }

        /// <summary>True once its main attack has gathered at its staging point and goes for the target.</summary>
        public bool Engaged => main != null && main.Engaged;

        /// <summary>What its army does now (its main force's attack or retreat, else its home guard's defence or gathering).</summary>
        public ArmyMode Mode { get; private set; }

        /// <summary>What its main attack goes for: a building's id (0 for a place), its owner and tile.</summary>
        public int TargetId => main?.TargetId ?? 0;
        public int TargetOwner => main?.TargetOwner ?? 0;
        public int2 Target => main?.Target ?? default;

        /// <summary>The unit ids of the force its main attack fights with (empty without one).</summary>
        public IReadOnlyCollection<int> Group => main != null ? main.Units : NoUnits;
        private bool forecastGather;
        /// <summary>v0.21 part 3 §11: how its attacks went, per target region and side (one match).</summary>
        public readonly AttackMemory Memory = new AttackMemory();
        /// <summary>v0.21 part 3 §11: attacks at a place and side that failed there before (dev reads: repeat failures).</summary>
        public int RepeatFailures { get; private set; }

        /// <summary>v0.21 part 3 §14: the panel's Attack memory section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            if (!ai.Difficulty.AttackMemory) into.Add("off (its foresight is below MemoryFrom)");
            Memory.Describe(into);
            into.Add($"caution {Caution:0.00}, repeat failures {RepeatFailures}, unit-control actions {ai.State.ControlActions}");
            return "Attack memory";
        }

        /// <summary>Where its main attack's front is (the force's units nearest the target), for allies' timing.</summary>
        public float2 FrontCentre(AiContext ai) => main != null && main.Units.Count > 0 ? main.FrontCentre(ai.View, ai.State, ai.Config.Play.ArmyRadius) : ai.State.Home;
        private int2 savedGather;
        /// <summary>v0.21 part 3 §7: combat units in no force (the home guard), as of its last think.</summary>
        public int GuardCount { get; private set; }

        /// <summary>Attacks it has started (Attack steps), and retreats it has made from them.</summary>
        public int Attacks { get; private set; }
        public int Retreats { get; private set; }

        /// <summary>Targets it gave up on, not reached in <c>MarchSeconds</c> or behind a breach that didn't open (dev reads).</summary>
        public int GiveUps { get; private set; }

        /// <summary>Breaches it has started (dev reads).</summary>
        public int BreachesStarted { get; private set; }

        /// <summary>The breach tiles its main attack plans to break (dev reads).</summary>
        internal IReadOnlyList<int2> Breach => main != null ? main.Breach : NoTiles;

        /// <summary>The breach its main attack is making, for <c>aistate</c> (dev reads), or empty.</summary>
        public string BreachStatus => main != null ? main.BreachStatus : "";

        // ---- AI overhaul §4.1: learning from its attacks ----
        /// <summary>Factor on the advantage it wants: up after bad trades, down after good ones (the Eliminate ambition reads its trades).</summary>
        public float Caution { get; private set; } = 1f;
        /// <summary>Bad trades in a row (dev reads).</summary>
        public int BadTradeStreak { get; private set; }
        /// <summary>The last attack's trade (enemy worth lost over its own), or NaN before one ended.</summary>
        public float LastTrade { get; private set; } = float.NaN;
        /// <summary>Each finished attack's trade, newest last (dev reads), at most 20.</summary>
        public readonly List<string> Trades = new List<string>(20);
        /// <summary>True while its main attack sieges turrets it out-ranges (short-range units held back).</summary>
        public bool Sieging => main != null && main.Sieging;

        /// <summary>Units let go from marches as stragglers (dev reads).</summary>
        public int Stragglers { get; private set; }

        /// <summary>Retreats because an attack lost <c>RetreatLossShare</c> of its worth at a bad trade (dev reads).</summary>
        public int BleedRetreats { get; private set; }

        // ---- the idle clock (part 3 §6.1, restored by stall 2, G1) ----

        /// <summary>
        /// Seconds its army has waited for a push since its last main attack started: while a Destroy base's main force hasn't
        /// formed (<see cref="DestroyBaseMethod.Waiting"/>), with at least <c>AttackArmySize</c> combat units, past its
        /// <c>FirstAttackSeconds</c> and <c>AttackIntervalSeconds</c> after its last main attack; twice as fast while money
        /// piles up and the army is twice that size. It lowers the advantage an attack wants (<see cref="IdleFactor"/>).
        /// </summary>
        public double Idle { get; private set; }

        /// <summary>Seconds the idle clock ran in all (the bench's <c>idleArmySeconds</c>).</summary>
        public double IdleArmySeconds { get; private set; }

        private double idleTickedAt = double.NaN, lastMainAttack = double.NegativeInfinity;

        /// <summary>What idling has taken off the advantage an attack wants: max(<c>IdleFloor</c>, 1 − idle / <c>IdlePatienceSeconds</c>).</summary>
        public float IdleFactor(AiContext ai) =>
            math.max(ai.Style.IdleFloor, 1f - (float)(Idle / math.max(1f, ai.Style.IdlePatienceSeconds)));

        /// <summary>A main attack (a Destroy base's Main force) started: the idle clock starts again.</summary>
        internal void MainAttackStarted(AiContext ai)
        {
            Idle = 0;
            lastMainAttack = ai.Now;
        }

        // ---- who destroys an enemy HQ (stall 2, G6) ----

        /// <summary>What its units near an enemy HQ were doing: a Destroy base's Main force, a raid (Raid, Post, Probe), a defence (Response, Guard, alarm responders), or a reflex (no force: the Army's own Defend and gathering).</summary>
        public static readonly string[] HqCategories = { "planned", "raid", "defend", "reflex" };

        /// <summary>Per enemy owner: its HQ it believes in, when its units were last near it, and their worth by <see cref="HqCategories"/>.</summary>
        private readonly Dictionary<int, (int hq, double time, float[] worth)> hqNear = new Dictionary<int, (int, double, float[])>();
        private readonly List<int> hqGone = new List<int>(2);

        /// <summary>
        /// Enemy HQs it saw fall (their owner out of the match), by what stood nearest them in worth the last time any of its
        /// units did, within <c>EventMemorySeconds</c> of the fall ("unknown" past that) (dev reads).
        /// </summary>
        public readonly Dictionary<string, int> HqKills = new Dictionary<string, int>();

        /// <summary>Per enemy owner whose HQ it saw fall: what destroyed it, as <see cref="HqKills"/> counts it (the bench reads it per loser).</summary>
        public readonly Dictionary<string, string> HqKilledBy = new Dictionary<string, string>();

        private double hqWatchedAt;
        private float hqMemory = float.PositiveInfinity;

        /// <summary>Per enemy owner whose HQ it believes in: what of its units stood by it the last time any did, within <c>EventMemorySeconds</c> (the bench reads it when the match ends at once).</summary>
        public Dictionary<string, string> HqNear()
        {
            var d = new Dictionary<string, string>();
            foreach (KeyValuePair<int, (int hq, double time, float[] worth)> e in hqNear) d[e.Key.ToString()] = Credit(e.Value, hqWatchedAt, hqMemory);
            return d;
        }

        /// <summary>Review M6: what a snapshot credits at <paramref name="now"/>: its dominant worth, or "unknown" once older than <paramref name="memory"/>.</summary>
        private static string Credit((int hq, double time, float[] worth) snapshot, double now, float memory) =>
            now - snapshot.time <= memory ? Dominant(snapshot.worth) : "unknown";

        private static string Dominant(float[] worth)
        {
            int best = -1;
            for (int k = 0; k < worth.Length; k++) if (worth[k] > 0f && (best < 0 || worth[k] > worth[best])) best = k;
            return best < 0 ? "unknown" : HqCategories[best];
        }

        /// <summary>
        /// Every think: for each enemy HQ it believes in, the worth of its own units within <see cref="HqWatchRadius"/> of it by
        /// what they were doing (kept while any stood there); an HQ it no longer believes in whose owner is out of the match (an HQ that
        /// falls takes its player out) is credited to the last such snapshot when that is within <c>EventMemorySeconds</c>,
        /// else "unknown"; a belief dropped with its owner still in (a Stale one expiring) is no kill (review M6).
        /// </summary>
        private void WatchHqs(AiContext ai, TeamView view, AiState state)
        {
            hqWatchedAt = ai.Now;
            hqMemory = ai.Board.EventMemorySeconds;
            hqGone.Clear();
            foreach (KeyValuePair<int, (int hq, double time, float[] worth)> e in hqNear)
                if (!ai.Beliefs.Knows(e.Value.hq)) hqGone.Add(e.Key);
            foreach (int owner in hqGone)
            {
                (int hq, double time, float[] worth) held = hqNear[owner];
                hqNear.Remove(owner);
                if (!Out(view, owner)) continue;
                string by = Credit(held, ai.Now, hqMemory);
                HqKills.TryGetValue(by, out int n);
                HqKills[by] = n + 1;
                HqKilledBy[owner.ToString()] = by;
                string shown = by;
                ai.Log.Add(ai.Now, AiLogKind.Order, "Army", owner, default, () => $"enemy {owner}'s HQ fell: {shown}");
            }
            ForceCommander forces = ai.Brain?.Manager<ForceCommander>();
            float radius = HqWatchRadius(ai), r2 = radius * radius;
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
            {
                if (b.Type != BuildingType.Base || !view.IsEnemy(b.OwnerId)) continue;
                float2 at = state.CentreOf(b);
                float[] worth = null;
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (math.distancesq(u.Position, at) > r2) continue;
                    worth ??= new float[HqCategories.Length];
                    worth[Category(state, forces, u.Id)] += math.max(1f, StrengthEstimate.Of(ai.Game, u));
                }
                if (worth != null) hqNear[b.OwnerId] = (b.Id, ai.Now, worth);
                else if (hqNear.TryGetValue(b.OwnerId, out var held) && held.hq != b.Id) hqNear.Remove(b.OwnerId);
            }
        }

        /// <summary>
        /// Review R2-4 (a dev readout): how far from an enemy HQ's centre its units count as standing by it: the longest weapon
        /// range of any unit type plus half the HQ's footprint, at least <c>ArmyRadius</c> (Artillery and Snipers kill an HQ
        /// from beyond <c>ArmyRadius</c>, and the fall was "unknown" then).
        /// </summary>
        public static float HqWatchRadius(AiContext ai)
        {
            float longest = 0f;
            foreach (UnitConfig u in ai.Game.Units.Values) longest = math.max(longest, u.Range);
            float half = ai.Game.Buildings.TryGetValue(BuildingType.Base, out BuildingConfig hq) ? math.max(hq.Width, hq.Height) * 0.5f : 0f;
            return math.max(ai.Config.Play.ArmyRadius, longest + half);
        }

        private static bool Out(TeamView view, int owner)
        {
            foreach (AiPlayer p in view.Players) if (p.OwnerId == owner) return p.Eliminated;
            return false;
        }

        private static int Category(AiState state, ForceCommander forces, int id)
        {
            ForceGroup f = forces?.Of(id);
            if (f != null)
                switch (f.Kind)
                {
                    case ForceKind.Main: return 0;
                    case ForceKind.Raid: case ForceKind.Post: case ForceKind.Probe: return 1;
                    default: return 2; // Response, Guard
                }
            return state.Responding.Contains(id) ? 2 : 3;
        }

        private void TickIdle(AiContext ai, AiState state)
        {
            double dt = double.IsNaN(idleTickedAt) ? 0.0 : ai.Now - idleTickedAt;
            idleTickedAt = ai.Now;
            if (!(dt > 0.0)) return;
            AiStyleConfig style = ai.Style;
            if (state.PlayingSeconds < style.FirstAttackSeconds || ai.Now - lastMainAttack < style.AttackIntervalSeconds) return;
            Objective waiting = DestroyBaseMethod.WaitingOne(ai);
            if (waiting == null) return;
            // Review M1: its free units (part 3's CountArmy, as the army wait counts them), not those in a force, an alarm or scouting.
            DestroyBaseMethod.Free(ai, waiting, out int size);
            if (size < math.max(1, style.AttackArmySize)) return;
            Idle += state.Banked && size >= 2 * style.AttackArmySize ? 2.0 * dt : dt;
            IdleArmySeconds += dt;
        }

        private static bool Busy(AiState state, int id) => state.Scouts.Contains(id) || state.Responding.Contains(id) || state.Tasked.Contains(id);

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) return;
            AiPlayConfig play = ai.Config.Play;
            if (ai.Now >= nextGather || !state.HasGatherPoint) { PlaceGatherPoint(ai, view, state); nextGather = ai.Now + play.ReplanSeconds; }
            // v0.21 part 3 §10: an attack forecast: the army waits on that lane, between home and where it comes in.
            if (state.ForecastUntil > ai.Now && main == null)
            {
                if (!forecastGather) { savedGather = state.GatherPoint; forecastGather = true; }
                state.GatherPoint = state.GroundNear(math.lerp(state.Home, state.ForecastSpot, 0.75f), 6);
            }
            else if (forecastGather) { state.GatherPoint = savedGather; forecastGather = false; }

            alive.Clear();
            foreach (int i in state.Combat) alive.Add(view.OwnUnits[i].Id);
            stale.Clear();
            foreach (int id in holding) if (!alive.Contains(id) || Busy(state, id)) stale.Add(id);
            foreach (int id in stale) holding.Remove(id);
            PruneRuns(ai);

            Defend(ai, view, state);
            if (!hasThreat) Gather(ai, view, state);
            TickIdle(ai, state);
            WatchHqs(ai, view, state);

            ForceGroup returning = null;
            ForceCommander forces = ai.Brain?.Manager<ForceCommander>();
            if (main == null && forces != null)
                foreach (ForceGroup f in forces.Groups)
                    if (f.Kind == ForceKind.Main && f.Stage == ForceStage.Return && f.Units.Count > 0) returning = f;
            Mode = main != null ? ArmyMode.Attack : returning != null ? ArmyMode.Retreat : hasThreat ? ArmyMode.Defend : ArmyMode.Gather;
            state.Attacking = main != null;
            state.SiegeWanted = ai.Difficulty.AttackMemory && main != null && Memory.TurretsStopped(state.RegionAt((float2)main.Target + 0.5f));
            int guard = 0;
            foreach (int i in state.Combat) if (!Busy(state, view.OwnUnits[i].Id)) guard++;
            GuardCount = guard;
            state.Defending = Mode == ArmyMode.Defend;
            state.InAttack.Clear();
            foreach (AttackRun r in runs.Values) foreach (int id in r.Units) state.InAttack.Add(id);
            state.AttackTarget = Target;
            if (orderedAt.Count > 64) orderedAt.Clear();
        }

        // ---- gathering ----

        private void PlaceGatherPoint(AiContext ai, TeamView view, AiState state)
        {
            AiPlayConfig play = ai.Config.Play;
            // v0.21 §5: it gathers towards the lane it expects attacks through.
            float2 enemy = BuilderManager.ThreatPoint(ai, view, state);
            float2 dir = math.normalizesafe(enemy - state.Home, new float2(1f, 0f));
            // Its variation turns the gathering point off the straight line to the enemy (AI overhaul §6.1).
            float angle = ai.Variation.GatherAngle;
            if (angle != 0f) dir = new float2(dir.x * math.cos(angle) - dir.y * math.sin(angle), dir.x * math.sin(angle) + dir.y * math.cos(angle));
            float2 point = ai.Style.HoldsChokes && state.DefenceSpots.Count > 0
                ? state.DefenceSpots[0] - state.DefenceDirs[0] * play.DefenceSpread * 0.5f
                : state.Home + dir * play.GatherDistance;
            // 2026-11-23: a forward base with a producer standing is where it gathers (its producers rally there, so its
            // units no longer walk home first); the one nearest the enemy, for a style that doesn't hold its chokes.
            if (!ai.Style.HoldsChokes)
            {
                float bestD = math.distancesq(state.Home, enemy);
                foreach (int r in state.ForwardRegions)
                {
                    if (r < 0 || r >= view.Regions.Length) continue;
                    float2 c = (float2)view.Regions[r].Centre + 0.5f;
                    float reach = view.Regions[r].Radius + 8f;
                    if (state.CountNear(BuildingType.Barracks, c, reach) + state.CountNear(BuildingType.HeavyFactory, c, reach) + state.CountNear(BuildingType.SiegeWorkshop, c, reach) == 0) continue;
                    float d = math.distancesq(c, enemy);
                    if (d < bestD) { bestD = d; point = c + math.normalizesafe(enemy - c, dir) * play.GatherDistance; }
                }
            }
            state.GatherPoint = state.GroundNear(point, (int)math.max(play.DefenceSpread, play.GatherDistance));
            state.HasGatherPoint = true;
        }

        /// <summary>Its units in no force, away from the gathering point with nothing to do, go there; Turtle holds it.</summary>
        private void Gather(AiContext ai, TeamView view, AiState state)
        {
            AiPlayConfig play = ai.Config.Play;
            float2 g = (float2)state.GatherPoint + 0.5f;
            float r2 = play.ArmyRadius * play.ArmyRadius;
            ids.Clear();
            back.Clear();
            foreach (int i in state.Combat)
            {
                AiUnit u = view.OwnUnits[i];
                if (Busy(state, u.Id) || u.HasOrder || u.Stance == 3) continue;
                if (math.distancesq(u.Position, g) > r2) ids.Add(u.Id);
                else if (ai.Style.HoldsChokes && !holding.Contains(u.Id)) back.Add(u.Id);
            }
            if (ids.Count > 0 && Due(ai, AiKeys.Army)) ai.Propose(AiPriority.Low, AiAction.OrderUnits(ids, OrderKind.Move, state.GatherPoint), AiKeys.Of(AiKeys.Army));
            if (back.Count > 0)
            {
                ai.Propose(AiPriority.Low, AiAction.OrderUnits(back, OrderKind.Hold, state.GatherPoint), AiKeys.Of(AiKeys.Hold));
                foreach (int id in back) holding.Add(id);
            }
        }

        /// <summary>Units let go from a march as stragglers (a force's or an attack's) go back to the gathering point and the home guard.</summary>
        internal void LetGo(AiContext ai, List<int> units, int key)
        {
            if (units.Count == 0) return;
            Stragglers += units.Count;
            Note(ai, $"let go {units.Count} stragglers");
            if (ai.State.HasGatherPoint) ai.Propose(AiPriority.Normal, AiAction.OrderUnits(units, OrderKind.Move, ai.State.GatherPoint), key);
        }

        // ---- targets ----

        /// <summary>
        /// A target's worth (AI overhaul §3.4): an HQ wins the game, a Miner adds the income it denies (v0.17: by the gem it
        /// faces, so a rich Miner is worth <c>RichGemMultiplier</c> times as much), the rest their cost.
        /// </summary>
        internal static float WorthOf(AiContext ai, TeamView view, AiBuilding b)
        {
            if (b.Type == BuildingType.Base) return ai.Policy.HqValue;
            float cost = ai.Game.Buildings.TryGetValue(b.Type, out BuildingConfig c) ? c.UpfrontCost : 0f;
            if (b.Type != BuildingType.Miner) return cost;
            TileType faced = view.TileAt(b.Anchor + MinerRules.FacingOffset(b.Rotation * 90f));
            return cost + ai.Policy.MinerIncomeValue * math.max(1f, MinerRules.RateOf(faced, ai.Game.Resources.RichGemMultiplier));
        }

        /// <summary>Maxed out (no upkeep room for another unit, money piling up): a player fights on with what they have.</summary>
        private static bool Maxed(AiContext ai, AiState state) =>
            ai.Difficulty.KeepsUpkeepPaid && state.Free >= ai.Config.Play.MaxedAttackResources && !state.MayAddUpkeep(state.UpkeepOf(UnitType.Tank));

        private static string Shown(float advantage) => float.IsPositiveInfinity(advantage) ? "inf" : advantage.ToString("F2");

        // ---- defending (a reflex: its home guard) ----

        /// <summary>
        /// A threat near its base it may act on (a threat its buildings saw, past the reaction delay, or an Under-attack
        /// alert past it): its units in no force near home or near the threat attack-move there.
        /// </summary>
        private void Defend(AiContext ai, TeamView view, AiState state)
        {
            AiPlayConfig play = ai.Config.Play;
            bool had = hasThreat;
            hasThreat = false;
            if (!FindThreat(ai, state, out float2 threat))
            {
                if (had) nextGather = ai.Now; // and back to the gathering point
                return;
            }
            // A threat at an expansion is met too: home units near their base or near the threat come (a threat it
            // ignored would hold the army in Defend for good).
            ids.Clear();
            float d2 = play.DefendRadius * play.DefendRadius;
            foreach (int i in state.Combat)
            {
                AiUnit u = view.OwnUnits[i];
                if (Busy(state, u.Id)) continue;
                if (math.distancesq(u.Position, state.Home) > d2 && math.distancesq(u.Position, threat) > d2) continue;
                // Only those not already on their way there (an order is a click: it isn't repeated for nothing).
                if (!u.HasOrder || math.distancesq(u.OrderGoal, threat) > play.ArmyRadius * play.ArmyRadius) ids.Add(u.Id);
            }
            hasThreat = true;
            if (math.distance(threat, state.Home) <= play.DefendRadius) ai.Board.LastBaseThreat = ai.Now;
            foreach (int id in ids) holding.Remove(id);
            if (ids.Count > 0 && Due(ai, AiKeys.Defend))
                ai.Propose(AiPriority.High + 5f, AiAction.OrderUnits(ids, OrderKind.AttackMove, (int2)math.floor(threat)), AiKeys.Of(AiKeys.Defend));
        }

        private bool FindThreat(AiContext ai, AiState state, out float2 at)
        {
            at = default;
            double newest = double.NegativeInfinity;
            Blackboard board = ai.Board;
            float recent = ai.Config.Play.OrderSeconds + board.ReactionSeconds;
            // The current threat nearest its HQ first (an HQ falls in seconds; an outpost can wait).
            float nearest = float.MaxValue;
            foreach (Threat t in board.Threats.Values)
            {
                if (!board.IsActionable(t) || board.Now - t.LastSeen > recent) continue;
                float d = math.distancesq(t.Position, state.Home);
                if (d < nearest) { nearest = d; newest = t.LastSeen; at = t.Position; }
            }
            if (newest > double.NegativeInfinity) return true;
            board.Alerts.Ready(board.Now, alerts);
            foreach (AiAlert a in alerts)
            {
                if (a.Kind != AlertKind.UnderAttack || board.Now - a.Time > board.ReactionSeconds + recent) continue;
                float d = math.distancesq((float2)a.Tile + 0.5f, state.Home);
                if (d < nearest) { nearest = d; newest = a.Time; at = (float2)a.Tile + 0.5f; }
            }
            return newest > double.NegativeInfinity;
        }

        // ---- helpers ----

        /// <summary>True when the reflex orders keyed <paramref name="key"/> may be given now (at most every <c>OrderSeconds</c>).</summary>
        private bool Due(AiContext ai, int key)
        {
            if (orderedAt.TryGetValue(key, out double at) && ai.Now - at < ai.Config.Play.OrderSeconds) return false;
            orderedAt[key] = ai.Now;
            return true;
        }
    }
}
