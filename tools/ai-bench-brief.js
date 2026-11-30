#!/usr/bin/env node
// A short summary of AI bench results (tools/ai-bench.sh): about eight lines in place of the full report, for quick
// tuning runs: per pairing, the stronger side's win rate with a 95% Wilson interval (by map size when there are
// several) and the matches that didn't finish; the stronger side's wins by its style and mirror wins by style; per
// difficulty, the economy at minute 10 and the mean highest balance; why each capped match didn't end; and which
// config it played (with the values that differ from the repo's). The exit criteria are the full report's: every match
// ends, and the stronger side wins at least 80% of every non-mirror pairing on every map size.
//
// Usage: node tools/ai-bench-brief.js <results-dir>... [--json]
//        (tools/ai-bench.sh --brief runs it; tools/ai-tune.js uses it as a module)
'use strict';
const fs = require('fs');
const path = require('path');
const xml = require('./lib/config-xml');

const ORDER = { Easy: 0, Normal: 1, Hard: 2 };
const STYLES = ['Rusher', 'Turtle', 'Expander', 'Balanced'];
const PAIRING_ORDER = ['Hard-Normal', 'Normal-Easy', 'Hard-Easy', 'Hard-Hard', 'Normal-Normal', 'Easy-Easy'];

/** Every result in the bench directories, plus an error entry for each job that never wrote one (as the full report). */
function loadGames(dirs) {
  const games = [];
  for (const dir of dirs) {
    const have = new Set();
    for (const f of fs.readdirSync(dir).filter((f) => f.endsWith('.json')).sort()) {
      let g;
      try { g = JSON.parse(fs.readFileSync(path.join(dir, f), 'utf8')); } catch { g = { outcome: 'error', error: 'unreadable result', seats: [] }; }
      const [size, pairing, seed] = f.slice(0, -5).split('_');
      if (!pairing) continue;
      games.push({ ...g, file: f, size: g.size || Number(size), pairing, seed: g.seed || Number(seed), seats: g.seats || [] });
      have.add(f);
    }
    const jobs = path.join(dir, 'jobs.txt');
    if (!fs.existsSync(jobs)) continue;
    for (const line of fs.readFileSync(jobs, 'utf8').split('\n').filter(Boolean)) {
      const name = line.split(/\s+/)[0];
      if (have.has(`${name}.json`)) continue;
      const [size, pairing, seed] = name.split('_');
      games.push({ file: `${name}.json`, size: Number(size), pairing, seed: Number(seed), outcome: 'error', error: 'no result (crashed or killed)', seats: [], matchSeconds: 0 });
    }
  }
  return games;
}

const isMirror = (pairing) => { const [a, b] = pairing.split('-'); return a === b; };

/** The stronger and the weaker seat of a non-mirror match (v0.21 part 3: of a team match, a seat of the stronger and of the weaker side, the winner first if it won). */
function strongWeak(g) {
  if (g.seats.length === 2) {
    const [a, b] = g.seats;
    return ORDER[a.difficulty] > ORDER[b.difficulty] ? [a, b] : [b, a];
  }
  const side = (t) => g.seats.filter((x) => (x.team || 0) === t);
  const power = (t) => side(t).reduce((n, x) => n + ORDER[x.difficulty], 0);
  const [s0, s1] = power(0) >= power(1) ? [side(0), side(1)] : [side(1), side(0)];
  const pick = (xs) => xs.find((x) => x.won) || xs[0];
  return [pick(s0), pick(s1)];
}

/** A finished match's seats count (1v1 or a team match). */
const played = (g) => g.seats.length >= 2;

/** The 95% Wilson score interval for k successes in n trials, as [low, high]. */
function wilson(k, n, z = 1.96) {
  if (!n) return [0, 1];
  const p = k / n, d = 1 + (z * z) / n;
  const c = (p + (z * z) / (2 * n)) / d;
  const h = (z * Math.sqrt((p * (1 - p)) / n + (z * z) / (4 * n * n))) / d;
  return [Math.max(0, c - h), Math.min(1, c + h)];
}

/** One line of a seat's per-minute timeline (Dev/AiBench.cs), or null. */
function parseMinute(line) {
  const m = /^(\d+)m res (-?\d+) inc (-?\d+) upk (-?\d+) army (\d+) bld (\d+)/.exec(line || '');
  if (!m) return null;
  const eb = / eb (\d+) /.exec(line), mode = / (\w+) free -?\d+ rq/.exec(line);
  return { minute: +m[1], res: +m[2], inc: +m[3], upk: +m[4], army: +m[5], bld: +m[6], bases: eb ? +eb[1] : null, mode: mode ? mode[1] : '?' };
}

const median = (xs) => { if (!xs.length) return NaN; const s = [...xs].sort((a, b) => a - b), m = s.length >> 1; return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2; };
const mean = (xs) => (xs.length ? xs.reduce((a, b) => a + b, 0) / xs.length : NaN);

