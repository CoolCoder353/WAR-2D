# v0.21 Warpath: AI bench

`tools/ai-bench.sh --brief`, 90 matches (6 seeds × 3 map sizes × 5 pairings), 40-minute cap, 32× fast-forward, on a
Linux release build (`BuildCommands.LinuxBench`) of the commit named. The brief's v0.21 lines (idle army minutes,
give-ups, posts, forward bases, breaches) come from the phase 0 readouts.

## Baseline (2026-11-22, `9a885a0a`: v0.20 AI with the readouts, no behaviour change)

```
AI bench: 90 matches, map 256/512/1024; exit criteria NOT met
  Hard-Normal    83% (15/18, 95% 61%–94%) [256: 6/6, 512: 6/6, 1024: 3/6]  caps 3, draws 0, errors 0, median 7.7 min
  Normal-Easy    72% (13/18, 95% 49%–88%) [256: 6/6, 512: 5/6, 1024: 2/6]  caps 5, draws 0, errors 0, median 5.2 min
  Hard-Hard      18 games            caps 10, draws 0, errors 0, median 4.1 min
  Normal-Normal  18 games            caps 8, draws 0, errors 0, median 11.3 min
  Easy-Easy      18 games            caps 2, draws 0, errors 0, median 7.1 min
  At 10 min (mean): Hard bank 639526, income 3034/s, upkeep 885/s, army 569 · Normal bank 347028, income 1676/s, upkeep 514/s, army 322 · Easy bank 52650, income 539/s, upkeep 393/s, army 218
  Mean highest balance: Hard 3285908 · Normal 2224391 · Easy 130631
  Killed/lost: Hard 0.80 · Normal 0.75 · Easy 0.45; raids/seat: Hard 1.1 · Normal 0.8 · Easy 0.4
  Idle army min/seat: Hard 0.3 · Normal 0.8 · Easy 1.5; give-ups/seat: Hard 1.1 · Normal 0.8 · Easy 0.4
  Unfinished: 28 caps
```

What it says: armies hardly idle at the gathering point (under two minutes a match); the stalls are 28 of 90 matches
reaching the cap, mostly 1024 maps and mirrors, with armies marching on targets ("next target … building False",
"gave up on …: not reached in 240 s"). Money piles up into the millions by minute 10 (the rich-gem economy, out of
scope here).

## First after run (2026-11-22, `86984444`: every phase, the forward-base fix)

```
AI bench: 90 matches, map 256/512/1024; exit criteria NOT met
  Hard-Normal    61% (11/18, 95% 39%–80%) [256: 6/6, 512: 2/6, 1024: 3/6]  caps 5, draws 0, errors 0, median 4.5 min
  Normal-Easy    83% (15/18, 95% 61%–94%) [256: 6/6, 512: 5/6, 1024: 4/6]  caps 2, draws 0, errors 0, median 6.6 min
  Hard-Hard      18 games            caps 6, draws 0, errors 0, median 7.8 min
  Normal-Normal  18 games            caps 6, draws 0, errors 0, median 7.3 min
  Easy-Easy      18 games            caps 3, draws 0, errors 0, median 6.6 min
  At 10 min (mean): Hard bank 410521, income 2089/s, upkeep 554/s, army 329 · Normal bank 250562, income 1523/s, upkeep 412/s, army 264 · Easy bank 50233, income 500/s, upkeep 253/s, army 127
  Mean highest balance: Hard 2972248 · Normal 2007413 · Easy 201386
  Killed/lost: Hard 0.81 · Normal 0.74 · Easy 0.41; raids/seat: Hard 5.4 · Normal 1.2 · Easy 0.3
  Idle army min/seat: Hard 0.4 · Normal 0.5 · Easy 1.1; give-ups/seat: Hard 0.8 · Normal 0.6 · Easy 0.5
  Per seat: posts Hard 11.6 · Normal 5.8 · Easy 0.0; forward bases Hard 3.6 · Normal 3.4 · Easy 0.0; breaches Hard 0.0 · Normal 0.0 · Easy 0.0
  Unfinished: 22 caps
```

