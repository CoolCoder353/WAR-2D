using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Config;
using Mirror;
using Newtonsoft.Json;
using UnityEngine;
using WAR2D.Dev.Logging;

/// <summary>
/// One AI-vs-AI match for the v0.14 bench (<c>tools/ai-bench.sh</c>, spec §12). Started with <c>-perf -aiBench
/// &lt;result.json&gt;</c> (and <c>-port n</c> when several run at once), it hosts a lobby, adds two AI seats
/// (<c>-benchA</c> / <c>-benchB</c> as <c>Difficulty:Style</c>), starts a 1v1 Free-for-all on a generated map
/// (<c>-benchSize</c>, <c>-benchSeed</c>) with the host out of the match (it places no HQ, so the win/loss rules drop it
/// at once), runs the match at <c>-benchScale</c> times speed (the dev fast-forward) until GameOver or
/// <c>-benchCapMinutes</c> of match time, and writes the result as JSON: the winner, the match length, and per seat its
/// style, peak army, first attack, attacks, retreats, highest balance, unpaid seconds and whether it conceded. A match
/// still running at the cap is a <c>cap</c> result (a failure to fix). Replays are off. Does nothing without the flags.
/// </summary>
public sealed class AiBench : MonoBehaviour
{
    /// <summary>True when this process runs a bench match (<c>-perf -aiBench</c>).</summary>
    public static bool Requested => DevApi.PerfFlag && PerfMatch.ArgValue("-aiBench") != null;

    private sealed class SeatResult
    {
        public int owner;
        public string difficulty, style, callsign;
        /// <summary>v0.21 part 3: its side (0 or 1).</summary>
        public int team;
        /// <summary>v0.21 part 3 §14: goals, Builders, expansions, walls, forces, forecasts, unit control, memory, allies.</summary>
        public Dictionary<string, object> part3;
        /// <summary>v0.21.3 §9: it played the -benchChampion config.</summary>
        public bool champion;
        public bool won, conceded;
        public int peakArmy, attacks, retreats, finalArmy, finalBuildings;
        public float firstAttackSeconds = -1f, peakResources, unpaidSeconds;
        public Dictionary<string, int> finalUnits = new Dictionary<string, int>();
        /// <summary>Each match minute: minute, balance, income and upkeep (its estimates), army, buildings, Miners, producers, army mode.</summary>
        public List<string> timeline = new List<string>();
        /// <summary>The army's last decisions (attacks, staging, retreats, recalls).</summary>
        public string[] armyLog;
        /// <summary>AI overhaul: the style it ended on, its style switches (none since v0.21.3), its attacks' trades, its last caution, raids, slips and kill ledger.</summary>
        public string finalStyle;
        public string[] switches, trades;
        public float caution = 1f, killed, lost;
        public int raids, slips;
        /// <summary>v0.21 phase 0: seconds its army idled big enough to attack, targets given up on, income earned, and its balance at the end.</summary>
        public float idleArmySeconds, earned, finalResources;
        public int giveUps;
        /// <summary>v0.21: posts taken, forward bases started, breaches started.</summary>
        public int postsTaken, forwardBases, breaches;
        /// <summary>v0.21 part 2: cancels by reason, seconds from a blueprint's placement to its first progress (mean, longest), and blueprints the old stuck rule would have cancelled.</summary>
        public Dictionary<string, int> cancels = new Dictionary<string, int>();
        public float waitFirstMean, waitFirstMax;
        public int oldRuleCancels;
        /// <summary>v0.21 part 2 phases 2 to 4: held expansions with a turret (at the end), seconds from a claim to its first turret, alarms and the seconds to their response order and to arrival (-1: none).</summary>
        public int expansionsTurreted, expansionsHeld, alarmsOpened;
        public float claimToTurret = -1f, alarmResponse = -1f, alarmArrival = -1f;
        [JsonIgnore] public int nextMinute;
    }