/** Everything the brief, the tuner's scores and the exit criteria need, from a list of games. */
function summarise(games) {
  const sizes = [...new Set(games.map((g) => g.size))].sort((a, b) => a - b);
  // v0.21 part 3: team pairings ("HardxHard-HardxHard") after the 1v1 ones.
  const pairings = PAIRING_ORDER.filter((p) => games.some((g) => g.pairing === p)).concat([...new Set(games.map((g) => g.pairing))].filter((p) => p && !PAIRING_ORDER.includes(p)));
  const fails = games.filter((g) => g.outcome !== 'win');
  let met = fails.length === 0;
  const rows = pairings.map((p) => {
    const gs = games.filter((g) => g.pairing === p);
    const mirror = isMirror(p);
    const wonByStronger = (g) => g.outcome === 'win' && played(g) && strongWeak(g)[0].won;
    const bySize = sizes.map((s) => {
      const c = gs.filter((g) => g.size === s);
      const wins = mirror ? 0 : c.filter(wonByStronger).length;
      if (!mirror && c.length && wins / c.length < 0.8) met = false;
      return { size: s, games: c.length, wins };
    }).filter((c) => c.games);
    const wins = mirror ? 0 : gs.filter(wonByStronger).length;
    return {
      pairing: p, mirror, games: gs.length, wins, rate: mirror ? null : wins / gs.length, ci: mirror ? null : wilson(wins, gs.length),
      bySize, caps: gs.filter((g) => g.outcome === 'cap').length, draws: gs.filter((g) => g.outcome === 'draw').length,
      errors: gs.filter((g) => g.outcome === 'error').length,
      medianMinutes: median(gs.filter((g) => g.outcome === 'win').map((g) => g.matchSeconds / 60)),
    };
  });
  // The stronger side's results by the style it played, over the non-mirror pairings.
  const strongerByStyle = {};
  for (const st of STYLES) {
    const gs = games.filter((g) => !isMirror(g.pairing) && g.seats.length === 2 && strongWeak(g)[0].style === st);
    strongerByStyle[st] = { games: gs.length, wins: gs.filter((g) => g.outcome === 'win' && strongWeak(g)[0].won).length };
  }
  // Mirror matches: wins per seat of each style, all of them and only against a different style.
  const mirrorByStyle = {};
  for (const st of STYLES) {
    const seats = [], versusOther = [];
    for (const g of games.filter((g) => isMirror(g.pairing) && g.seats.length === 2)) {
      g.seats.forEach((x, i) => {
        if (x.style !== st) return;
        seats.push(x);
        if (g.seats[1 - i].style !== st) versusOther.push(x);
      });
    }
    mirrorByStyle[st] = { seats: seats.length, wins: seats.filter((x) => x.won).length, versusOther: versusOther.length, versusOtherWins: versusOther.filter((x) => x.won).length };
  }
  const byDifficulty = {};
  for (const d of ['Hard', 'Normal', 'Easy']) {
    const seats = games.flatMap((g) => g.seats).filter((x) => x.difficulty === d);
    if (!seats.length) continue;
    byDifficulty[d] = {
      seats: seats.length,
      highestBalance: mean(seats.map((x) => x.peakResources || 0)),
      unpaidSeconds: mean(seats.map((x) => x.unpaidSeconds || 0)),
      peakArmy: mean(seats.map((x) => x.peakArmy || 0)),
      firstAttackMinutes: mean(seats.filter((x) => x.firstAttackSeconds >= 0).map((x) => x.firstAttackSeconds / 60)),
      // AI overhaul fields (absent in older results): attacks' trades, caution, raids.
      caution: mean(seats.filter((x) => x.caution != null).map((x) => x.caution)),
      tradeRatio: (() => { const k = seats.reduce((n, x) => n + (x.killed || 0), 0), l = seats.reduce((n, x) => n + (x.lost || 0), 0); return l > 0 ? k / l : NaN; })(),
      raids: mean(seats.map((x) => x.raids || 0)),
      // v0.21 fields (absent in older results): the idle army clock, give-ups, and how much of what it earned it spent.
      hasV021: seats.some((x) => x.earned != null),
      idleMinutes: mean(seats.map((x) => (x.idleArmySeconds || 0) / 60)),
      giveUps: mean(seats.map((x) => x.giveUps || 0)),
      postsTaken: mean(seats.map((x) => x.postsTaken || 0)),
      forwardBases: mean(seats.map((x) => x.forwardBases || 0)),
      breaches: mean(seats.map((x) => x.breaches || 0)),
      // v0.21 part 2 fields (absent in older results): cancels by reason, the wait to a blueprint's first progress.
      hasPlanner: seats.some((x) => x.cancels != null),
      cancelStuck: mean(seats.map((x) => (x.cancels || {}).Stuck || 0)),
      cancelUnreachable: mean(seats.map((x) => (x.cancels || {}).Unreachable || 0)),
      cancelUpkeep: mean(seats.map((x) => (x.cancels || {}).Upkeep || 0)),
      oldRuleCancels: mean(seats.map((x) => x.oldRuleCancels || 0)),
      waitFirstMean: mean(seats.filter((x) => x.waitFirstMean > 0).map((x) => x.waitFirstMean)),
      waitFirstMax: seats.reduce((m, x) => Math.max(m, x.waitFirstMax || 0), 0),
      expTurretShare: (() => { const h = seats.reduce((n, x) => n + (x.expansionsHeld || 0), 0), t = seats.reduce((n, x) => n + (x.expansionsTurreted || 0), 0); return h > 0 ? t / h : NaN; })(),
      claimToTurret: median(seats.filter((x) => x.claimToTurret >= 0).map((x) => x.claimToTurret)),
      alarms: mean(seats.map((x) => x.alarmsOpened || 0)),
      alarmResponse: median(seats.filter((x) => x.alarmResponse >= 0).map((x) => x.alarmResponse)),
      alarmArrival: median(seats.filter((x) => x.alarmArrival >= 0).map((x) => x.alarmArrival)),
      spentShare: (() => { const e = seats.reduce((n, x) => n + (x.earned || 0), 0), k = seats.reduce((n, x) => n + Math.max(0, x.finalResources || 0), 0); return e > 0 ? 1 - k / e : NaN; })(),
    };
    // v0.21 part 3 fields (absent in older results): goals, Builders, expansions, walls, forces, forecasts, unit control, memory, allies.
    const p3 = games.flatMap((g) => g.seats.filter((x) => x.difficulty === d && x.part3).map((x) => ({ ...x.part3, minutes: Math.max(1, (g.matchSeconds || 60) / 60) })));
    if (p3.length) {
      const sum = (k) => p3.reduce((n, x) => n + (Number(x[k]) || 0), 0);
      // v0.21.3: the commander's objectives (older results: part 3's goals, under their old keys).
      const sumOf = (k, old) => p3.reduce((n, x) => n + (Number(x[k] ?? x[old]) || 0), 0);
      const drops = {};
      for (const x of p3) for (const [k, v] of Object.entries(x.objectiveEnds || x.goalDrops || {})) if (k !== 'Done' && k !== 'None') drops[k] = (drops[k] || 0) + v;
      const formed = {};
      for (const x of p3) for (const [k, v] of Object.entries(x.forcesFormed || {})) formed[k] = (formed[k] || 0) + v;
      byDifficulty[d].part3 = {
        seats: p3.length, goalsStarted: sumOf('objectivesStarted', 'goalsStarted') / p3.length, goalsDone: sumOf('objectivesDone', 'goalsDone') / p3.length, goalsDropped: sumOf('objectivesDropped', 'goalsDropped') / p3.length,
        deadlineShare: sumOf('objectivesStarted', 'goalsStarted') > 0 ? (drops.Deadline || 0) / sumOf('objectivesStarted', 'goalsStarted') : NaN,
        topDrops: Object.entries(drops).sort((a, b) => b[1] - a[1]).slice(0, 3),
        builders: mean(p3.map((x) => x.builders || 0)), builderTarget: mean(p3.map((x) => x.builderTarget || 0)),
        expStarted: sum('expansionsStarted'), expBuilt: sum('expansionsBuilt'), expDropped: sum('expansionsDropped'),
        // 2026-11-24: of the expansions that resolved (built or dropped), the share built; the same for seats still standing; still going at the end; lost after building.
        expLost: sum('expansionsLost'), expRunning: sumOf('takeRegionsRunning', 'expansionGoalsRunning'),
        expStandBuilt: p3.filter((x) => !x.eliminated).reduce((n, x) => n + (x.expansionsBuilt || 0), 0), expStandDropped: p3.filter((x) => !x.eliminated).reduce((n, x) => n + (x.expansionsDropped || 0), 0),
        expHeldNow: sum('expansionsHeldNow') / p3.length, expMiners: sum('expansionMiners') / p3.length, fwdNow: sum('forwardBasesNow') / p3.length, fwdProducers: sum('forwardProducers') / p3.length,
        startToPackage: median(p3.filter((x) => x.startToPackage >= 0).map((x) => x.startToPackage)),
        wallsWanted: sum('wallsWanted'), wallsFinished: sum('wallsFinished'), wallsRemoved: sum('wallsRemoved') / p3.length, wallTilesMissing: sum('wallTilesMissing'), wallTilesUnbuilt: sum('wallTilesUnbuilt'), wallTilesBlocked: sum('wallTilesBlocked'), wallsOverdue: sum('wallsOverdue'), wallsOverduePeak: sum('wallsOverduePeak') / p3.length, wallTilesRetried: sum('wallTilesRetried') / p3.length, wallOrdersDropped: sum('wallOrdersDropped') / p3.length, wallBlueprintsRested: sum('wallBlueprintsRested') / p3.length, wallTilesRefused: sum('wallTilesRefused') / p3.length, wallTilesUnseen: sum('wallTilesUnseen'), wallLooks: sum('wallLooks') / p3.length, wallBuildersEarly: sum('wallBuildersEarly') / p3.length, wallsKeptByGrace: sum('wallsKeptByGrace'),
        formed: Object.entries(formed).map(([k, v]) => `${k} ${(v / p3.length).toFixed(1)}`).join(', '),
        forecastsMade: sum('forecastsMade'), forecastHits: sum('forecastHits'), forecastAttacks: sum('forecastAttacks'), forecastLead: median(p3.filter((x) => x.forecastLead >= 0).map((x) => x.forecastLead)),
        controlPerMinute: mean(p3.map((x) => (x.controlActions || 0) / x.minutes)),
        repeatFailures: sum('repeatFailures') / p3.length,
        stragglers: sum('stragglers') / p3.length, bleedRetreats: sum('bleedRetreats') / p3.length, repeatSkipped: sum('repeatOrdersSkipped') / p3.length,
        forecastTrusted: p3.filter((x) => x.forecastTrusted === true).length / p3.length,
        managerMs: (() => { const m = {}; for (const x of p3) for (const [k, v] of Object.entries(x.managerMs || {})) m[k] = (m[k] || 0) + v / p3.length; return Object.entries(m).sort((a, b) => b[1] - a[1]).slice(0, 4); })(),
        expLevel: mean(p3.map((x) => x.expansionLevelMean || 0)), expTurrets: sum('expansionTurrets') / p3.length, expProducers: sum('expansionProducers') / p3.length,
        expMines: sum('expansionMines') / p3.length, expJammers: sum('expansionJammers') / p3.length, expRadars: sum('expansionRadars') / p3.length,
        developStarted: (() => { const m = {}; for (const x of p3) for (const [k, v] of Object.entries(x.developStarted || {})) m[k] = (m[k] || 0) + v; return m; })(),
        developEnded: (() => { const m = {}; for (const x of p3) for (const [k, v] of Object.entries(x.developEnded || {})) m[k] = (m[k] || 0) + v; return m; })(),
        backlineGap: mean(p3.filter((x) => x.backlineGap >= 0).map((x) => x.backlineGap)), backlineMade: sum('backlineMade'), backlineLost: sum('backlineLost'),
        allySeats: p3.filter((x) => (x.allies || 0) > 0).length, allyHelp: sum('allyHelp'), allyJoined: sum('allyJoinedAi') + sum('allyJoinedHuman'), claimConflicts: sum('claimConflicts'),
      };
    }
    // The economy at minute 10 (seats still playing then): unlike the highest balance, it doesn't grow with match length.
    const at10 = seats.map((x) => (x.timeline || []).map(parseMinute).find((t) => t && t.minute === 10)).filter(Boolean);
    if (at10.length) byDifficulty[d].at10 = { seats: at10.length, ...Object.fromEntries(['res', 'inc', 'upk', 'army'].map((k) => [k, mean(at10.map((t) => t[k]))])) };
  }
  // Each capped match: both seats' state at their last timeline minute and the army's last log line.
  const caps = games.filter((g) => g.outcome === 'cap').map((g) => ({
    file: g.file.slice(0, -5), minutes: (g.matchSeconds || 0) / 60,
    seats: g.seats.map((x) => ({ difficulty: x.difficulty, style: x.style, last: parseMinute((x.timeline || []).slice(-1)[0]), log: (x.armyLog || []).slice(-1)[0] || '' })),
  }));
  return {
    matches: games.length, sizes, met, rows, champion: championStats(games), commander: commanderStats(games), guards: guardStats(games), strongerByStyle, mirrorByStyle, byDifficulty, caps,
    failures: {
      caps: fails.filter((g) => g.outcome === 'cap').length, draws: fails.filter((g) => g.outcome === 'draw').length,
      errors: fails.filter((g) => g.outcome === 'error').length, files: fails.map((g) => g.file.slice(0, -5)),
      // Why matches errored, most common first: [message, count].
      errorMessages: Object.entries(fails.filter((g) => g.outcome === 'error').reduce((m, g) => { const e = g.error || 'no message'; m[e] = (m[e] || 0) + 1; return m; }, {})).sort((a, b) => b[1] - a[1]),
    },
  };
}

