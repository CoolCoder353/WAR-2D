#!/usr/bin/env node
// Tunes GameConfig.xml numbers (AI knobs, or any balance value) against the AI bench, with nobody watching: it
// writes a candidate config per setting, plays it with tools/ai-bench.sh --brief (AI_BENCH_CONFIG, so no rebuild),
// scores it, and keeps the best. Coordinate search: each pass tries every listed value of one knob at a time with
// the others at their best so far. A candidate and the best so far always play the same seeds (paired), and with the
// "stronger" objective a close call plays on in steps of more seeds until their 95% intervals separate or maxSeeds
// is reached (sequential stopping), so clear losers stop early and close ones get the games to tell them apart.
// Then a confirm stage replays the best few and the base config on the same fresh seeds, so a lucky screen doesn't win. It prints one line per candidate and a short final table, and writes everything
// under the tune directory: <id>.xml (the candidate config), <id>/ (its bench results and full report), tune.jsonl
// (one line per run; re-running with the same --out skips what it already played) and summary.md.
//
// Usage: node tools/ai-tune.js <spec.json> [--out <dir>] [--dry-run]
//        node tools/ai-tune.js apply <tune-dir> [candidate-id]   (write a candidate's values into the base config)
//        node tools/ai-tune.js promote <tune-dir> <candidate-id> <name>   (save a candidate as the champion <name>)
//
// The spec (JSON; see tools/ai-tune.example.json), every field but "knobs" optional:
//   knobs      { "<path>": [values...] }: config paths (tools/lib/config-xml.js, e.g. "Play.RetreatLossShare",
//              "Unit.Tank.Damage", "DamageTable.Tank.Wall") and the values to try; the base value is always tried
//   config     the base config (default Assets/Resources/GameConfig.xml)
//   player     the Linux player (default Builds/Linux/WAR-2D.x86_64)
//   bench      { sizes, pairings, styles, seeds, jobs, cap, scale, seed0, step, maxSeeds }: AI_BENCH_* for the screen runs
//              (defaults "512", "Hard-Hard", the four styles, 8, 4, 40, 32, 101, 8, 32); step and maxSeeds
//              set the sequential stopping (maxSeeds = seeds turns it off)
//   objective  { kind: "champion", champion: "<name>" } (default; v0.21.3 §9): the candidate (side A) plays the saved
//              champion tools/ai-champion/<name>.xml (side B) at Speed 1, Mistakes 0 (AI_BENCH_SPEED/MISTAKES/CHAMPION),
//              pairing Hard-Hard whatever "bench.pairings" says. Score = the candidate's win rate - failurePenalty
//              (default 0.5) x the share of matches that didn't finish, a tie broken by the finished share. Tuning
//              tunes the top AI: knob paths under "Difficulty." are refused. Or the older objectives, which play
//              the bench's own presets (no champion): { kind: "stronger" }: the stronger side's win rate over the
//              non-mirror pairings, { kind: "style", style: "Turtle" | "*", target: 0.5 }: in the mirror pairings,
//              a style's win rate against other styles as close to target as it gets ("*": the worst style's distance),
//              { kind: "finish" }: the share of matches that end (no cap, draw or error), any pairing.
//   passes     coordinate-search passes (default 2; stops early when a pass changes nothing)
//   minGain    how much a score must beat the best to replace it (default 0)
//   confirm    { top, seeds, seed0 }: candidates replayed on fresh seeds (default 3, 32, 1001); top 0 skips it
//
// Guards (champion objective): after the confirm stage every confirmed candidate plays a MIRROR bench (no champion,
// both seats its own config, Speed 1, Mistakes 0, Hard-Hard) on the confirm seeds, and the champion's own mirror on the
// same seeds is played once and cached in the tune dir. A candidate is accepted only if it isn't worse beyond noise:
//   capped share             rejected when the candidate's and the champion's Wilson 95% intervals don't overlap and
//                            the candidate's is entirely ABOVE the champion's
//   expansions built/started rejected when the intervals don't overlap and the candidate's is entirely BELOW
//   walls finished/wanted    (same rule as expansions)
//   think ms p95             rejected when above the champion's x 1.1 (per seat: the sum of its managers' mean ms a
//                            think, the brain's "(view, reach, state)" entry included; p95 over seats)
// Guards fail closed: a guard with no data (no matches, nothing counted, no think samples) is "unmeasured" and rejects.
// Pooled seat-level counts aren't independent, so the intervals are optimistic. Results are cached by a fingerprint
// (champion file, seeds, bench shape, base config, candidate values); an empty champion mirror aborts the tune.
// summary.md has the guard table; the best accepted candidate is the one to promote ("promote" saves its <Ai> as a new
// champion; promotion is the owner's decision).
'use strict';
const fs = require('fs');
const path = require('path');
const os = require('os');
const crypto = require('crypto');
const { spawn, execFileSync } = require('child_process');
const xml = require('./lib/config-xml');
const bench = require('./ai-bench-brief');