An earlier run on `c0099517` (before the forward-base fix: a forward base chosen and dropped every think, 85 starts a
seat) gave Hard-Normal 61%, Normal-Easy 94%, 23 caps.

| Against the baseline | Baseline | After | |
| --- | --- | --- | --- |
| Capped matches | 28 | 22 | better, far from the spec's 5 |
| Hard beats Normal | 83% | 61% (both runs) | **worse** |
| Normal beats Easy | 72% | 83% | better |
| Give-ups per seat (Hard, Normal, Easy) | 1.1, 0.8, 0.4 | 0.8, 0.6, 0.5 | a little better |
| Highest balance (Hard, Normal) | 3.29 M, 2.22 M | 2.97 M, 2.01 M | −10% |
| Army at 10 min (Hard, Normal) | 569, 322 | 329, 264 | **smaller** |
| Raids per seat (Hard) | 1.1 | 5.4 | as designed |

Reading it: the new behaviour runs (posts, raids, forward bases, fortifying all show up), but Hard's army at minute 10 is
42% smaller and Hard now loses a third of its matches to Normal. Likely causes, to check before tuning: queue top-ups at
Low priority slow a rich AI's production; three posts and three raids split Hard's army before its main attacks; and
forward-base producers spend money that went into units. No breach started in 90 matches: AI walls always leave a gap,
so a target behind them is still open; breaches matter against a player who walls in fully. Idle armies were already
rare (under two minutes a match), so the idle bar changes little in the bench. Not met: the spec's §9 exit criteria
(the ladder, at most 5 caps, idle and banked halved).

## After the Hard fix (2026-11-22, `30e4ddaf`)

The cause: "banked" (1,500 held for 30 s) comes in a Hard AI's first minute, and the banked rung claimed its most
expansions at once, so its Builders scattered and its home gems went half mined (32 Miners and 975/s at minute 5,
against 46 and 2,014/s in the baseline). The late rungs now wait for `Overflowing` (`<Ai><Warpath><OverflowSeconds>`).

```
AI bench: 90 matches, map 256/512/1024; exit criteria NOT met
  Hard-Normal    83% (15/18, 95% 61%–94%) [256: 5/6, 512: 6/6, 1024: 4/6]  caps 2, draws 0, errors 0, median 3.2 min
  Normal-Easy    94% (17/18, 95% 74%–99%) [256: 6/6, 512: 6/6, 1024: 5/6]  caps 1, draws 0, errors 0, median 7.2 min
  Hard-Hard      18 games            caps 9, draws 0, errors 0, median 9.2 min
  Normal-Normal  18 games            caps 5, draws 0, errors 0, median 12.4 min
  Easy-Easy      18 games            caps 3, draws 0, errors 0, median 9.1 min
  At 10 min (mean): Hard bank 557754, income 2385/s, upkeep 753/s, army 471 · Normal bank 300085, income 1600/s, upkeep 442/s, army 240 · Easy bank 62333, income 499/s, upkeep 258/s, army 116
  Mean highest balance: Hard 2968128 · Normal 1513429 · Easy 158969
  Killed/lost: Hard 0.84 · Normal 0.72 · Easy 0.43; raids/seat: Hard 8.8 · Normal 1.3 · Easy 0.5
  Idle army min/seat: Hard 0.4 · Normal 0.6 · Easy 1.5; give-ups/seat: Hard 1.1 · Normal 0.6 · Easy 0.3
  Per seat: posts Hard 11.2 · Normal 6.0 · Easy 0.0; forward bases Hard 1.8 · Normal 1.7 · Easy 0.0; breaches Hard 0.0 · Normal 0.0 · Easy 0.0
  Unfinished: 20 caps
```

| Against the baseline | Baseline | Now |
| --- | --- | --- |
| Hard beats Normal | 83% | 83% |
| Normal beats Easy | 72% | 94% |
| Capped matches | 28 | 20 |
| Highest balance (Hard, Normal) | 3.29 M, 2.22 M | 2.97 M, 1.51 M |
| Give-ups per seat (Hard, Normal, Easy) | 1.1, 0.8, 0.4 | 1.1, 0.6, 0.3 |