/**
 * v0.21.3 §10: the commander's readouts pooled over every seat that has them (older results lack the keys and count as
 * none): objectives done / dropped at the deadline of those started, method switches and repairs a seat, step lateness
 * p90 (median over seats that finished steps), projection fit failures a seat, and the mistakes by kind.
 */
function commanderStats(games) {
  const all = games.flatMap((g) => g.seats.filter((x) => x.part3).map((x) => ({ ...x.part3, champion: !!x.champion })));
  const pool = (p3) => {
    const started = p3.reduce((n, x) => n + (Number(x.objectivesStarted ?? x.goalsStarted) || 0), 0);
    const done = p3.reduce((n, x) => n + (Number(x.objectivesDone ?? x.goalsDone) || 0), 0);
    const deadline = p3.reduce((n, x) => n + (Number((x.objectiveEnds || x.goalDrops || {}).Deadline) || 0), 0);
    const kinds = {};
    let mistakes = 0;
    for (const x of p3) for (const [k, v] of Object.entries(x.mistakes || {})) { kinds[k] = (kinds[k] || 0) + v; mistakes += v; }
    // Stall 2 (G6): objective ends by kind and reason (Done included).
    const endsByKind = {};
    for (const x of p3) for (const [kind, reasons] of Object.entries(x.objectiveEndsByKind || {})) {
      endsByKind[kind] = endsByKind[kind] || {};
      for (const [r, v] of Object.entries(reasons || {})) endsByKind[kind][r] = (endsByKind[kind][r] || 0) + v;
    }
    const per = (k) => (p3.length ? p3.reduce((n, x) => n + (Number(x[k]) || 0), 0) / p3.length : NaN);
    // Stall fix 3 (F7): when each seat first believed an enemy HQ, Know proposals the Done-block held, Recall holds, what
    // broke Take regions, claims that failed in time and claimed Builders lost (seats with the keys only).
    const s3 = p3.filter((x) => x.hqBelievedAt !== undefined);
    const breaks = {};
    for (const x of s3) for (const [k, v] of Object.entries(x.takeRegionBreaks || {})) breaks[k] = (breaks[k] || 0) + v;
    const per3 = (k) => (s3.length ? s3.reduce((n, x) => n + (Number(x[k]) || 0), 0) / s3.length : NaN);
    const stall3 = s3.length ? {
      seats: s3.length, hqBy15: s3.filter((x) => x.hqBelievedAt >= 0 && x.hqBelievedAt <= 900).length, hqNever: s3.filter((x) => !(x.hqBelievedAt >= 0)).length,
      hqMedian: median(s3.filter((x) => x.hqBelievedAt >= 0).map((x) => x.hqBelievedAt)),
      knowBlocked: per3('knowBlocked'), recallHolds: per3('recallHolds'), recallSeconds: per3('recallSeconds'),
      claimFailures: per3('claimFailures'), claimDeaths: per3('claimDeaths'), breaks,
    } : null;
    return {
      seats: p3.length, started, done, deadline,
      doneShare: started > 0 ? done / started : NaN, deadlineShare: started > 0 ? deadline / started : NaN,
      switchesPerSeat: per('objectiveSwitches'), repairsPerSeat: per('objectiveRepairs'),
      latenessP90: median(p3.filter((x) => x.latenessP90 >= 0 && x.latenessSteps > 0).map((x) => x.latenessP90)),
      latenessMean: mean(p3.filter((x) => x.latenessMean != null && x.latenessSteps > 0).map((x) => x.latenessMean)),
      fitFailuresPerSeat: p3.some((x) => x.fitFailures != null) ? per('fitFailures') : NaN,
      mistakes, mistakeSeats: p3.filter((x) => Object.keys(x.mistakes || {}).length > 0 || x.mistakesDial > 0).length,
      topMistakes: Object.entries(kinds).sort((a, b) => b[1] - a[1]).slice(0, 3),
      endsByKind, stall3,
    };
  };
  // The headline is the candidate's seats (all seats when there is no champion); the champion's seats are pooled apart.
  // Stall 2 (G6): each HQ destroyed, by what stood by it last (match-level `hqKills`).
  const hqKills = {};
  for (const g of games) for (const k of g.hqKills || []) hqKills[k.category || 'unknown'] = (hqKills[k.category || 'unknown'] || 0) + 1;
  return { ...pool(all.filter((x) => !x.champion)), champion: all.some((x) => x.champion) ? pool(all.filter((x) => x.champion)) : null, hqKills };
}