const ROOT = path.resolve(__dirname, '..');
const DEFAULTS = {
  config: 'Assets/Resources/GameConfig.xml',
  player: 'Builds/Linux/WAR-2D.x86_64',
  bench: { sizes: '512', pairings: 'Hard-Hard', styles: 'Rusher Turtle Expander Balanced', seeds: 8, jobs: 4, cap: 40, scale: 32, seed0: 101, step: 8, maxSeeds: 32 },
  objective: { kind: 'champion', failurePenalty: 0.5 },
  passes: 2,
  minGain: 0,
  confirm: { top: 3, seeds: 32, seed0: 1001 },
};

const isNum = (v) => v !== '' && v !== null && !Number.isNaN(Number(v));
/** One spelling per value, so 1, 1.0 and "1.0" are the same candidate. */
const norm = (v) => (isNum(v) ? String(Number(v)) : String(v));
const keyOf = (values) => JSON.stringify(Object.keys(values).sort().map((k) => [k, values[k]]));
const pct = (x) => `${Math.round(x * 100)}%`;
/** A path relative to the repository when it is inside it. */
const shown = (p) => { const r = path.relative(ROOT, p); return r.startsWith('..') ? p : r; };
const CHAMPION_DIR = path.join(__dirname, 'ai-champion');
const stamp = () => new Date().toISOString().replace(/[-:]/g, '').replace('T', '-').slice(0, 15);

function loadSpec(file) {
  const raw = JSON.parse(fs.readFileSync(file, 'utf8'));
  if (!raw.knobs || !Object.keys(raw.knobs).length) throw new Error(`${file}: no "knobs"`);
  const spec = {
    ...DEFAULTS, ...raw,
    bench: { ...DEFAULTS.bench, ...raw.bench },
    objective: { ...DEFAULTS.objective, ...raw.objective },
    confirm: { ...DEFAULTS.confirm, ...raw.confirm },
  };
  if (spec.objective.kind === 'champion') {
    const name = spec.objective.champion;
    if (!name) throw new Error(`${file}: objective "champion" needs "champion": "<name>" (a saved tools/ai-champion/<name>.xml; node tools/ai-champion.js list)`);
    spec.championMissing = !fs.existsSync(path.join(CHAMPION_DIR, `${name}.xml`)); // a dry run only warns
    const dials = Object.keys(spec.knobs).filter((k) => k.startsWith('Difficulty.'));
    if (dials.length) throw new Error(`${file}: tuning tunes the top AI; dials aren't tuned (refused: ${dials.join(', ')})`);
    spec.bench.pairings = 'Hard-Hard'; // side A the candidate, side B the champion
  }
  return spec;
}

/** The environment that makes a bench play the champion objective's rules (Speed 1, Mistakes 0; the champion on side B when named). */
function championEnv(objective, withChampion = true) {
  const env = { AI_BENCH_SPEED: '1', AI_BENCH_MISTAKES: '0' };
  if (withChampion) env.AI_BENCH_CHAMPION = objective.champion;
  return env;
}

/**
 * Whether `cand` is worse than `champ` beyond noise on each guard (see the header): rows of { name, cand, champ, ok,
 * verdict }. Guards fail closed: missing data (no matches, nothing counted, no think samples) is "unmeasured" and not ok.
 * A share is worse only when the two Wilson 95% intervals don't overlap and the candidate's is on the worse side.
 */
function guardRows(cand, champ) {
  const fmt = (k, n) => (n ? `${pct(k / n)} (${k}/${n})` : '–');
  const rows = [];
  const share = (name, k, n, ck, cn, higherIsWorse) => {
    const row = { name, cand: fmt(k, n), champ: fmt(ck, cn) };
    if (!(n > 0) || !(cn > 0)) { rows.push({ ...row, ok: false, verdict: 'unmeasured' }); return; }
    const [lo, hi] = bench.wilson(k, n), [clo, chi] = bench.wilson(ck, cn);
    const worse = higherIsWorse ? lo > chi : hi < clo;
    rows.push({ ...row, ok: !worse, verdict: worse ? 'worse beyond noise' : 'ok' });
  };
  share('capped matches', cand.caps, cand.matches, champ.caps, champ.matches, true);
  share('expansions built of started', cand.expBuilt, cand.expStarted, champ.expBuilt, champ.expStarted, false);
  share('walls finished of wanted', cand.wallsFinished, cand.wallsWanted, champ.wallsFinished, champ.wallsWanted, false);
  const ms = (v) => (Number.isFinite(v) ? `${v.toFixed(3)} ms` : '–');
  const measured = Number.isFinite(cand.thinkP95) && Number.isFinite(champ.thinkP95) && cand.thinkSeats > 0 && champ.thinkSeats > 0;
  const worse = measured && cand.thinkP95 > champ.thinkP95 * 1.1;
  rows.push({ name: 'think time p95', cand: ms(cand.thinkP95), champ: `${ms(champ.thinkP95)} (limit ${ms(champ.thinkP95 * 1.1)})`, ok: measured && !worse, verdict: !measured ? 'unmeasured' : worse ? 'worse beyond noise' : 'ok' });
  return rows;
}

