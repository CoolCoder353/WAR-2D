using WAR2D.Dev.Logging;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Config;
using Mirror;
using Unity.Mathematics;
using UnityEngine;
using WAR2D.Net.Replication;
using WAR2D.Sim;

/// <summary>
/// The v0.4 performance gate (spec §4.1). Started with <c>-perf</c> (optionally <c>-perfOut &lt;dir&gt;</c>),
/// it hosts a match on a generated 1024² map (seed 1) with the host plus seven bots, 12,500 units
/// each, runs the v0.3 battle script (four fronts, a quarter of each army re-ordered every 2 s), warms
/// up for 100 ticks, samples 1,200 ticks, writes <c>perf.csv</c> and quits. The bots' replication
/// streams go to virtual clients that count payload plus KCP/UDP overhead. Armies are topped back up to
/// 12,500 every second (as the v0.3 spike's spawn target did), so the load stays at 100,000 units while
/// the battle kills them. With <c>-perfClients n</c> the first n bots are instead real players (see
/// <see cref="PerfClient"/>) who measure what they receive over KCP. Does nothing without the flag.
/// </summary>
public sealed class PerfMatch : MonoBehaviour
{
    public const int WarmupTicks = 100, OrderEveryTicks = 40;

    /// <summary>
    /// The gate's 8 owners × 12,500 units and 1,200 sampled ticks, or other scales for the client benchmark
    /// (<c>tools/perf-10k.sh</c>: 2 × 5,000): <c>-perfOwners</c> (an even 2 to 8; front partners are pairs),
    /// <c>-perfUnitsPerOwner</c> (100 to 12,500, the unit cap) and <c>-perfSampleTicks</c> (a longer soak).
    /// </summary>
    public static readonly int Owners = ArgInt("-perfOwners", 8, 2, 8) & ~1, UnitsPerOwner = ArgInt("-perfUnitsPerOwner", 12500, 100, 12500),
        SampleTicks = ArgInt("-perfSampleTicks", 1200, 100, 1200000);

    private readonly PerfStats stats = new PerfStats();
    private readonly HashSet<int>[] armyIds = new HashSet<int>[Owners];
    private readonly int[] pendingSpawns = new int[Owners];
    private const int TopUpEveryTicks = 20, MaxTopUpPerOwner = 2000, ReinforcementTiles = 2048;
    private List<int2>[] reinforcementTiles;
    private readonly int[] reinforcementCursor = new int[Owners];
    private readonly long[] botBytesThisSecond = new long[Owners];
    private WAR2D.Net.Replay.MatchRecorder perfRecorder;
    private long lastRecordBytes;
    private int[] owners;
    /// <summary>
    /// <c>-perfInteractive</c> (<c>tools/perf-play.sh</c>): the real players' armies, builders and diggers get no scripted orders, so a
    /// person can play them against the same 100,000-unit battle. Everything else is as in the benchmark.
    /// </summary>
    private static readonly bool Interactive = Array.IndexOf(Environment.GetCommandLineArgs(), "-perfInteractive") >= 0;
    private bool PlayerOwned(int i) => Interactive && i >= 1 && i < firstBot;
    /// <summary>Owners before this index are real players (the host and -perfClients); from it on, bots.</summary>
    private int firstBot = 1;
    private int2[] armyStart;
    private int lastTick = -1, startTick = -1;
    private float secondTimer;
    // Server stability while sampling: this process's CPU and memory, logged errors and dropped connections.
    private readonly System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess();
    private TimeSpan lastCpu;
    private double firstMemoryMb = double.NaN, lastMemoryMb;
    private int errors, connectionsAtStart = -1, fewestConnections = int.MaxValue, memorySeconds;
    private readonly System.Text.StringBuilder memorySeries = new System.Text.StringBuilder();

    // v0.7 siege load per owner: walls, Radars, bombs, Builders on the walls and Diggers on the rock.
    public const int WallsPerOwner = 200, RadarsPerOwner = 5, BombsPerOwner = 20, BuildersPerOwner = 50, DiggersPerOwner = 20, SiegeSetupTick = 60;
    // v0.13 defences per owner (owner decision O4): Gun turrets in a double row across the front, facing the opposing
    // army, and Jammers (two at the front, two by the HQ). Free and sturdy (1e6 health), so the load stays all run.
    public const int TurretsPerOwner = 40, JammersPerOwner = 4;
    private bool siegeSetUp;
    private readonly List<int>[] builderIds = new List<int>[Owners], diggerIds = new List<int>[Owners];
    private readonly List<int2>[] wallTiles = new List<int2>[Owners], rockTiles = new List<int2>[Owners];

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Boot()
    {
        if (!DevApi.PerfFlag || ArgValue("-perfClient") != null || AiBench.Requested) return;
        var go = new GameObject("PerfMatch");
        DontDestroyOnLoad(go);
        go.AddComponent<PerfMatch>();
    }