/**
 * A champion bench (AI_BENCH_CHAMPION; v0.21.3 §9) from the candidate's side: each match's seats carry `champion: true`
 * on side B, so the candidate is the other seat. Wins are matches the candidate's seat won; finished are matches that
 * ended in a win (no cap, draw or error).
 */
function championStats(games) {
  const finished = games.filter((g) => g.outcome === 'win');
  const wins = finished.filter((g) => g.seats.some((x) => !x.champion && x.won)).length;
  return { name: [...new Set(games.map((g) => g.champion).filter(Boolean))].join(', '), matches: games.length, seated: games.filter((g) => g.seats.length).length, championSeen: games.filter((g) => g.seats.some((x) => x.champion)).length, wins, finished: finished.length, championWins: finished.filter((g) => g.seats.some((x) => x.champion && x.won)).length };
}

/** The 95th percentile (nearest rank) of a list, NaN when empty. */
const p95 = (xs) => { if (!xs.length) return NaN; const s = [...xs].sort((a, b) => a - b); return s[Math.min(s.length - 1, Math.ceil(0.95 * s.length) - 1)]; };

/**
 * What the tuner's guards read from a (mirror) bench: capped matches of all, expansions built of started and walls
 * finished of wanted (pooled over every seat), and the think time p95: per seat the sum of its managers' mean ms a
 * think (`part3.managerMs`, which includes the brain's "(view, reach, state)" entry), then the 95th percentile over seats.
 */
