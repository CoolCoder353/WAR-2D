using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Builder (spec §5.3, plan Task 7). Adds its own wants once the opening is done: the style's producers (one new one
    /// at a time), a Radar (when the style or its scouting wants one), and defences at the spots it defends (<c>DefendsChokepoints</c>, the policy's:
    /// chokepoints on the lanes out of its start region towards known enemies, from the map's plan; others: its front,
    /// beside its base): Gun turrets, Jammers and bombs by style (Jammers and bombs scaled by <c>SpecialUse</c>), an
    /// extra turret against massed light units (Normal, Hard), and a wall line with a gap for its own army (styles that
    /// wall, at chokepoints). Then it serves every manager's building requests, highest priority first: claims the money
    /// (saving up for opening steps), runs the placement search (spread over thinks) and proposes the placement. It sends
    /// idle Builders to its blueprints and wall blueprints, and to repair damaged buildings out of danger.
    /// </summary>
    public sealed class BuilderManager : IAiManager, IAiSections
    {
        private readonly Dictionary<int, PlacementSearch> searches = new Dictionary<int, PlacementSearch>();
        private readonly Dictionary<int, double> failedUntil = new Dictionary<int, double>();
        private readonly Dictionary<int, double> assignedAt = new Dictionary<int, double>();
        private readonly HashSet<int> requestKeys = new HashSet<int>();
        private readonly List<int> stale = new List<int>();
        private readonly List<int> ids = new List<int>(8);
        private readonly List<int2> wallTiles = new List<int2>(64);
        private readonly List<int2> wallScratch = new List<int2>(64);
        /// <summary>v0.21 part 3 §13: the wall lines it wants this round and the ones it placed (key → its tiles), and when it last tried each.</summary>
        private readonly Dictionary<long, WallLine> wantedWalls = new Dictionary<long, WallLine>(), placedWalls = new Dictionary<long, WallLine>();
        private readonly Dictionary<long, double> wallTriedAt = new Dictionary<long, double>();
        private readonly List<long> wallKeys = new List<long>(8);
        private double nextWallCheck;
        /// <summary>Wall lines it wants, finished (every tile a wall), and tiles still missing, as of its last check; tiles it put back (dev reads).</summary>
        public int WallsWanted { get; private set; }
        public int WallsFinished { get; private set; }
        public int WallTilesMissing { get; private set; }
        /// <summary>Of the missing tiles: placed but not built yet, and blocked (not ground, or ground marked used).</summary>
        public int WallTilesUnbuilt { get; private set; }
        public int WallTilesBlocked { get; private set; }
        /// <summary>Lines wanted for over <see cref="OverdueSeconds"/> and still not finished (now); and the most seen at once.</summary>
        public int WallsOverdue { get; private set; }
        public int WallsOverduePeak { get; private set; }
        private const double OverdueSeconds = 180.0;
        private readonly Dictionary<long, double> wantedSince = new Dictionary<long, double>();
        public int RebuiltWalls { get; private set; }
        /// <summary>Wall tiles proposed again after a line's first placement (whatever happened to the first try).</summary>
        public int WallTilesRetried { get; private set; }
        /// <summary>Wall tiles placed earlier that were still bare, seen ground at the next check (refused by the server or the order dropped).</summary>
        public int WallTilesRefused { get; private set; }
        /// <summary>Missing wall tiles it couldn't see at the last check (the server refuses walls on unseen tiles).</summary>
        public int WallTilesUnseen { get; private set; }
        /// <summary>Builders sent to look at a wall line it couldn't see.</summary>
        public int WallLooks { get; private set; }
        /// <summary>Builders sent to a wall blueprint that had waited WallBuilderWaitSeconds, ahead of building blueprints.</summary>
        public int WallBuildersEarly { get; private set; }
        /// <summary>Started wall lines kept wanted at the last check only by WallGraceSeconds.</summary>
        public int WallsKeptByGrace { get; private set; }
        private readonly Dictionary<long, (WallLine line, double at)> lastWanted = new Dictionary<long, (WallLine, double)>();
        private readonly Dictionary<int, double> wallPlacedAt = new Dictionary<int, double>(), wallRestUntil = new Dictionary<int, double>(), wallBlueprintSince = new Dictionary<int, double>(), wallLookAt = new Dictionary<int, double>();
        private readonly Dictionary<int, int> wallFails = new Dictionary<int, int>();
        private readonly HashSet<int> everWall = new HashSet<int>();
        private readonly List<long> graceKeys = new List<long>();
        private System.Action<AiAction, bool> onWallOutcome;
        private int width;
        private double now;
        private readonly List<int2> outcomeLine = new List<int2>(32);
        /// <summary>Wall placements that waited too long for an action and were dropped (not refusals).</summary>
        public int WallOrdersDropped { get; private set; }
        /// <summary>Wall blueprints given up for a while: Builders sent WallSendLimit times and it never started.</summary>
        public int WallBlueprintsRested { get; private set; }
        private readonly Dictionary<int, int> wallSends = new Dictionary<int, int>();
        private readonly Dictionary<int, int> lookers = new Dictionary<int, int>(); // Builder id -> line key it looks for
        /// <summary>Builders held now for a look at a wall line.</summary>
        public int Lookers => lookers.Count;
        private readonly Dictionary<int, double> lookerSince = new Dictionary<int, double>();
        private readonly List<int> lookerScratch = new List<int>();
        private readonly Dictionary<int, double> unseenSince = new Dictionary<int, double>();
        private double earlyWindow;
        private int earlyInWindow;
        private const int WallSendLimit = 4;
        private const double LookHoldSeconds = 30.0;

        /// <summary>
        /// 2026-11-24: a wall placement that ran marks its tiles placed (a tile still bare, seen ground later was refused);
        /// one dropped by the budget is only counted (it never reached the server).
        /// </summary>
        private void OnWallOutcome(AiAction a, bool ran)
        {
            if (!ran) { WallOrdersDropped++; return; }
            outcomeLine.Clear();
            WallRules.Line(a.Tile, a.To, outcomeLine);
            foreach (int2 t in outcomeLine) wallPlacedAt[t.y * width + t.x] = now;
        }
        private const int WallFailsToRest = 3;
        private const double WallRestSeconds = 120.0;
        /// <summary>Unbuilt wall blueprints it removed from lines it no longer wants (dev reads).</summary>
        public int WallsRemoved { get; private set; }
        private static readonly System.Comparison<BuildRequest> HighestFirst = (a, b) => b.Priority.CompareTo(a.Priority);
        private double nextSpots;
        /// <summary>Milliseconds spent in each part of its think so far (dev reads, perf).</summary>
        public readonly Dictionary<string, double> PartMs = new Dictionary<string, double>();

        private void Part(string name, long t0)
        {
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            PartMs.TryGetValue(name, out double v);
            PartMs[name] = v + ms;
        }

        private readonly List<int> stuck = new List<int>(4), unreachable = new List<int>(4);
        private readonly HashSet<int> live = new HashSet<int>();

        /// <summary>What it knows of each own blueprint (v0.21 part 2 §4).</summary>
        internal sealed class BlueprintRecord
        {
            public BuildingType Type;
            public int2 Anchor;
            public double FirstSeen, AssignedAt = double.NegativeInfinity, ArrivedAt = double.NegativeInfinity, ProgressSince;
            public byte Progress;
            public int ShortTries;
            public bool Started, PastOldLimit;
            /// <summary>One of its Builders has been seen heading for it since it was last assigned (its order was carried out).</summary>
            public bool SeenOnTheWay;
            public readonly HashSet<int> Builders = new HashSet<int>();
        }

        private readonly Dictionary<int, BlueprintRecord> records = new Dictionary<int, BlueprintRecord>();

        /// <summary>Blueprints cancelled in the last <see cref="RecentCancelSeconds"/> (dev reads for the overlay).</summary>
        internal readonly List<AiDebugBlueprint> RecentCancels = new List<AiDebugBlueprint>(16);
        private const double RecentCancelSeconds = 20;
        private System.Action<IReadOnlyList<int>, AiCancelReason> onCancelled;
        private AiContext context;

        /// <summary>Seconds from first seen to first progress, over the blueprints that started (dev reads).</summary>
        public double WaitFirstSum { get; private set; }
        public int WaitFirstCount { get; private set; }
        public double WaitFirstMax { get; private set; }

        /// <summary>
        /// Blueprints that went <c>StuckBlueprintSeconds</c> without progress before any Builder reached them: what the old
        /// stuck rule (before v0.21 part 2) cancelled (dev reads; the live check of spec §4).
        /// </summary>
        public int OldRuleCancels { get; private set; }

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            context = ai;
            onCancelled ??= OnCancelled;
            ai.Cancelled = onCancelled;
            onWallOutcome ??= OnWallOutcome;
            ai.WallOutcome = onWallOutcome;
            width = view.Width;
            now = ai.Now;
            if (view.State != GameState.Playing || !state.HasHq) return;
            state.BaseRegions.Clear();
            int homeRegion = state.RegionAt(state.Home);
            if (homeRegion >= 0) state.BaseRegions.Add(homeRegion);
            foreach (int r in state.ForwardRegions) if (r != homeRegion && !state.BaseRegions.Contains(r)) state.BaseRegions.Add(r);
            ai.Board.Axes.Observe(ai, state.BaseRegions);
            if (ai.Now >= nextSpots) { FindDefenceSpots(ai, view, state); nextSpots = ai.Now + ai.Config.Play.ReplanSeconds; }
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); ai.Layouts.Update(ai); Part("layouts", _t); } // v0.21 part 2 §7.1: its bases' plots and corridors
            EarlyTurrets(ai, state);
            HomeTurrets(ai, state);
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); WantBuildings(ai, view, state); Part("wants", _t); }
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); ExpansionPackages.Want(ai, this, view, state); Part("packages", _t); }
            HoldLookers(ai, view, state);
            // v0.21 part 3 §13: its wall lines finished and kept (missing tiles placed, unwanted blueprints removed), before requests claim the money.
            if (ai.Now >= nextWallCheck) { { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); KeepWalls(ai, view, state); Part("walls", _t); } nextWallCheck = ai.Now + ai.Config.Warpath.WallCheckSeconds; }
            wantedWalls.Clear();
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); ai.Timeline.Plan(ai); Part("timeline", _t); } // v0.21 part 2 §6: the wants that can start soon become requests
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); ServeRequests(ai, state); Part("serve", _t); }
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); CancelStuck(ai, view, state); Part("stuck", _t); }
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); AssignBuilders(ai, view, state); Part("assign", _t); }
        }

        /// <summary>
        /// v0.21 part 2 §4: a blueprint is cancelled only for what its Builders found there. Stuck: one of its Builders has
        /// stood within work reach for <c>StuckBlueprintSeconds</c> with no progress. Unreachable: its Builders' orders ended
        /// short of it <c>UnreachableTries</c> times in a row; only then is the ground round it kept out of the search (a
        /// cave pocket). A blueprint still waiting for a Builder is never cancelled (it used to be, after the same 60 s, so
        /// defences, which Builders serve last, were placed and revoked unbuilt).
        /// </summary>
        private void CancelStuck(AiContext ai, TeamView view, AiState state)
        {
            stuck.Clear();
            unreachable.Clear();
            double now = ai.Now;
            float limit = ai.Config.Play.StuckBlueprintSeconds;
            float reach = ai.Game.Siege.WorkReach + 1.5f;
            foreach (int index in state.Blueprints)
            {
                if (stuck.Count + unreachable.Count >= SpawnerRules.MaxSpawnersPerCommand) break;
                AiBuilding b = view.Buildings[index];
                BlueprintRecord r = Record(b, now);
                Progressed(r, b, now);
                if (!r.PastOldLimit && !r.Started && r.ArrivedAt < r.FirstSeen && now - r.FirstSeen >= limit)
                {
                    r.PastOldLimit = true;
                    OldRuleCancels++;
                }
                if (r.Builders.Count == 0) continue;
                int2 size = state.SizeOf(b.Type);
                bool there = false, onTheWay = false, stoppedShort = false;
                foreach (int i in state.Builders)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (!r.Builders.Contains(u.Id)) continue;
                    if (FootprintDistance(u.Position, b.Anchor, size) <= reach) there = true;
                    else if (u.HasOrder && FootprintDistance(u.OrderGoal, b.Anchor, size) <= reach) onTheWay = true;
                    // Only an idle Builder away from it stopped short: one with another order was given other work.
                    else if (!u.HasOrder && u.Work == 0) stoppedShort = true;
                }
                if (onTheWay) r.SeenOnTheWay = true;
                if (there)
                {
                    if (r.ArrivedAt < r.AssignedAt) r.ArrivedAt = now;
                    if (now - math.max(r.ArrivedAt, r.ProgressSince) >= limit)
                    {
                        stuck.Add(b.Id);
                        r.Builders.Clear();
                    }
                    continue;
                }
                // Sent, not there and no longer on its way. Same threshold as AssignBuilders' resend (and this runs first), so a
                // stop is counted before the Builder is sent again. Builders given other work (or dead) are let go uncounted.
                if (onTheWay || now - r.AssignedAt < ai.Config.Play.AssignSeconds) continue;
                r.Builders.Clear();
                // A Build order the budget dropped never moved it: not a stop (it is simply sent again).
                if (!stoppedShort || !r.SeenOnTheWay) continue;
                ai.Log.Add(now, AiLogKind.Order, "Builder", b.Id, b.Anchor, () => $"Builders stopped short of {b.Type} {b.Id} ({r.ShortTries + 1})");
                if (++r.ShortTries < ai.Config.Planner.UnreachableTries) continue;
                unreachable.Add(b.Id);
                int patch = ai.Config.Play.StuckPatch;
                for (int y = -patch; y <= patch; y++)
                    for (int x = -patch; x <= patch; x++) state.Block(b.Anchor + new int2(x, y), now);
            }
            ai.Cancel(stuck, AiCancelReason.Stuck, AiPriority.High, AiKeys.Of(AiKeys.Cancel, 1));
            ai.Cancel(unreachable, AiCancelReason.Unreachable, AiPriority.High, AiKeys.Of(AiKeys.Cancel, 2));
            PruneRecords(state, view);
        }

        /// <summary>Distance from a point to the nearest edge of a footprint (0 inside): a Builder works a big building from its side.</summary>
        internal static float FootprintDistance(float2 p, int2 anchor, int2 size)
        {
            float2 lo = anchor, hi = anchor + size;
            float2 d = math.max(math.max(lo - p, p - hi), 0f);
            return math.length(d);
        }

        /// <summary>Notes a blueprint's progress; true when it moved on since the last look.</summary>
        private bool Progressed(BlueprintRecord r, in AiBuilding b, double now)
        {
            if (r.Progress == b.Progress) return false;
            if (!r.Started && b.Progress > 0)
            {
                r.Started = true;
                double waited = now - r.FirstSeen;
                WaitFirstSum += waited;
                WaitFirstCount++;
                if (waited > WaitFirstMax) WaitFirstMax = waited;
            }
            r.Progress = (byte)b.Progress;
            r.ProgressSince = now;
            r.ShortTries = 0;
            return true;
        }

        private BlueprintRecord Record(in AiBuilding b, double now)
        {
            if (!records.TryGetValue(b.Id, out BlueprintRecord r))
                records[b.Id] = r = new BlueprintRecord { Type = b.Type, Anchor = b.Anchor, FirstSeen = now, ProgressSince = now, Progress = (byte)b.Progress, Started = b.Progress > 0 };
            return r;
        }

        /// <summary>Records of blueprints that are gone (built or cancelled), and cancels older than the overlay shows.</summary>
        private void PruneRecords(AiState state, TeamView view)
        {
            for (int i = RecentCancels.Count - 1; i >= 0; i--) if (view.Time - RecentCancels[i].Since > RecentCancelSeconds) RecentCancels.RemoveAt(i);
            if (records.Count <= state.Blueprints.Count) return;
            live.Clear();
            foreach (int index in state.Blueprints) live.Add(view.Buildings[index].Id);
            stale.Clear();
            foreach (int id in records.Keys) if (!live.Contains(id)) stale.Add(id);
            foreach (int id in stale) records.Remove(id);
        }

        private void OnCancelled(IReadOnlyList<int> cancelled, AiCancelReason reason)
        {
            if (context == null || !context.Log.Enabled) return;
            foreach (int id in cancelled)
            {
                if (!records.TryGetValue(id, out BlueprintRecord r)) continue;
                if (RecentCancels.Count >= 64) RecentCancels.RemoveAt(0);
                RecentCancels.Add(new AiDebugBlueprint { Id = id, Type = r.Type, Anchor = r.Anchor, Size = context.State.SizeOf(r.Type), State = AiBlueprintState.Cancelled, Reason = reason, Since = context.Now });
            }
        }

        /// <summary>Its blueprints as the overlay colours them (dev reads).</summary>
        internal void BlueprintStates(AiContext ai, List<AiDebugBlueprint> into)
        {
            foreach (int index in ai.State.Blueprints)
            {
                AiBuilding b = ai.View.Buildings[index];
                records.TryGetValue(b.Id, out BlueprintRecord r);
                AiBlueprintState st = b.Progress > 0 ? AiBlueprintState.Building
                    : r != null && r.Builders.Count > 0 ? AiBlueprintState.BuilderOnWay : AiBlueprintState.WaitingBuilder;
                into.Add(new AiDebugBlueprint { Id = b.Id, Type = b.Type, Anchor = b.Anchor, Size = ai.State.SizeOf(b.Type), State = st, Since = r?.FirstSeen ?? ai.Now });
            }
            into.AddRange(RecentCancels);
        }

        /// <summary>Its blueprints not started yet, and seconds since each was first seen (dev reads).</summary>
        public void Unstarted(AiContext ai, List<(int id, BuildingType type, double waited)> into)
        {
            foreach (int index in ai.State.Blueprints)
            {
                AiBuilding b = ai.View.Buildings[index];
                if (b.Progress > 0) continue;
                double since = records.TryGetValue(b.Id, out BlueprintRecord r) ? r.FirstSeen : ai.Now;
                into.Add((b.Id, b.Type, ai.Now - since));
            }
        }

        // ---- what it wants ----

        /// <summary>Its difficulty's early Gun turrets, in front of its HQ towards the enemy (where its army gathers), from <c>EarlyTurretSeconds</c>.</summary>
        private static void EarlyTurrets(AiContext ai, AiState state)
        {
            AiPlayConfig play = ai.Config.Play;
            // A rush expected (AI overhaul §4.3): more of them, sooner and first.
            int wanted = ai.Difficulty.EarlyTurrets + state.ExtraTurrets;
            if (wanted <= 0 || (state.PlayingSeconds < play.EarlyTurretSeconds && !state.RushExpected)) return;
            int have = state.CountNear(BuildingType.GunTurret, state.Home, play.BaseRadius);
            if (have >= wanted) return;
            // v0.21 part 2: a want on the timeline (its top lane's plot when laid out, else in front of its HQ).
            int2 near = LaneNear(ai, state, 0, Front(state, 0, play.GatherDistance * 0.5f));
            state.Want(WantCategory.Defence, BuildingType.GunTurret, near, play.DefenceSpread, 1f - (float)have / wanted, AiKeys.Of(AiKeys.Place, (int)BuildingType.GunTurret, 100),
                lane: HomeLane(ai, 0), urgency: state.RushExpected ? 1f : 0.25f);
        }

        /// <summary>
        /// Its style's HQ ring (playtest 2026-10-30: a Turtle's turrets all stood at its chokepoints, so an attack from another
        /// side met none): <c>HomeTurrets</c> Gun turrets spaced evenly round its HQ, the first towards the enemy, one missing
        /// one at a time, from <c>EarlyTurretSeconds</c> and once it has a producer.
        /// </summary>
        private static void HomeTurrets(AiContext ai, AiState state)
        {
            AiPlayConfig play = ai.Config.Play;
            int wanted = ai.Style.HomeTurrets;
            if (wanted <= 0 || state.PlayingSeconds < play.EarlyTurretSeconds || !HasProducer(state)) return;
            float2 towards = math.normalizesafe(ThreatPoint(ai, ai.View, state) - state.Home, new float2(1f, 0f));
            float start = math.atan2(towards.y, towards.x);
            float reach = state.SizeOf(BuildingType.Base).x + play.DefenceSpread * 0.5f;
            for (int k = 0; k < wanted; k++)
            {
                float a = start + k * 2f * math.PI / wanted;
                float2 spot = state.Home + new float2(math.cos(a), math.sin(a)) * reach;
                if (state.CountNear(BuildingType.GunTurret, spot, play.DefenceSpread * 0.5f + 1f) > 0) continue;
                state.Want(WantCategory.Defence, BuildingType.GunTurret, (int2)math.floor(spot), play.DefenceSpread * 0.5f, 0.6f, AiKeys.Of(AiKeys.Place, (int)BuildingType.GunTurret, 200 + k));
                return;
            }
        }

        /// <summary>True once it has finished a unit producer.</summary>
        private static bool HasProducer(AiState state) =>
            state.CompleteCount[(int)BuildingType.Barracks] + state.CompleteCount[(int)BuildingType.HeavyFactory] + state.CompleteCount[(int)BuildingType.SiegeWorkshop] > 0;

        /// <summary>
        /// v0.21 part 2 §8.1: where a home lane's defences go: the home layout's exit for the lane (at its base's edge, where
        /// the lane leaves it), else <paramref name="fallback"/> (no layout yet).
        /// </summary>
        internal static int2 LaneNear(AiContext ai, AiState state, int spot, int2 fallback)
        {
            BaseLayout home = ai.Layouts.Home;
            int lane = HomeLane(ai, spot);
            if (home == null || lane < 0 || lane >= home.DefencePoints.Count) return fallback;
            foreach (Plot p in home.Plots) if (p.Kind == PlotKind.Defence && p.Lane == lane && !p.Dropped && !state.Placement.IsUsed(p.Anchor)) return p.Anchor;
            return home.DefencePoints[lane];
        }

        /// <summary>The home lane a defended spot is (-1: a spot of another base, defended where it is).</summary>
        private static int HomeLane(AiContext ai, int spot) =>
            spot >= 0 && spot < ai.Layouts.HomeLaneOfSpot.Count ? ai.Layouts.HomeLaneOfSpot[spot] : -1;

        /// <summary>v0.21 part 2 §8.1: a home lane's defence point (stable between layouts; turrets are counted round it), else <paramref name="fallback"/>.</summary>
        internal static int2 LanePoint(AiContext ai, int spot, int2 fallback)
        {
            BaseLayout home = ai.Layouts.Home;
            int lane = HomeLane(ai, spot);
            return home != null && lane >= 0 && lane < home.DefencePoints.Count ? home.DefencePoints[lane] : fallback;
        }

        private static readonly BuildingType[] ProducerOrder = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };

        private void WantBuildings(AiContext ai, TeamView view, AiState state)
        {
            AiPlayConfig play = ai.Config.Play;
            int2 hq = state.Hq.Anchor;
            // Producers: one at a time (no producer blueprint standing), the type furthest below the style's count.
            bool producerBuilding = false;
            int producers = 0;
            foreach (BuildingType t in ProducerOrder)
            {
                if (state.BuildingCount[(int)t] > state.CompleteCount[(int)t]) producerBuilding = true;
                producers += state.BuildingCount[(int)t];
            }
            if (!state.OpeningDone)
            {
                // v0.21 part 2 §5 (Open, in place of the build orders): its style's first producer once half its Miners are placed.
                int miners = state.BuildingCount[(int)BuildingType.Miner];
                if (producers == 0 && miners * 2 >= ai.Style.Miners)
                    state.Want(WantCategory.Production, ai.Style.FirstProducer, hq, play.BaseRadius, 1f, AiKeys.Of(AiKeys.Place, (int)ai.Style.FirstProducer, 1000), play.BuildingGap, urgency: 0.5f);
            }
            else
            {
                // Another producer only once its income carries one more (a producer's upkeep is many units' worth), unless
                // money is piling up (AI overhaul §3.3): then up to its extra producers beyond the style's, if its upkeep
                // allows another unit's worth too.
                bool affordable = ai.Difficulty.IncomePerProducer <= 0f || state.Income >= ai.Difficulty.IncomePerProducer * producers;
                int extra = 0;
                if (state.Banked && state.MayAddUpkeep(state.UpkeepOf(UnitType.Tank)))
                {
                    affordable = true;
                    extra = ai.Difficulty.ExtraProducers;
                }
                if (!producerBuilding && affordable)
                {
                    BuildingType next = BuildingType.None;
                    float lowest = 1f;
                    int styleProducers = 0;
                    foreach (BuildingType t in ProducerOrder)
                        if (ai.Style.Producers.TryGetValue(t, out int w) && w > 0) styleProducers += w;
                    foreach (BuildingType t in ProducerOrder)
                    {
                        if (!ai.Style.Producers.TryGetValue(t, out int wanted) || wanted <= 0) continue;
                        // Banking: each type's share of the extra producers, by the style's weight.
                        float target = wanted + (styleProducers > 0 ? extra * wanted / (float)styleProducers : 0f);
                        float share = state.BuildingCount[(int)t] / target;
                        if (share < lowest) { lowest = share; next = t; }
                    }
                    // Tech: a type it has none of comes first.
                    // v0.21 part 3: a running Tech goal's producer comes first.
                    if (state.TechProducer != BuildingType.None && state.BuildingCount[(int)state.TechProducer] == 0) { next = state.TechProducer; lowest = 0f; }
                    if (next != BuildingType.None)
                        state.Want(WantCategory.Production, next, hq, play.BaseRadius, 1f - lowest, AiKeys.Of(AiKeys.Place, (int)next), play.BuildingGap);
                }
            }
            if (!HasProducer(state)) return;
            bool hold = state.Holding;
            if (!state.OpeningDone && !hold) return;

            if ((ai.Style.Radar || ai.Difficulty.Scouting == AiScouting.RegularWithRadar) && state.BuildingCount[(int)BuildingType.Radar] == 0)
                state.Want(WantCategory.Intel, BuildingType.Radar, Front(state, 0, play.DefenceSpread), play.BaseRadius / 2f, 1f, AiKeys.Of(AiKeys.Place, (int)BuildingType.Radar), play.BuildingGap);
            // v0.21 §5: a Radar style watches its second most threatened lane too (early warning).
            else if (ai.Style.Radar && ai.Difficulty.Scouting == AiScouting.RegularWithRadar && state.DefenceSpots.Count > 1 && state.BuildingCount[(int)BuildingType.Radar] < 2
                && state.CountNear(BuildingType.Radar, state.DefenceSpots[1], play.BaseRadius) == 0)
                state.Want(WantCategory.Intel, BuildingType.Radar, Front(state, 1, play.DefenceSpread), play.BaseRadius / 2f, 0.5f, AiKeys.Of(AiKeys.Place, (int)BuildingType.Radar, 1), play.BuildingGap);

            // Defences: per lane, one missing piece at a time (cheap first), once its army has had its start (sooner for a
            // style with a DefenceStart under 1, at once in Hold or Recover). v0.21 part 2 §8: they are timeline wants on the
            // home layout's lane plots (at its base's edge where the lane leaves it), so they get money and a Builder kept for
            // them; the old blueprint limit is gone.
            if (state.PlayingSeconds < play.DefenceAfterSeconds * ai.Style.DefenceStart && !hold) return;
            int turrets = ai.Style.Turrets + (LightEnemies(ai) ? 1 : 0);
            int jammers = (int)math.round(ai.Style.Jammers * ai.Difficulty.SpecialUse);
            int bombs = (int)math.round(ai.Style.Mines * ai.Difficulty.SpecialUse) + (state.Fortify ? ai.Config.Warpath.FortifyMines : 0);
            // v0.21 §4.2: every style walls its top WallLanes lanes (Easy only a style that walls).
            bool walls = ai.Style.Walls || ai.Difficulty.Breaches;
            float urgency = hold ? 1f : 0f;
            for (int s = 0; s < state.DefenceSpots.Count; s++)
            {
                // v0.21 part 3 §12.3: a lane an ally nearer it fortifies is theirs.
                if (state.CoveredSpots.Contains(s)) continue;
                float2 spot = state.DefenceSpots[s], dir = state.DefenceDirs[s];
                // v0.21 §5: a lane less threatened than the top one gets its share of the defences (at least one turret).
                float weight = s < state.DefenceWeights.Count ? state.DefenceWeights[s] : 1f;
                int spotTurrets = turrets > 0 ? math.max(1, (int)math.round(turrets * weight)) : 0;
                int spotBombs = (int)math.round(bombs * math.max(0.5f, weight));
                float spread = play.DefenceSpread;
                // Where this lane is defended: its plot at the base's edge (a style that holds its chokes keeps its first wall at the choke).
                int2 at = LaneNear(ai, state, s, (int2)math.floor(spot));
                float2 where = (float2)LanePoint(ai, s, (int2)math.floor(spot)) + 0.5f;
                float ahead = ai.Config.Warpath.WallAhead;
                float2 front = where + dir * (ahead + 2f + spread * 0.5f), back = where - dir * spread * 0.5f;
                int have = state.CountNear(BuildingType.GunTurret, where, spread + 4f);
                // v0.21 part 3 §4: a lane short of its turrets is a Fortify goal (its score by the lane's threat).
                if (have < spotTurrets)
                    ai.Goals.Propose(GoalKind.Fortify, at, 1.1f + 0.7f * weight + (hold ? 0.5f : 0f), 90f, state.RegionAt(where), HomeLane(ai, s),
                        detail: $"{have}/{spotTurrets} turrets on lane {s}");
                if (have < spotTurrets)
                {
                    state.Want(WantCategory.Defence, BuildingType.GunTurret, at, spread, (1f - (float)have / spotTurrets) * math.max(0.4f, weight),
                        AiKeys.Of(AiKeys.Place, (int)BuildingType.GunTurret, s), lane: HomeLane(ai, s), urgency: urgency);
                    // 2026-11-24: a wall line already started stays wanted while the lane is short of a turret (one lost, or one more against light enemies).
                    if (walls && s < ai.Style.WallLanes)
                    {
                        BaseLayout layout = ai.Layouts.Home;
                        int l = HomeLane(ai, s);
                        WallLine started = layout != null && l >= 0 && l < layout.Walls.Count ? layout.Walls[l] : null;
                        if (started != null && Started(ai.View, started)) WantWall(ai, layout, started);
                    }
                    continue;
                }
                // v0.21 part 3 §13: once its turret stands, the lane's wall line from its layout (rock to rock at its narrowest
                // cross-section in reach), on a lane threatened enough; a lane short of it is a Fortify goal too.
                if (walls && s < ai.Style.WallLanes && weight >= ai.Config.Commander.WallThreat)
                {
                    BaseLayout home = ai.Layouts.Home;
                    int lane = HomeLane(ai, s);
                    WallLine line = home != null && lane >= 0 && lane < home.Walls.Count ? home.Walls[lane] : null;
                    if (line != null && WantWall(ai, home, line) > 0)
                        ai.Goals.Propose(GoalKind.Fortify, line.Centre, 1.1f + 0.5f * weight + (hold ? 0.5f : 0f), 90f, state.RegionAt(where), lane, detail: $"wall on lane {s} unfinished");
                }
                if (state.CountNear(BuildingType.Mine, front, spread) < spotBombs)
                    state.Want(WantCategory.Defence, BuildingType.Mine, (int2)math.floor(front), spread, 0.4f, AiKeys.Of(AiKeys.Place, (int)BuildingType.Mine, s));
                else if (state.CountNear(BuildingType.Jammer, back, spread + 2f) < jammers)
                    state.Want(WantCategory.Defence, BuildingType.Jammer, (int2)math.floor(back), spread, 0.4f, AiKeys.Of(AiKeys.Place, (int)BuildingType.Jammer, s), play.BuildingGap);
            }
        }

        /// <summary>
        /// 2026-11-24: wall blueprints that waited <c>WallBuilderWaitSeconds</c> get a Builder ahead of building blueprints
        /// (two every <c>AssignSeconds</c>). A blueprint Builders were sent to <see cref="WallSendLimit"/> times that never
        /// started rests for a while (unreachable, or always refused).
        /// </summary>
        private void EarlyWalls(AiContext ai, TeamView view, AiState state, float reach)
        {
            AiPlayConfig play = ai.Config.Play;
            if (ai.Now - earlyWindow >= play.AssignSeconds) { earlyWindow = ai.Now; earlyInWindow = 0; }
            for (int i = 0; i < wallTiles.Count && state.IdleBuilders.Count > 0 && earlyInWindow < 2; i++)
            {
                int2 t = wallTiles[i];
                int ti = t.y * view.Width + t.x;
                if (view.TileAt(t) != TileType.WallBlueprint) { wallBlueprintSince.Remove(ti); wallSends.Remove(ti); continue; }
                if (!wallBlueprintSince.TryGetValue(ti, out double since) || ai.Now - since < ai.Config.Warpath.WallBuilderWaitSeconds) continue;
                if (wallRestUntil.TryGetValue(ti, out double until) && ai.Now < until) continue;
                // Started (it has health): Builders got there, no limit.
                bool started = view.Walls.TryGetValue(ti, out AiWall w) && w.Health > 0;
                wallSends.TryGetValue(ti, out int sends);
                if (!started && sends >= WallSendLimit)
                {
                    wallRestUntil[ti] = ai.Now + WallRestSeconds;
                    wallSends.Remove(ti);
                    WallBlueprintsRested++;
                    continue;
                }
                int key = AiKeys.Of(AiKeys.Wall, t.x, t.y);
                if (assignedAt.TryGetValue(key, out double was) && ai.Now - was < play.AssignSeconds) continue;
                bool working = false;
                foreach (int b in state.Builders)
                {
                    AiUnit u = view.OwnUnits[b];
                    if (u.HasOrder && math.distancesq((float2)u.OrderGoal, (float2)t) <= reach * reach) { working = true; break; }
                }
                if (working) continue;
                Pick(view, state, (float2)t + 0.5f, 1);
                if (ids.Count == 0) break;
                ai.Propose(AiPriority.High, AiAction.OrderUnits(ids, OrderKind.Build, t), key);
                assignedAt[key] = ai.Now;
                wallSends[ti] = started ? 0 : sends + 1;
                earlyInWindow++;
                WallBuildersEarly++;
            }
        }

        private static bool IsDefence(BuildingType t) => t == BuildingType.GunTurret || t == BuildingType.Mine || t == BuildingType.Jammer;


        /// <summary>A point in front of its HQ (towards its first defended spot or gathering point), <paramref name="distance"/> tiles out.</summary>
        private static int2 Front(AiState state, int spot, float distance)
        {
            float2 to = state.DefenceSpots.Count > spot ? state.DefenceSpots[spot] : state.HasGatherPoint ? (float2)state.GatherPoint : state.Home;
            float2 d = to - state.Home;
            float len = math.length(d);
            return (int2)math.floor(len > 0.01f ? state.Home + d / len * math.min(distance, len) : state.Home);
        }

        /// <summary>True when most enemy units it remembers are light (massed Scouts, Tanks...): an extra turret per spot.</summary>
        private static bool LightEnemies(AiContext ai)
        {
            if (ai.Difficulty.CounterWeight <= 0f) return false;
            float light = 0f, all = 0f;
            foreach (EnemyModel model in ai.Board.Models.Values)
            {
                if (!ai.View.IsEnemy(model.Owner)) continue;
                foreach (KeyValuePair<UnitType, float> seen in ai.Beliefs.MakeupOf(model.Owner)) // v0.21.3 §7: as believed
                {
                    if (seen.Value <= 0f || seen.Key == UnitType.Builder) continue;
                    all += seen.Value;
                    UnitConfig c = ai.State.UnitOf(seen.Key);
                    if (c != null && c.Armour == TargetClass.LightUnit) light += seen.Value;
                }
            }
            return all > 0 && light >= all * ai.Config.Play.LightTurretShare;
        }

        /// <summary>
        /// v0.21 part 3 §13: wants a layout's wall line this round; returns its tiles not yet a wall (0: finished).
        /// <see cref="KeepWalls"/> places what is missing.
        /// </summary>
        internal int WantWall(AiContext ai, BaseLayout layout, WallLine line)
        {
            // A line already started (a blueprint or a wall on it) stays where it is when the layout is redrawn.
            long lane = ((long)(layout.Region + 1) << 8) | (uint)(line.Lane & 0xFF);
            if (laneLines.TryGetValue(lane, out WallLine kept) && kept != line && Started(ai.View, kept)) line = kept;
            else laneLines[lane] = line;
            long key = WallKey(layout, line);
            wantedWalls[key] = line;
            lastWanted[key] = (line, ai.Now);
            int missing = 0;
            foreach (int2 t in line.Tiles) if (ai.View.TileAt(t) != TileType.PlayerWall) missing++;
            return missing;
        }

        private static long WallKey(BaseLayout layout, WallLine line) => ((long)(layout.Region + 1) << 40) ^ ((long)line.Lane << 32) ^ (uint)(line.Centre.x * 4099 + line.Centre.y);

        /// <summary>
        /// v0.21 part 3 §13: every wanted line's missing tiles (ground: never placed, cancelled or destroyed) are placed, a
        /// straight run at a time, out of danger and as money allows; a line is finished only when every tile is a wall. The
        /// unbuilt blueprints of lines it no longer wants (the lane's threat fell, its layout moved the line) are removed, so
        /// no stub is left.
        /// </summary>
        private void KeepWalls(AiContext ai, TeamView view, AiState state)
        {
            float r2 = ai.Config.Play.ArmyRadius * ai.Config.Play.ArmyRadius;
            double settle = ai.Config.Brain.ProposalWaitSeconds + ai.Config.Play.AssignSeconds;
            // 2026-11-24: a started line stays wanted for WallGraceSeconds after its lane stops asking (one turret lost, the
            // threat dipped for a moment), so a half-built wall isn't torn down and started again.
            int kept = 0;
            graceKeys.Clear();
            foreach (KeyValuePair<long, (WallLine line, double at)> kv in lastWanted)
            {
                if (wantedWalls.ContainsKey(kv.Key)) continue;
                if (ai.Now - kv.Value.at > ai.Config.Warpath.WallGraceSeconds || !Started(view, kv.Value.line)) { graceKeys.Add(kv.Key); continue; }
                wantedWalls[kv.Key] = kv.Value.line;
                kept++;
            }
            foreach (long key in graceKeys) lastWanted.Remove(key);
            WallsKeptByGrace = kept;
            int finished = 0, missingAll = 0, unbuilt = 0, blocked = 0, overdue = 0, unseenAll = 0;
            foreach (KeyValuePair<long, WallLine> kv in wantedWalls)
            {
                WallLine line = kv.Value;
                placedWalls[kv.Key] = line;
                int missing = 0, unseen = 0, again = 0;
                wallScratch.Clear();
                foreach (int2 t in line.Tiles)
                {
                    TileType k = view.TileAt(t);
                    int ti = t.y * view.Width + t.x;
                    if (k != TileType.PlayerWall) missing++;
                    if (k == TileType.WallBlueprint || k == TileType.PlayerWall) { everWall.Add(ti); wallPlacedAt.Remove(ti); wallFails.Remove(ti); }
                    if (k == TileType.Ground && !state.Placement.IsUsed(t))
                    {
                        // 2026-11-24: the server places walls only on tiles its side sees now (and says nothing when it refuses).
                        if (view.FogAt((float2)t + 0.5f) != 2) { unseen++; continue; }
                        // Placed before and still bare ground it sees: refused or its order dropped. Three times, and the tile rests.
                        if (wallPlacedAt.TryGetValue(ti, out double placed) && ai.Now - placed >= settle)
                        {
                            wallPlacedAt.Remove(ti);
                            WallTilesRefused++;
                            wallFails.TryGetValue(ti, out int fails);
                            wallFails[ti] = ++fails;
                            if (fails >= WallFailsToRest) { wallRestUntil[ti] = ai.Now + WallRestSeconds; wallFails.Remove(ti); }
                        }
                        if (wallRestUntil.TryGetValue(ti, out double until) && ai.Now < until) { blocked++; continue; }
                        wallScratch.Add(t);
                        if (everWall.Contains(ti)) again++;
                    }
                    else if (k == TileType.WallBlueprint)
                    {
                        unbuilt++;
                        if (!wallTiles.Contains(t)) wallTiles.Add(t);
                        if (!wallBlueprintSince.ContainsKey(ti)) wallBlueprintSince[ti] = ai.Now;
                    }
                    else if (k != TileType.PlayerWall) blocked++;
                }
                missingAll += missing;
                unseenAll += unseen;
                if (unseen == 0) unseenSince.Remove((int)(kv.Key & 0x7FFFFFFF));
                if (!wantedSince.TryGetValue(kv.Key, out double since)) wantedSince[kv.Key] = since = ai.Now;
                if (missing == 0) { finished++; continue; }
                if (ai.Now - since > OverdueSeconds) overdue++;
                if (wallScratch.Count == 0 && unseen == 0) continue;
                bool danger = false;
                foreach (AiUnit u in view.OtherUnits)
                    if (view.IsEnemy(u.OwnerId) && math.distancesq(u.Position, (float2)line.Centre + 0.5f) <= r2) { danger = true; break; }
                if (danger) continue;
                // Tiles out of sight: a Builder walks to the nearest of them so its side sees them.
                if (unseen > 0) Look(ai, view, state, kv.Key, line);
                if (wallScratch.Count == 0) continue;
                if (wallTriedAt.TryGetValue(kv.Key, out double tried) && ai.Now - tried < settle) continue;
                if (!state.TrySpend(ai.Game.Siege.WallCost * wallScratch.Count, 0f)) continue;
                wallTriedAt[kv.Key] = ai.Now;
                // The missing tiles as wall drags: each run of edge-neighbours that the game's line draws exactly, one action each.
                PlaceRuns(ai, wallScratch, ai.Now - since >= ai.Config.Warpath.WallBuilderWaitSeconds ? AiPriority.High : AiPriority.Building - 1f); // 2026-11-24: an overdue line goes ahead of the queue
                foreach (int2 t in wallScratch) if (!wallTiles.Contains(t)) wallTiles.Add(t);
                RebuiltWalls += again;
                if (placedOnce.Contains(kv.Key)) WallTilesRetried += wallScratch.Count; else placedOnce.Add(kv.Key);
                ai.Log.Add(ai.Now, AiLogKind.Place, "Builder", (int)kv.Key, line.Centre, () => $"wall on lane {line.Lane}: {wallScratch.Count} tile(s) of {line.Tiles.Count}");
            }
            WallsWanted = wantedWalls.Count;
            WallTilesUnseen = unseenAll;
            WallsFinished = finished;
            WallTilesMissing = missingAll;
            WallTilesUnbuilt = unbuilt;
            WallTilesBlocked = blocked;
            WallsOverdue = overdue;
            WallsOverduePeak = math.max(WallsOverduePeak, overdue);
            sinceKeys.Clear();
            foreach (long key in wantedSince.Keys) if (!wantedWalls.ContainsKey(key)) sinceKeys.Add(key);
            foreach (long key in sinceKeys) wantedSince.Remove(key);

            // Lines no longer wanted: their unbuilt blueprints go (tiles another wanted line uses stay).
            wallKeys.Clear();
            foreach (long key in placedWalls.Keys) if (!wantedWalls.ContainsKey(key)) wallKeys.Add(key);
            foreach (long key in wallKeys)
            {
                WallLine old = placedWalls[key];
                placedWalls.Remove(key);
                wallScratch.Clear();
                foreach (int2 t in old.Tiles)
                {
                    if (view.TileAt(t) != TileType.WallBlueprint || InWantedLine(t)) continue;
                    if (t.x >= 0 && t.y >= 0 && view.Walls.TryGetValue(t.y * view.Width + t.x, out AiWall w) && w.Health > 0) continue; // started: keep
                    wallScratch.Add(t);
                }
                if (wallScratch.Count == 0) continue;
                WallsRemoved += wallScratch.Count;
                ai.Propose(AiPriority.Building - 2f, AiAction.RemoveWalls(wallScratch), AiKeys.Of(AiKeys.Wall, (int)(key & 0xFFFFFF), 262144));
                ai.Log.Add(ai.Now, AiLogKind.Cancel, "Builder", (int)key, old.Centre, () => $"wall on lane {old.Lane} no longer wanted: {wallScratch.Count} blueprint tile(s) removed (Replanned)");
            }
        }

        private readonly HashSet<long> placedOnce = new HashSet<long>();
        private readonly List<long> sinceKeys = new List<long>();
        private readonly Dictionary<long, WallLine> laneLines = new Dictionary<long, WallLine>();

        /// <summary>
        /// 2026-11-24: a Builder walks to the nearest missing tile of a wall line its side can't see (Builder sight is short:
        /// the line's middle shows little of a long line). It is held for the look (kept out of other work) until the line's
        /// tiles are seen or <see cref="LookHoldSeconds"/> pass.
        /// </summary>
        private void Look(AiContext ai, TeamView view, AiState state, long key, WallLine line)
        {
            int k = (int)(key & 0x7FFFFFFF);
            foreach (KeyValuePair<int, int> l in lookers) if (l.Value == k) return; // one already on its way
            if (wallLookAt.TryGetValue(k, out double at) && ai.Now - at < ai.Config.Play.AssignSeconds + ai.Config.Brain.ProposalWaitSeconds) return;
            if (!unseenSince.TryGetValue(k, out double since)) unseenSince[k] = since = ai.Now;
            // No Builder idle: once the line has waited WallBuilderWaitSeconds, one not working (walking to a job, not an expansion's) is taken.
            bool overdue = ai.Now - since >= ai.Config.Warpath.WallBuilderWaitSeconds;
            if (state.IdleBuilders.Count == 0 && !overdue) return;
            // The unseen missing tile nearest an idle Builder's side of the line: the nearest to its home.
            int2 goal = line.Centre;
            float best = float.MaxValue;
            foreach (int2 t in line.Tiles)
            {
                if (view.TileAt(t) != TileType.Ground || view.FogAt((float2)t + 0.5f) == 2) continue;
                float d = math.distancesq((float2)t, state.Home);
                if (d < best) { best = d; goal = t; }
            }
            Pick(view, state, (float2)goal + 0.5f, 1);
            if (ids.Count == 0 && overdue)
            {
                int pick = -1;
                float near = float.MaxValue;
                foreach (int i in state.Builders)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (u.Work != 0 || state.ClaimedBuilders.ContainsKey(u.Id) || lookers.ContainsKey(u.Id)) continue;
                    float d = math.distancesq(u.Position, (float2)goal);
                    if (d < near) { near = d; pick = u.Id; }
                }
                if (pick >= 0) ids.Add(pick);
            }
            if (ids.Count == 0) return;
            ai.Propose(overdue ? AiPriority.High : AiPriority.Building, AiAction.OrderUnits(ids, OrderKind.Move, state.GroundNear((float2)goal + 0.5f, 2)), AiKeys.Of(AiKeys.Wall, (int)(key & 0xFFFFFF), 131072));
            foreach (int id in ids) { lookers[id] = k; lookerSince[id] = ai.Now; }
            wallLookAt[k] = ai.Now;
            WallLooks++;
            ai.Log.Add(ai.Now, AiLogKind.Order, "Builder", k, goal, () => $"a Builder to look at the wall on lane {line.Lane} ({goal})");
        }

        /// <summary>
        /// 2026-11-24: Builders held for a look stay out of other work until their line's tiles are seen (the line is then
        /// checked at once) or the hold runs out; dead ones are let go.
        /// </summary>
        private void HoldLookers(AiContext ai, TeamView view, AiState state)
        {
            if (lookers.Count == 0) return;
            lookerScratch.Clear();
            foreach (KeyValuePair<int, int> l in lookers)
            {
                bool alive = false;
                foreach (int i in state.Builders) if (view.OwnUnits[i].Id == l.Key) { alive = true; break; }
                bool seen = true;
                if (alive && placedWalls.TryGetValue(LineOf(l.Value), out WallLine line))
                    foreach (int2 t in line.Tiles)
                        if (view.TileAt(t) == TileType.Ground && view.FogAt((float2)t + 0.5f) != 2) { seen = false; break; }
                if (seen) unseenSince.Remove(l.Value);
                if (!alive || seen || ai.Now - lookerSince[l.Key] > LookHoldSeconds)
                {
                    lookerScratch.Add(l.Key);
                    if (alive && seen) nextWallCheck = math.min(nextWallCheck, ai.Now); // place its tiles now, not at the next check
                }
            }
            foreach (int id in lookerScratch) { lookers.Remove(id); lookerSince.Remove(id); }
            for (int i = state.IdleBuilders.Count - 1; i >= 0; i--)
                if (lookers.ContainsKey(view.OwnUnits[state.IdleBuilders[i]].Id)) state.IdleBuilders.RemoveAt(i);
        }

        private long LineOf(int k)
        {
            foreach (long key in placedWalls.Keys) if ((int)(key & 0x7FFFFFFF) == k) return key;
            return 0;
        }

        private static bool Started(TeamView view, WallLine line)
        {
            foreach (int2 t in line.Tiles) { TileType k = view.TileAt(t); if (k == TileType.WallBlueprint || k == TileType.PlayerWall) return true; }
            return false;
        }
        private readonly List<int2> runScratch = new List<int2>(32), drawScratch = new List<int2>(32);

        /// <summary>
        /// Splits tiles (in line order) into runs of edge-neighbours and places each as one wall drag when the game's
        /// 4-connected line from its first to its last tile is exactly that run; else as straight pieces.
        /// </summary>
        private void PlaceRuns(AiContext ai, List<int2> tiles, float priority)
        {
            int start = 0;
            for (int i = 1; i <= tiles.Count; i++)
            {
                bool joins = i < tiles.Count && math.abs(tiles[i].x - tiles[i - 1].x) + math.abs(tiles[i].y - tiles[i - 1].y) == 1;
                if (joins) continue;
                runScratch.Clear();
                for (int k = start; k < i; k++) runScratch.Add(tiles[k]);
                Drag(ai, runScratch, priority);
                start = i;
            }
        }

        private void Drag(AiContext ai, List<int2> run, float priority)
        {
            drawScratch.Clear();
            WallRules.Line(run[0], run[run.Count - 1], drawScratch);
            bool same = drawScratch.Count == run.Count;
            for (int k = 0; same && k < run.Count; k++) same = drawScratch[k].Equals(run[k]);
            if (same) { ai.Propose(priority, AiAction.PlaceWall(run[0], run[run.Count - 1]), AiKeys.Of(AiKeys.Wall, run[0].x, run[0].y + 131072)); return; }
            // Straight pieces (a straight line always draws exactly).
            int a = 0;
            for (int k = 1; k <= run.Count; k++)
            {
                bool straight = k < run.Count && (run[k].x == run[a].x || run[k].y == run[a].y) && (k - a < 2 || (run[k] - run[k - 1]).Equals(run[k - 1] - run[k - 2]));
                if (straight) continue;
                ai.Propose(priority, AiAction.PlaceWall(run[a], run[k - 1]), AiKeys.Of(AiKeys.Wall, run[a].x, run[a].y + 131072));
                a = k;
            }
        }

        private bool InWantedLine(int2 t)
        {
            foreach (WallLine l in wantedWalls.Values) if (l.Tiles.Contains(t)) return true;
            return false;
        }

        /// <summary>v0.21 part 3 §14: the panel's Builders and walls section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            into.Add(ai.State.StaffText.Length > 0 ? ai.State.StaffText : $"{ai.State.Builders.Count} Builders");
            into.Add($"{ai.State.IdleBuilders.Count} idle, {ai.State.ClaimedBuilders.Count} claimed by expansions");
            into.Add($"walls: {WallsFinished} of {WallsWanted} lines finished, {WallTilesMissing} tile(s) missing, {RebuiltWalls} put back, {WallsRemoved} unwanted removed");
            return "Builders and walls";
        }

        /// <summary>The wall lines it wants (dev reads, the overlay).</summary>
        internal IEnumerable<WallLine> WantedWallLines => placedWalls.Values;

        /// <summary>
        /// The spots it defends. Hard (<c>DefendsChokepoints</c>): where each lane out of its start region leaves it,
        /// nearest the known enemies first (else all lanes), at most <c>MaxDefendedSpots</c>. Otherwise one spot in front
        /// of its HQ towards the enemy (or the map's centre).
        /// </summary>
        private static void FindDefenceSpots(AiContext ai, TeamView view, AiState state)
        {
            state.DefenceSpots.Clear();
            state.DefenceDirs.Clear();
            state.DefenceWeights.Clear();
            AiPlayConfig play = ai.Config.Play;
            // v0.21 §5: the lanes it expects (and has seen) attacks come through, most threatened first.
            ThreatAxes axes = ai.Board.Axes;
            axes.Update(ai, state.BaseRegions);
            if (axes.Axes.Count > 0)
            {
                float top = math.max(1e-4f, axes.Axes[0].Score);
                if (ai.Difficulty.DefendsChokepoints)
                {
                    int most = play.MaxDefendedSpots + math.max(0, state.BaseRegions.Count - 1);
                    foreach (ThreatAxes.Axis a in axes.Axes)
                    {
                        if (state.DefenceSpots.Count >= most) break;
                        if (a.Score <= 0f && state.DefenceSpots.Count > 0) break;
                        if (Contains(state.DefenceSpots, a.Spot)) continue;
                        state.DefenceSpots.Add(a.Spot);
                        state.DefenceDirs.Add(a.Dir);
                        state.DefenceWeights.Add(math.saturate(a.Score / top));
                    }
                    if (state.DefenceSpots.Count > 0) return;
                }
                if (axes.TryTop(out ThreatAxes.Axis first))
                {
                    float2 to = math.normalizesafe(first.Spot - state.Home, new float2(1f, 0f));
                    state.DefenceSpots.Add(state.Home + to * (state.SizeOf(BuildingType.Base).x + play.DefenceSpread));
                    state.DefenceDirs.Add(to);
                    state.DefenceWeights.Add(1f);
                    return;
                }
            }
            float2 enemy = EnemyDirectionPoint(ai, view, state);
            int start = state.RegionAt(state.Home);
            if (ai.Difficulty.DefendsChokepoints && start >= 0 && view.Lanes.Length > 0)
            {
                AiRegion home = view.Regions[start];
                for (int pass = 0; pass < play.MaxDefendedSpots; pass++)
                {
                    float best = float.MaxValue;
                    float2 bestSpot = default, bestDir = default;
                    foreach (AiLane lane in view.Lanes)
                    {
                        int other = lane.A == start ? lane.B : lane.B == start ? lane.A : -1;
                        if (other < 0 || other >= view.Regions.Length) continue;
                        float2 dir = math.normalizesafe((float2)(view.Regions[other].Centre - home.Centre));
                        float2 spot = (float2)home.Centre + dir * (home.Radius + play.DefenceDistance);
                        if (Contains(state.DefenceSpots, spot)) continue;
                        float score = math.distance(spot, enemy);
                        if (score < best) { best = score; bestSpot = spot; bestDir = dir; }
                    }
                    if (best == float.MaxValue) break;
                    state.DefenceSpots.Add(bestSpot);
                    state.DefenceDirs.Add(bestDir);
                }
            }
            if (state.DefenceSpots.Count > 0) { while (state.DefenceWeights.Count < state.DefenceSpots.Count) state.DefenceWeights.Add(1f); return; }
            float2 d = math.normalizesafe(enemy - state.Home, new float2(1f, 0f));
            state.DefenceSpots.Add(state.Home + d * (state.SizeOf(BuildingType.Base).x + play.DefenceSpread));
            state.DefenceDirs.Add(d);
            state.DefenceWeights.Add(1f);
        }

        /// <summary>
        /// v0.21 §5: where it expects attacks on its HQ to come from: the most threatened lane into its HQ's region, else the
        /// nearest known enemy base (or the map's centre).
        /// </summary>
        internal static float2 ThreatPoint(AiContext ai, TeamView view, AiState state)
        {
            int home = state.RegionAt(state.Home);
            foreach (ThreatAxes.Axis a in ai.Board.Axes.Axes)
                if (a.Region == home) return a.Spot;
            return EnemyDirectionPoint(ai, view, state);
        }

        private static bool Contains(List<float2> spots, float2 spot)
        {
            foreach (float2 s in spots) if (math.distancesq(s, spot) < 4f) return true;
            return false;
        }

        /// <summary>Where it expects the enemy: the nearest known enemy base, else the map's centre.</summary>
        internal static float2 EnemyDirectionPoint(AiContext ai, TeamView view, AiState state)
        {
            float best = float.MaxValue;
            float2 at = new float2(view.Width, view.Height) * 0.5f;
            foreach (EnemyBase b in ai.Board.EnemyBases.Values)
            {
                float d = math.distancesq((float2)b.Anchor, state.Home);
                if (d < best) { best = d; at = b.Anchor; }
            }
            return at;
        }

        // ---- serving requests ----

        /// <summary>What happened to requests each think, summed: why one wasn't placed, or how it was.</summary>
        private readonly long[] outcomes = new long[8];
        private static readonly string[] OutcomeNames = { "money", "upkeep", "buildingShare", "retryWait", "searching", "notFound", "plot", "search" };
        internal string RequestOutcomes()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < outcomes.Length; i++) sb.Append(i > 0 ? " " : "").Append(OutcomeNames[i]).Append('=').Append(outcomes[i]);
            return sb.ToString();
        }

        private void ServeRequests(AiContext ai, AiState state)
        {
            List<BuildRequest> requests = state.BuildRequests;
            if (requests.Count > 1) requests.Sort(HighestFirst);
            int tries = ai.Config.Play.PlacementTriesPerThink;
            requestKeys.Clear();
            foreach (BuildRequest r in requests)
            {
                requestKeys.Add(r.Key);
                if (failedUntil.TryGetValue(r.Key, out double until) && ai.Now < until) { outcomes[3]++; continue; }
                float cost = state.CostOf(r.Type), upkeep = state.UpkeepOf(r.Type);
                // A Miner adds no upkeep and pays for itself in seconds: it may use the upkeep reserve (an AI whose upkeep
                // has caught up with its income would otherwise never afford the Miners that free it).
                bool earner = r.Type == BuildingType.Miner && upkeep <= 0f;
                if (earner ? !state.TrySpendEarner(cost) : !state.TrySpendBuilding(cost, upkeep))
                {
                    outcomes[state.Free < cost ? 0 : !state.MayAddUpkeep(upkeep) ? 1 : 2]++;
                    if (r.Save && state.MayAddUpkeep(upkeep) && state.MayAddBuildingUpkeep(upkeep)) state.Reserve(cost); // saves up: nothing after it is bought
                    continue;
                }
                // v0.21 part 2 §7.1: its base layout's plot first.
                if (ai.Layouts.TryPlot(ai, r.Type, r.Near, r.Lane, out int2 plot))
                {
                    searches.Remove(r.Key);
                    outcomes[6]++;
                    ai.Propose(r.Priority, AiAction.PlaceBuilding(r.Type, plot, 0f), r.Key);
                    state.AddPending(r.Type, plot);
                    ai.Log.Add(ai.Now, AiLogKind.Place, "Builder", r.Key, plot, () => $"{r.Type} on its plot");
                    continue;
                }
                if (tries <= 0) continue; // paid for, searched next think
                int radius = (int)math.ceil(r.Radius);
                searches.TryGetValue(r.Key, out PlacementSearch search);
                if (!search.Same(r.Type, r.Near, radius, r.Gap)) search = PlacementSearch.Around(r.Type, r.Near, radius, r.Gap);
                SearchResult result = state.Placement.Search(ref search, ref tries, out int2 anchor, out float rotation);
                if (result == SearchResult.Searching) { outcomes[4]++; searches[r.Key] = search; continue; }
                searches.Remove(r.Key);
                if (result == SearchResult.NotFound)
                {
                    outcomes[5]++;
                    state.Release(cost, earner ? 0f : upkeep, building: !earner);
                    failedUntil[r.Key] = ai.Now + ai.Config.Play.SearchRetrySeconds;
                    // No Miner spot and no gem left to explore there: that area is full (saturation, expansions).
                    if (!Explore(ai, state, r) && r.Type == BuildingType.Miner) state.SaturatedUntil[r.Key] = ai.Now + ai.Config.Play.SaturatedSeconds;
                    continue;
                }
                outcomes[7]++;
                ai.Propose(r.Priority, AiAction.PlaceBuilding(r.Type, anchor, rotation), r.Key);
                state.AddPending(r.Type, anchor);
                ai.Log.Add(ai.Now, AiLogKind.Place, "Builder", r.Key, anchor, () => $"{r.Type} by search");
            }
            // Forget searches nobody asks for any more.
            stale.Clear();
            foreach (int key in searches.Keys) if (!requestKeys.Contains(key)) stale.Add(key);
            foreach (int key in stale) searches.Remove(key);
        }

        /// <summary>
        /// No spot on the ground it has seen: an idle Builder walks to the nearest ground in the request's area its side
        /// hasn't explored (for a Miner, beside the nearest gem it knows of from the map, as every client does).
        /// </summary>
        /// <returns>False when there is no unexplored ground (or gem) left in the area to explore.</returns>
        private bool Explore(AiContext ai, AiState state, in BuildRequest r)
        {
            TeamView view = ai.View;
            int radius = (int)math.ceil(r.Radius);
            int2 goal = default;
            bool found = false;
            for (int ring = 0; ring <= radius && !found; ring++)
                for (int i = 0, n = ring == 0 ? 1 : 8 * ring; i < n && !found; i++)
                {
                    int2 t = r.Near + Placement.RingOffset(ring, i);
                    if (state.Placement.Explored(t)) continue;
                    TileType kind = view.TileAt(t);
                    if (r.Type == BuildingType.Miner ? TileRules.IsGem(kind) : kind == TileType.Ground) { goal = t; found = true; }
                }
            if (!found) return false;
            if (state.IdleBuilders.Count == 0) return true;
            Pick(view, state, (float2)goal + 0.5f, 1);
            if (ids.Count == 0) return true;
            goal = state.GroundNear((float2)goal + 0.5f, 3);
            ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.Move, goal), AiKeys.Of(AiKeys.Expand, r.Key));
            return true;
        }

        // ---- Builders ----

        private void AssignBuilders(AiContext ai, TeamView view, AiState state)
        {
            AiPlayConfig play = ai.Config.Play;
            if (state.IdleBuilders.Count == 0) return;
            float reach = ai.Game.Siege.WorkReach + 1.5f;
            // Miners first (income), then producers and the rest, defences last; nearest its HQ first within a rank.
            order.Clear();
            order.AddRange(state.Blueprints);
            if (order.Count > 1)
            {
                float2 home = state.Home;
                order.Sort((a, b) =>
                {
                    AiBuilding x = view.Buildings[a], y = view.Buildings[b];
                    int rx = Rank(x.Type), ry = Rank(y.Type);
                    if (rx != ry) return rx.CompareTo(ry);
                    return math.distancesq((float2)x.Anchor, home).CompareTo(math.distancesq((float2)y.Anchor, home));
                });
            }
            bool earlyDone = false;
            foreach (int index in order)
            {
                if (state.IdleBuilders.Count == 0) return;
                AiBuilding b = view.Buildings[index];
                // 2026-11-24: overdue wall blueprints come after the Miners, before everything else.
                if (!earlyDone && Rank(b.Type) > 0) { earlyDone = true; EarlyWalls(ai, view, state, reach); if (state.IdleBuilders.Count == 0) return; }
                if (assignedAt.TryGetValue(b.Id, out double at) && ai.Now - at < play.AssignSeconds) continue;
                float2 centre = state.CentreOf(b);
                int2 size = state.SizeOf(b.Type);
                int working = 0;
                foreach (int i in state.Builders)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (u.HasOrder && FootprintDistance(u.OrderGoal, b.Anchor, size) <= reach) working++;
                }
                int need = play.BuildersPerBlueprint - working;
                if (need <= 0) continue;
                Pick(view, state, centre, need);
                if (ids.Count == 0) continue;
                ai.Propose(AiPriority.High, AiAction.OrderUnits(ids, OrderKind.Build, b.Anchor), AiKeys.Of(AiKeys.Build, b.Id));
                assignedAt[b.Id] = ai.Now;
                BlueprintRecord rec = Record(b, ai.Now);
                rec.AssignedAt = ai.Now;
                rec.SeenOnTheWay = false;
                foreach (int id in ids) rec.Builders.Add(id);
                ai.Log.Add(ai.Now, AiLogKind.Order, "Builder", b.Id, b.Anchor, () => $"{ids.Count} Builder(s) to {b.Type} {b.Id}");
            }
            if (!earlyDone) EarlyWalls(ai, view, state, reach);
            // Its wall blueprints, one Builder per segment.
            for (int i = wallTiles.Count - 1; i >= 0 && state.IdleBuilders.Count > 0; i--)
            {
                int2 t = wallTiles[i];
                TileType kind = view.TileAt(t);
                if (kind != TileType.WallBlueprint)
                {
                    if (kind == TileType.PlayerWall || kind == TileType.Wall || TileRules.IsGem(kind)) wallTiles.RemoveAt(i);
                    continue;
                }
                int key = AiKeys.Of(AiKeys.Wall, t.x, t.y);
                if (assignedAt.TryGetValue(key, out double at) && ai.Now - at < play.AssignSeconds) continue;
                Pick(view, state, (float2)t + 0.5f, 1);
                if (ids.Count == 0) break;
                ai.Propose(AiPriority.Building, AiAction.OrderUnits(ids, OrderKind.Build, t), key);
                assignedAt[key] = ai.Now;
            }
            // Repairs: a damaged, finished building out of danger.
            for (int i = 0; i < view.Buildings.Count && state.IdleBuilders.Count > 0; i++)
            {
                AiBuilding b = view.Buildings[i];
                if (b.OwnerId != ai.Owner || b.Ghost || b.Progress < 100 || b.MaxHealth <= 0 || b.Health >= b.MaxHealth * play.RepairBelow) continue;
                if (ai.Board.Threats.TryGetValue(b.Id, out Threat threat) && ai.Now - threat.LastSeen < play.AssignSeconds) continue;
                int key = AiKeys.Of(AiKeys.Repair, b.Id);
                if (assignedAt.TryGetValue(key, out double at) && ai.Now - at < play.AssignSeconds) continue;
                Pick(view, state, state.CentreOf(b), 1);
                if (ids.Count == 0) break;
                ai.Propose(AiPriority.Normal - 5f, AiAction.OrderUnits(ids, OrderKind.Repair, b.Anchor), key);
                assignedAt[key] = ai.Now;
            }
            // v0.21 §4.2: its damaged walls, out of danger.
            if (state.IdleBuilders.Count > 0)
                foreach (KeyValuePair<int, AiWall> w in view.Walls)
                {
                    if (state.IdleBuilders.Count == 0) break;
                    if (w.Value.OwnerId != ai.Owner || w.Value.Health >= play.RepairBelow * 100f) continue;
                    int2 t = new int2(w.Key % view.Width, w.Key / view.Width);
                    int key = AiKeys.Of(AiKeys.Repair, t.x, t.y + 65536);
                    if (assignedAt.TryGetValue(key, out double at) && ai.Now - at < play.AssignSeconds * 4f) continue;
                    bool danger = false;
                    float r2 = play.ArmyRadius * play.ArmyRadius;
                    foreach (AiUnit u in view.OtherUnits)
                        if (view.IsEnemy(u.OwnerId) && math.distancesq(u.Position, (float2)t + 0.5f) <= r2) { danger = true; break; }
                    if (danger) continue;
                    Pick(view, state, (float2)t + 0.5f, 1);
                    if (ids.Count == 0) break;
                    ai.Propose(AiPriority.Normal - 6f, AiAction.OrderUnits(ids, OrderKind.Repair, t), key);
                    assignedAt[key] = ai.Now;
                }
            if (assignedAt.Count > 512) assignedAt.Clear();
        }

        private readonly List<int> order = new List<int>(16);

        private static int Rank(BuildingType t) => t == BuildingType.Miner ? 0 : IsDefence(t) ? 2 : 1;

        /// <summary>Fills <see cref="ids"/> with up to <paramref name="count"/> idle Builders nearest a point, taking them off the idle list.</summary>
        private void Pick(TeamView view, AiState state, float2 at, int count)
        {
            ids.Clear();
            for (int n = 0; n < count && state.IdleBuilders.Count > 0; n++)
            {
                int best = -1;
                float bestD = float.MaxValue;
                for (int k = 0; k < state.IdleBuilders.Count; k++)
                {
                    AiUnit u = view.OwnUnits[state.IdleBuilders[k]];
                    if (!state.MayWork(u.Id, at)) continue; // v0.21 part 3 §6: claimed by an expansion elsewhere
                    float d = math.distancesq(u.Position, at);
                    if (d < bestD) { bestD = d; best = k; }
                }
                if (best < 0) return;
                ids.Add(view.OwnUnits[state.IdleBuilders[best]].Id);
                state.IdleBuilders.RemoveAt(best);
            }
        }
    }
}