    private IEnumerator Start()
    {
        Application.targetFrameRate = -1;
        QualitySettings.vSyncCount = 0;
        Application.logMessageReceivedThreaded += (_, _, type) =>
        {
            if (startTick >= 0 && (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)) System.Threading.Interlocked.Increment(ref errors);
        };
        yield return new WaitUntil(() => GameManager.Instance != null);

        GameConfigData config = ConfigLoader.LoadConfig();
        if (AiRun)
        {
            // The AI run plays a real match: the lobby's resources, no free money.
            config.Replays.Enabled = false;
            config.Match.CountdownSeconds = 0.5f;
            yield return StartAiRun(config);
            yield break;
        }
        config.Match.Map.Size = 1024;
        config.Match.Map.Seed = 1;
        config.Match.CountdownSeconds = 0.5f;
        config.Resources.StartingResources = 1e9f;
        // Tuning experiments without a rebuild (values still have to be inside the config ranges).
        if (float.TryParse(ArgValue("-perfCorrectionThreshold"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float threshold))
            config.Replication.CorrectionThreshold = math.clamp(threshold, 0.01f, 8f);
        if (int.TryParse(ArgValue("-perfCorrectionInterval"), out int interval)) config.Replication.CorrectionIntervalTicks = math.clamp(interval, 1, 20);
        if (int.TryParse(ArgValue("-perfDeltaScale"), out int scale)) config.Replication.DeltaScale = math.clamp(scale, 1, 127);
        if (float.TryParse(ArgValue("-perfSeparationStrength"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float strength))
            config.Simulation.SeparationStrength = math.clamp(strength, 0f, 4f);

        GameManager.Instance.HostServer();
        yield return new WaitUntil(() => NetworkClient.isConnected && NetworkClient.localPlayer != null);
        // Real players (-perfClients n): wait for them; the rest of the owners are bots.
        int realClients = int.TryParse(ArgValue("-perfClients"), out int wanted) ? math.clamp(wanted, 0, Owners - 1) : 0;
        float waitStart = Time.realtimeSinceStartup;
        yield return new WaitUntil(() => GameCore.Instance.ServerPlayers.Count >= 1 + realClients || Time.realtimeSinceStartup - waitStart > 180f);
        if (GameCore.Instance.ServerPlayers.Count < 1 + realClients) Fail($"only {GameCore.Instance.ServerPlayers.Count - 1} of {realClients} perf clients joined");
        GameCore.Instance.Cmd_StartGame();
        yield return new WaitUntil(() => WorldStateManager.Instance != null && WorldStateManager.Instance.Sim != null && GameCore.Instance.CurrentState == GameState.PlacingHQ);
        WorldStateManager world = WorldStateManager.Instance;

        int host = BuildingData.UIntToInt(NetworkClient.localPlayer.netId);
        owners = new int[Owners];
        owners[0] = host;
        firstBot = 1;
        foreach (NetworkIdentity identity in GameCore.Instance.ServerPlayers.Keys)
        {
            int id = BuildingData.UIntToInt(identity.netId);
            if (id != host && firstBot < Owners) owners[firstBot++] = id;
        }
        for (int i = firstBot; i < Owners; i++)
        {
            owners[i] = AiOwnerIds.For(i);
            GameCore.Instance.DevAddScriptedAi(owners[i], 1e9f);
        }

        int2[] sites = PairedSites(world.Map.HqSites, world.MapSize);
        for (int i = 0; i < Owners; i++)
            if (!PlaceNear(world, owners[i], sites[i])) Fail($"no room for owner {i}'s HQ near {sites[i]}");
        foreach (NetworkIdentity identity in GameCore.Instance.ServerPlayers.Keys) identity.GetComponent<ClientPlayer>().hasPlacedHQ = true;
        GameCore.Instance.CheckHQPlacementProgress();
        yield return new WaitUntil(() => GameCore.Instance.CurrentState == GameState.Playing);

        // Armies: each pair of neighbouring clearings meets at its front's midpoint, each army on its own side.
        armyStart = new int2[Owners];
        for (int i = 0; i < Owners; i++)
        {
            int2 a = sites[i & ~1], b = sites[(i & ~1) + 1];
            float2 mid = ((float2)a + b) * 0.5f;
            armyStart[i] = (int2)math.round(mid + math.normalizesafe((float2)sites[i] - mid) * 12f);
            armyIds[i] = new HashSet<int>();
            int placed = Spawn(world, i, UnitsPerOwner, WalkableSpiral(world, armyStart[i], UnitsPerOwner));
            if (placed < UnitsPerOwner) Fail($"owner {i}: only {placed} spawn tiles");
        }
        // Reinforcements appear on a rotating ring of tiles around each HQ (as the v0.3 spike's lifecycle
        // did), not on top of the army in the fight.
        reinforcementTiles = new List<int2>[Owners];
        for (int i = 0; i < Owners; i++) reinforcementTiles[i] = new List<int2>(WalkableSpiral(world, sites[i] + new int2(0, 6), ReinforcementTiles));
        world.Sim.UnitDied += (id, _) => { foreach (HashSet<int> army in armyIds) if (army.Remove(id)) break; };
        // -perfShareVision (the 10,000-unit benchmark): every owner shares its vision with the others, so the measured player
        // knows, and draws, every unit in the match, not only the enemies its own army sees.
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-perfShareVision") >= 0)
            for (int a = 0; a < Owners; a++)
            for (int b = 0; b < Owners; b++)
                if (a != b) world.Sim.Commands.Enqueue(new SimCommand { Kind = SimCommandKind.SetShareVision, OwnerId = owners[a], TargetOwnerId = owners[b], Flag = true });

        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-perfRecord") >= 0)
        {
            var header = new WAR2D.Net.Replay.ReplayHeader { GameVersion = Application.version, MapSize = world.MapSize, Seed = world.MapSeed, TickSeconds = config.Simulation.TickSeconds };
            string recPath = Path.Combine(ArgValue("-perfOut") ?? Application.persistentDataPath, "perf-record" + WAR2D.Net.Replay.ReplayFile.Extension);
            perfRecorder = new WAR2D.Net.Replay.MatchRecorder(world.Replication, world.Sim, header, recPath, 1L << 33);
        }

        bool breakdown = Array.IndexOf(Environment.GetCommandLineArgs(), "-perfBreakdown") >= 0;
        for (int i = firstBot; i < Owners; i++)
        {
            int bot = i;
            if (breakdown && i == firstBot)
            {
                world.Replication.AddVirtualClient(owners[i], (segment, channel) => { botBytesThisSecond[bot] += WireLimits.WireBytes(segment.Count); if (channel >= 0 && startTick >= 0) CountTypes(segment, typeBytes, typeUnits); });
                world.Replication.SetVirtualView(owners[i], armyStart[i] - new int2(32, 18), armyStart[i] + new int2(32, 18));
                continue;
            }
            world.Replication.AddVirtualClient(owners[i], (segment, channel) => botBytesThisSecond[bot] += WireLimits.WireBytes(segment.Count));
            int2 halfView = new int2(32, 18); // a 1080p view at the harness zoom
            world.Replication.SetVirtualView(owners[i], armyStart[i] - halfView, armyStart[i] + halfView);
        }

        Camera cam = Camera.main;
        if (cam != null)
        {
            cam.transform.position = new Vector3(armyStart[0].x, armyStart[0].y, cam.transform.position.z);
            cam.orthographicSize = 34f;
        }
        WarLog.Info(LogCategory.Dev, "match ready; sampling");
        SimTiming.TickEnded += OnTick;
    }

    private void OnDestroy() => SimTiming.TickEnded -= OnTick;

    private void Update()
    {
        if (AiRun) { UpdateAiRun(); return; }
        SimContext sim = SimContext.Current;
        if (owners == null || armyStart == null || sim == null) return;

        if (startTick >= 0)
        {
            stats.Add("perf.fps", 1.0 / Math.Max(1e-6, Time.unscaledDeltaTime));
            stats.Add("perf.frame.ms", Time.unscaledDeltaTime * 1000.0);
            secondTimer += Time.unscaledDeltaTime;
            if (secondTimer >= 1f)
            {
                for (int i = firstBot; i < Owners; i++)
                {
                    stats.Add("perf.bw.avg", botBytesThisSecond[i] / secondTimer);
                    stats.Add("perf.bw.peak1s", botBytesThisSecond[i] / secondTimer);
                    botBytesThisSecond[i] = 0;
                }
                if (perfRecorder != null)
                {
                    stats.Add("perf.recordKBps", (perfRecorder.QueuedBytes - lastRecordBytes) / 1024.0 / secondTimer);
                    lastRecordBytes = perfRecorder.QueuedBytes;
                }
                SampleServer(secondTimer);
                secondTimer = 0f;
            }
            // Ticks this frame ran: more than one means the host fell behind the 20 Hz clock and caught up.
            if (ticksThisFrame > 0) stats.Add("perf.tick.perFrame", ticksThisFrame);
        }
        ticksThisFrame = 0;
        if (!siegeSetUp && lastTick >= SiegeSetupTick) SetUpSiege(sim);
    }

    private int ticksThisFrame;

    /// <summary>
    /// Every tick (<see cref="SimTiming.TickEnded"/>): the battle's orders, the top-up and the tick's samples. A host that falls
    /// behind runs several ticks in one frame to catch up, and a frame's Update saw only the last of them, so the slower the host,
    /// the fewer orders and top-ups a run issued and the fewer ticks it sampled (2026-11-08).
    /// </summary>
    private void OnTick()
    {
        SimContext sim = SimContext.Current;
        if (sim == null) return;
        int tick = sim.Clock.Tick;
        if (tick == lastTick) return; // the group also runs while the clock is stopped
        lastTick = tick;
        ticksThisFrame++;
        if (tick % OrderEveryTicks == 0) { IssueOrders(sim, tick); IssueSiegeOrders(sim, tick); }
        if (tick % TopUpEveryTicks == 0) TopUp();

        if (startTick < 0)
        {
            if (sim.Clock.UnitCount >= Owners * UnitsPerOwner * 9 / 10 && tick > WarmupTicks)
            {
                startTick = tick;
                for (int i = 0; i < Owners; i++) botBytesThisSecond[i] = 0;
                secondTimer = 0f;
                lastCpu = self.TotalProcessorTime;
            }
            return;
        }
        stats.Add("perf.server.commandQueue", sim.Commands.Count);
        stats.Add("perf.tick.main", SimTiming.LastMainThreadMs - SimTiming.LastBoundaryWaitMs);
        stats.Add("perf.tick.wait", SimTiming.LastBoundaryWaitMs);
        stats.Add("perf.tick.replication", ReplicationService.LastMilliseconds);
        // The split of tick.main (the boundary's wait excluded): see SimTiming.
        stats.Add("perf.part.removeDead", SimTiming.LastRemoveDeadMs);
        stats.Add("perf.part.upkeep", SimTiming.LastUpkeepMs);
        stats.Add("perf.part.orders", SimTiming.LastOrdersMs);
        stats.Add("perf.part.settled", SimTiming.LastSettledMs);
        stats.Add("perf.part.matchSettled", SimTiming.LastMatchSettledMs);
        stats.Add("perf.part.ai", SimTiming.LastAiMs); // v0.14: AI thinking (view build and brain) on the main thread
        stats.Add("perf.part.commands", SimTiming.LastCommandsMs);
        stats.Add("perf.part.stages", SimTiming.LastStagesMs);
        // v0.13: the combat and vision stages' job chains on the workers (the turrets' jobs, the jam rebuild and stamping).
        stats.Add("perf.part.combat", SimTiming.LastCombatJobsMs);
        if (SimTiming.LastVisionRan) stats.Add("perf.part.vision", SimTiming.LastVisionJobsMs); // only ticks the stage ran
        for (int s = 0; s < PerfSplits.Names.Length; s++) stats.Add("perf.split." + PerfSplits.Names[s], PerfSplits.Ms[s]);
        stats.Add("perf.units", sim.Clock.UnitCount);
        if (tick - startTick >= SampleTicks) Finish();
    }

    /// <summary>Once a second while sampling: this process's CPU (% of one core) and memory, and the server's connections.</summary>
    private void SampleServer(float seconds)
    {
        self.Refresh();
        TimeSpan cpu = self.TotalProcessorTime;
        stats.Add("perf.server.cpu", (cpu - lastCpu).TotalMilliseconds / Math.Max(1.0, seconds * 1000.0) * 100.0);
        lastCpu = cpu;
        lastMemoryMb = UnityMemoryMb(); // Mono reports no working set on Windows
        memorySeries.Append(memorySeries.Length == 0 ? "second,unityMB,gcUsedMB,commandQueue\n" : "")
            .Append(++memorySeconds).Append(',').Append(lastMemoryMb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
            .Append((GC.GetTotalMemory(false) / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
            .Append(SimContext.Current?.Commands.Count ?? 0).Append('\n');
        if (double.IsNaN(firstMemoryMb)) firstMemoryMb = lastMemoryMb;
        stats.Add("perf.server.memMB", lastMemoryMb);
        stats.Add("perf.server.gcMB", GC.GetTotalMemory(false) / 1048576.0);
        stats.Add("perf.server.unityMB", UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0);
        if (connectionsAtStart < 0) connectionsAtStart = NetworkServer.connections.Count;
        fewestConnections = Math.Min(fewestConnections, NetworkServer.connections.Count);
    }

    /// <summary>Memory Unity has reserved, native and managed, in MB.</summary>
    internal static double UnityMemoryMb() =>
        (UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() + UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong()) / 1048576.0;

    /// <summary>A quarter of each army (rotating) heads for its front partner's start point.</summary>
    private void IssueOrders(SimContext sim, int tick)
    {
        int quarter = tick / OrderEveryTicks % 4;
        for (int i = 0; i < Owners; i++)
        {
            if (PlayerOwned(i)) continue;
            HashSet<int> ids = armyIds[i];
            if (ids == null || ids.Count == 0) continue;
            var picked = new List<int>(ids.Count / 4 + 1);
            foreach (int id in ids) if (NetIdAllocator.IndexOf(id) % 4 == quarter) picked.Add(id);
            // v0.18: one batch in four is an Attack order on one of the partner's units, the shared goal's repath being new tick work
            // (a target their side doesn't see yet falls back to the Attack-move below).
            int target = 0;
            if (quarter == 3) foreach (int enemy in armyIds[i ^ 1]) { target = enemy; break; }
            sim.Commands.Enqueue(new SimCommand { Kind = SimCommandKind.OrderUnits, Order = target != 0 ? OrderKind.Attack : OrderKind.AttackMove, TargetId = target, OwnerId = owners[i], Tile = armyStart[i ^ 1], Ids = picked.ToArray(), Formation = true }); // v0.16: the gate measures formations
        }
    }

    /// <summary>
    /// Places each owner's walls (blueprints), Radars and bombs near its HQ, its Gun turrets and Jammers (v0.13), and
    /// spawns its Builders and Diggers.
    /// </summary>
    private void SetUpSiege(SimContext sim)
    {
        siegeSetUp = true;
        WorldStateManager world = WorldStateManager.Instance;
        int2[] sites = PairedSites(world.Map.HqSites, world.MapSize);
        for (int i = 0; i < Owners; i++)
        {
            int owner = owners[i];
            int2 site = sites[i];
            builderIds[i] = new List<int>();
            diggerIds[i] = new List<int>();
            wallTiles[i] = new List<int2>();
            rockTiles[i] = new List<int2>();
            int radars = 0, bombs = 0, step = 0;
            foreach (int2 tile in WalkableSpiral(world, site, 900))
            {
                step++;
                if (radars < RadarsPerOwner && step % 37 == 0 && world.DevPlaceBuilding(owner, BuildingType.Radar, tile, 1e6f)) radars++;
                else if (bombs < BombsPerOwner && step % 11 == 0 && world.DevPlaceBuilding(owner, BuildingType.Mine, tile, 1e6f)) bombs++;
            }
            PlaceDefences(world, i);
            int walls = 0;
            foreach (int2 tile in WalkableSpiral(world, site, 600))
            {
                if (walls >= WallsPerOwner * 3 / 2) break;
                if (math.abs(tile.x - site.x) < 5 && math.abs(tile.y - site.y) < 5) continue;
                if (tile.x % 2 != 0 || tile.y % 2 != 0) continue; // spaced so units can still path
                walls++;
                int2 t = tile;
                List<int2> list = wallTiles[i];
                sim.Commands.Enqueue(new SimCommand { Kind = SimCommandKind.PlaceWall, OwnerId = owner, Tile = t, OnApplied = ok => { if (ok && list.Count < WallsPerOwner) list.Add(t); } });
            }
            for (int dy = -40; dy <= 40; dy++)
            for (int dx = -40; dx <= 40; dx++)
            {
                int2 t = site + new int2(dx, dy);
                if (world.Map.Grid.Contains(t) && world.Map.Grid.TileAt(t) == TileType.Wall && rockTiles[i].Count < 400) rockTiles[i].Add(t);
            }
            for (int k = 0; k < BuildersPerOwner; k++) { List<int> ids = builderIds[i]; world.DevSpawnUnit(owner, (float2)site + new float2(-3 + k % 8, -7 - k / 8), id => { if (id > 0) ids.Add(id); }, UnitType.Builder); }
            for (int k = 0; k < DiggersPerOwner; k++) { List<int> ids = diggerIds[i]; world.DevSpawnUnit(owner, (float2)site + new float2(-3 + k % 8, -12 - k / 8), id => { if (id > 0) ids.Add(id); }, UnitType.Digger); }
        }
    }

    /// <summary>
    /// Owner <paramref name="i"/>'s v0.13 defences: <see cref="TurretsPerOwner"/> Gun turrets in two rows 6 and 8 tiles
    /// in front of its army's start, toward its front partner (the battle is at the midpoint, 12 tiles ahead, inside their
    /// range of 7 from the front row), spread 2 tiles apart across the front; and <see cref="JammersPerOwner"/> Jammers,
    /// half at the front's flanks and half by the HQ.
    /// </summary>
    private void PlaceDefences(WorldStateManager world, int i)
    {
        int owner = owners[i];
        float2 start = armyStart[i];
        float2 forward = math.normalizesafe((float2)armyStart[i ^ 1] - start);
        float2 across = new float2(-forward.y, forward.x);
        int turrets = 0;
        for (int k = 0; turrets < TurretsPerOwner && k < TurretsPerOwner * 8; k++)
        {
            int row = k % 2, column = k / 2;
            float lateral = (column % 2 == 0 ? 1f : -1f) * ((column + 1) / 2) * 2f; // 0, -2, 2, -4, 4, ...
            int2 tile = (int2)math.round(start + forward * (6f + 2f * row) + across * lateral);
            if (world.DevPlaceBuilding(owner, BuildingType.GunTurret, tile, 1e6f)) turrets++;
        }
        int jammers = 0;
        for (int k = 0; jammers < JammersPerOwner / 2 && k < 40; k++)
        {
            float lateral = (k % 2 == 0 ? 1f : -1f) * (24f + k / 2);
            if (world.DevPlaceBuilding(owner, BuildingType.Jammer, (int2)math.round(start + across * lateral), 1e6f)) jammers++;
        }
        int step = 0;
        foreach (int2 tile in WalkableSpiral(world, PairedSites(world.Map.HqSites, world.MapSize)[i], 900))
        {
            if (jammers >= JammersPerOwner) break;
            if (++step % 53 == 0 && world.DevPlaceBuilding(owner, BuildingType.Jammer, tile, 1e6f)) jammers++;
        }
        WarLog.Info(LogCategory.Dev, $"owner {i}: {turrets} Gun turrets, {jammers} Jammers");
    }

    /// <summary>Keeps the Builders building walls and the Diggers digging rock, in batches of ten.</summary>
    private void IssueSiegeOrders(SimContext sim, int tick)
    {
        if (!siegeSetUp) return;
        int round = tick / OrderEveryTicks;
        for (int i = 0; i < Owners; i++)
        {
            if (PlayerOwned(i)) continue;
            Batches(sim, builderIds[i], wallTiles[i], OrderKind.Build, owners[i], round);
            Batches(sim, diggerIds[i], rockTiles[i], OrderKind.Dig, owners[i], round);
        }
    }

    private static void Batches(SimContext sim, List<int> ids, List<int2> targets, OrderKind kind, int owner, int round)
    {
        if (ids == null || ids.Count == 0 || targets == null || targets.Count == 0) return;
        for (int b = 0; b * 10 < ids.Count; b++)
        {
            int count = math.min(10, ids.Count - b * 10);
            var batch = new int[count];
            ids.CopyTo(b * 10, batch, 0, count);
            sim.Commands.Enqueue(new SimCommand { Kind = SimCommandKind.OrderUnits, Order = kind, OwnerId = owner, Tile = targets[(round * 7 + b) % targets.Count], Ids = batch });
        }
    }

    private readonly long[] typeBytes = new long[8], typeUnits = new long[8];
    private static readonly List<EnterUnit> scratchEnters = new List<EnterUnit>();
    private static readonly List<RouteUnit> scratchRoutes = new List<RouteUnit>();
    private static readonly List<CorrectionUnit> scratchCorrections = new List<CorrectionUnit>();
    private static readonly List<HealthUnit> scratchHealth = new List<HealthUnit>();
    private static readonly List<LeaveUnit> scratchLeaves = new List<LeaveUnit>();
    private static readonly List<AttackEvent> scratchAttacks = new List<AttackEvent>();
    private static readonly List<int2> scratchTiles = new List<int2>();

    /// <summary>
    /// Diagnostics (-perfBreakdown): adds a replication payload's bytes and units per message type (one bot's stream here, the
    /// measured player's in <see cref="PerfClient"/>). Main thread only.
    /// </summary>
    internal static void CountTypes(ArraySegment<byte> segment, long[] typeBytes, long[] typeUnits)
    {
        var reader = new NetworkReader(segment);
        while (reader.Remaining > 0)
        {
            int before = reader.Position;
            MessageType type = Messages.PeekType(reader);
            int units;
            scratchTiles.Clear();
            switch (type)
            {
                case MessageType.Enter: scratchEnters.Clear(); Messages.DecodeEnter(reader, scratchEnters, scratchTiles); units = scratchEnters.Count; break;
                case MessageType.MoveOrder: scratchRoutes.Clear(); Messages.DecodeMoveOrder(reader, scratchRoutes, scratchTiles); units = scratchRoutes.Count; break;
                case MessageType.Correction: scratchCorrections.Clear(); Messages.DecodeCorrection(reader, scratchCorrections, out _); units = scratchCorrections.Count; break;
                case MessageType.Health: scratchHealth.Clear(); Messages.DecodeHealth(reader, scratchHealth); units = scratchHealth.Count; break;
                case MessageType.Leave: scratchLeaves.Clear(); Messages.DecodeLeave(reader, scratchLeaves); units = scratchLeaves.Count; break;
                case MessageType.Attack: scratchAttacks.Clear(); Messages.DecodeAttack(reader, scratchAttacks); units = scratchAttacks.Count; break;
                default: return;
            }
            typeBytes[(int)type] += reader.Position - before;
            typeUnits[(int)type] += units;
        }
    }

    /// <summary>Writes <see cref="CountTypes"/>' totals as <c>type,bytes,units</c>.</summary>
    internal static void WriteBreakdown(string path, long[] typeBytes, long[] typeUnits)
    {
        var lines = new System.Text.StringBuilder("type,bytes,units\n");
        for (int t = 1; t < typeBytes.Length; t++) lines.AppendLine($"{(MessageType)t},{typeBytes[t]},{typeUnits[t]}");
        File.WriteAllText(path, lines.ToString());
    }

    /// <summary>Spawns a unit for army <paramref name="army"/> on each of <paramref name="tiles"/> (up to <paramref name="count"/>).</summary>
    private int Spawn(WorldStateManager world, int army, int count, IEnumerable<int2> tiles)
    {
        int placed = 0;
        foreach (int2 tile in tiles)
        {
            if (placed >= count) break;
            pendingSpawns[army]++;
            world.DevSpawnUnit(owners[army], (float2)tile + 0.5f, id =>
            {
                pendingSpawns[army]--;
                if (id > 0) armyIds[army].Add(id);
            }, MixedType(spawnCounter++));
            placed++;
        }
        return placed;
    }

    private int spawnCounter;

    /// <summary>WAR_PERF_TANKS_ONLY=1 deals the old all-Tank armies, to tell the roster's cost from the code's.</summary>
    private static readonly bool TanksOnly = System.Environment.GetEnvironmentVariable("WAR_PERF_TANKS_ONLY") == "1";

    /// <summary>WAR_PERF_NO_BOMBERS=1 deals the v0.19 roster (a Tank for the Bomber), to tell the Bombers' cost from the rest of v0.20's.</summary>
    private static readonly bool NoBombers = System.Environment.GetEnvironmentVariable("WAR_PERF_NO_BOMBERS") == "1";

    /// <summary>
    /// The gate roster, dealt by a counter: 55 % Tanks, 15 % Scouts, 10 % Heavies, and 5 % each of Artillery, Snipers,
    /// Flamethrowers and (v0.20, spec §13: leaps, fire, shells and aims in the load) Bombers.
    /// </summary>
    public static UnitType MixedType(int k)
    {
        if (TanksOnly) return UnitType.Tank;
        int slot = k % 20;
        if (slot == 11) return NoBombers ? UnitType.Tank : UnitType.Bomber;
        if (slot < 12) return UnitType.Tank;
        if (slot < 15) return UnitType.Scout;
        if (slot < 17) return UnitType.Heavy;
        return slot == 17 ? UnitType.Artillery : slot == 18 ? UnitType.Sniper : UnitType.Flamethrower;
    }

    /// <summary>Keeps every army at strength while the battle kills it.</summary>
    private void TopUp()
    {
        WorldStateManager world = WorldStateManager.Instance;
        if (world == null) return;
        for (int i = 0; i < Owners; i++)
        {
            int missing = UnitsPerOwner - armyIds[i].Count - pendingSpawns[i];
            if (missing <= 0) continue;
            List<int2> ring = reinforcementTiles[i];
            int n = math.min(missing, MaxTopUpPerOwner);
            var tiles = new List<int2>(n);
            for (int k = 0; k < n && ring.Count > 0; k++) tiles.Add(ring[reinforcementCursor[i]++ % ring.Count]);
            Spawn(world, i, n, tiles);
        }
    }

    private void Finish()
    {
        string dir = ArgValue("-perfOut") ?? Path.Combine(Application.persistentDataPath, "PerfResults");
        string path = Path.Combine(dir, "perf.csv");
        var budgets = new Dictionary<string, (string, double, bool)>
        {
            ["perf.tick.main"] = ("p95", 28.0, true), // raised from 25 from v0.19 on (owner, 2026-11-06; roadmap §3)
            ["perf.bw.avg"] = ("mean", 262144.0, true),
            ["perf.bw.peak1s"] = ("max", 786432.0, true),
        };
        // A headless host (WAR_PERF_HEADLESS_HOST=1, tools/perf-10k.sh) draws nothing, so its frame rate means nothing (perf-run.sh);
        // there the measured client's perf.client.fps is the frame budget.
        if (!Application.isBatchMode) budgets["perf.fps"] = ("mean", 60.0, false);
        if (AiRun) budgets["perf.part.ai"] = ("p95", 8.0, true); // v0.14 spec §12: AI thinking with 7 Hard AIs (v0.21 part 3: 8 ms, owner 2026-11-23)
        // Server stability (proposed with the 10,000-unit benchmark): no errors and no dropped connections at any scale, and at 10,000
        // units Unity's memory grows at most 64 MB over the sampled window (memory.csv has it each second, for a soak's trend).
        if (!double.IsNaN(firstMemoryMb))
        {
            stats.Add("perf.server.memGrowthMB", lastMemoryMb - firstMemoryMb);
            stats.Add("perf.server.errors", errors);
            stats.Add("perf.server.drops", Math.Max(0, connectionsAtStart - fewestConnections));
            if (Owners * UnitsPerOwner <= 10000) budgets["perf.server.memGrowthMB"] = ("max", 64.0, true);
            budgets["perf.server.errors"] = ("max", 0.0, true);
            budgets["perf.server.drops"] = ("max", 0.0, true);
        }
        stats.WriteCsv(path, budgets);
        // WAR_PERF_TICKS=1: every tick's numbers as well (ticks.csv), to see what lines up on the slow ticks.
        if (Environment.GetEnvironmentVariable("WAR_PERF_TICKS") == "1") stats.WriteSeries(Path.Combine(dir, "ticks.csv"), "perf.tick.main");
        if (memorySeries.Length > 0) File.WriteAllText(Path.Combine(dir, "memory.csv"), memorySeries.ToString());
        WarLog.Info(LogCategory.Dev, $"wrote {path}");
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-perfBreakdown") >= 0)
        {
            WriteBreakdown(Path.Combine(dir, "breakdown.csv"), typeBytes, typeUnits);
        }
        enabled = false;
        Application.Quit();
    }

    /// <summary>
    /// The perf layout's eight sites, ordered so that sites (0,1), (2,3), (4,5) and (6,7) are front partners: in each
    /// quadrant of the map, the site nearest the quadrant's centre and its nearest neighbour in that quadrant. The four
    /// fronts are separate battles, as on the old circle of clearings (a fixed rule on the seeded map, so the gate's
    /// layout is stable). Pairing the nearest sites anywhere put three fronts within ~250 tiles of each other.
    /// </summary>
    internal static int2[] PairedSites(int2[] all, int size)
    {
        var result = new List<int2>();
        for (int q = 0; q < 4 && result.Count < Owners; q++)
        {
            int2 lo = new int2(q % 2 * size / 2, q / 2 * size / 2), hi = lo + size / 2;
            float2 centre = (float2)(lo + hi) * 0.5f;
            var inside = new List<int2>();
            foreach (int2 s in all) if (math.all(s >= lo) && math.all(s < hi)) inside.Add(s);
            if (inside.Count < 2) continue;
            inside.Sort((a, b) => math.distancesq(centre, a).CompareTo(math.distancesq(centre, b)));
            int2 first = inside[0], partner = inside[1];
            foreach (int2 s in inside)
                if (!s.Equals(first) && math.distancesq(first, s) < math.distancesq(first, partner)) partner = s;
            result.Add(first);
            result.Add(partner);
        }
        return result.ToArray();
    }

    // ---- v0.14: the AI run (-perfAi [difficulty]) ----

    /// <summary>
    /// True with <c>-perfAi</c>: the gate's second run (v0.14 spec §12). Seven lobby AI seats of the given difficulty
    /// (Hard by default, Random styles) play a real Free-for-all on the 1024² map (seed 1) with the host sitting out (no
    /// HQ); the match is fast-forwarded (<c>-perfAiScale</c>, 8) through <c>-perfAiWarmupMinutes</c> (12) of play, so the
    /// AIs have bases and armies, then runs at normal speed for <see cref="SampleTicks"/> ticks, recording the tick and
    /// <c>perf.part.ai</c> (budget 8 ms p95, v0.21 part 3). No bots, armies or virtual clients: the AIs make the load.
    /// </summary>
    private static bool AiRun => ArgValue("-perfAi") != null || Array.IndexOf(Environment.GetCommandLineArgs(), "-perfAi") >= 0;

    private float aiRunWarmupSeconds;
    private bool aiRunPlaying;
    private double aiRunPlayingSince = double.NaN;

    private IEnumerator StartAiRun(GameConfigData config)
    {
        string named = ArgValue("-perfAi");
        AiDifficulty difficulty = named != null && !named.StartsWith("-") && Enum.TryParse(named, out AiDifficulty d) && d != AiDifficulty.Scripted ? d : AiDifficulty.Hard;
        aiRunWarmupSeconds = 60f * (float.TryParse(ArgValue("-perfAiWarmupMinutes"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float m) ? math.max(0f, m) : 12f);
        float scale = float.TryParse(ArgValue("-perfAiScale"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float s) ? math.clamp(s, 1f, 32f) : 8f;

        GameManager.Instance.HostServer();
        yield return new WaitUntil(() => NetworkClient.isConnected && NetworkClient.localPlayer != null && GameCore.Instance != null);
        GameCore core = GameCore.Instance;
        MatchSettings settings = core.Settings;
        settings.Mode = MatchMode.FreeForAll;
        settings.MapSize = 1024;
        settings.Seed = 1;
        settings.StartPickSeconds = StartPickRules.Unlimited;
        core.Settings = settings;
        for (int i = 1; i < Owners; i++)
            if (core.AddAi(difficulty, AiStyle.Random) == null) Fail($"could not add AI seat {i}");
        core.DevStartMatch(settings);
        yield return new WaitUntil(() => WorldStateManager.Instance != null && WorldStateManager.Instance.Sim != null && core.CurrentState == GameState.PlacingHQ);
        // The host sits out (no HQ): the AIs place theirs from their dealt options.
        NetworkClient.localPlayer.GetComponent<ClientPlayer>().hasPlacedHQ = true;
        core.CheckHQPlacementProgress();
        yield return new WaitUntil(() => core.CurrentState == GameState.Playing);
        Time.timeScale = scale;
        Time.maximumDeltaTime = math.max(1f / 3f, 0.05f * scale);
        aiRunPlaying = true;
        WarLog.Info(LogCategory.Dev, $"AI run: 7 {difficulty} AIs playing; warming up {aiRunWarmupSeconds / 60f:F0} min at {scale}x");
    }

    private void UpdateAiRun()
    {
        SimContext sim = SimContext.Current;
        WorldStateManager world = WorldStateManager.Instance;
        if (!aiRunPlaying || sim == null || world == null || world.AiRunner == null) return;
        if (GameCore.Instance == null || GameCore.Instance.CurrentState != GameState.Playing) { Fail("the AI match ended before sampling finished"); aiRunPlaying = false; return; }
        double now = world.AiRunner.Now;
        if (double.IsNaN(aiRunPlayingSince)) aiRunPlayingSince = now;
        int tick = sim.Clock.Tick;
        if (startTick < 0)
        {
            if (now - aiRunPlayingSince < aiRunWarmupSeconds) return;
            Time.timeScale = 1f;
            Time.maximumDeltaTime = 1f / 3f;
            startTick = tick;
            lastTick = tick;
            WarLog.Info(LogCategory.Dev, $"AI run: sampling at {sim.Clock.UnitCount} units");
            return;
        }
        stats.Add("perf.fps", 1.0 / Math.Max(1e-6, Time.unscaledDeltaTime));
        stats.Add("perf.frame.ms", Time.unscaledDeltaTime * 1000.0);
        if (tick == lastTick) return;
        lastTick = tick;
        stats.Add("perf.tick.main", SimTiming.LastMainThreadMs - SimTiming.LastBoundaryWaitMs);
        stats.Add("perf.tick.wait", SimTiming.LastBoundaryWaitMs);
        stats.Add("perf.tick.replication", ReplicationService.LastMilliseconds);
        stats.Add("perf.part.settled", SimTiming.LastSettledMs);
        stats.Add("perf.part.matchSettled", SimTiming.LastMatchSettledMs);
        stats.Add("perf.part.ai", SimTiming.LastAiMs);
        stats.Add("perf.part.commands", SimTiming.LastCommandsMs);
        stats.Add("perf.part.stages", SimTiming.LastStagesMs);
        stats.Add("perf.part.combat", SimTiming.LastCombatJobsMs);
        if (SimTiming.LastVisionRan) stats.Add("perf.part.vision", SimTiming.LastVisionJobsMs);
        stats.Add("perf.units", sim.Clock.UnitCount);
        if (tick - startTick >= SampleTicks) { aiRunPlaying = false; Finish(); }
    }

    private static bool PlaceNear(WorldStateManager world, int owner, int2 site)
    {
        for (int ring = 0; ring < 40; ring++)
        for (int i = 0; i < math.max(1, 8 * ring); i++)
            if (world.DevPlaceBuilding(owner, BuildingType.Base, RingTile(site, ring, i), 1e7f)) return true;
        return false;
    }

    private static IEnumerable<int2> WalkableSpiral(WorldStateManager world, int2 origin, int count)
    {
        int found = 0;
        for (int ring = 0; found < count && ring < 300; ring++)
        for (int i = 0; i < math.max(1, 8 * ring) && found < count; i++)
        {
            int2 tile = RingTile(origin, ring, i);
            if (!world.Map.Grid.IsWalkable(tile)) continue;
            found++;
            yield return tile;
        }
    }

    private static int2 RingTile(int2 origin, int ring, int i)
    {
        if (ring == 0) return origin;
        int side = 2 * ring;
        if (i < side) return new int2(origin.x - ring + i, origin.y - ring);
        i -= side;
        if (i < side) return new int2(origin.x + ring, origin.y - ring + i);
        i -= side;
        if (i < side) return new int2(origin.x + ring - i, origin.y + ring);
        i -= side;
        return new int2(origin.x - ring, origin.y + ring - i);
    }

    internal static string ArgValue(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static int ArgInt(string name, int fallback, int min, int max) => int.TryParse(ArgValue(name), out int v) ? math.clamp(v, min, max) : fallback;

    private void Fail(string reason)
    {
        WarLog.Error(LogCategory.Dev, $"{reason}");
        Application.Quit(1);
    }
}