function guardStats(games) {
  const p3 = games.flatMap((g) => g.seats.map((x) => x.part3).filter(Boolean));
  const sum = (k) => p3.reduce((n, x) => n + (Number(x[k]) || 0), 0);
  return {
    matches: games.length, caps: games.filter((g) => g.outcome === 'cap').length,
    expStarted: sum('expansionsStarted'), expBuilt: sum('expansionsBuilt'), wallsWanted: sum('wallsWanted'), wallsFinished: sum('wallsFinished'),
    thinkSeats: p3.length, thinkP95: p95(p3.map((x) => Object.values(x.managerMs || {}).reduce((n, v) => n + (Number(v) || 0), 0))),
  };
}

const pct = (x) => `${Math.round(x * 100)}%`;

/** The brief: about eight lines. */
function formatBrief(s) {
  const out = [`AI bench: ${s.matches} matches, map ${s.sizes.join('/')}; exit criteria ${s.met ? 'met' : 'NOT met'}`];
  for (const r of s.rows) {
    const fin = `caps ${r.caps}, draws ${r.draws}, errors ${r.errors}, median ${Number.isNaN(r.medianMinutes) ? '–' : r.medianMinutes.toFixed(1)} min`;
    if (r.mirror) { out.push(`  ${r.pairing.padEnd(13)} ${String(r.games).padStart(3)} games            ${fin}`); continue; }
    const sizes = r.bySize.length > 1 ? ` [${r.bySize.map((c) => `${c.size}: ${c.wins}/${c.games}`).join(', ')}]` : '';
    out.push(`  ${r.pairing.padEnd(13)} ${pct(r.rate).padStart(4)} (${r.wins}/${r.games}, 95% ${pct(r.ci[0])}–${pct(r.ci[1])})${sizes}  ${fin}`);
  }
  const strong = STYLES.filter((st) => s.strongerByStyle[st].games).map((st) => `${st} ${s.strongerByStyle[st].wins}/${s.strongerByStyle[st].games}`);
  if (strong.length) out.push(`  Stronger side wins, by its style: ${strong.join(' · ')}`);
  const mirror = STYLES.filter((st) => s.mirrorByStyle[st].seats).map((st) => `${st} ${s.mirrorByStyle[st].wins}/${s.mirrorByStyle[st].seats}`);
  if (mirror.length) out.push(`  Mirror wins, by style: ${mirror.join(' · ')}`);
  const diff = Object.entries(s.byDifficulty);
  const at10 = diff.filter(([, x]) => x.at10);
  if (at10.length) out.push(`  At 10 min (mean): ${at10.map(([d, { at10: t }]) => `${d} bank ${Math.round(t.res)}, income ${Math.round(t.inc)}/s, upkeep ${Math.round(t.upk)}/s, army ${Math.round(t.army)}`).join(' · ')}`);
  if (diff.length) out.push(`  Mean highest balance: ${diff.map(([d, x]) => `${d} ${Math.round(x.highestBalance)}`).join(' · ')}; unpaid s: ${diff.map(([d, x]) => `${d} ${Math.round(x.unpaidSeconds)}`).join(' · ')}`);
  if (diff.some(([, x]) => !Number.isNaN(x.tradeRatio))) out.push(`  Killed/lost: ${diff.map(([d, x]) => `${d} ${Number.isNaN(x.tradeRatio) ? '–' : x.tradeRatio.toFixed(2)}`).join(' · ')}; caution: ${diff.map(([d, x]) => `${d} ${Number.isNaN(x.caution) ? '–' : x.caution.toFixed(2)}`).join(' · ')}; raids/seat: ${diff.map(([d, x]) => `${d} ${x.raids.toFixed(1)}`).join(' · ')}`);
  if (diff.some(([, x]) => x.hasV021)) out.push(`  Idle army min/seat: ${diff.map(([d, x]) => `${d} ${x.idleMinutes.toFixed(1)}`).join(' · ')}; give-ups/seat: ${diff.map(([d, x]) => `${d} ${x.giveUps.toFixed(1)}`).join(' · ')}`);
  const f0 = (v) => (Number.isFinite(v) ? v.toFixed(0) : '–');
  const f1 = (v) => (Number.isFinite(v) ? v.toFixed(1) : '–');
  const f2 = (v) => (Number.isFinite(v) ? v.toFixed(2) : '–');
  if (diff.some(([, x]) => x.hasPlanner)) out.push(`  Planner: held expansions with a turret ${diff.map(([d, x]) => `${d} ${Number.isFinite(x.expTurretShare) ? (x.expTurretShare * 100).toFixed(0) + '%' : '–'}`).join(' · ')}; claim to turret (median s) ${diff.map(([d, x]) => `${d} ${f0(x.claimToTurret)}`).join(' · ')}`);
  if (diff.some(([, x]) => x.hasPlanner)) out.push(`  Alarms/seat ${diff.map(([d, x]) => `${d} ${x.alarms.toFixed(1)}`).join(' · ')}; to response order (median s) ${diff.map(([d, x]) => `${d} ${f0(x.alarmResponse)}`).join(' · ')}; to arrival ${diff.map(([d, x]) => `${d} ${f0(x.alarmArrival)}`).join(' · ')}`);
  if (diff.some(([, x]) => x.hasPlanner)) out.push(`  Blueprints/seat: cancels ${diff.map(([d, x]) => `${d} stuck ${x.cancelStuck.toFixed(1)}, unreachable ${x.cancelUnreachable.toFixed(1)}, upkeep ${x.cancelUpkeep.toFixed(1)}`).join(' · ')}; old rule would cancel ${diff.map(([d, x]) => `${d} ${x.oldRuleCancels.toFixed(1)}`).join(' · ')}; wait to start ${diff.map(([d, x]) => `${d} ${Number.isFinite(x.waitFirstMean) ? x.waitFirstMean.toFixed(0) : '–'} s (longest ${x.waitFirstMax.toFixed(0)})`).join(' · ')}`);
  const p3 = diff.filter(([, x]) => x.part3);
  const pc = (v) => (Number.isFinite(v) ? `${Math.round(v * 100)}%` : '–');
  if (p3.length) {
    out.push(`  Objectives/seat: ${p3.map(([d, { part3: x }]) => `${d} ${x.goalsStarted.toFixed(1)} started, ${x.goalsDone.toFixed(1)} done, ${x.goalsDropped.toFixed(1)} dropped (deadline ${pc(x.deadlineShare)}; ${x.topDrops.map(([k, v]) => `${k} ${v}`).join(', ')})`).join(' · ')}`);
    out.push(`  Builders (mean last): ${p3.map(([d, { part3: x }]) => `${d} ${x.builders.toFixed(1)} of ${x.builderTarget.toFixed(1)}`).join(' · ')}; expansions built/started ${p3.map(([d, { part3: x }]) => `${d} ${x.expBuilt}/${x.expStarted} (${pc(x.expStarted ? x.expBuilt / x.expStarted : NaN)}, dropped ${x.expDropped}, ${f0(x.startToPackage)} s; built of resolved ${pc(x.expBuilt + x.expDropped ? x.expBuilt / (x.expBuilt + x.expDropped) : NaN)}, seats standing ${pc(x.expStandBuilt + x.expStandDropped ? x.expStandBuilt / (x.expStandBuilt + x.expStandDropped) : NaN)}, going at the end ${x.expRunning || 0}, lost ${x.expLost || 0})`).join(' · ')}; at the end/seat: held, their Miners, forward bases, their producers ${p3.map(([d, { part3: x }]) => `${d} ${(x.expHeldNow ?? 0).toFixed(1)}, ${(x.expMiners ?? 0).toFixed(1)}, ${(x.fwdNow ?? 0).toFixed(1)}, ${(x.fwdProducers ?? 0).toFixed(1)}`).join(' · ')}`);
    out.push(`  Walls finished/wanted (last): ${p3.map(([d, { part3: x }]) => `${d} ${x.wallsFinished}/${x.wallsWanted} (${pc(x.wallsWanted ? x.wallsFinished / x.wallsWanted : NaN)}), removed/seat ${x.wallsRemoved.toFixed(1)}, tiles missing ${x.wallTilesMissing} (unbuilt ${x.wallTilesUnbuilt || 0}, blocked ${x.wallTilesBlocked || 0}), overdue (>3 min) ${x.wallsOverdue || 0}, peak overdue/seat ${(x.wallsOverduePeak || 0).toFixed(1)}; tiles/seat retried ${(x.wallTilesRetried || 0).toFixed(0)}, refused ${(x.wallTilesRefused || 0).toFixed(0)}, orders dropped ${(x.wallOrdersDropped || 0).toFixed(0)}, blueprints rested ${(x.wallBlueprintsRested || 0).toFixed(1)}; unseen at the end ${x.wallTilesUnseen || 0}; looks/seat ${(x.wallLooks || 0).toFixed(1)}, early Builders/seat ${(x.wallBuildersEarly || 0).toFixed(1)}, lines kept by grace ${x.wallsKeptByGrace || 0}`).join(' · ')}`);
    out.push(`  Forces formed/seat: ${p3.map(([d, { part3: x }]) => `${d} ${x.formed || 'none'}`).join(' · ')}`);
    out.push(`  Develop region/seat: level ${p3.map(([d, { part3: x }]) => `${d} ${f1(x.expLevel)}`).join(' · ')}; turrets, producers, Mines, Jammers, Radars ${p3.map(([d, { part3: x }]) => `${d} ${f1(x.expTurrets)}, ${f1(x.expProducers)}, ${f1(x.expMines)}, ${f1(x.expJammers)}, ${f1(x.expRadars)}`).join(' · ')}; started ${p3.map(([d, { part3: x }]) => `${d} ${Object.entries(x.developStarted).map(([k, v]) => `${k} ${v}`).join(', ') || 'none'}`).join(' · ')}; done ${p3.map(([d, { part3: x }]) => `${d} ${Object.entries(x.developEnded).filter(([k]) => k.endsWith(' Done')).reduce((n, [, v]) => n + v, 0)} of ${Object.values(x.developEnded).reduce((n, v) => n + v, 0)}`).join(' · ')}`);
    out.push(`  Backline: gap (distance over range, in fights) ${p3.map(([d, { part3: x }]) => `${d} ${f2(x.backlineGap)}`).join(' · ')}; lost of made ${p3.map(([d, { part3: x }]) => `${d} ${x.backlineLost}/${x.backlineMade} (${pc(x.backlineMade ? x.backlineLost / x.backlineMade : NaN)})`).join(' · ')}`);
    out.push(`  Forecasts hit/made, hit/attacks: ${p3.map(([d, { part3: x }]) => `${d} ${x.forecastHits}/${x.forecastsMade}, of attacks ${x.forecastHits}/${x.forecastAttacks || 0} (lead ${f0(x.forecastLead)} s)`).join(' · ')}; unit control/min ${p3.map(([d, { part3: x }]) => `${d} ${x.controlPerMinute.toFixed(1)}`).join(' · ')}; repeat failures/seat ${p3.map(([d, { part3: x }]) => `${d} ${x.repeatFailures.toFixed(1)}`).join(' · ')}`);
    out.push(`  Army and orders/seat: stragglers let go ${p3.map(([d, { part3: x }]) => `${d} ${(x.stragglers ?? 0).toFixed(0)}`).join(' · ')}; bleeding retreats ${p3.map(([d, { part3: x }]) => `${d} ${(x.bleedRetreats ?? 0).toFixed(1)}`).join(' · ')}; repeat orders skipped (units) ${p3.map(([d, { part3: x }]) => `${d} ${(x.repeatSkipped ?? 0).toFixed(0)}`).join(' · ')}; forecasts trusted at the end ${p3.map(([d, { part3: x }]) => `${d} ${pc(x.forecastTrusted)}`).join(' · ')}`);
    out.push(`  Think ms (mean a think, top 4): ${p3.map(([d, { part3: x }]) => `${d} ${(x.managerMs || []).map(([k, v]) => `${k} ${v.toFixed(3)}`).join(', ')}`).join(' · ')}`);
    if (p3.some(([, { part3: x }]) => x.allySeats > 0)) out.push(`  Allies: ${p3.map(([d, { part3: x }]) => `${d} help ${x.allyHelp}, joined pushes ${x.allyJoined}, claim conflicts ${x.claimConflicts} (${x.allySeats} seats with allies)`).join(' · ')}`);
  }
  if (diff.some(([, x]) => x.hasV021)) out.push(`  Per seat: posts ${diff.map(([d, x]) => `${d} ${x.postsTaken.toFixed(1)}`).join(' · ')}; forward bases ${diff.map(([d, x]) => `${d} ${x.forwardBases.toFixed(1)}`).join(' · ')}; breaches ${diff.map(([d, x]) => `${d} ${x.breaches.toFixed(1)}`).join(' · ')}`);
  const c = s.commander;
  if (c && c.seats > 0 && c.started > 0) out.push(`  objectives: done ${pc(c.doneShare)}, dropped at deadline ${pc(c.deadlineShare)} (target < 20%), switches ${Number.isFinite(c.switchesPerSeat) ? c.switchesPerSeat.toFixed(1) : '–'} a seat, lateness median seat p90 ${Number.isFinite(c.latenessP90) ? c.latenessP90.toFixed(1) + 's' : '–'}${Number.isFinite(c.fitFailuresPerSeat) ? `; repairs ${c.repairsPerSeat.toFixed(1)}, fit failures ${c.fitFailuresPerSeat.toFixed(1)} a seat` : ''}`);
  // Stall 2 (G6): ends by kind and reason, and who destroyed each HQ.
  if (c && c.endsByKind && Object.keys(c.endsByKind).length) {
    const kinds = Object.entries(c.endsByKind).sort((a, b) => Object.values(b[1]).reduce((n, v) => n + v, 0) - Object.values(a[1]).reduce((n, v) => n + v, 0));
    out.push(`  ends by kind: ${kinds.map(([k, r]) => `${k} ${Object.entries(r).sort((a, b) => b[1] - a[1]).map(([why, n]) => `${why} ${n}`).join(', ')}`).join(' · ')}`);
  }
  // Stall fix 3 (F7).
  if (c && c.stall3) {
    const t = c.stall3;
    out.push(`  enemy HQ believed by 15 min: ${t.hqBy15}/${t.seats} seats (never ${t.hqNever}, median ${Number.isFinite(t.hqMedian) ? (t.hqMedian / 60).toFixed(1) + ' min' : '–'}); Know held by Done/seat ${t.knowBlocked.toFixed(1)}; Recall holds/seat ${t.recallHolds.toFixed(1)} (${t.recallSeconds.toFixed(0)} s); claims failed/seat ${t.claimFailures.toFixed(1)}, claimed Builders lost/seat ${t.claimDeaths.toFixed(1)}; Take region breaks ${Object.entries(t.breaks).sort((a, b) => b[1] - a[1]).map(([k, n]) => `${k} ${n}`).join(', ') || 'none'}`);
  }
  if (c && c.hqKills && Object.keys(c.hqKills).length) out.push(`  HQs destroyed by: ${Object.entries(c.hqKills).sort((a, b) => b[1] - a[1]).map(([k, n]) => `${k} ${n}`).join(', ')}`);
  if (c && c.mistakeSeats > 0) out.push(`  mistakes: ${c.mistakes} total (${c.mistakeSeats} seats), top ${c.topMistakes.map(([k, v]) => `${k} ${v}`).join(', ') || 'none'}`);
  const cc = c && c.champion;
  if (cc && cc.seats > 0 && cc.started > 0) out.push(`  champion: objectives done ${pc(cc.doneShare)}, dropped at deadline ${pc(cc.deadlineShare)}, switches ${Number.isFinite(cc.switchesPerSeat) ? cc.switchesPerSeat.toFixed(1) : '–'} a seat, lateness median seat p90 ${Number.isFinite(cc.latenessP90) ? cc.latenessP90.toFixed(1) + 's' : '–'}`);
  const ch = s.champion;
  if (ch && ch.championSeen > 0 && ch.finished > 0) {
    const [lo, hi] = wilson(ch.wins, ch.finished);
    out.push(`  vs ${ch.name || 'champion'}: ${pct(ch.wins / ch.finished)} of finished (95% ${pct(lo)}–${pct(hi)}; ${ch.wins}/${ch.finished}), ${pct(ch.wins / ch.matches)} of all ${ch.matches} matches`);
  }
  const f = s.failures;
  if (f.files.length) out.push(`  Unfinished: ${f.caps} caps, ${f.draws} draws, ${f.errors} errors (${f.files.slice(0, 4).join(', ')}${f.files.length > 4 ? ', …' : ''})`);
  if (f.errorMessages.length) out.push(`  Errors: ${f.errorMessages.slice(0, 3).map(([e, n]) => `"${e}" ×${n}`).join(' · ')} (each match's log is kept in the results directory)`);
  if (s.caps.length) {
    out.push('  Caps (each seat at its last minute: army, buildings, enemy bases known, army mode; then its army\'s last log line):');
    const seat = (x) => `${x.difficulty} ${x.style}: ${x.last ? `army ${x.last.army}, bld ${x.last.bld}, knows ${x.last.bases}, ${x.last.mode}` : 'no timeline'}${x.log ? ` "${x.log.length > 60 ? `${x.log.slice(0, 59)}…` : x.log}"` : ''}`;
    for (const c of s.caps.slice(0, 8)) out.push(`    ${c.file}: ${c.seats.map(seat).join(' | ')}`);
    if (s.caps.length > 8) out.push(`    … and ${s.caps.length - 8} more (--json lists them all)`);
  }
  return out.join('\n');
}

