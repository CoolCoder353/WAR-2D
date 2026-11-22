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
    public sealed class BuilderManager : IAiManager
    {
        private readonly Dictionary<int, PlacementSearch> searches = new Dictionary<int, PlacementSearch>();
        private readonly Dictionary<int, double> failedUntil = new Dictionary<int, double>();
        private readonly Dictionary<int, double> assignedAt = new Dictionary<int, double>();
        private readonly HashSet<int> requestKeys = new HashSet<int>();
        private readonly List<int> stale = new List<int>();
        private readonly List<int> ids = new List<int>(8);
        private readonly List<int2> wallTiles = new List<int2>(64);
        private readonly HashSet<long> walledSpots = new HashSet<long>();
        /// <summary>v0.21 §4.2: every wall tile it planned, to put back when destroyed.</summary>
        private readonly HashSet<int2> plannedWalls = new HashSet<int2>();
        /// <summary>v0.21 §4.2: the planned wall tiles it has seen stand (a wall); one that is ground again was destroyed.</summary>
        private readonly HashSet<int2> stoodWalls = new HashSet<int2>();
        private readonly List<int2> wallScratch = new List<int2>(64);
        private double nextWallCheck;
        /// <summary>Wall tiles it has put back (dev reads).</summary>
        public int RebuiltWalls { get; private set; }
        /// <summary>Planned wall tiles, and those it has seen stand (dev reads).</summary>
        public int PlannedWalls => plannedWalls.Count;
        public int StoodWalls => stoodWalls.Count;
        /// <summary>When it last proposed each wall line (a proposal the budget dropped is tried again).</summary>
        private readonly Dictionary<long, double> wallTriedAt = new Dictionary<long, double>();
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
            // v0.21 §4.2: destroyed wall tiles first (a few resources each), before requests claim the money.
            foreach (int2 t in plannedWalls) if (view.TileAt(t) == TileType.PlayerWall) stoodWalls.Add(t);
            if (ai.Now >= nextWallCheck) { RebuildWalls(ai, view, state); nextWallCheck = ai.Now + ai.Config.Warpath.WallCheckSeconds; }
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
                    if (state.Strategy == AiStrategy.Tech)
                        foreach (BuildingType t in ProducerOrder)
                            if (ai.Style.Producers.TryGetValue(t, out int w) && w > 0 && state.BuildingCount[(int)t] == 0) { next = t; lowest = 0f; break; }
                    if (next != BuildingType.None)
                        state.Want(WantCategory.Production, next, hq, play.BaseRadius, 1f - lowest, AiKeys.Of(AiKeys.Place, (int)next), play.BuildingGap);
                }
            }
            if (!HasProducer(state)) return;
            bool hold = state.Strategy == AiStrategy.Hold || state.Strategy == AiStrategy.Recover;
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
                if (have < spotTurrets)
                {
                    state.Want(WantCategory.Defence, BuildingType.GunTurret, at, spread, (1f - (float)have / spotTurrets) * math.max(0.4f, weight),
                        AiKeys.Of(AiKeys.Place, (int)BuildingType.GunTurret, s), lane: HomeLane(ai, s), urgency: urgency);
                    continue;
                }
                // v0.21 §4.2: once its turret stands, the wall across the lane (a Mine or Jammer it can't place never holds it up).
                if (walls && s < ai.Style.WallLanes)
                {
                    float2 line = ai.Style.HoldsChokes && s == 0 ? spot + dir * ahead : where + dir * ahead;
                    Wall(ai, state, line, dir, s, 0);
                    // Fortifying (§7.1): more lines behind the first, while money piles up.
                    if (state.Fortify)
                        for (int layer = 1; layer < ai.Style.MaxWallLayers; layer++) Wall(ai, state, line - dir * 2f * layer, dir, s, layer);
                }
                if (state.CountNear(BuildingType.Mine, front, spread) < spotBombs)
                    state.Want(WantCategory.Defence, BuildingType.Mine, (int2)math.floor(front), spread, 0.4f, AiKeys.Of(AiKeys.Place, (int)BuildingType.Mine, s));
                else if (state.CountNear(BuildingType.Jammer, back, spread + 2f) < jammers)
                    state.Want(WantCategory.Defence, BuildingType.Jammer, (int2)math.floor(back), spread, 0.4f, AiKeys.Of(AiKeys.Place, (int)BuildingType.Jammer, s), play.BuildingGap);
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
                for (int t = 0; t < model.Peak.Length; t++)
                {
                    if (model.Peak[t] <= 0f || (UnitType)t == UnitType.Builder) continue;
                    all += model.Peak[t];
                    UnitConfig c = ai.State.UnitOf((UnitType)t);
                    if (c != null && c.Armour == TargetClass.LightUnit) light += model.Peak[t];
                }
            }
            return all > 0 && light >= all * ai.Config.Play.LightTurretShare;
        }

        /// <summary>
        /// A wall line across the lane at a spot, leaving <c>WallGap</c> tiles open in the middle, once per spot and
        /// <paramref name="layer"/> (v0.21: extra lines behind the first while it fortifies). Its tiles are remembered, to
        /// be put back when destroyed.
        /// </summary>
        internal void Wall(AiContext ai, AiState state, float2 spot, float2 dir, int index, int layer)
        {
            long key = ((long)(index * 8 + layer) << 32) | (uint)state.Hq.Id;
            if (walledSpots.Contains(key)) return;
            // Walls are straight lines (horizontal, vertical or diagonal): snap the line across the lane to 45 degrees.
            float angle = math.atan2(dir.y, dir.x) + math.PI / 2f;
            float step = math.PI / 4f;
            angle = math.round(angle / step) * step;
            int2 across = new int2((int)math.round(math.cos(angle)), (int)math.round(math.sin(angle)));
            int half = 0;
            foreach (AiLane lane in ai.View.Lanes) half = math.max(half, lane.Width);
            half = math.max(3, half / 2 + 2);
            int gap = ai.Config.Play.WallGap;
            int2 centre = (int2)math.floor(spot);
            int2 a0 = centre + across * half, a1 = centre + across * ((gap + 1) / 2);
            int2 b0 = centre - across * (gap / 2 + 1), b1 = centre - across * half;
            float cost = ai.Game.Siege.WallCost * (2 * half - gap);
            wallScratch.Clear();
            WallRules.Line(a0, a1, wallScratch);
            WallRules.Line(b0, b1, wallScratch);
            // Done once its wall (or a blueprint of it) stands on the line; until then a dropped proposal is tried again.
            foreach (int2 t in wallScratch)
            {
                TileType kind = ai.View.TileAt(t);
                if (kind == TileType.WallBlueprint || kind == TileType.PlayerWall) { walledSpots.Add(key); return; }
            }
            if (wallTriedAt.TryGetValue(key, out double tried) && ai.Now - tried < ai.Config.Brain.ProposalWaitSeconds + ai.Config.Play.AssignSeconds) return;
            if (!state.TrySpend(cost, 0f)) return;
            ai.Propose(AiPriority.Low + 10f, AiAction.PlaceWall(a0, a1), AiKeys.Of(AiKeys.Wall, index * 8 + layer, 0));
            ai.Propose(AiPriority.Low + 10f, AiAction.PlaceWall(b0, b1), AiKeys.Of(AiKeys.Wall, index * 8 + layer, 1));
            wallTriedAt[key] = ai.Now;
            foreach (int2 t in wallScratch)
            {
                if (!wallTiles.Contains(t)) wallTiles.Add(t);
                // Only floor it planned on: a tile of rock in the line was never going to be wall.
                if (TileRules.IsFloor(ai.View.TileAt(t))) plannedWalls.Add(t);
            }
        }

        /// <summary>
        /// v0.21 §4.2: wall tiles it planned that are ground again (destroyed) are put back, a few at a time, once no enemy it
        /// sees is near them and it can pay.
        /// </summary>
        private void RebuildWalls(AiContext ai, TeamView view, AiState state)
        {
            if (stoodWalls.Count == 0) return;
            float r2 = ai.Config.Play.ArmyRadius * ai.Config.Play.ArmyRadius;
            int put = 0;
            wallScratch.Clear();
            foreach (int2 t in stoodWalls)
            {
                if (put >= 8) break;
                if (view.TileAt(t) != TileType.Ground || state.Placement.IsUsed(t)) continue;
                bool danger = false;
                foreach (AiUnit u in view.OtherUnits)
                    if (view.IsEnemy(u.OwnerId) && math.distancesq(u.Position, (float2)t + 0.5f) <= r2) { danger = true; break; }
                if (danger || !state.TrySpend(ai.Game.Siege.WallCost, 0f)) continue;
                RebuiltWalls++;
                ai.Propose(AiPriority.Normal, AiAction.PlaceWall(t, t), AiKeys.Of(AiKeys.Wall, t.x, t.y + 65536));
                if (!wallTiles.Contains(t)) wallTiles.Add(t);
                wallScratch.Add(t);
                put++;
            }
            // Put back: it counts as standing again once it sees the wall.
            foreach (int2 t in wallScratch) stoodWalls.Remove(t);
        }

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

        private void ServeRequests(AiContext ai, AiState state)
        {
            List<BuildRequest> requests = state.BuildRequests;
            if (requests.Count > 1) requests.Sort(HighestFirst);
            int tries = ai.Config.Play.PlacementTriesPerThink;
            requestKeys.Clear();
            foreach (BuildRequest r in requests)
            {
                requestKeys.Add(r.Key);
                if (failedUntil.TryGetValue(r.Key, out double until) && ai.Now < until) continue;
                float cost = state.CostOf(r.Type), upkeep = state.UpkeepOf(r.Type);
                // A Miner adds no upkeep and pays for itself in seconds: it may use the upkeep reserve (an AI whose upkeep
                // has caught up with its income would otherwise never afford the Miners that free it).
                bool earner = r.Type == BuildingType.Miner && upkeep <= 0f;
                if (earner ? !state.TrySpendEarner(cost) : !state.TrySpendBuilding(cost, upkeep))
                {
                    if (r.Save && state.MayAddUpkeep(upkeep) && state.MayAddBuildingUpkeep(upkeep)) state.Reserve(cost); // saves up: nothing after it is bought
                    continue;
                }
                // v0.21 part 2 §7.1: its base layout's plot first.
                if (ai.Layouts.TryPlot(ai, r.Type, r.Near, r.Lane, out int2 plot))
                {
                    searches.Remove(r.Key);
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
                if (result == SearchResult.Searching) { searches[r.Key] = search; continue; }
                searches.Remove(r.Key);
                if (result == SearchResult.NotFound)
                {
                    state.Release(cost, earner ? 0f : upkeep, building: !earner);
                    failedUntil[r.Key] = ai.Now + ai.Config.Play.SearchRetrySeconds;
                    // No Miner spot and no gem left to explore there: that area is full (saturation, expansions).
                    if (!Explore(ai, state, r) && r.Type == BuildingType.Miner) state.SaturatedUntil[r.Key] = ai.Now + ai.Config.Play.SaturatedSeconds;
                    continue;
                }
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
            foreach (int index in order)
            {
                if (state.IdleBuilders.Count == 0) return;
                AiBuilding b = view.Buildings[index];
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
                ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.Build, t), key);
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
                    float d = math.distancesq(view.OwnUnits[state.IdleBuilders[k]].Position, at);
                    if (d < bestD) { bestD = d; best = k; }
                }
                ids.Add(view.OwnUnits[state.IdleBuilders[best]].Id);
                state.IdleBuilders.RemoveAt(best);
            }
        }
    }
}