    private sealed class BenchResult
    {
        public int size;
        public uint seed;
        public string outcome; // "win", "draw", "cap", "error"
        public float matchSeconds, wallSeconds;
        public string error;
        /// <summary>v0.21 part 3: the mind/hands override, if any.</summary>
        public string overrides = "";
        /// <summary>v0.21.3 §9: the champion side B played (its file name), if any.</summary>
        public string champion = "";
        public List<SeatResult> seats = new List<SeatResult>();
        /// <summary>
        /// Stall 2 (G6): each HQ destroyed: by the owner that last hit it (the server's record, review R2-4), and what that
        /// seat's units by it were doing (its brain's kill, else <c>hqNear</c>): "planned" (a Destroy base's Main force),
        /// "raid", "defend", "reflex" or "unknown".
        /// </summary>
        public List<HqKill> hqKills = new List<HqKill>();
    }

    private sealed class HqKill
    {
        public int loser, by;
        public string category;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Boot()
    {
        if (!Requested) return;
        var go = new GameObject("AiBench");
        DontDestroyOnLoad(go);
        go.AddComponent<AiBench>();
    }

    private readonly BenchResult result = new BenchResult();
    private string outPath;
    private float wallStart, watchdogMinutes = 70f;
    private bool finished;
    /// <summary>The brain factory to put back when the match ends (set when a champion replaced it).</summary>
    private Func<AiSeat, IAiBrain> standardFactory;
    private bool factoryReplaced;

    /// <summary>A stuck run (an exception in the match loop) still ends, as an error.</summary>
    private void Update()
    {
        if (!finished && Time.realtimeSinceStartup - wallStart > watchdogMinutes * 60f) Finish("error", "watchdog: the bench loop stopped");
    }