/** The score and a short description of one bench summary, for the spec's objective. */
function scoreOf(summary, objective) {
  const failShare = summary.matches ? (summary.failures.caps + summary.failures.draws + summary.failures.errors) / summary.matches : 1;
  const unfinished = failShare ? `, unfinished ${pct(failShare)}` : '';
  const penalty = (objective.failurePenalty ?? 0.5) * failShare;
  if (objective.kind === 'champion') {
    const c = summary.champion;
    if (!c || !c.matches) throw new Error('objective "champion" needs matches with a champion side');
    if (c.seated > 0 && c.championSeen === 0) throw new Error(`objective "champion": no seat in the results has champion: true, so ${objective.champion} was not played (is the build older than the champion option?)`);
    const finished = c.finished / c.matches;
    const [lo, hi] = bench.wilson(c.wins, c.matches);
    // Ties on the win rate and the penalty are broken by the finished share (a term too small to outrank a real difference).
    return { score: c.wins / c.matches - penalty + 1e-6 * finished, wins: c.wins, games: c.matches, detail: `vs ${objective.champion} ${pct(c.wins / c.matches)} (${c.wins}/${c.matches}, 95% ${pct(lo)}–${pct(hi)}; champion won ${c.championWins}, finished ${pct(finished)})${unfinished}` };
  }
  if (objective.kind === 'stronger') {
    const rows = summary.rows.filter((r) => !r.mirror);
    const games = rows.reduce((n, r) => n + r.games, 0), wins = rows.reduce((n, r) => n + r.wins, 0);
    if (!games) throw new Error('objective "stronger" needs a non-mirror pairing (e.g. Hard-Normal)');
    const [lo, hi] = bench.wilson(wins, games);
    const per = rows.length > 1 ? `; ${rows.map((r) => `${r.pairing} ${pct(r.rate)}`).join(', ')}` : '';
    return { score: wins / games - penalty, wins, games, detail: `stronger ${pct(wins / games)} (${wins}/${games}, 95% ${pct(lo)}–${pct(hi)}${per})${unfinished}` };
  }
  if (objective.kind === 'style') {
    const target = objective.target ?? 0.5;
    const styles = objective.style === '*' ? bench.STYLES : [objective.style];
    const seen = styles.map((st) => ({ st, ...summary.mirrorByStyle[st] })).filter((x) => x.versusOther > 0);
    if (!seen.length) throw new Error(`objective "style" needs mirror pairings (e.g. Normal-Normal) and bench styles with ${objective.style === '*' ? 'several styles' : `${objective.style} and another style`}`);
    const worst = seen.map((x) => ({ ...x, rate: x.versusOtherWins / x.versusOther })).sort((a, b) => Math.abs(b.rate - target) - Math.abs(a.rate - target));
    const desc = worst.map((x) => `${x.st} ${pct(x.rate)} (${x.versusOtherWins}/${x.versusOther})`).join(', ');
    return { score: -Math.abs(worst[0].rate - target) - penalty, detail: `vs other styles: ${desc}${unfinished}` };
  }
  if (objective.kind === 'finish') {
    const done = summary.matches - (summary.failures.caps + summary.failures.draws + summary.failures.errors);
    const [lo, hi] = bench.wilson(done, summary.matches);
    return { score: summary.matches ? done / summary.matches : 0, detail: `finished ${done}/${summary.matches} (95% ${pct(lo)}–${pct(hi)}; caps ${summary.failures.caps}, draws ${summary.failures.draws}, errors ${summary.failures.errors})` };
  }
  throw new Error(`unknown objective kind "${objective.kind}" (champion, stronger, style or finish)`);
}

/** Runs tools/ai-bench.sh; on a terminal it shows the matches finished so far on one line (stderr) while they play. */
function runBench(args, env, dir, total, label) {
  return new Promise((resolve, reject) => {
    const child = spawn('bash', ['tools/ai-bench.sh', ...args], { env, stdio: ['ignore', 'pipe', 'pipe'] });
    let output = '';
    child.stdout.on('data', (d) => { output += d; });
    child.stderr.on('data', (d) => { output += d; });
    const t0 = Date.now();
    const timer = process.stderr.isTTY && setInterval(() => {
      let done = 0;
      try { done = fs.readdirSync(dir).filter((f) => f.endsWith('.json')).length; } catch { /* not created yet */ }
      const line = `  ${done}/${total} matches, ${Math.round((Date.now() - t0) / 1000)} s: ${label}`;
      process.stderr.write(`\r\x1b[K${line.slice(0, (process.stderr.columns || 100) - 1)}`);
    }, 2000);
    child.on('error', reject);
    child.on('close', (status, signal) => {
      if (timer) { clearInterval(timer); process.stderr.write('\r\x1b[K'); }
      resolve({ status, signal, output });
    });
  });
}