Still not met from §9: at most 5 caps (the 1024 mirrors still run to 40 minutes), idle and banked halved (idle armies
were never the problem; the bank is the rich-gem economy's). Each pairing has 18 matches, so a rate moves by about 20
points within its interval.

## Part 2: the planner (2026-11-22, `release/v0.21-planner`)

Every phase in, on the final build (Miners exempt from the timeline's Builder gate, first in it, at their old priority;
Open ending on all its Miners; lanes mapped to home spots):

```
AI bench: 90 matches, map 256/512/1024; exit criteria NOT met
  Hard-Normal    89% (16/18, 95% 67%–97%) [256: 6/6, 512: 6/6, 1024: 4/6]  caps 2, draws 0, errors 0, median 9.7 min
  Normal-Easy    83% (15/18, 95% 61%–94%) [256: 6/6, 512: 5/6, 1024: 4/6]  caps 3, draws 0, errors 0, median 6.7 min
  Hard-Hard      18 games            caps 9, draws 0, errors 0, median 7.1 min
  Normal-Normal  18 games            caps 5, draws 0, errors 0, median 7.1 min
  Easy-Easy      18 games            caps 4, draws 0, errors 0, median 8.5 min
  At 10 min (mean): Hard bank 364837, income 1740/s, upkeep 643/s, army 343 · Normal bank 306483, income 1554/s, upkeep 390/s, army 183 · Easy bank 66264, income 498/s, upkeep 242/s, army 118
  Mean highest balance: Hard 2499348 · Normal 1725146 · Easy 370478; unpaid s: Hard 3 · Normal 1 · Easy 0
  Planner: strategy changes/seat Hard 7.4 · Normal 7.3 · Easy 9.0; held expansions with a turret Hard 83% · Normal 72% · Easy 57%; claim to turret (median s) Hard 146 · Normal 117 · Easy 264
  Alarms/seat Hard 95.5 · Normal 51.6 · Easy 42.1; to response order (median s) Hard 1 · Normal 2 · Easy 3; to arrival Hard 11 · Normal 10 · Easy 9
  Blueprints/seat: cancels Hard stuck 0.2, unreachable 0.1, upkeep 0.6 · Normal stuck 0.0, unreachable 0.3, upkeep 0.0 · Easy stuck 0.0, unreachable 0.1, upkeep 0.1; old rule would cancel Hard 36.6 · Normal 15.3 · Easy 8.7; wait to start Hard 53 s (longest 1504) · Normal 34 s (longest 1788) · Easy 38 s (longest 808)
  Unfinished: 23 caps
```

| Against part 1 (`b961a0cc`) | Part 1 | Part 2 |
| --- | --- | --- |
| Hard beats Normal | 83% | 89% |
| Normal beats Easy | 94% | 83% (inside part 1's interval) |
| Capped matches | 20 | 23 (9 of them Hard mirrors) |
| Income at 10 min (Hard, Normal, Easy) | 2385, 1600, 499 /s | 1740, 1554, 498 /s |
| Army at 10 min (Hard, Normal) | 471, 240 | 343, 183 |
| Blueprints cancelled unreached | not counted (the old rule would cancel 37 a Hard seat) | about 0 |

On the way: the first part 2 build held Miners to the timeline's Builder budget and income at minute 10 fell to 1082
(Hard) and 617 (Normal); Miners now keep their own pace, go first in the timeline and keep their old priority. A
PlayMode test then caught Open waiting for the style's Miners near the HQ only (an AI with 10,000 banked and 5 units at
three minutes); Open now counts all its Miners. Spec §10 targets: alarms (Hard ≤ 3 s / 25 s, Normal ≤ 5 s / 35 s) met;
win rates inside their intervals; no cancel of an unreached blueprint met; held expansions with a turret met for Hard
(83%), not Normal (72%); capped matches (23 of at most 20) and the wait to start (the longest are tens of minutes, far
expansions) not met. Hard's income at minute 10 is still 27% under part 1's.

**Perf gate, AI form** (`WAR_PERF_AI=Hard tools/perf-run.sh`, seven Hard AIs on 1024), three runs a side, alternating,
`tools/perf-compare.py`: `perf.part.ai` p95 part 1 (`main`, `456ab3f7`) 2.48 ms (1.9–3.9), part 2 2.44 ms (2.1–5.5),
within noise; both over the 2 ms budget on this machine. `perf.tick.main` p95 6.30 and 5.51 ms (budget 28). The tool
marks them not strictly comparable: part 2's AIs field fewer units (1,666 against 2,311). Measured on the build before
the last Open and lane fixes. Found on the way: alarms looked for threats every think (2.9 ms summed over seven AIs, now
0.4 by looking once a second), and layouts were redrawn whenever mining changed a gem tile (now at most every 30 s,
checked once a second). `aistate managerMs` and `builderPartsMs` give each manager's and each Builder step's mean
milliseconds per think.

## Part 3, the commander (2026-11-23)

[Spec](../../superpowers/specs/2026-11-23-v0.21-commander-design.md) §17 has the full results. Bench
(`PerfResults/ai-bench-part3c`, 90 matches): Hard-Normal 89% (16/18), Normal-Easy 83% (15/18), 22 caps (part 2: 23),
Hard's income at minute 10 2,277/s (part 2: 1,740). 2v2 bench (`ai-bench-part3-teams-b`, 30 matches): 13 caps.

**Perf gate, AI form:** the AI budget is now 3 ms p95 (8 ms after tuning, owner 2026-11-23; `Dev/PerfMatch.cs`, `tools/perf-run.sh`), for Hard's 300
actions a minute, unit control and the commander's managers. `WAR_PERF_AI=Hard tools/perf-run.sh 3`: `perf.part.ai`
p95 2.94 ms (1.73–3.32), pass; `perf.part.settled` p95 4.00 ms; up to 2,160 units. Measured one build before the last
fixes to the expansion and claim counters.

**After the first tuning** (`PerfResults/ai-bench-part3f`, 90 matches; `QueueAhead` 4, `EconomyShare` 0.5, grouped
production actions, the march waits for its slowest unit): Hard-Normal 78% (14/18), Normal-Easy 94% (17/18), 16 caps
(Hard-Hard 8), `perf.part.ai` p95 4.78 ms.

**Second round** (spec §17; budget 8 ms): with the building priority and expansion changes (`ai-bench-part3g`)
`perf.part.ai` p95 2.88 ms (2.06–3.04); with all ten AI changes (`ai-bench-part3h`) 5.65 ms, pass. Most of Hard's
think time is the Army manager (1.98 ms a think), then Allies (0.97) and Production (0.82). After the army tune (`ai-bench-part3i`) 4.19 ms (3.85–6.89), with the Army at 1.72 ms a think. After the wall and expansion fixes (`ai-bench-part3k`) 4.88 ms (3.92–5.21), with the Army at 1.63 ms a think; `perf.tick.main` p95 7.39 ms. The fps mean (1230, from 1628 in part3g) dropped too; it was run straight after the bench and hasn't been re-run alone.

## v0.21.3, the goal commander (2026-11-28 and 29)

[Spec](../../superpowers/specs/2026-11-25-v0.21.3-goal-commander-design.md) §14, Results, has the full tables and the
exit criteria. Mirror benches in part 3's shape (90 matches), against `part3k` above.

First 90 matches (`PerfResults/ai-bench-v0213-first`, `0c7c8087`: after stall fix 2, before stall fix 3):

```
AI bench: 90 matches, map 256/512/1024; exit criteria NOT met
  Hard-Normal    83% (15/18, 95% 61%–94%) [256: 6/6, 512: 6/6, 1024: 3/6]  caps 3, draws 0, errors 0, median 6.3 min
  Normal-Easy    78% (14/18, 95% 55%–91%) [256: 6/6, 512: 5/6, 1024: 3/6]  caps 4, draws 0, errors 0, median 5.6 min
  Hard-Hard      18 games            caps 9, draws 0, errors 0, median 9.3 min
  Normal-Normal  18 games            caps 6, draws 0, errors 0, median 12.4 min
  Easy-Easy      18 games            caps 6, draws 0, errors 0, median 19.2 min
  Unfinished: 28 caps
```

**The tune** (`PerfResults/ai-tune-v0213`, against the champion `v0213-0`, Hard-Hard at Speed 1 and Mistakes 0, 11
knobs, confirmed on 16 seeds × 256, 512 and 1024): the best accepted, c071 (`Eliminate.Base` 1.5, `Survive.Base` 0.6,
`AttackAdvantage` 1.6), won 15 and lost 2 of 48, with 31 unfinished; the base config (the champion's own values) won 11
and lost 8, 29 unfinished. c070 (the two `Base` values alone) was rejected on think time. The guards' mirrors capped 63
to 69% of 48 Hard mirrors.

Final mirror (`PerfResults/ai-bench-v0213-exit-mirror-v2`, `eb30a637`: c071's two `Base` values, `AttackAdvantage` back
at 1.3):

```
AI bench: 90 matches, map 256/512/1024; exit criteria NOT met
  Hard-Normal    83% (15/18, 95% 61%–94%) [256: 6/6, 512: 6/6, 1024: 3/6]  caps 3, draws 0, errors 0, median 6.8 min
  Normal-Easy   100% (18/18, 95% 82%–100%) [256: 6/6, 512: 6/6, 1024: 6/6]  caps 0, draws 0, errors 0, median 9.2 min
  Hard-Hard      18 games            caps 12, draws 0, errors 0, median 6.1 min
  Normal-Normal  18 games            caps 2, draws 0, errors 0, median 11.4 min
  Easy-Easy      18 games            caps 0, draws 0, errors 0, median 21.3 min
  Unfinished: 17 caps
```

| Mirror | `part3k` | First | Exit at 1.6 (`eab0e89b`) | Exit at 1.3 (`eb30a637`) |
| --- | --- | --- | --- | --- |
| Capped matches (256 / 512 / 1024) | 18 (2 / 4 / 12) | 28 (0 / 8 / 20) | 22 (3 / 8 / 11) | 17 (1 / 6 / 10) |
| Hard beats Normal | 83% | 83% | 94% | 83% |
| Normal beats Easy | 94% | 78% | 89% | 100% |
| Expansions built of started (Hard, Normal, Easy) | 57%, 54%, 46% | 42%, 43%, 40% | 41%, 45%, 38% | 47%, 47%, 42% |
| Walls finished of wanted (Hard, Normal, Easy) | 42%, 66%, – | 95%, 82%, 78% | 91%, 61%, 74% | 87%, 78%, 81% |
| Dropped at a deadline | 8% | 11% | 15% | 14% |

| Against `v0213-0` (90 matches, seeds from 2001) | New AI won | Champion won | Unfinished | Win rate of finished |
| --- | --- | --- | --- | --- |
| Exit at 1.6 (c071) | 11 | 16 | 63 | 41% (95% 25–59%) |
| Exit at 1.3 | 12 | 17 | 61 | 41% (95% 26–59%) |

Reading it: the mirror caps as often as part 3's, keeps the ladder and finishes more walls, but builds fewer of the
expansions it starts; 10 of the 17 caps are on 1024 maps and 12 are Hard mirrors (5 on 512, 6 on 1024). c071's lead in the tune came from 17
finished matches and did not hold on fresh seeds. At 1.6 a Balanced AI never attacked an army it believed equal (its
lowest bar, 1.6 × the idle floor 0.75, is over 1), so the owner put `AttackAdvantage` back at 1.3. Not met from the
spec's §12: 60% against the champion, at most 10 caps, 80% of expansions built, 90% of walls finished.

**Perf gate, AI form** (`WAR_PERF_AI=Hard tools/perf-run.sh 3` at `eb30a637`): `perf.part.ai` p95 3.82 ms (3.29–5.32),
pass against 8 (part3k's build 4.88); `perf.tick.main` p95 8.19 ms (7.45–8.43), pass against 28; `perf.part.settled`
p95 5.73 ms; fps mean 1,085; up to 5,358 units. Hard's think time is now mostly the Commander (0.83 ms a think in the
final mirror), then the view and reach (0.73) and Alarms (0.65).

**After the fixes** (mirror only, same shape; the champion bench was not re-run). `-v3` is at `c26f30f6` (the final
review's fixes, the dead config numbers removed, saturating Miners at Spare). `-v4` is at `19e9aaf9`, the branch's last
code, which adds the idle reflex's batch a click and the claim give-up. `-v4-noclaim` is the same build with
`ClaimLosses` 64 (through `AI_BENCH_CONFIG`), which turns the give-up off.

| Mirror (90 matches) | `eb30a637` | `-v3` | `-v4-noclaim` | `-v4` |
| --- | --- | --- | --- | --- |
| Capped (256 / 512 / 1024) | 17 (1 / 6 / 10) | 18 (2 / 5 / 11) | 21 (1 / 6 / 14) | 29 (3 / 11 / 15) |
| Hard beats Normal | 83% | 89% | 67% | 78% |
| Normal beats Easy | 100% | 94% | 89% | 89% |
| Expansions built of started (Hard, Normal, Easy) | 47%, 47%, 42% | 45%, 48%, 46% | 44%, 44%, 40% | 31%, 34%, 35% |
| Claimed Builders lost, a seat | 27.8 | 30.6 | 31.1 | 14.0 |
| Walls finished (Hard, Normal, Easy) | 87%, 78%, 81% | 91%, 77%, 84% | 91%, 86%, 81% | 94%, 84%, 77% |
| Army at 10 min (Hard, Normal, Easy) | 977, 277, 19 | 916, 284, 58 | 1,663, 625, 154 | 1,329, 747, 140 |

Batching roughly doubled the armies at minute 10. The give-up halved the claimed Builders lost but ends many more
claims early (expansions started 1,961 → 2,779, about as many built and held at the end, so built of started falls to
about a third). The caps went 18 → 21 → 29, but the two `19e9aaf9` runs, one number apart, also differ by 11 points in
Hard against Normal: a difference of 8 caps in 90 is about one standard deviation, so neither change is shown to move
the caps. The owner kept both (2026-11-30). `tools/check.sh` at `19e9aaf9`: EditMode 1885/1888 (3 skipped), PlayMode
105/105.

## v0.21.4, Develop region and the backline (2026-12-01)

[Spec](../../superpowers/specs/2026-11-30-v0.21.4-develop-and-backline-design.md) §11, Results, has the full table and
the exit criteria. Not compared with `-v4`: `b5f2f6b6` changed the difficulty dials and AI timings after it. The
baseline is the Steam build (`b5f2f6b6`'s code) with the config before v0.21.4 (`66cf840a`'s, through
`AI_BENCH_CONFIG`).

| Mirror (90 matches) | Baseline (`PerfResults/ai-bench-v0214-base`) | v0.21.4 (`62540e63`, `-mirror`) |
| --- | --- | --- |
| Capped (256 / 512 / 1024) | 50 (4 / 21 / 25) | 63 (13 / 22 / 28) |
| Hard beats Normal | 11% | 22% |
| Normal beats Easy | 17% | 39% |
| Expansions built of started (Hard, Normal, Easy) | 30%, 27%, 33% | 30%, 25%, 31% |
| Held expansions with a turret (Hard, Normal, Easy) | 59%, 68%, 67% | 92%, 89%, 92% |
| Dropped at a deadline | 12% | 10% |

v0.21.4's new lines, Hard: expansion level 38.5 a seat; turrets, producers, Mines, Jammers, Radars 17.1, 7.2, 6.2, 0.0,
5.4; backline gap 2.62 of range, lost of made 73%. Reading it: expansions now grow and income at 10 minutes is up a
fifth to a third, but 13 more matches cap, 9 of them on 256 maps; Jammers are almost never placed; the backline gap
readout is far from 0.8 and also counts Artillery walking up, so it doesn't yet show whether units stand back.