    private IEnumerator Start()
    {
        wallStart = Time.realtimeSinceStartup;
        outPath = PerfMatch.ArgValue("-aiBench");
        Application.targetFrameRate = -1;
        QualitySettings.vSyncCount = 0;
        yield return new WaitUntil(() => GameManager.Instance != null);

        result.size = int.TryParse(PerfMatch.ArgValue("-benchSize"), out int size) ? size : 256;
        result.seed = uint.TryParse(PerfMatch.ArgValue("-benchSeed"), out uint seed) && seed != 0 ? seed : 1u;
        float capMinutes = float.TryParse(PerfMatch.ArgValue("-benchCapMinutes"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float cap) ? cap : 40f;
        float scale = float.TryParse(PerfMatch.ArgValue("-benchScale"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float s) ? Mathf.Clamp(s, 1f, 100f) : 32f;
        float wallCapMinutes = float.TryParse(PerfMatch.ArgValue("-benchWallMinutes"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float w) ? w : 60f;
        watchdogMinutes = wallCapMinutes + 5f;

        GameConfigData config = ConfigLoader.LoadConfig();
        config.Replays.Enabled = false;
        config.Match.CountdownSeconds = 0.5f;
        if (!ConfigLoader.IsValid) { Finish("error", "GameConfig.xml is invalid"); yield break; }

        // v0.21.3 §9: -benchSpeed and -benchMistakes play every seat at these dials (any number).
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var any = System.Globalization.NumberStyles.Float;
        bool hasSpeed = float.TryParse(PerfMatch.ArgValue("-benchSpeed"), any, inv, out float benchSpeed) && !float.IsNaN(benchSpeed) && !float.IsInfinity(benchSpeed);
        bool hasMistakes = float.TryParse(PerfMatch.ArgValue("-benchMistakes"), any, inv, out float benchMistakes) && !float.IsNaN(benchMistakes) && !float.IsInfinity(benchMistakes);
        if (hasSpeed || hasMistakes)
        {
            ApplyDials(config.Ai, hasSpeed, benchSpeed, hasMistakes, benchMistakes);
            var parts = new List<string>(2);
            if (hasSpeed) parts.Add($"speed {benchSpeed.ToString(inv)}");
            if (hasMistakes) parts.Add($"mistakes {benchMistakes.ToString(inv)}");
            result.overrides = string.Join(", ", parts);
        }

        // v0.21.3 §9: -benchChampion: side B's seats play this config's <Ai> (a saved champion).
        string championFile = PerfMatch.ArgValue("-benchChampion");
        AiConfig championAi = null;
        if (!string.IsNullOrEmpty(championFile))
        {
            var errors = new List<string>();
            GameConfigData champ;
            try { champ = ConfigParser.Parse(File.ReadAllText(championFile), errors); }
            catch (Exception e) { Finish("error", $"champion config: {e.Message}"); yield break; }
            if (errors.Count > 0) { Finish("error", $"champion config: {errors[0]}"); yield break; }
            championAi = champ.Ai;
            if (hasSpeed || hasMistakes) ApplyDials(championAi, hasSpeed, benchSpeed, hasMistakes, benchMistakes);
            result.champion = Path.GetFileNameWithoutExtension(championFile);
        }
        var championSeats = new HashSet<int>();
        if (championAi != null)
        {
            standardFactory = AiBrains.Factory;
            factoryReplaced = true;
            Func<AiSeat, IAiBrain> standard = standardFactory;
            AiBrains.Factory = seat => championSeats.Contains(seat.OwnerId) ? AiBrains.ForWith(seat, championAi) : standard(seat);
        }

        try { GameManager.Instance.HostServer(); }
        catch (Exception e) { Finish("error", $"could not host: {e.Message}"); yield break; }
        float hostStart = Time.realtimeSinceStartup;
        yield return new WaitUntil(() => (NetworkClient.isConnected && NetworkClient.localPlayer != null && GameCore.Instance != null) || Time.realtimeSinceStartup - hostStart > 30f);
        GameCore core = GameCore.Instance;
        if (core == null || NetworkClient.localPlayer == null) { Finish("error", "could not host"); yield break; }

        // v0.21 part 3 §14: -benchA and -benchB are a side each: one seat, or several ("Hard:Turtle,Normal:Rusher") for a team match.
        var seats = new List<AiSeat>();
        var teamOf = new Dictionary<AiSeat, int>();
        bool teams = false;
        var sides = new[] { "-benchA", "-benchB" };
        foreach (string arg in sides) if ((PerfMatch.ArgValue(arg) ?? "").Contains(",")) teams = true;
        // Teams are picked in the lobby: the mode first, then each seat's team.
        if (teams) core.Settings.Mode = MatchMode.Teams;
        for (int side = 0; side < sides.Length; side++)
        {
            string[] specs = (PerfMatch.ArgValue(sides[side]) ?? "Normal:Balanced").Split(',');
            foreach (string spec in specs)
            {
                string[] parts = spec.Split(':');
                if (!Enum.TryParse(parts[0], out AiDifficulty difficulty) || !Enum.TryParse(parts.Length > 1 ? parts[1] : "Random", out AiStyle style))
                {
                    Finish("error", $"bad seat '{spec}'");
                    yield break;
                }
                AiSeat seat = core.AddAi(difficulty, style, -1, teams ? side : TeamRules.NoTeam);
                if (seat == null) { Finish("error", $"could not add seat '{spec}'"); yield break; }
                seats.Add(seat);
                teamOf[seat] = side;
                if (championAi != null && side == 1) championSeats.Add(seat.OwnerId);
            }
        }

        MatchSettings settings = core.Settings;
        settings.Mode = teams ? MatchMode.Teams : MatchMode.FreeForAll;
        settings.MapSize = result.size;
        settings.Seed = result.seed;
        settings.StartPickSeconds = StartPickRules.Unlimited;
        core.DevStartMatch(settings);
        float startAt = Time.realtimeSinceStartup;
        yield return new WaitUntil(() => (WorldStateManager.Instance != null && WorldStateManager.Instance.Sim != null && core.CurrentState == GameState.PlacingHQ) || Time.realtimeSinceStartup - startAt > 60f);
        if (core.CurrentState != GameState.PlacingHQ) { Finish("error", "the match did not start"); yield break; }

        // The host sits out: marked placed without an HQ, it holds nothing and the win/loss rules drop it at once.
        NetworkClient.localPlayer.GetComponent<ClientPlayer>().hasPlacedHQ = true;
        core.CheckHQPlacementProgress();

        Time.timeScale = scale;
        Time.maximumDeltaTime = Mathf.Max(1f / 3f, 0.05f * scale);

        var bySeat = new Dictionary<AiSeat, SeatResult>();
        foreach (AiSeat seat in seats)
        {
            var r = new SeatResult { owner = seat.OwnerId, difficulty = seat.Difficulty.ToString(), callsign = seat.Callsign, team = teamOf[seat], champion = championSeats.Contains(seat.OwnerId) };
            bySeat[seat] = r;
            result.seats.Add(r);
        }

        double playingSince = double.NaN;
        float nextSample = 0f;
        while (true)
        {
            WorldStateManager world = WorldStateManager.Instance;
            double now = world != null && world.AiRunner != null ? world.AiRunner.Now : 0;
            GameState state = core.CurrentState;
            if (state == GameState.Playing && double.IsNaN(playingSince)) playingSince = now;
            double played = double.IsNaN(playingSince) ? 0 : now - playingSince;
            if (state == GameState.Playing && Time.realtimeSinceStartup >= nextSample)
            {
                nextSample = Time.realtimeSinceStartup + 0.25f;
                foreach (AiSeat seat in seats) Sample(seat, bySeat[seat], (float)played);
                result.matchSeconds = (float)played;
            }
            if (state == GameState.GameOver || state == GameState.Lobby) break;
            if (played > capMinutes * 60f) { Finish("cap", null); yield break; }
            if (Time.realtimeSinceStartup - wallStart > wallCapMinutes * 60f) { Finish("cap", "wall-clock cap"); yield break; }
            yield return null;
        }

        int winners = 0;
        foreach (AiSeat seat in seats)
        {
            SeatResult r = bySeat[seat];
            r.won = seat.Player.state == PlayerState.Playing && core.CurrentState == GameState.GameOver;
            if (r.won) winners++;
        }
        // Stall 2 (G6): one last look at every brain (the match ends the tick the HQ falls, between samples), then who
        // destroyed each HQ.
        foreach (AiSeat seat in seats)
        {
            try { Sample(seat, bySeat[seat], result.matchSeconds); }
            catch (Exception e) { WarLog.Warn(LogCategory.Dev, $"bench: last sample of {seat.Callsign} failed: {e.Message}"); }
        }
        foreach (AiSeat lost in seats)
        {
            if (bySeat[lost].won || core.CurrentState != GameState.GameOver) continue;
            others.Clear();
            foreach (AiSeat other in seats)
                if (other != lost && bySeat[other].part3 != null) others.Add((other.OwnerId, bySeat[other].part3));
            string category = HqKiller(lost.OwnerId, core.HqLastHitBy(lost.OwnerId), others, out int by);
            result.hqKills.Add(new HqKill { loser = lost.OwnerId, by = by, category = category });
        }
        Finish(winners > 0 ? "win" : "draw", null);
    }

    private readonly List<(int owner, Dictionary<string, object> part3)> others = new List<(int, Dictionary<string, object>)>(4);

    /// <summary>
    /// Stall 2 (G6): what destroyed <paramref name="loser"/>'s HQ, from the other seats' last <c>part3</c> status. Review
    /// R2-4: the killer is the owner the server says last hit that HQ (<paramref name="lastHitBy"/>,
    /// <see cref="GameCore.HqLastHitBy"/>), and the kill is what that seat's brain says its units by the HQ were doing
    /// (<c>hqKilledBy</c>, per loser, else <c>hqNear</c>: the match ends the tick the HQ falls, maybe before that brain thinks
    /// again; its units within the longest weapon range of the HQ, <see cref="WAR2D.Ai.ArmyManager.HqWatchRadius"/>):
    /// "planned", "raid", "defend" or "reflex"; "unknown" when that seat's brain has neither. With no last hit recorded (0),
    /// the first seat whose brain says so, as before. Never another loser's entry or a running total (review M6).
    /// <paramref name="by"/> is the killer's owner (0: none).
    /// </summary>
    internal static string HqKiller(int loser, int lastHitBy, IReadOnlyList<(int owner, Dictionary<string, object> part3)> others, out int by)
    {
        by = 0;
        string key = loser.ToString();
        if (lastHitBy != 0 && lastHitBy != loser)
        {
            by = lastHitBy;
            foreach ((int owner, Dictionary<string, object> p3) in others)
                if (owner == lastHitBy)
                    foreach (string field in HqFields)
                        if (Credited(p3, field, key, out string c)) return c;
            return "unknown";
        }
        foreach (string field in HqFields)
            foreach ((int owner, Dictionary<string, object> p3) in others)
                if (Credited(p3, field, key, out string c))
                {
                    by = owner;
                    return c;
                }
        return "unknown";
    }

    private static readonly string[] HqFields = { "hqKilledBy", "hqNear" };

    private static bool Credited(Dictionary<string, object> p3, string field, string loser, out string category)
    {
        category = null;
        return p3 != null && p3.TryGetValue(field, out object d) && d is Dictionary<string, string> byLoser && byLoser.TryGetValue(loser, out category);
    }

    /// <summary>
    /// Reads a brain status's unit counts and returns its army (units other than Builders); while the seat is
    /// <paramref name="playing"/> they become its <paramref name="finalUnits"/> (review M7: the last sample, after a seat is
    /// out of the match with nothing left, keeps its units from before, as its final army and buildings).
    /// </summary>
    internal static int ReadUnits(Dictionary<string, int> finalUnits, Dictionary<string, object> status, bool playing)
    {
        int army = 0;
        if (playing) finalUnits.Clear();
        if (status.TryGetValue("units", out object u) && u is Dictionary<string, int> units)
            foreach (KeyValuePair<string, int> e in units)
            {
                if (playing) finalUnits[e.Key] = e.Value;
                if (e.Key != nameof(UnitType.Builder)) army += e.Value;
            }
        return army;
    }

    /// <summary>Reads one seat's state (its style, army, attacks and balance) from the brain's dev status.</summary>
    private static void Sample(AiSeat seat, SeatResult r, float played)
    {
        r.style = seat.ResolvedStyle.ToString();
        r.peakResources = Mathf.Max(r.peakResources, seat.Player.Resources);
        r.unpaidSeconds = seat.Player.UnpaidSeconds;
        if (!(seat.Brain is IAiBrainStatus brain)) return;
        Dictionary<string, object> status = brain.Status();
        int buildings = 0;
        int army = ReadUnits(r.finalUnits, status, seat.Player.state == PlayerState.Playing);
        if (status.TryGetValue("buildings", out object b) && b is Dictionary<string, int> built)
            foreach (KeyValuePair<string, int> e in built) buildings += e.Value;
        if (seat.Player.state == PlayerState.Playing)
        {
            r.finalArmy = army;
            r.finalBuildings = buildings;
        }
        r.peakArmy = Mathf.Max(r.peakArmy, army);
        int attacks = status.TryGetValue("attacks", out object a) ? Convert.ToInt32(a) : 0;
        if (attacks > 0 && r.firstAttackSeconds < 0f) r.firstAttackSeconds = played;
        r.attacks = attacks;
        r.retreats = status.TryGetValue("retreats", out object re) ? Convert.ToInt32(re) : 0;
        r.conceded = status.TryGetValue("conceded", out object c) && c is bool conceded && conceded;
        if (status.TryGetValue("armyLog", out object log) && log is string[] lines) r.armyLog = lines;
        if (status.TryGetValue("style", out object st)) r.finalStyle = st as string;
        if (status.TryGetValue("trades", out object tr) && tr is string[] trades) r.trades = trades;
        if (status.TryGetValue("caution", out object ca)) r.caution = Convert.ToSingle(ca);
        if (status.TryGetValue("raids", out object ra)) r.raids = Convert.ToInt32(ra);
        if (status.TryGetValue("slips", out object sl)) r.slips = Convert.ToInt32(sl);
        if (status.TryGetValue("killed", out object k)) r.killed = Convert.ToSingle(k);
        if (status.TryGetValue("lost", out object lo)) r.lost = Convert.ToSingle(lo);
        if (status.TryGetValue("idleArmy", out object ia)) r.idleArmySeconds = Convert.ToSingle(ia);
        if (status.TryGetValue("giveUps", out object gu)) r.giveUps = Convert.ToInt32(gu);
        if (status.TryGetValue("earned", out object ea)) r.earned = Convert.ToSingle(ea);
        if (status.TryGetValue("postsTaken", out object pt)) r.postsTaken = Convert.ToInt32(pt);
        if (status.TryGetValue("forwardStarted", out object fs)) r.forwardBases = Convert.ToInt32(fs);
        if (status.TryGetValue("breaches", out object br)) r.breaches = Convert.ToInt32(br);
        if (status.TryGetValue("cancels", out object cn) && cn is Dictionary<string, int> cancels) r.cancels = new Dictionary<string, int>(cancels);
        if (status.TryGetValue("waitFirstMean", out object wm)) r.waitFirstMean = Convert.ToSingle(wm);
        if (status.TryGetValue("waitFirstMax", out object wx)) r.waitFirstMax = Convert.ToSingle(wx);
        if (status.TryGetValue("oldRuleCancels", out object oc)) r.oldRuleCancels = Convert.ToInt32(oc);
        if (status.TryGetValue("expansionsTurreted", out object et) && seat.Player.state == PlayerState.Playing) r.expansionsTurreted = Convert.ToInt32(et);
        if (status.TryGetValue("expansionsHeld", out object eh) && seat.Player.state == PlayerState.Playing) r.expansionsHeld = Convert.ToInt32(eh);
        if (status.TryGetValue("claimToTurret", out object ct)) r.claimToTurret = Convert.ToSingle(ct);
        if (status.TryGetValue("alarmsOpened", out object ao)) r.alarmsOpened = Convert.ToInt32(ao);
        if (status.TryGetValue("alarmResponse", out object ar)) r.alarmResponse = Convert.ToSingle(ar);
        if (status.TryGetValue("alarmArrival", out object aa)) r.alarmArrival = Convert.ToSingle(aa);
        // v0.21 part 3 §14: the commander's readouts, as the brain gives them (numbers and small tables).
        if (status.TryGetValue("part3", out object p3) && p3 is Dictionary<string, object> part3) r.part3 = part3;
        if (seat.Player.state == PlayerState.Playing) r.finalResources = seat.Player.Resources;
        if (played >= r.nextMinute * 60f && seat.Player.state == PlayerState.Playing)
        {
            int Count(string key) => status.TryGetValue("buildings", out object bs) && bs is Dictionary<string, int> d && d.TryGetValue(key, out int n) ? n : 0;
            // Every key read here is one AiBrain.Status() produces; a missing one reads as 0 or "-" rather than failing the seat.
            object Key(string key) => status.TryGetValue(key, out object v) && v != null ? v : "-";
            float Number(string key) => status.TryGetValue(key, out object v) && v != null ? Convert.ToSingle(v) : 0f;
            r.timeline.Add($"{r.nextMinute}m res {seat.Player.Resources:F0} inc {Number("incomeEst"):F0} upk {Number("upkeepEst"):F0} army {army} bld {buildings} min {Count("Miner")} bar {Count("Barracks")} hf {Count("HeavyFactory")} sw {Count("SiegeWorkshop")} tur {Count("GunTurret")} exp {Key("expansions")} bp {Key("blueprints")} idle {Key("idleBuilders")} eb {Key("knownEnemyBases")} sc {Key("scout")} {Key("army")} free {Number("free"):F0} rq [{Key("requestList")}]");
            r.nextMinute++;
        }
    }

    /// <summary>Sets every difficulty's dials (a bench override) and resolves the config again.</summary>
    private static void ApplyDials(AiConfig ai, bool hasSpeed, float speed, bool hasMistakes, float mistakes)
    {
        foreach (AiDialsConfig dials in ai.Dials.Values)
        {
            if (hasSpeed) dials.Speed = speed;
            if (hasMistakes) dials.Mistakes = mistakes;
        }
        AiPolicy.ResolveAll(ai);
    }

    private void Finish(string outcome, string error)
    {
        if (finished) return;
        finished = true;
        if (factoryReplaced) { AiBrains.Factory = standardFactory; factoryReplaced = false; }
        result.outcome = outcome;
        result.error = error;
        result.wallSeconds = Time.realtimeSinceStartup - wallStart;
        try
        {
            string dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, JsonConvert.SerializeObject(result, Formatting.Indented));
        }
        catch (Exception e) { WarLog.Error(LogCategory.Dev, $"could not write {outPath}: {e.Message}"); }
        WarLog.Info(LogCategory.Dev, $"bench match {outcome} after {result.matchSeconds:F0} s ({result.wallSeconds:F0} s wall)");
        Time.timeScale = 1f;
        Application.Quit(outcome == "error" ? 1 : 0);
    }
}