async function tune(specFile, outArg, dryRun) {
  const spec = loadSpec(specFile);
  process.chdir(ROOT);
  if (spec.championMissing) {
    const msg = `no champion "${spec.objective.champion}" in tools/ai-champion (node tools/ai-champion.js save ${spec.objective.champion})`;
    if (!dryRun) throw new Error(`${specFile}: ${msg}`);
    console.log(`Warning: ${msg}`);
  }
  const baseSrc = fs.readFileSync(spec.config, 'utf8');
  const root = xml.parse(baseSrc);
  const knobs = Object.entries(spec.knobs).map(([p, vals]) => {
    const base = norm(xml.text(baseSrc, xml.find(root, p)));
    const values = [...new Set([base, ...vals.map(norm)])];
    return { path: p, base, values };
  });
  const baseValues = Object.fromEntries(knobs.map((k) => [k.path, k.base]));
  const b = spec.bench;
  const perRun = (seeds) => seeds * b.sizes.split(/\s+/).filter(Boolean).length * b.pairings.split(/\s+/).filter(Boolean).length;
  const screenRuns = 1 + spec.passes * knobs.reduce((n, k) => n + k.values.length - 1, 0);
  const confirmRuns = spec.confirm.top > 0 ? spec.confirm.top + 1 : 0;
  const champ = spec.objective.kind === 'champion';
  const guardRuns = champ ? (confirmRuns || 1) + 1 : 0; // a mirror per confirmed candidate, and the champion's own
  console.log(`Knobs (base value first): ${knobs.map((k) => `${k.path} ${k.values.join('/')}`).join('; ')}`);
  console.log(`Objective ${JSON.stringify(spec.objective)}; at most ${screenRuns} screen runs of ${perRun(b.seeds)} matches, then ${confirmRuns} confirm runs of ${perRun(spec.confirm.seeds)}${champ ? `, then ${guardRuns} guard (mirror) runs of ${perRun(spec.confirm.seeds)}` : ''} (${screenRuns * perRun(b.seeds) + (confirmRuns + guardRuns) * perRun(spec.confirm.seeds)} matches at most)`);
  if (champ) console.log(`Champion ${spec.objective.champion}: every bench plays Speed 1, Mistakes 0 (${Object.entries(championEnv(spec.objective)).map(([k, v]) => `${k}=${v}`).join(' ')}), pairings ${b.pairings} (candidate = side A, champion = side B).`);
  // A fake summary checks the objective against the pairings and styles before hours of play.
  const probe = bench.summarise(b.pairings.split(/\s+/).filter(Boolean).flatMap((p, i) => {
    const [d1, d2] = p.split('-');
    const styles = b.styles.split(/\s+/);
    return styles.map((st, j) => ({ file: `0_${p}_${i}${j}.json`, size: 0, pairing: p, outcome: 'win', matchSeconds: 60, seats: [{ difficulty: d1, style: st, won: true }, { difficulty: d2, style: styles[(j + 1) % styles.length], won: false, champion: champ }] }));
  }));
  scoreOf(probe, spec.objective);
  if (dryRun) {
    // The plan: the bench each kind of run plays, with the champion environment.
    const env = (e) => Object.entries(e).map(([k, v]) => `${k}=${v}`).join(' ');
    const base = { AI_BENCH_SIZES: b.sizes, AI_BENCH_PAIRINGS: b.pairings, AI_BENCH_STYLES: b.styles, AI_BENCH_CAP: b.cap, AI_BENCH_SCALE: b.scale, ...(champ ? championEnv(spec.objective) : {}) };
    console.log(`Planned runs (tools/ai-bench.sh --brief <seeds> ${b.jobs} <player>, AI_BENCH_CONFIG=<candidate>.xml):`);
    console.log(`  screen:  ${b.seeds} seeds from ${b.seed0}${(b.maxSeeds || b.seeds) > b.seeds ? `, up to ${b.maxSeeds} in steps of ${Math.max(1, b.step || b.seeds)} on a close call` : ''}, ${screenRuns} runs at most; ${env(base)}`);
    if (confirmRuns) console.log(`  confirm: ${spec.confirm.seeds} seeds from ${spec.confirm.seed0}, ${confirmRuns} runs at most; ${env({ ...base, AI_BENCH_SEED0: spec.confirm.seed0 })}`);
    if (champ) {
      const mirror = { ...base }; delete mirror.AI_BENCH_CHAMPION;
      console.log(`  guards:  ${spec.confirm.seeds} seeds from ${spec.confirm.seed0}, a mirror run per confirmed candidate and the champion's own (cached), ${guardRuns} runs at most; ${env({ ...mirror, AI_BENCH_SEED0: spec.confirm.seed0 })}; the champion's mirror plays ${spec.objective.champion}'s <Ai> on both sides`);
      console.log('  guards judged: capped share, expansions built/started, walls finished/wanted (Wilson 95%), think ms p95 (<= champion x 1.1)');
    }
    return;
  }

  if (!fs.existsSync(spec.player)) throw new Error(`No player at ${spec.player} - make a Linux build first.`);
  const out = path.resolve(outArg || `PerfResults/ai-tune-${stamp()}`);
  fs.mkdirSync(out, { recursive: true });
  fs.writeFileSync(path.join(out, 'spec.json'), JSON.stringify({ ...spec, specFile }, null, 2));
  const logFile = path.join(out, 'tune.jsonl');
  const log = fs.existsSync(logFile) ? fs.readFileSync(logFile, 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l)) : [];
  const sha = (t) => crypto.createHash('sha1').update(t).digest('hex').slice(0, 16);
  const championFile = champ ? path.join(CHAMPION_DIR, `${spec.objective.champion}.xml`) : null;
  // What a result depends on: the champion's contents, the seeds and bench shape, the base config and the candidate values.
  const fingerprint = (values, seeds, seed0, kind = 'run') => sha(JSON.stringify([kind, championFile ? sha(fs.readFileSync(championFile, 'utf8')) : null, seeds, seed0, b.cap, b.scale, b.sizes, b.pairings, b.styles, sha(baseSrc), keyOf(values)]));
  const memo = new Map(log.filter((e) => e.fp).map((e) => [e.fp, e]));
  if (log.length) console.log(`Resuming ${out}: ${log.length} runs already played`);
  console.log(`Playing in ${shown(out)}: one line per run when its matches finish (a screen run is ${perRun(b.seeds)}). Ctrl-C stops; the same --out resumes.`);
  const nChanged = (values) => Object.entries(values).filter(([k, v]) => v !== baseValues[k]).length;
  const changes = (values) => Object.entries(values).filter(([k, v]) => v !== baseValues[k]).map(([k, v]) => `${k}=${v}`).join(' ') || '(base config)';

  async function evaluate(values, stage, seeds, seed0) {
    const key = fingerprint(values, seeds, seed0);
    if (memo.has(key)) return memo.get(key);
    const id = `c${String(log.length + 1).padStart(3, '0')}`;
    const cfgFile = path.join(out, `${id}.xml`);
    fs.writeFileSync(cfgFile, xml.setValues(baseSrc, values));
    const dir = path.join(out, id);
    fs.rmSync(dir, { recursive: true, force: true }); // what an interrupted attempt at this run left
    const env = {
      ...process.env, AI_BENCH_CONFIG: cfgFile, AI_BENCH_DIR: dir, AI_BENCH_OUT: path.join(dir, 'report.md'),
      AI_BENCH_SIZES: b.sizes, AI_BENCH_PAIRINGS: b.pairings, AI_BENCH_STYLES: b.styles, AI_BENCH_CAP: String(b.cap),
      AI_BENCH_SCALE: String(b.scale), AI_BENCH_SEED0: String(seed0),
      ...(champ ? championEnv(spec.objective) : {}),
    };
    const t0 = Date.now();
    const r = await runBench(['--brief', String(seeds), String(b.jobs), spec.player], env, dir, perRun(seeds), `${id} ${stage} ${changes(values)}`);
    if (r.status !== 0 && r.status !== 2) throw new Error(`ai-bench.sh failed (${r.status ?? r.signal}) for ${id}:\n${r.output.split('\n').slice(-12).join('\n')}`);
    const summary = bench.summarise(bench.loadGames([dir]));
    // Every match failing means the candidate config or the build is broken, not that it played badly.
    if (summary.matches && summary.failures.errors === summary.matches) throw new Error(`${id}: every match failed (${summary.failures.errorMessages.map(([e, n]) => `"${e}" ×${n}`).join(', ')}); config ${cfgFile}, logs in ${dir}`);
    const { score, detail } = scoreOf(summary, spec.objective);
    const entry = { id, stage, seeds, seed0, fp: key, values, score, detail, wallSeconds: Math.round((Date.now() - t0) / 1000) };
    fs.appendFileSync(logFile, `${JSON.stringify(entry)}\n`);
    log.push(entry);
    memo.set(key, entry);
    console.log(`${id} ${stage.padEnd(7)} ${score.toFixed(3).padStart(6)}  ${changes(values)}: ${detail} [${entry.wallSeconds} s]`);
    return entry;
  }

  // A screen result over its first n chunks of seeds: chunk 0 is bench.seeds from seed0, each later one bench.step
  // more seeds after the last, so every config plays the same seeds in the same order (paired).
  const step = Math.max(1, b.step || b.seeds);
  const maxChunks = 1 + Math.max(0, Math.ceil(((b.maxSeeds || b.seeds) - b.seeds) / step));
  const chunk = (i) => (i === 0 ? { seeds: b.seeds, seed0: b.seed0 } : { seeds: step, seed0: b.seed0 + b.seeds + (i - 1) * step });
  const screenedResults = new Map();
  async function screen(values, chunks) {
    const runs = [];
    for (let i = 0; i < chunks; i++) runs.push(await evaluate(values, 'screen', chunk(i).seeds, chunk(i).seed0));
    const summary = bench.summarise(bench.loadGames(runs.map((e) => path.join(out, e.id))));
    const result = { ...scoreOf(summary, spec.objective), values, chunks, id: runs[runs.length - 1].id, seeds: runs.reduce((n, e) => n + e.seeds, 0) };
    const known = screenedResults.get(keyOf(values));
    if (!known || known.chunks <= chunks) screenedResults.set(keyOf(values), result);
    return result;
  }
  const separated = (x, y) => {
    if (x.games == null || y.games == null) return true; // only the "stronger" objective has win counts to test
    const [xl, xh] = bench.wilson(x.wins, x.games), [yl, yh] = bench.wilson(y.wins, y.games);
    return xh < yl || yh < xl;
  };

  // Screen: coordinate search from the base config; a close call against the best plays on (sequential stopping).
  let best = await screen(baseValues, 1);
  for (let pass = 1; pass <= spec.passes; pass++) {
    let changed = false;
    for (const k of knobs) {
      for (const v of k.values) {
        if (v === best.values[k.path]) continue;
        const values = { ...best.values, [k.path]: v };
        let n = 1;
        let e = await screen(values, n), incumbent = await screen(best.values, n);
        while (n < maxChunks && !separated(e, incumbent)) {
          n++;
          e = await screen(values, n);
          incumbent = await screen(best.values, n);
        }
        if (n > 1) console.log(`  ${changes(values)} against the best on ${e.seeds} seeds each: ${e.score.toFixed(3)} vs ${incumbent.score.toFixed(3)}${separated(e, incumbent) ? '' : ' (still overlapping at maxSeeds)'}`);
        if (e.score > incumbent.score + spec.minGain) { best = e; changed = true; } else best = incumbent;
      }
    }
    if (!changed) break;
  }

  // Confirm: the best few distinct screen results and the base config, on fresh seeds.
  // Each config's screen result on the most seeds it played (paired with the best it was measured against).
  const screened = [...screenedResults.values()].sort((x, y) => y.score - x.score || nChanged(x.values) - nChanged(y.values));
  let ranked;
  if (spec.confirm.top > 0) {
    // Runs tied with the last pick are ones the screen couldn't tell apart: confirm them too, up to twice top.
    const cut = screened[Math.min(spec.confirm.top, screened.length) - 1].score;
    const picks = screened.filter((e, i) => i < spec.confirm.top || (e.score >= cut && i < 2 * spec.confirm.top));
    if (!picks.some((e) => keyOf(e.values) === keyOf(baseValues))) picks.push(screened.find((e) => keyOf(e.values) === keyOf(baseValues)));
    ranked = [];
    for (const e of picks) ranked.push({ screen: e, confirm: await evaluate(e.values, 'confirm', spec.confirm.seeds, spec.confirm.seed0) });
    ranked.sort((x, y) => y.confirm.score - x.confirm.score);
  } else {
    ranked = screened.slice(0, 5).map((e) => ({ screen: e, confirm: null }));
  }

  // Guards (champion objective): a mirror bench per confirmed candidate against the champion's own mirror, same seeds.
  async function mirror(tag, values, mergeChampion) {
    const cacheFile = path.join(out, `${tag}.guard.json`);
    const fp = fingerprint(values, spec.confirm.seeds, spec.confirm.seed0, mergeChampion ? 'champion-mirror' : 'mirror');
    if (fs.existsSync(cacheFile)) {
      try { const c = JSON.parse(fs.readFileSync(cacheFile, 'utf8')); if (c.fp === fp) return c.stats; } catch { /* recompute */ }
    }
    const cfgFile = path.join(out, `${tag}.xml`);
    if (mergeChampion) {
      fs.writeFileSync(cfgFile, xml.setValues(baseSrc, values));
      execFileSync('node', ['tools/ai-champion.js', 'merge', spec.objective.champion, cfgFile, cfgFile]);
    } else fs.writeFileSync(cfgFile, xml.setValues(baseSrc, values));
    const dir = path.join(out, tag);
    fs.rmSync(dir, { recursive: true, force: true });
    const env = {
      ...process.env, AI_BENCH_CONFIG: cfgFile, AI_BENCH_DIR: dir, AI_BENCH_OUT: path.join(dir, 'report.md'),
      AI_BENCH_SIZES: b.sizes, AI_BENCH_PAIRINGS: b.pairings, AI_BENCH_STYLES: b.styles, AI_BENCH_CAP: String(b.cap),
      AI_BENCH_SCALE: String(b.scale), AI_BENCH_SEED0: String(spec.confirm.seed0), ...championEnv(spec.objective, false),
    };
    delete env.AI_BENCH_CHAMPION;
    const r = await runBench(['--brief', String(spec.confirm.seeds), String(b.jobs), spec.player], env, dir, perRun(spec.confirm.seeds), `${tag} guard`);
    if (r.status !== 0 && r.status !== 2) throw new Error(`ai-bench.sh failed (${r.status ?? r.signal}) for ${tag}:\n${r.output.split('\n').slice(-12).join('\n')}`);
    const stats = bench.guardStats(bench.loadGames([dir]));
    const summary = bench.summarise(bench.loadGames([dir]));
    if (!summary.matches || summary.failures.errors === summary.matches) throw new Error(`${tag}: the mirror bench produced no usable matches (${summary.matches} matches, ${summary.failures.errors} errors; ${summary.failures.errorMessages.map(([e, n]) => `"${e}" ×${n}`).join(', ') || 'no messages'}); logs in ${dir}`);
    fs.writeFileSync(cacheFile, JSON.stringify({ fp, stats }));
    console.log(`${tag} guard: caps ${stats.caps}/${stats.matches}, expansions ${stats.expBuilt}/${stats.expStarted}, walls ${stats.wallsFinished}/${stats.wallsWanted}, think p95 ${Number.isFinite(stats.thinkP95) ? stats.thinkP95.toFixed(3) : '–'} ms`);
    return stats;
  }
  let guarded = null;
  if (champ) {
    const championStats = await mirror('guard-champion', baseValues, true);
    if (!championStats.matches || !(championStats.thinkSeats > 0) || !(championStats.expStarted > 0 || championStats.wallsWanted > 0)) throw new Error(`the champion's own mirror bench measured nothing to guard against (${JSON.stringify(championStats)}); aborting the tune, see ${path.join(out, 'guard-champion')}`);
    guarded = [];
    for (const r of ranked) {
      const e = r.confirm || r.screen;
      const rows = guardRows(await mirror(`guard-${e.id}`, e.values, false), championStats);
      guarded.push({ id: e.id, rows, accepted: rows.every((x) => x.ok) });
    }
  }

  const lines = [
    `# AI tune: ${path.basename(out)}`, '',
    `Spec \`${shown(specFile)}\`, objective \`${JSON.stringify(spec.objective)}\`; screen ${b.seeds} seeds from ${b.seed0} (up to ${b.maxSeeds || b.seeds} on a close call, in steps of ${step}), confirm ${spec.confirm.seeds} seeds from ${spec.confirm.seed0}; bench ${b.sizes} · ${b.pairings} · ${b.styles}.`, '',
    '| Rank | Run | Changes from the base config | Screen | Confirm |', '| --- | --- | --- | --- | --- |',
    ...ranked.map((r, i) => `| ${i + 1} | ${(r.confirm || r.screen).id} | ${changes(r.screen.values)} | ${r.screen.score.toFixed(3)} | ${r.confirm ? `${r.confirm.score.toFixed(3)}: ${r.confirm.detail}` : '–'} |`),
  ];
  if (guarded) {
    lines.push('', `## Guards: a mirror bench of each candidate against the champion \`${spec.objective.champion}\`'s own mirror (Speed 1, Mistakes 0, ${spec.confirm.seeds} seeds from ${spec.confirm.seed0})`, '',
      'A candidate is rejected when a guard is worse beyond noise: the candidate\'s and the champion\'s Wilson 95% intervals don\'t overlap and the candidate\'s is on the worse side (capped share entirely above; expansions built of started and walls finished of wanted entirely below); think time p95 over the champion\'s x 1.1. Unmeasured data fails the guard. Pooled seat-level counts aren\'t independent, so the intervals are optimistic.', '',
      '| Run | Guard | Candidate | Champion | Verdict |', '| --- | --- | --- | --- | --- |');
    for (const g of guarded) for (const [i, x] of g.rows.entries()) lines.push(`| ${i ? '' : `${g.id} (${g.accepted ? 'accepted' : 'REJECTED'})`} | ${x.name} | ${x.cand} | ${x.champ} | ${x.verdict} |`);
  }
  const acceptedIds = guarded ? new Set(guarded.filter((g) => g.accepted).map((g) => g.id)) : null;
  const top = (acceptedIds ? ranked.find((r) => acceptedIds.has((r.confirm || r.screen).id)) : ranked[0]);
  const topRun = top ? top.confirm || top.screen : null;
  const tied = screened.filter((e) => e.score === screened[0].score).length;
  if (tied > 1) lines.push('', `${tied} screen runs tied at the top score (${screened[0].score.toFixed(3)}): the screen couldn't tell them apart. More seeds, or a harder slice (more sizes or styles), would.`);
  lines.push('', !topRun
    ? 'Every candidate failed a guard; none can be promoted.'
    : keyOf(topRun.values) === keyOf(baseValues)
      ? 'No candidate beat the base config.'
      : `Best${champ ? ' accepted' : ''}: ${changes(topRun.values)}. Apply it with \`node tools/ai-tune.js apply ${shown(out)} ${topRun.id}\`${champ ? `, or save it as a champion with \`node tools/ai-tune.js promote ${shown(out)} ${topRun.id} <name>\` (the owner's decision)` : ''}.`);
  const text = lines.join('\n') + '\n';
  fs.writeFileSync(path.join(out, 'summary.md'), text);
  console.log(`\n${text}`);
}

function apply(dir, id) {
  process.chdir(ROOT);
  const spec = JSON.parse(fs.readFileSync(path.join(dir, 'spec.json'), 'utf8'));
  const log = fs.readFileSync(path.join(dir, 'tune.jsonl'), 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l));
  const pool = log.some((e) => e.stage === 'confirm') ? log.filter((e) => e.stage === 'confirm') : log;
  const entry = id ? log.find((e) => e.id === id) : [...pool].sort((x, y) => y.score - x.score)[0];
  if (!entry) throw new Error(`no run ${id} in ${dir}`);
  const src = fs.readFileSync(spec.config, 'utf8');
  const root = xml.parse(src);
  const changed = Object.fromEntries(Object.entries(entry.values).filter(([k, v]) => norm(xml.text(src, xml.find(root, k))) !== v));
  if (!Object.keys(changed).length) { console.log(`${entry.id}: ${spec.config} already has these values.`); return; }
  for (const [k, v] of Object.entries(changed)) console.log(`${k}: ${xml.text(src, xml.find(root, k))} -> ${v}`);
  fs.writeFileSync(spec.config, xml.setValues(src, changed));
  console.log(`Wrote ${entry.id}'s values into ${spec.config}.`);
}

