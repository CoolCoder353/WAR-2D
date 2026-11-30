using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Builder (spec §5.3, plan Task 7; v0.21.3 §6.4: an executor). It decides nothing to build of its own: it carries out
    /// the commander's <c>Place</c> steps (a building on the step's plot, else another free plot of its kind in the
    /// objective's layout, else a placement search round the step's tile; a wall line with its part-3 retries, rests and
    /// looks) and <c>ClaimBuilders</c> steps (Builders claimed and walked to a place). Its reflexes: the HQ placed while HQs
    /// are placed (<see cref="PlaceHq"/>), idle Builders go to its blueprints and wall blueprints (an <c>Idle</c> mistake
    /// leaves a newly idle Builder unnoticed for a few seconds), Builders repair damaged buildings and walls out of danger,
    /// and stuck or unreachable blueprints are cancelled.
    /// </summary>
    public sealed class BuilderManager : IAiManager, IAiSections, IStepExecutor
    {
        private readonly Dictionary<int, double> assignedAt = new Dictionary<int, double>();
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
            // v0.21.3 §6.4: the commander runs first, so its Place steps search first with this think's budget; the reflexes
            // here get what they left (review M5).
            FreshTries(ai);
            if (view.State == GameState.PlacingHQ) { PlaceHq(ai, view, state); return; }
            if (view.State != GameState.Playing || !state.HasHq) return;
            FilterIdle(ai);
            idleFilteredAt = ai.Now;
            state.BaseRegions.Clear();
            int homeRegion = state.RegionAt(state.Home);
            if (homeRegion >= 0) state.BaseRegions.Add(homeRegion);
            foreach (int r in state.ForwardRegions) if (r != homeRegion && !state.BaseRegions.Contains(r)) state.BaseRegions.Add(r);
            ai.Board.Axes.Observe(ai, state.BaseRegions);
            if (ai.Now >= nextSpots) { FindDefenceSpots(ai, view, state); nextSpots = ai.Now + ai.Config.Play.ReplanSeconds; }
            PruneClaims(ai, state); // before the layouts: the regions its plans took are claimed (their layouts drawn)
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); ai.Layouts.Update(ai); Part("layouts", _t); } // v0.21 part 2 §7.1: its bases' plots and corridors
            ExpansionPackages.Track(ai, state); // readouts only (claim and first-turret times)
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); KeepMiners(ai, state); Part("miners", _t); }
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); KeepProducers(ai, state); Part("producers", _t); }
            HoldLookers(ai, view, state);
            KeepFinishedWalls(ai, state);
            // v0.21 part 3 §13: the wall lines its wall steps want this think finished and kept (missing tiles placed,
            // unwanted blueprints removed). v0.21.3: a line is wanted only by a running wall step (RunWall).
            if (ai.Now >= nextWallCheck) { { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); KeepWalls(ai, view, state); Part("walls", _t); } nextWallCheck = ai.Now + ai.Config.Warpath.WallCheckSeconds; }
            wantedWalls.Clear();
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); CancelStuck(ai, view, state); Part("stuck", _t); }
            { long _t = System.Diagnostics.Stopwatch.GetTimestamp(); AssignBuilders(ai, view, state); Part("assign", _t); }
            PruneJobs(ai);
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

        /// <summary>
        /// v0.21 part 3 §13: wants a layout's wall line this round; returns its tiles not yet a wall (0: finished).
        /// <see cref="KeepWalls"/> places what is missing.
        /// </summary>
        internal int WantWall(AiContext ai, BaseLayout layout, WallLine line) => WantWall(ai, layout, line, out _);

        /// <summary>As <see cref="WantWall(AiContext, BaseLayout, WallLine)"/>; <paramref name="key"/> is the key the line is wanted under.</summary>
        internal int WantWall(AiContext ai, BaseLayout layout, WallLine line, out long key)
        {
            // A line already started (a blueprint or a wall on it) stays where it is when the layout is redrawn.
            long lane = ((long)(layout.Region + 1) << 8) | (uint)(line.Lane & 0xFF);
            if (laneLines.TryGetValue(lane, out WallLine kept) && kept != line && Started(ai.View, kept)) line = kept;
            else laneLines[lane] = line;
            key = WallKey(layout, line);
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
            into.Add($"{ai.State.Builders.Count} of {ai.Difficulty.Builders} Builders");
            into.Add($"{ai.State.IdleBuilders.Count} idle, {ai.State.ClaimedBuilders.Count} claimed (expansions and plans)");
            into.Add($"walls: {WallsFinished} of {WallsWanted} lines finished, {WallTilesMissing} tile(s) missing, {RebuiltWalls} put back, {WallsRemoved} unwanted removed");
            return "Builders and walls";
        }

        /// <summary>The wall lines it wants (dev reads, the overlay).</summary>
        internal IEnumerable<WallLine> WantedWallLines => placedWalls.Values;

        // ---- the HQ (a reflex; v0.21.3: moved here from the Opening manager) ----

        private int chosenSite = -2; // -2: not scored yet; -1: no options (dev seats, scene maps)
        private PlacementSearch hqSearch;

        /// <summary>The start option it chose for its HQ (a start site index), or -1.</summary>
        public int ChosenSite => chosenSite;

        /// <summary>
        /// While HQs are placed: scores its dealt start options (gems and open ground around each, rich fields in reach,
        /// closeness to its teammates' picks) and places its HQ in the best one through <see cref="PlayerActions.PlaceHq"/>,
        /// at once (well before the pick deadline). With nothing found there, the next option.
        /// </summary>
        private void PlaceHq(AiContext ai, TeamView view, AiState state)
        {
            if (state.HasHq || state.HqPending) return;
            if (chosenSite == -2) chosenSite = BestOption(ai, view);
            int2 centre;
            int radius;
            if (chosenSite >= 0 && chosenSite < view.HqSites.Length)
            {
                centre = view.HqSites[chosenSite];
                radius = view.HqClearRadius;
            }
            else
            {
                // No options (a dev seat or a scene map): anywhere free, from the map's centre.
                centre = new int2(view.Width / 2, view.Height / 2);
                radius = math.max(view.Width, view.Height) / 2;
            }
            if (!hqSearch.Same(BuildingType.Base, centre, radius, 0)) hqSearch = PlacementSearch.Around(BuildingType.Base, centre, radius, 0);
            int tries = ai.Config.Play.PlacementTriesPerThink;
            SearchResult result = state.Placement.Search(ref hqSearch, ref tries, out int2 anchor, out _);
            if (result == SearchResult.NotFound)
            {
                // Nothing in the chosen option (blocked tries): the next best one, or start over.
                chosenSite = NextOption(view, chosenSite);
                hqSearch = default;
                return;
            }
            if (result != SearchResult.Found) return;
            ai.Propose(AiPriority.Critical, AiAction.PlaceHq(anchor), AiKeys.Of(AiKeys.Hq));
            state.AddPending(BuildingType.Base, anchor);
            hqSearch = default;
        }

        /// <summary>Its own option with the best score, or -1 when it has none.</summary>
        internal int BestOption(AiContext ai, TeamView view)
        {
            int best = -1;
            float bestScore = float.MinValue;
            foreach (AiStartOption o in view.StartOptions)
            {
                if (o.OwnerId != view.Owner) continue;
                float score = OptionScore(ai, view, o.Centre);
                if (score > bestScore) { bestScore = score; best = o.Site; }
            }
            return best;
        }

        private static int NextOption(TeamView view, int after)
        {
            bool passed = after < 0;
            foreach (AiStartOption o in view.StartOptions)
            {
                if (o.OwnerId != view.Owner) continue;
                if (passed) return o.Site;
                if (o.Site == after) passed = true;
            }
            foreach (AiStartOption o in view.StartOptions) if (o.OwnerId == view.Owner) return o.Site;
            return -1;
        }

        /// <summary>
        /// A start option's score from the generated map (static, as every client has it): gems and open ground within
        /// <c>OptionRadius</c>, expansions in reach (closer counts more), less distance to its teammates' picks.
        /// </summary>
        internal static float OptionScore(AiContext ai, TeamView view, int2 centre)
        {
            AiPlayConfig play = ai.Config.Play;
            int r = (int)math.ceil(play.OptionRadius);
            float r2 = play.OptionRadius * play.OptionRadius;
            float gems = 0f; // v0.17: a rich tile counts RichGemMultiplier gems
            int open = 0;
            for (int y = -r; y <= r; y++)
                for (int x = -r; x <= r; x++)
                {
                    if (x * x + y * y > r2) continue;
                    TileType t = view.TileAt(centre + new int2(x, y));
                    if (t == TileType.Gem) gems += 1f;
                    else if (t == TileType.RichGem) gems += ai.Game.Resources.RichGemMultiplier;
                    else if (t == TileType.Ground) open++;
                }
            float score = gems * play.OptionGemWeight + open * play.OptionOpenWeight;
            foreach (AiRegion region in view.Regions)
            {
                if (region.Kind != AiRegionKind.Expansion) continue;
                float d = math.distance(region.Centre, centre);
                if (d < play.OptionExpansionReach) score += play.OptionExpansionWeight * (1f - d / play.OptionExpansionReach);
            }
            float nearest = float.MaxValue;
            foreach (AiStartOption o in view.StartOptions)
                if (o.OwnerId != view.Owner && o.Picked) nearest = math.min(nearest, math.distance(o.Centre, centre));
            if (nearest < float.MaxValue) score -= nearest * play.OptionTeammateWeight;
            return score;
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

        /// <summary>What happened to requests each think, summed: why one wasn't placed, or how it was.</summary>
        private readonly long[] outcomes = new long[8];
        private static readonly string[] OutcomeNames = { "money", "upkeep", "buildingShare", "retryWait", "searching", "notFound", "plot", "search" };
        internal string RequestOutcomes()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < outcomes.Length; i++) sb.Append(i > 0 ? " " : "").Append(OutcomeNames[i]).Append('=').Append(outcomes[i]);
            return sb.ToString();
        }

        // ---- the executor (v0.21.3 §6.4) ----

        /// <summary>Seconds a placement job, a wall step or a parked blueprint may go without its step being run before it is forgotten.</summary>
        private const double JobForgetSeconds = 120.0;
        /// <summary>Tiles past a region's radius a Miner search covers (geometry: a Miner faces a gem at the region's edge).</summary>
        private const float MinerSearchMargin = 4f;
        /// <summary>Tiles round a claim's point within which its Builders' walk ends on open ground.</summary>
        private const int ClaimGroundRadius = 4;
        private const string IdleText = "an idle Builder";

        /// <summary>One Place step's placement: where it was proposed, the blueprint that came of it, its refusals and its search.</summary>
        private sealed class PlaceJob
        {
            public BuildingType Type;
            public int2 Anchor;
            public bool Proposed;
            public int BuildingId, Refusals;
            public double RetryAt = double.NegativeInfinity, LastRun;
            public PlacementSearch Search;
        }

        private readonly Dictionary<int, PlaceJob> jobs = new Dictionary<int, PlaceJob>();
        private readonly Dictionary<int, (long key, double at)> wallSteps = new Dictionary<int, (long, double)>(); // wall step handle -> its line's key, last run
        /// <summary>Wall lines whose step finished: kept wanted while their region is held (missing tiles put back, part 3's RebuiltWalls).</summary>
        private readonly Dictionary<long, (BaseLayout layout, WallLine line)> keptWalls = new Dictionary<long, (BaseLayout, WallLine)>();
        private readonly List<long> keptScratch = new List<long>(4);
        /// <summary>A started blueprint whose step was let go (its plan ended or switched), waiting for a step to adopt it.</summary>
        private struct ParkedBlueprint
        {
            public int Id, Region;
            public BuildingType Type;
            public double At;
        }

        /// <summary>
        /// Started blueprints of released steps: the next step that places the same type in the same region adopts one,
        /// whatever its objective (a method switch, or a Develop region after a Take region); those none adopts within
        /// <see cref="JobForgetSeconds"/> are cancelled (a shell no step finishes would stand half-built for good).
        /// </summary>
        private readonly List<ParkedBlueprint> parked = new List<ParkedBlueprint>(8);
        /// <summary>The Miner reflex's searches and retry times, by want key.</summary>
        private readonly Dictionary<int, PlacementSearch> minerSearches = new Dictionary<int, PlacementSearch>();
        private readonly Dictionary<int, double> minerRetryAt = new Dictionary<int, double>();
        private readonly HashSet<int> minerKeys = new HashSet<int>();
        private readonly Dictionary<int, double> claimSentAt = new Dictionary<int, double>();
        /// <summary>Stall fix 3 (F6): when each ClaimBuilders step (by handle) began its current try (once it held all its Builders: review minor 6).</summary>
        private readonly Dictionary<int, double> claimSince = new Dictionary<int, double>();
        /// <summary>Review minor 7: when each ClaimBuilders step (by handle) last ran, so housekeeping drops only stale entries.</summary>
        private readonly Dictionary<int, double> claimRan = new Dictionary<int, double>();

        /// <summary>Stall fix 3 (F6): ClaimBuilders steps that failed because their Builders didn't get there in time (dev reads).</summary>
        public int ClaimFailures { get; private set; }
        /// <summary>v0.21.3: claims given up because <c>ClaimLosses</c> of their Builders died, once per objective (dev reads).</summary>
        public int ClaimsGivenUp { get; private set; }
        private readonly Dictionary<int, double> noticedAt = new Dictionary<int, double>(); // Builder id -> when its idleness is noticed (Idle mistake)
        private readonly List<int> cancelIds = new List<int>(1), claimScratch = new List<int>(8);
        private int placeTries = -1;
        private double triesAt = double.NaN;
        private double idleFilteredAt = double.NaN;

        /// <summary>Place steps that failed: refused or without a spot <c>PlaceRefusals</c> times, or their blueprint lost (dev reads).</summary>
        public int PlaceStepsFailed { get; private set; }
        /// <summary>Placements for Place steps that never showed up: refused, or dropped by the action budget (dev reads).</summary>
        public int PlaceRefusals { get; private set; }
        /// <summary>Unstarted blueprints of steps whose plan ended, cancelled (dev reads).</summary>
        public int PlanEndCancels { get; private set; }

        /// <summary>v0.21.3 §6.4: it carries out Place (buildings and wall lines) and ClaimBuilders steps.</summary>
        public bool Handles(StepKind kind) => kind == StepKind.Place || kind == StepKind.ClaimBuilders;

        /// <summary>
        /// Carries a due or running step one think further. ClaimBuilders: <see cref="RunClaim"/>. A wall line (checked
        /// before any building lookup: <see cref="Step.Wall"/> is no building): <see cref="RunWall"/>. A building:
        /// <see cref="RunPlace"/>. The step's <see cref="Step.Handle"/> (its placement key) is a hash of the objective's id
        /// and the step's index in its plan.
        /// </summary>
        public StepState Run(AiContext ai, Objective o, Step s)
        {
            if (ai.View == null || ai.State == null) return StepState.Running;
            if (!(ai.Now == idleFilteredAt)) { FilterIdle(ai); idleFilteredAt = ai.Now; }
            FreshTries(ai);
            if (s.Handle == 0) s.Handle = HandleOf(o, s);
            if (s.Kind == StepKind.ClaimBuilders) return RunClaim(ai, o, s);
            if (s.IsWall) return RunWall(ai, o, s);
            return RunPlace(ai, o, s);
        }

        /// <summary>
        /// The placement search budget (<c>PlacementTriesPerThink</c>) is fresh at the first search of a think: the
        /// commander's Place steps (its dispatch runs before this manager thinks) search first, the reflexes after them with
        /// what is left. Before, it was reset in <see cref="Think"/>, after the dispatch, so a reflex's search spent the
        /// budget the next think's plan steps searched with (review M5).
        /// </summary>
        private void FreshTries(AiContext ai)
        {
            if (triesAt == ai.Now) return;
            triesAt = ai.Now;
            placeTries = ai.Config.Play.PlacementTriesPerThink;
        }

        /// <summary>
        /// Lets go of a step whose plan ended or switched: a claim's Builders are unclaimed; a wall line stops being wanted
        /// (its unstarted blueprint tiles are removed at the next wall check, unless another step wants the line); a
        /// building's blueprint that hasn't started is cancelled (<see cref="AiCancelReason.PlanEnded"/>), and one that has
        /// started is parked under the objective and its type, for the next plan's step of that type to adopt (a method
        /// switch mid-construction doesn't place a second one).
        /// </summary>
        public void Release(AiContext ai, Objective o, Step s)
        {
            if (s.Kind == StepKind.ClaimBuilders)
            {
                if (ai.State != null) Unclaim(ai.State, ClaimOf(o));
                claimSentAt.Remove(s.Handle);
                claimSince.Remove(s.Handle);
                claimRan.Remove(s.Handle);
                o.Committed = false;
                return;
            }
            if (s.IsWall)
            {
                if (wallSteps.TryGetValue(s.Handle, out (long key, double at) w)) { wallSteps.Remove(s.Handle); lastWanted.Remove(w.key); }
                return;
            }
            if (!jobs.TryGetValue(s.Handle, out PlaceJob j)) return;
            jobs.Remove(s.Handle);
            if (!j.Proposed || ai.View == null) return;
            int index = FindOwn(ai.View, ai.Owner, j);
            if (index < 0) return;
            LetGo(ai, ai.View.Buildings[index]);
        }

        /// <summary>A blueprint no step owns any more: parked for a step to adopt when started, else cancelled.</summary>
        internal void LetGo(AiContext ai, AiBuilding b)
        {
            if (b.Progress >= 100) return;
            if (b.Progress > 0)
            {
                parked.Add(new ParkedBlueprint { Id = b.Id, Type = b.Type, Region = ai.State.RegionAt((float2)b.Anchor), At = ai.Now });
                return;
            }
            CancelPlanEnded(ai, b.Id);
        }

        private void CancelPlanEnded(AiContext ai, int id)
        {
            cancelIds.Clear();
            cancelIds.Add(id);
            ai.Cancel(cancelIds, AiCancelReason.PlanEnded, AiPriority.High, AiKeys.Of(AiKeys.Cancel, 3, id));
            PlanEndCancels++;
        }

        /// <summary>A stable placement key for a step: its objective's id and its index in the plan.</summary>
        private static int HandleOf(Objective o, Step s)
        {
            int index = o.Plan != null ? o.Plan.Steps.IndexOf(s) : -1;
            return AiKeys.Of(AiKeys.Place, o.Id, 0x100000 | (index & 0xFFFFF));
        }

        /// <summary>The claim an objective's Builders are held under in <see cref="AiState.ClaimedBuilders"/> (the objective's id, negated).</summary>
        private static int ClaimOf(Objective o) => -math.max(1, o.Id);

        /// <summary>The area claimed Builders work in, and count as arrived within: the region's radius plus <c>ClaimMargin</c> (the Economy's expansions' too), else the base radius.</summary>
        private static float ClaimRadius(AiContext ai, Objective o) =>
            o.Region >= 0 && o.Region < ai.View.Regions.Length ? ai.View.Regions[o.Region].Radius + ai.Config.Commander.ClaimMargin : ai.Config.Play.BaseRadius;

        /// <summary>The layout a step's plots come from: the objective's region's (a draft while it isn't held, as its method saw), else the one holding the tile, else home.</summary>
        private static BaseLayout LayoutOf(AiContext ai, Objective o, int2 at) =>
            ai.Layouts.OfOrDraft(ai, o.Region) ?? ai.Layouts.At(at) ?? ai.Layouts.Home;

        /// <summary>
        /// ClaimBuilders: claims <c>Count</c> Builders for the objective (idle ones, nearest first, none looking at a wall
        /// line) and walks the ones not there yet to the step's tile together (again, a claimed Builder whose order points
        /// outside the area: stall fix 3, F6). Done when <c>Count</c> of them are within the claim area; failed when it has
        /// fewer Builders than that and can never queue enough (no HQ, or its difficulty's most Builders is fewer), or when
        /// they aren't all there by the walk (<c>Needs.Seconds</c>) × <c>MarchSlack</c> + <c>ScoutStopSeconds</c> from the
        /// try's start, the first think it holds them all (stall fix 3, F6: before, a claim that never got there held its
        /// objective, committed, until the cap; review minor 6);
        /// else running (the Builder need queues more). Claimed Builders take no work outside the area until the objective
        /// ends; while it has any, the objective is committed (§6.1). It also fails, at every run, once <c>ClaimLosses</c> of
        /// the objective's claimed Builders died (<see cref="ClaimLost"/>).
        /// </summary>
        private StepState RunClaim(AiContext ai, Objective o, Step s)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            int claim = ClaimOf(o);
            if (ClaimLost(ai, o, s, claim)) return StepState.Failed;
            float2 centre = (float2)s.At + 0.5f;
            float area = ClaimRadius(ai, o), area2 = area * area;
            state.ClaimAreas[claim] = (centre, area);
            // v0.21.3 §6.4: a region it takes is claimed like the Economy's expansions (its layout drawn, the readouts count it);
            // v0.21.4 §3.5: so is one it develops (its Miners topped up, a forward base once a producer stands there).
            if ((o.Kind == ObjectiveKind.TakeRegion || o.Kind == ObjectiveKind.DevelopRegion) && o.Region >= 0 && o.Region < view.Regions.Length && o.Region != state.RegionAt(state.Home))
            {
                state.PlanRegions[o.Region] = o.Id;
                if (!state.Claimed.Contains(o.Region)) state.Claimed.Add(o.Region);
            }
            int want = math.max(1, s.Count), have = 0, there = 0;
            ids.Clear();
            foreach (int i in state.Builders)
            {
                AiUnit u = view.OwnUnits[i];
                if (!state.ClaimedBuilders.TryGetValue(u.Id, out int c) || c != claim) continue;
                have++;
                if (math.distancesq(u.Position, centre) <= area2) there++;
                else if (u.Work == 0 && (!u.HasOrder || math.distancesq(u.OrderGoal, centre) > area2)) ids.Add(u.Id);
            }
            while (have < want)
            {
                int best = -1;
                float bestD = float.MaxValue;
                for (int k = 0; k < state.IdleBuilders.Count; k++)
                {
                    AiUnit u = view.OwnUnits[state.IdleBuilders[k]];
                    if (state.ClaimedBuilders.ContainsKey(u.Id) || lookers.ContainsKey(u.Id)) continue;
                    float d = math.distancesq(u.Position, centre);
                    if (d < bestD) { bestD = d; best = k; }
                }
                if (best < 0) break;
                AiUnit chosen = view.OwnUnits[state.IdleBuilders[best]];
                state.ClaimedBuilders[chosen.Id] = claim;
                state.IdleBuilders.RemoveAt(best);
                have++;
                if (math.distancesq(chosen.Position, centre) <= area2) there++;
                else ids.Add(chosen.Id);
            }
            o.Committed = have > 0;
            claimRan[s.Handle] = ai.Now;
            if (there >= want) { claimSince.Remove(s.Handle); claimRan.Remove(s.Handle); return StepState.Done; }
            // Review minor 6: the try's clock starts once it holds all its Builders: waiting for one to be made or come free
            // spends none of the walk's budget (a claim on a busy economy failed for want of an idle Builder).
            bool timed = claimSince.TryGetValue(s.Handle, out double since);
            if (!timed && have >= want) { claimSince[s.Handle] = since = ai.Now; timed = true; }
            float budget = s.Needs.Seconds * math.max(1f, ai.Config.Play.MarchSlack) + ai.Config.Play.ScoutStopSeconds;
            if (timed && ai.Now - since > budget)
            {
                claimSince.Remove(s.Handle);
                claimRan.Remove(s.Handle);
                claimSentAt.Remove(s.Handle);
                ClaimFailures++;
                int haveNow = have, thereNow = there;
                ai.Log.Add(ai.Now, AiLogKind.Order, "Builder", o.Id, s.At, () => $"claim of {o}: {thereNow} of {want} Builders there ({haveNow} claimed) after {budget:0} s, step failed");
                return StepState.Failed;
            }
            if (ids.Count > 0 && (!claimSentAt.TryGetValue(s.Handle, out double sent) || ai.Now - sent >= ai.Config.Play.AssignSeconds))
            {
                int2 goal = state.GroundNear(centre, ClaimGroundRadius);
                ai.Propose(AiPriority.Normal + 3f, AiAction.OrderUnits(ids, OrderKind.Move, goal), AiKeys.Of(AiKeys.Expand, s.Handle, 77));
                claimSentAt[s.Handle] = ai.Now;
                if (ai.Log.Enabled) LogClaim(ai, o, ids.Count, goal);
            }
            bool never = !state.HasHq || math.max(ai.Difficulty.Builders, ai.Difficulty.MaxBuilders) < want;
            if (have < want && state.Builders.Count + state.QueuedCount[(int)UnitType.Builder] < want && never) { claimSince.Remove(s.Handle); claimRan.Remove(s.Handle); return StepState.Failed; }
            return StepState.Running;
        }

        /// <summary>
        /// v0.21.3 (owner's ruling): a claim that keeps losing its Builders gives up. Once <c>ClaimLosses</c> of the objective's
        /// claimed Builders died (counted by the Economy manager in <see cref="AiState.ClaimDeaths"/>, over every try and
        /// method of the objective, since its claim is the objective's), the step lets its survivors go (no longer committed)
        /// and fails, then at every redo too: the plan check redoes it <c>StepFailLimit</c> times and switches method, the
        /// next method's claim fails as well, and the objective ends NoMethod. However it ends, its region is then avoided
        /// for <c>AvoidSeconds</c> (<see cref="Objective.ClaimLost"/>). The check runs in the step's dispatch, every think,
        /// so a Skip slip (which skips a plan check) only delays the redo and the switch, while the failed step sends and
        /// claims no Builder. Before, the step ran on and its Builder need had lost ones replaced, a claim a think, into a
        /// region an enemy held.
        /// </summary>
        private bool ClaimLost(AiContext ai, Objective o, Step s, int claim)
        {
            AiState state = ai.State;
            if (!o.ClaimLost)
            {
                state.ClaimDeaths.TryGetValue(claim, out int dead);
                if (dead < math.max(1, ai.Config.Commander.ClaimLosses)) return false;
                o.ClaimLost = true;
                ClaimsGivenUp++;
                ai.Log.Add(ai.Now, AiLogKind.Order, "Builder", o.Id, s.At, () => $"claim of {o}: {dead} claimed Builders died, step failed (gives up)");
            }
            Unclaim(state, claim);
            claimSentAt.Remove(s.Handle);
            claimSince.Remove(s.Handle);
            claimRan.Remove(s.Handle);
            o.Committed = false;
            return true;
        }

        /// <summary>
        /// Stall fix 3 (F6): what a ClaimBuilders step's Builders are doing, for the commander's deadline note: how many it holds,
        /// how many stand in the area, how many of its claimed Builders died, and the nearest one's distance from the area.
        /// </summary>
        public string ClaimNote(AiContext ai, Objective o, Step s)
        {
            if (ai.View == null || ai.State == null) return "";
            AiState state = ai.State;
            int claim = ClaimOf(o), have = 0, there = 0;
            float2 centre = (float2)s.At + 0.5f;
            float area = ClaimRadius(ai, o), nearest = float.MaxValue;
            foreach (int i in state.Builders)
            {
                AiUnit u = ai.View.OwnUnits[i];
                if (!state.ClaimedBuilders.TryGetValue(u.Id, out int c) || c != claim) continue;
                have++;
                float d = math.distance(u.Position, centre);
                if (d <= area) there++;
                nearest = math.min(nearest, math.max(0f, d - area));
            }
            state.ClaimDeaths.TryGetValue(claim, out int dead);
            return $"claimed {have}, there {there}, died {dead}{(have > 0 && there < have ? $", nearest {nearest:0} tiles out" : "")}";
        }

        /// <summary>
        /// A wall line step: the objective's layout's wall line on the step's lane (<c>Count</c>), else the line whose centre is
        /// the step's tile, else the nearest (a redraw may move it a little), is wanted this think; <see cref="KeepWalls"/>
        /// places what is missing with its retries, refusal rests and looks. Done when every tile is a wall (the line is then
        /// kept wanted while its region is held: <see cref="KeepFinishedWalls"/>); failed when the layout has no wall line.
        /// </summary>
        private StepState RunWall(AiContext ai, Objective o, Step s)
        {
            BaseLayout layout = LayoutOf(ai, o, s.At);
            WallLine line = layout == null ? null : s.Count >= 0 && s.Count < layout.Walls.Count && layout.Walls[s.Count] != null ? layout.Walls[s.Count] : layout.WallNear(s.At);
            if (line == null) { wallSteps.Remove(s.Handle); return StepState.Failed; }
            int missing = WantWall(ai, layout, line, out long key);
            if (missing > 0) { wallSteps[s.Handle] = (key, ai.Now); return StepState.Running; }
            wallSteps.Remove(s.Handle);
            keptWalls[key] = (layout, line);
            return StepState.Done;
        }

        /// <summary>
        /// v0.21.3 §6.4 (reflex): a wall line whose step finished stays wanted while its region is held (home, or a held
        /// expansion), so tiles lost later are put back (part 3's RebuiltWalls); in a region no longer held it is let go.
        /// </summary>
        private void KeepFinishedWalls(AiContext ai, AiState state)
        {
            if (keptWalls.Count == 0) return;
            int home = state.RegionAt(state.Home);
            keptScratch.Clear();
            foreach (KeyValuePair<long, (BaseLayout layout, WallLine line)> k in keptWalls)
            {
                BaseLayout l = k.Value.layout;
                bool held = l.Home || l.Region == home || state.HeldExpansions.Contains(l.Region);
                if (!held) { keptScratch.Add(k.Key); continue; }
                WantWall(ai, l, k.Value.line);
            }
            foreach (long key in keptScratch) keptWalls.Remove(key);
        }

        /// <summary>
        /// A building step. Once proposed: its blueprint finished is done; its blueprint standing is running (the blueprint
        /// reflex keeps Builders on it); its blueprint gone (destroyed, cancelled as stuck) fails; a placement that never
        /// showed up (refused: its ground is kept out of the search a while; or dropped by the budget) is placed again, and
        /// fails at the <c>PlaceRefusals</c>th. Not yet proposed: <see cref="Place"/> (or, on its first run, a started
        /// blueprint parked for the objective by a method switch is adopted).
        /// </summary>
        private StepState RunPlace(AiContext ai, Objective o, Step s)
        {
            TeamView view = ai.View;
            if (!jobs.TryGetValue(s.Handle, out PlaceJob j) || j.Type != s.Building)
            {
                jobs[s.Handle] = j = new PlaceJob { Type = s.Building };
                Adopt(ai, s, j);
            }
            j.LastRun = ai.Now;
            if (j.Proposed)
            {
                int index = FindOwn(view, ai.Owner, j);
                if (index >= 0)
                {
                    AiBuilding b = view.Buildings[index];
                    j.BuildingId = b.Id;
                    if (b.Progress < 100) return StepState.Running;
                    jobs.Remove(s.Handle);
                    return StepState.Done;
                }
                if (j.BuildingId != 0) return Fail(ai, o, s, "its blueprint is gone");
                if (IsPending(ai.State, j.Type, j.Anchor)) return StepState.Running;
                j.Proposed = false;
                PlaceRefusals++;
                if (++j.Refusals >= ai.Config.Commander.PlaceRefusals) return Fail(ai, o, s, "refused");
            }
            if (ai.Now < j.RetryAt) { outcomes[3]++; return StepState.Running; }
            return Place(ai, o, s, j);
        }

        /// <summary>A started blueprint of this type parked in the step's region (the nearest) becomes the new job's own.</summary>
        private void Adopt(AiContext ai, Step s, PlaceJob j)
        {
            if (parked.Count == 0) return;
            int region = ai.State.RegionAt((float2)s.At);
            while (true)
            {
                int pick = -1;
                float best = float.MaxValue;
                for (int i = 0; i < parked.Count; i++)
                {
                    ParkedBlueprint p = parked[i];
                    if (p.Type != j.Type || p.Region != region) continue;
                    int index = FindId(ai.View, ai.Owner, p.Id);
                    float d = index < 0 ? -1f : math.distancesq((float2)ai.View.Buildings[index].Anchor, (float2)s.At);
                    if (d < best) { best = d; pick = i; }
                }
                if (pick < 0) return;
                int id = parked[pick].Id;
                parked.RemoveAt(pick);
                if (FindId(ai.View, ai.Owner, id) < 0) continue; // gone meanwhile
                j.BuildingId = id;
                j.Proposed = true;
                return;
            }
        }

        /// <summary>The building a step's placement job is on (0: none yet), for tests.</summary>
        internal int JobBuilding(Step s) => s.Handle != 0 && jobs.TryGetValue(s.Handle, out PlaceJob j) ? j.BuildingId : 0;

        private static int FindId(TeamView view, int owner, int id)
        {
            for (int i = 0; i < view.Buildings.Count; i++)
                if (view.Buildings[i].Id == id && view.Buildings[i].OwnerId == owner && !view.Buildings[i].Ghost) return i;
            return -1;
        }

        /// <summary>
        /// Pays for the step's building and proposes it at <see cref="AiPriority.Building"/> under the step's handle: on
        /// <see cref="PlotFor"/> when there is one, else where a placement search round the step's tile finds room (spread
        /// over thinks within <c>PlacementTriesPerThink</c>). A search that finds nothing gives the money back, sends an
        /// idle Builder to explore, retries after <c>SearchRetrySeconds</c> and counts as a refusal.
        /// </summary>
        private StepState Place(AiContext ai, Objective o, Step s, PlaceJob j)
        {
            AiState state = ai.State;
            BuildingType type = j.Type;
            float cost = state.CostOf(type), upkeep = state.UpkeepOf(type);
            // A Miner adds no upkeep and pays for itself in seconds: it may use the upkeep reserve.
            bool earner = type == BuildingType.Miner && upkeep <= 0f;
            bool reflex = o == producerOwner;
            if (reflex && (!ProducerMayPay(ai, state, type) || !state.TrySpendBuilding(cost, upkeep)))
            {
                // The producer reflex is no plan's step (nothing reserved its money): its gate is checked at each payment, and
                // a refusal counts like a refused placement, so a step whose money stopped piling up times out (review I3).
                outcomes[0]++;
                j.RetryAt = ai.Now + ai.Config.Play.SearchRetrySeconds;
                if (++j.Refusals >= ai.Config.Commander.PlaceRefusals) return Fail(ai, o, s, "money no longer piling up");
                return StepState.Running;
            }
            if (!reflex && (earner ? !state.TrySpendEarner(cost) : !state.TrySpendBuilding(cost, upkeep)))
            {
                outcomes[state.Free < cost ? 0 : !state.MayAddUpkeep(upkeep) ? 1 : 2]++;
                return StepState.Running;
            }
            // The producer reflex's payment goes on the think's ledger, its upkeep over the horizon too (review I2).
            float charge = reflex ? ProducerCharge(ai, state, type) : 0f;
            if (reflex) state.ChargeReflex(cost, charge);
            float rotation = 0f;
            if (PlotFor(ai, o, s, type, out int2 anchor))
            {
                outcomes[6]++;
                j.Search = default;
            }
            else
            {
                if (placeTries <= 0) return StepState.Running; // paid for this think, searched next think
                int radius = SearchRadius(ai, o, type), gap = GapOf(ai, type);
                if (!j.Search.Same(type, s.At, radius, gap)) j.Search = PlacementSearch.Around(type, s.At, radius, gap);
                SearchResult result = state.Placement.Search(ref j.Search, ref placeTries, out anchor, out rotation);
                if (result == SearchResult.Searching) { outcomes[4]++; return StepState.Running; }
                j.Search = default;
                if (result == SearchResult.NotFound)
                {
                    outcomes[5]++;
                    state.Release(cost, earner ? 0f : upkeep, building: !earner);
                    if (reflex) state.ChargeReflex(-cost, -charge);
                    j.RetryAt = ai.Now + ai.Config.Play.SearchRetrySeconds;
                    Explore(ai, state, type, s.At, radius, s.Handle);
                    if (++j.Refusals >= ai.Config.Commander.PlaceRefusals) return Fail(ai, o, s, "no spot");
                    return StepState.Running;
                }
                outcomes[7]++;
            }
            ai.Propose(AiPriority.Building, AiAction.PlaceBuilding(type, anchor, rotation), s.Handle);
            state.AddPending(type, anchor);
            j.Anchor = anchor;
            j.Proposed = true;
            j.BuildingId = 0;
            if (ai.Log.Enabled) LogPlace(ai, o, type, anchor, s.Handle);
            return StepState.Running;
        }

        private StepState Fail(AiContext ai, Objective o, Step s, string why)
        {
            jobs.Remove(s.Handle);
            PlaceStepsFailed++;
            if (ai.Log.Enabled) LogFail(ai, o, s, why);
            return StepState.Failed;
        }

        private static void LogPlace(AiContext ai, Objective o, BuildingType type, int2 at, int key) =>
            ai.Log.Add(ai.Now, AiLogKind.Place, "Builder", key, at, () => $"{type} for {o}");

        private static void LogFail(AiContext ai, Objective o, Step s, string why) =>
            ai.Log.Add(ai.Now, AiLogKind.Place, "Builder", s.Handle, s.At, () => $"{s.Building} for {o} failed: {why}");

        private static void LogClaim(AiContext ai, Objective o, int n, int2 goal) =>
            ai.Log.Add(ai.Now, AiLogKind.Order, "Builder", o.Id, goal, () => $"{n} claimed Builder(s) to {goal.x},{goal.y} for {o}");

        /// <summary>
        /// The plot a step's building goes on: the step's tile when it is free, off every corridor and passes the placement check, else the
        /// nearest free plot of its kind in the objective's layout that passes (a plot failing <c>PlotFailLimit</c> times
        /// is dropped, as <see cref="Layouts.TryPlot"/> does). False for a type without plots (a Miner, a bomb) or none free.
        /// </summary>
        private static bool PlotFor(AiContext ai, Objective o, Step s, BuildingType type, out int2 anchor)
        {
            anchor = s.At;
            if (!BaseLayout.KindOf(type, out PlotKind kind)) return false;
            AiState state = ai.State;
            Placement placement = state.Placement;
            BaseLayout layout = LayoutOf(ai, o, s.At);
            int2 size = state.SizeOf(type);
            int gap = GapOf(ai, type);
            // Playtest 2026-12-01: the step's own tile and a plot keep BuildingGap from what stands, as a search does (a
            // producer put at an expansion's centre once its plots ran out stood flush against the Miner and turrets).
            if (!placement.IsUsed(s.At) && !state.IsBlocked(s.At) && !OnCorridor(state, layout, type, s.At) && placement.GapFree(s.At, size, gap)
                && placement.Check(type, s.At, 0f) == PlacementResult.Ok) return true;
            if (layout == null) return false;
            float best = float.MaxValue;
            bool found = false;
            foreach (Plot p in layout.Plots)
            {
                if (p.Dropped || p.Kind != kind || !p.Size.Equals(math.max(p.Size, size))) continue;
                if (placement.IsUsed(p.Anchor) || state.IsBlocked(p.Anchor) || OnCorridor(state, layout, type, p.Anchor) || !placement.GapFree(p.Anchor, size, gap)) continue;
                float d = math.distancesq((float2)p.Anchor, (float2)s.At);
                if (d >= best) continue;
                if (placement.Check(type, p.Anchor, 0f) != PlacementResult.Ok)
                {
                    if (++p.Fails >= ai.Config.Layout.PlotFailLimit) p.Dropped = true;
                    continue;
                }
                best = d;
                anchor = p.Anchor;
                found = true;
            }
            return found;
        }

        /// <summary>True when a building's footprint at an anchor touches a corridor (the layout's, or any held layout's): only a Miner goes there.</summary>
        private static bool OnCorridor(AiState state, BaseLayout layout, BuildingType type, int2 anchor)
        {
            int2 size = state.SizeOf(type), start = Footprint.Start(anchor, size);
            for (int y = 0; y < size.y; y++)
                for (int x = 0; x < size.x; x++)
                {
                    int2 t = start + new int2(x, y);
                    if (state.Placement.IsCorridor(t) || (layout != null && layout.Corridor.Contains(t))) return true;
                }
            return false;
        }

        /// <summary>How far round the step's tile a search looks: a Miner its region (radius + 4), defences <c>DefenceSpread</c>, others half the base radius.</summary>
        private static int SearchRadius(AiContext ai, Objective o, BuildingType type)
        {
            AiPlayConfig play = ai.Config.Play;
            if (type == BuildingType.Miner)
                return (int)math.ceil(o.Region >= 0 && o.Region < ai.View.Regions.Length ? ai.View.Regions[o.Region].Radius + MinerSearchMargin : play.BaseRadius);
            return (int)math.ceil(IsDefence(type) ? play.DefenceSpread : play.BaseRadius * 0.5f);
        }

        /// <summary>Free tiles kept round it: none for Miners, turrets and bombs (as their wants always had), else <c>BuildingGap</c>.</summary>
        private static int GapOf(AiContext ai, BuildingType type) =>
            type == BuildingType.Miner || type == BuildingType.GunTurret || type == BuildingType.Mine ? 0 : ai.Config.Play.BuildingGap;

        /// <summary>The index in the view of the building a job placed (by id once seen, else by type and anchor), or -1.</summary>
        private static int FindOwn(TeamView view, int owner, PlaceJob j)
        {
            for (int i = 0; i < view.Buildings.Count; i++)
            {
                AiBuilding b = view.Buildings[i];
                if (b.OwnerId != owner || b.Ghost) continue;
                if (j.BuildingId != 0 ? b.Id == j.BuildingId : b.Type == j.Type && b.Anchor.Equals(j.Anchor)) return i;
            }
            return -1;
        }

        private static bool IsPending(AiState state, BuildingType type, int2 anchor)
        {
            foreach (PendingBuilding p in state.Pending) if (p.Type == type && p.Anchor.Equals(anchor)) return true;
            return false;
        }

        /// <summary>
        /// v0.21.3 §3.2 Idle: a Builder newly idle is noticed only after <c>Dice.Seconds(Idle)</c> when an Idle mistake
        /// rolls (once, when it becomes idle); until then it is off the idle list. Builders held for a look at a wall line are
        /// off it too. Safe to run more than once a think.
        /// </summary>
        private void FilterIdle(AiContext ai)
        {
            AiState state = ai.State;
            TeamView view = ai.View;
            if (lookers.Count > 0)
                for (int k = state.IdleBuilders.Count - 1; k >= 0; k--)
                    if (lookers.ContainsKey(view.OwnUnits[state.IdleBuilders[k]].Id)) state.IdleBuilders.RemoveAt(k);
            if (ai.Dice.Chance(AiMistake.Idle) <= 0f)
            {
                if (noticedAt.Count > 0) noticedAt.Clear();
                return;
            }
            // Builders no longer idle (or gone) are forgotten: the next time one is idle it may be missed again.
            if (noticedAt.Count > 0)
            {
                claimScratch.Clear();
                foreach (KeyValuePair<int, double> n in noticedAt)
                {
                    if (state.UnitIndex.TryGetValue(n.Key, out int i) && i < view.OwnUnits.Count && !view.OwnUnits[i].HasOrder && view.OwnUnits[i].Work == 0) continue;
                    claimScratch.Add(n.Key);
                }
                foreach (int id in claimScratch) noticedAt.Remove(id);
            }
            for (int k = state.IdleBuilders.Count - 1; k >= 0; k--)
            {
                int id = view.OwnUnits[state.IdleBuilders[k]].Id;
                if (!noticedAt.TryGetValue(id, out double at))
                    noticedAt[id] = at = ai.Mistake(AiMistake.Idle, IdleText) ? ai.Now + ai.Dice.Seconds(AiMistake.Idle) : ai.Now;
                if (ai.Now < at) state.IdleBuilders.RemoveAt(k);
            }
        }

        /// <summary>
        /// Claims of objectives no longer running are let go (an objective may end with its ClaimBuilders step done), and so
        /// are the regions they took unless something was built there; the rest are registered as claimed (and held).
        /// </summary>
        private void PruneClaims(AiContext ai, AiState state)
        {
            claimScratch.Clear();
            foreach (KeyValuePair<int, (float2 centre, float radius)> a in state.ClaimAreas)
                if (a.Key < 0 && !ObjectiveRunning(ai, -a.Key)) claimScratch.Add(a.Key);
            for (int k = 0; k < claimScratch.Count; k++) Unclaim(state, claimScratch[k]);
            // Regions taken by objectives that ended: kept while a Miner of its own stands or goes up there, else let go.
            claimScratch.Clear();
            stale.Clear();
            foreach (KeyValuePair<int, int> r in state.PlanRegions)
            {
                if (r.Value != 0 && ObjectiveRunning(ai, r.Value)) continue;
                bool built = r.Key >= 0 && r.Key < ai.View.Regions.Length
                    && state.CountNear(BuildingType.Miner, ai.View.Regions[r.Key].Centre, ai.View.Regions[r.Key].Radius + MinerSearchMargin) > 0;
                if (!built) claimScratch.Add(r.Key);
                else if (r.Value != 0) stale.Add(r.Key);
            }
            foreach (int r in stale) state.PlanRegions[r] = 0;
            foreach (int r in claimScratch)
            {
                state.PlanRegions.Remove(r);
                state.Claimed.Remove(r);
                state.HeldExpansions.Remove(r);
            }
            // Its regions count as claimed, and held once a Miner of its own stands there (the Economy does the same; a brain without one relies on this).
            foreach (int r in state.PlanRegions.Keys)
            {
                if (r < 0 || r >= ai.View.Regions.Length) continue;
                if (!state.Claimed.Contains(r)) state.Claimed.Add(r);
                if (!state.HeldExpansions.Contains(r) && state.FinishedNear(BuildingType.Miner, ai.View.Regions[r].Centre, ai.View.Regions[r].Radius + MinerSearchMargin) > 0) state.HeldExpansions.Add(r);
            }
        }

        private static bool ObjectiveRunning(AiContext ai, int id)
        {
            IReadOnlyList<Objective> all = ai.Commander?.All;
            if (all == null) return false;
            for (int i = 0; i < all.Count; i++) if (all[i].Id == id) return all[i].Running;
            return false;
        }

        /// <summary>Lets go of every Builder held under a claim, and its area.</summary>
        private void Unclaim(AiState state, int claim)
        {
            stale.Clear();
            foreach (KeyValuePair<int, int> c in state.ClaimedBuilders) if (c.Value == claim) stale.Add(c.Key);
            foreach (int id in stale) state.ClaimedBuilders.Remove(id);
            state.ClaimAreas.Remove(claim);
        }

        /// <summary>Review minor 7: drops a claim table's entries for ClaimBuilders steps that haven't run for <see cref="JobForgetSeconds"/>.</summary>
        private void PruneClaims(AiContext ai, Dictionary<int, double> table)
        {
            stale.Clear();
            foreach (int key in table.Keys)
                if (!claimRan.TryGetValue(key, out double ran) || ai.Now - ran > JobForgetSeconds) stale.Add(key);
            foreach (int key in stale) table.Remove(key);
        }

        /// <summary>
        /// Placement jobs and wall steps whose step hasn't run for <see cref="JobForgetSeconds"/> (its plan ended unreleased)
        /// are forgotten, their blueprints let go as a released step's are; parked blueprints no step adopted in that time
        /// are cancelled.
        /// </summary>
        private void PruneJobs(AiContext ai)
        {
            if (jobs.Count > 0)
            {
                stale.Clear();
                foreach (KeyValuePair<int, PlaceJob> j in jobs) if (ai.Now - j.Value.LastRun > JobForgetSeconds) stale.Add(j.Key);
                foreach (int key in stale)
                {
                    PlaceJob j = jobs[key];
                    jobs.Remove(key);
                    int index = j.Proposed && ai.View != null ? FindOwn(ai.View, ai.Owner, j) : -1;
                    if (index >= 0) LetGo(ai, ai.View.Buildings[index]);
                }
            }
            // Review minor 7: safety nets that shouldn't fire; when they do, only the entries of claims not run lately go
            // (clearing them all restarted every live claim's clock).
            if (claimSentAt.Count > 64) PruneClaims(ai, claimSentAt);
            if (claimSince.Count > 64) PruneClaims(ai, claimSince);
            if (claimRan.Count > 64) PruneClaims(ai, claimRan);
            if (wallSteps.Count > 0)
            {
                stale.Clear();
                foreach (KeyValuePair<int, (long key, double at)> w in wallSteps) if (ai.Now - w.Value.at > JobForgetSeconds) stale.Add(w.Key);
                foreach (int key in stale) wallSteps.Remove(key);
            }
            for (int i = parked.Count - 1; i >= 0; i--)
            {
                ParkedBlueprint p = parked[i];
                if (ai.Now - p.At <= JobForgetSeconds) continue;
                parked.RemoveAt(i);
                int index = ai.View != null ? FindId(ai.View, ai.Owner, p.Id) : -1;
                if (index >= 0 && ai.View.Buildings[index].Progress < 100) CancelPlanEnded(ai, p.Id);
            }
        }

        /// <summary>
        /// A Miner want's placement priority: <see cref="AiPriority.Critical"/> − 1 in a deficit; <see cref="AiPriority.Spare"/>
        /// for one that only saturates while money piles up (<see cref="Want.Spare"/>); else <see cref="AiPriority.High"/>.
        /// </summary>
        internal static float MinerPriority(in Want w) =>
            w.Urgency >= Want.Deficit ? AiPriority.Critical - 1f : w.Urgency < 0f ? AiPriority.Spare : AiPriority.High;

        /// <summary>
        /// v0.21.3 §6.4 (reflex, in place of the part 2 timeline): the Economy manager's Miner wants (its home and its held
        /// regions, with its saturation rules) are placed on free gems with part 3's placement logic, at
        /// <see cref="MinerPriority"/> (High; Critical − 1 in a deficit; <see cref="AiPriority.Spare"/> for a Miner that only
        /// saturates while money piles up). Each want pays as an earner, searches
        /// round its point within its own budget of <c>PlacementTriesPerThink</c> a think, and with no spot found gives the
        /// money back, sends a Builder to explore and retries after <c>SearchRetrySeconds</c> (with nothing left to explore,
        /// its area is full for <c>SaturatedSeconds</c>). Needs a Builder to build them.
        /// </summary>
        private void KeepMiners(AiContext ai, AiState state)
        {
            minerKeys.Clear();
            List<Want> wants = state.Wants;
            int tries = ai.Config.Play.PlacementTriesPerThink;
            AiPlayConfig play = ai.Config.Play;
            for (int k = 0; k < wants.Count; k++)
            {
                Want w = wants[k];
                if (w.Type != BuildingType.Miner) continue;
                minerKeys.Add(w.Key);
                if (state.Builders.Count == 0) continue;
                if (minerRetryAt.TryGetValue(w.Key, out double until) && ai.Now < until) { outcomes[3]++; continue; }
                float cost = state.CostOf(BuildingType.Miner), upkeep = state.UpkeepOf(BuildingType.Miner);
                bool earner = upkeep <= 0f;
                if (earner ? !state.TrySpendEarner(cost) : !state.TrySpendBuilding(cost, upkeep))
                {
                    outcomes[state.Free < cost ? 0 : !state.MayAddUpkeep(upkeep) ? 1 : 2]++;
                    continue;
                }
                if (tries <= 0) continue; // paid for this think, searched next think
                int radius = (int)math.ceil(w.Radius);
                minerSearches.TryGetValue(w.Key, out PlacementSearch search);
                if (!search.Same(BuildingType.Miner, w.Near, radius, w.Gap)) search = PlacementSearch.Around(BuildingType.Miner, w.Near, radius, w.Gap);
                SearchResult result = state.Placement.Search(ref search, ref tries, out int2 anchor, out float rotation);
                if (result == SearchResult.Searching) { outcomes[4]++; minerSearches[w.Key] = search; continue; }
                minerSearches.Remove(w.Key);
                if (result == SearchResult.NotFound)
                {
                    outcomes[5]++;
                    state.Release(cost, earner ? 0f : upkeep, building: !earner);
                    minerRetryAt[w.Key] = ai.Now + play.SearchRetrySeconds;
                    if (!Explore(ai, state, BuildingType.Miner, w.Near, radius, w.Key)) state.SaturatedUntil[w.Key] = ai.Now + play.SaturatedSeconds;
                    continue;
                }
                outcomes[7]++;
                ai.Propose(MinerPriority(w), AiAction.PlaceBuilding(BuildingType.Miner, anchor, rotation), w.Key);
                state.AddPending(BuildingType.Miner, anchor);
                if (ai.Log.Enabled) LogMiner(ai, anchor, w.Key);
            }
            // Forget the searches and retries nobody asks for any more.
            if (minerSearches.Count > 0)
            {
                stale.Clear();
                foreach (int key in minerSearches.Keys) if (!minerKeys.Contains(key)) stale.Add(key);
                foreach (int key in stale) minerSearches.Remove(key);
            }
            if (minerRetryAt.Count > 0)
            {
                stale.Clear();
                foreach (KeyValuePair<int, double> r in minerRetryAt) if (ai.Now >= r.Value) stale.Add(r.Key);
                foreach (int key in stale) minerRetryAt.Remove(key);
            }
        }

        /// <summary>The idle reflex's producer placements stand under this objective (no commander objective: it owns no plan).</summary>
        private readonly Objective producerOwner = new Objective { Id = -2, Kind = ObjectiveKind.Army, State = ObjectiveState.Running, Detail = "money piling up" };
        private Step producerStep;

        /// <summary>True while the producer reflex has a step (searching, waiting or building; tests read it).</summary>
        internal bool ReflexStepExists => producerStep != null;

        /// <summary>Producers the money-piling-up reflex finished (dev reads: AiBrain's <c>idleProducers</c>).</summary>
        public int IdleProducers { get; private set; }

        /// <summary>
        /// v0.21.3 §6.4 reflex (stall 1, part 3's rule): while money piles up (<see cref="AiState.Banked"/>) and its upkeep
        /// allows another unit's worth, it adds a producer, one at a time (none while any producer is a blueprint), up to the
        /// style's <c>Producers</c> plus <c>ExtraProducers</c> shared by the style's weights; without that upkeep room only
        /// while its income carries one more (<c>IncomePerProducer</c> per producer). The type furthest under its target goes
        /// next. It spends only the money the plans leave above <c>BankHigh</c>, from the think's one ledger
        /// (<see cref="AiState.ReflexBudget"/>), charged its price and its upkeep over <c>GoalHorizonSeconds</c> in every think
        /// it pays, so the idle producers after it see that charge (stall 1 review I2). It is placed like a Place step (a free
        /// production plot of the home layout, else a search round home). No producer of a type is added while one of that
        /// type stands idle (<see cref="IdleOfType"/>).
        /// </summary>
        private void KeepProducers(AiContext ai, AiState state)
        {
            if (producerStep != null)
            {
                StepState r = RunPlace(ai, producerOwner, producerStep);
                if (r == StepState.Running) return;
                if (r == StepState.Done) IdleProducers++;
                producerStep = null;
                return;
            }
            BuildingType next = NextProducer(ai, state);
            if (next == BuildingType.None || !ProducerMayPay(ai, state, next)) return;
            // Its needs as a plan's Place step would have them (the Builders a blueprint takes), for the projection.
            producerStep = MethodBase.Place(ai, next, (int2)math.floor(state.Home), ai.Config.Play.BuildersPerBlueprint);
            producerStep.Handle = AiKeys.Of(AiKeys.Place, (int)next, 0x7AB);
            producerStep.Text = $"{next} (money piling up)";
            producerStep.Start = ai.Now;
            if (RunPlace(ai, producerOwner, producerStep) != StepState.Running) producerStep = null;
        }

        /// <summary>
        /// The producer reflex's work still to come, for the commander's projection (review M5: its blueprint's Builders
        /// weren't in the plans' Builder reservations): its step's Builders and the Builder work left of its estimate, from
        /// now (no money: the reflex pays from the ledger). False while it has no step, and while its blueprint doesn't exist
        /// yet (review R2-1: a step searching or waiting out a refused payment held two Builders from every plan).
        /// </summary>
        internal bool ReflexWork(AiContext ai, out Needs rest)
        {
            rest = default;
            if (producerStep == null || double.IsNaN(producerStep.Start)) return false;
            if (!jobs.TryGetValue(producerStep.Handle, out PlaceJob job) || job.BuildingId == 0) return false;
            Needs n = producerStep.Needs;
            float left = (float)math.max(0.0, producerStep.Start + n.Seconds - ai.Now);
            rest.Builders = n.Builders;
            rest.BuilderSeconds = n.Seconds > 0f ? n.BuilderSeconds * left / n.Seconds : 0f;
            rest.Seconds = left;
            return rest.Builders > 0;
        }

        /// <summary>What the producer reflex charges the think's ledger for a producer: its price and its upkeep over <c>GoalHorizonSeconds</c>.</summary>
        private static float ProducerCharge(AiContext ai, AiState state, BuildingType type) =>
            state.CostOf(type) + state.UpkeepOf(type) * ai.Config.Commander.GoalHorizonSeconds;

        /// <summary>
        /// The producer reflex's gate, checked when its step is made and again at each payment (stall 1 review I3; the step
        /// may search over thinks while money stops piling up): money still piling up, a Builder, room for another producer
        /// (<see cref="ProducerRoom"/>), its upkeep within the buildings' share, and its charge within the think's ledger.
        /// </summary>
        private bool ProducerMayPay(AiContext ai, AiState state, BuildingType type) =>
            state.Banked && state.Builders.Count > 0 && ProducerRoom(ai, state, out _)
            && state.MayAddBuildingUpkeep(state.UpkeepOf(type)) && state.ReflexBudget >= ProducerCharge(ai, state, type);

        private double roomAt = double.NaN;
        private bool roomOk;
        private int roomExtra;

        /// <summary>
        /// Room for another producer this think (worked out once a think: the upkeep check may roll a slip): upkeep room for
        /// a Tank, then up to <c>ExtraProducers</c> beyond the style's (<paramref name="extra"/>); else only while its income
        /// carries one more (<c>IncomePerProducer</c> per producer it has, 0: no limit), up to the style's.
        /// </summary>
        private bool ProducerRoom(AiContext ai, AiState state, out int extra)
        {
            if (roomAt != ai.Now)
            {
                roomAt = ai.Now;
                int producers = 0;
                foreach (BuildingType t in ArmyMakeup.ProducerTypes) producers += state.BuildingCount[(int)t];
                AiDifficultyConfig d = ai.Difficulty;
                roomExtra = 0;
                roomOk = d.IncomePerProducer <= 0f || state.Income >= d.IncomePerProducer * producers;
                if (state.MayAddUpkeep(state.UpkeepOf(UnitType.Tank))) { roomOk = true; roomExtra = d.ExtraProducers; }
            }
            extra = roomExtra;
            return roomOk;
        }

        /// <summary>
        /// True while a finished producer of the type stands idle (nothing queued). Money piling up beside it says its queue
        /// isn't being kept, not that it needs another (pm-flake-report.md: at Easy's 30 actions a minute its first Barracks
        /// stood idle while the reflex placed four more, each a placement and Builder orders taken from the queue clicks).
        /// </summary>
        private static bool IdleOfType(AiContext ai, AiState state, BuildingType type)
        {
            TeamView view = ai.View;
            foreach (int i in state.Producers)
            {
                if (i < 0 || i >= view.Buildings.Count) continue;
                AiBuilding b = view.Buildings[i];
                if (b.Type == type && b.Queued <= 0) return true;
            }
            return false;
        }

        /// <summary>The producer type the reflex adds next (see <see cref="KeepProducers"/>), or None.</summary>
        private BuildingType NextProducer(AiContext ai, AiState state)
        {
            if (!state.Banked || state.Builders.Count == 0) return BuildingType.None;
            int styleProducers = 0;
            foreach (BuildingType t in ArmyMakeup.ProducerTypes)
            {
                if (state.BuildingCount[(int)t] > state.CompleteCount[(int)t]) return BuildingType.None; // one at a time
                if (ai.Style.Producers.TryGetValue(t, out int w) && w > 0) styleProducers += w;
            }
            if (!ProducerRoom(ai, state, out int extra)) return BuildingType.None;
            BuildingType next = BuildingType.None;
            float lowest = 1f;
            foreach (BuildingType t in ArmyMakeup.ProducerTypes)
            {
                if (!ai.Style.Producers.TryGetValue(t, out int wanted) || wanted <= 0 || IdleOfType(ai, state, t)) continue;
                float target = wanted + (styleProducers > 0 ? extra * wanted / (float)styleProducers : 0f);
                float share = state.BuildingCount[(int)t] / target;
                if (share < lowest) { lowest = share; next = t; }
            }
            return next;
        }

        private static void LogMiner(AiContext ai, int2 at, int key) =>
            ai.Log.Add(ai.Now, AiLogKind.Place, "Builder", key, at, () => $"Miner by search (want {key})");

        /// <summary>
        /// No spot on the ground it has seen: an idle Builder walks to the nearest ground round <paramref name="near"/> its
        /// side hasn't explored (for a Miner, beside the nearest gem it knows of from the map, as every client does).
        /// </summary>
        /// <returns>False when there is no unexplored ground (or gem) left in the area to explore.</returns>
        private bool Explore(AiContext ai, AiState state, BuildingType type, int2 near, int radius, int key)
        {
            TeamView view = ai.View;
            int2 goal = default;
            bool found = false;
            for (int ring = 0; ring <= radius && !found; ring++)
                for (int i = 0, n = ring == 0 ? 1 : 8 * ring; i < n && !found; i++)
                {
                    int2 t = near + Placement.RingOffset(ring, i);
                    if (state.Placement.Explored(t)) continue;
                    TileType kind = view.TileAt(t);
                    if (type == BuildingType.Miner ? TileRules.IsGem(kind) : kind == TileType.Ground) { goal = t; found = true; }
                }
            if (!found) return false;
            if (state.IdleBuilders.Count == 0) return true;
            Pick(view, state, (float2)goal + 0.5f, 1);
            if (ids.Count == 0) return true;
            goal = state.GroundNear((float2)goal + 0.5f, 3);
            ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.Move, goal), AiKeys.Of(AiKeys.Expand, key));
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