/** Which config a results directory played: the build's own, or an AI_BENCH_CONFIG copy and how it differs from the repo's. */
function configNote(dir, repoConfig = path.join(__dirname, '..', 'Assets/Resources/GameConfig.xml')) {
  const copy = path.join(dir, 'GameConfig.xml');
  if (!fs.existsSync(copy)) return 'Config: the build\'s own';
  const leaves = (src) => {
    const out = new Map();
    const walk = (el, pre) => {
      for (const c of el.children) {
        const key = [pre, c.tag, ...c.attrs.map(([, v]) => v)].filter(Boolean).join('.');
        if (c.children.length) walk(c, key); else out.set(key, xml.text(src, c));
      }
    };
    walk(xml.parse(src), '');
    return out;
  };
  const norm = (v) => (v !== undefined && v !== '' && !Number.isNaN(Number(v)) ? String(Number(v)) : v);
  const a = leaves(fs.readFileSync(repoConfig, 'utf8')), b = leaves(fs.readFileSync(copy, 'utf8'));
  const diffs = [...new Set([...a.keys(), ...b.keys()])].filter((k) => norm(a.get(k)) !== norm(b.get(k)))
    .map((k) => `${k.replace(/^GameConfig\./, '')} ${a.has(k) ? a.get(k) : '(none)'} → ${b.has(k) ? b.get(k) : '(none)'}`);
  if (!diffs.length) return 'Config: an AI_BENCH_CONFIG copy, the same values as the repo\'s';
  return `Config: an AI_BENCH_CONFIG copy; vs the repo's: ${diffs.slice(0, 5).join(', ')}${diffs.length > 5 ? `, and ${diffs.length - 5} more` : ''}`;
}

module.exports = { championStats, guardStats, loadGames, summarise, formatBrief, configNote, parseMinute, wilson, strongWeak, isMirror, STYLES };

if (require.main === module) {
  const args = process.argv.slice(2);
  const json = args.includes('--json');
  const dirs = args.filter((a) => a !== '--json');
  if (!dirs.length) { console.error('Usage: node tools/ai-bench-brief.js <results-dir>... [--json]'); process.exit(1); }
  const games = loadGames(dirs);
  const s = summarise(games);
  const notes = [...new Set(dirs.map((d) => configNote(d)))];
  const overrides = [...new Set(games.map((g) => g.overrides).filter(Boolean))];
  const champions = [...new Set(games.map((g) => g.champion).filter(Boolean))];
  if (overrides.length) notes.push(`overrides: ${overrides.join(' | ')}`);
  if (champions.length) notes.push(`champion: ${champions.join(', ')} (side B)`);
  console.log(json ? JSON.stringify(s, null, 1) : `${formatBrief(s)}\n  ${notes.join('\n  ')}`);
  process.exit(s.met ? 0 : 2);
}