/** Saves a candidate's <Ai> as the champion <name>: its values applied to a temp copy of the base config, then ai-champion.js save. */
function promote(dir, id, name) {
  process.chdir(ROOT);
  const spec = JSON.parse(fs.readFileSync(path.join(dir, 'spec.json'), 'utf8'));
  const log = fs.readFileSync(path.join(dir, 'tune.jsonl'), 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l));
  const entry = log.find((e) => e.id === id);
  if (!entry) throw new Error(`no run ${id} in ${dir}`);
  const src = fs.readFileSync(spec.config, 'utf8');
  const next = xml.setValues(src, entry.values);
  const ai = (t) => t.slice(t.indexOf('<Ai>'), t.indexOf('</Ai>'));
  if (next.replace(ai(next), ai(src)) !== src) console.log('Note: some of this candidate\'s knobs are outside <Ai>; a champion is only the <Ai> block, so those are not saved.');
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ai-promote-'));
  const cfg = path.join(tmp, 'GameConfig.xml');
  fs.writeFileSync(cfg, next);
  try { execFileSync('node', ['tools/ai-champion.js', 'save', name, cfg], { stdio: 'inherit' }); } finally { fs.rmSync(tmp, { recursive: true, force: true }); }
  console.log(`Promoted ${entry.id} as champion "${name}". Promotion is the owner's decision: review the guard table in summary.md first, then commit tools/ai-champion/${name}.xml only on their word.`);
}

if (require.main === module) {
  const args = process.argv.slice(2);
  try {
    if (args[0] === 'apply') {
      if (!args[1]) throw new Error('Usage: node tools/ai-tune.js apply <tune-dir> [candidate-id]');
      apply(path.resolve(args[1]), args[2]);
    } else if (args[0] === 'promote') {
      if (!args[3]) throw new Error('Usage: node tools/ai-tune.js promote <tune-dir> <candidate-id> <name>');
      promote(path.resolve(args[1]), args[2], args[3]);
    } else {
      const spec = args.find((a) => !a.startsWith('--') && args[args.indexOf(a) - 1] !== '--out');
      if (!spec) throw new Error('Usage: node tools/ai-tune.js <spec.json> [--out <dir>] [--dry-run]\n       node tools/ai-tune.js apply <tune-dir> [candidate-id]\n       node tools/ai-tune.js promote <tune-dir> <candidate-id> <name>');
      const o = args.indexOf('--out');
      tune(path.resolve(spec), o >= 0 ? path.resolve(args[o + 1]) : null, args.includes('--dry-run')).catch((e) => { console.error(e.message); process.exit(1); });
    }
  } catch (e) {
    console.error(e.message);
    process.exit(1);
  }
}

module.exports = { scoreOf, loadSpec, guardRows, championEnv };
