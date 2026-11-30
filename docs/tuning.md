# Tuning the game

How to change balance numbers and the AI, and how to tell whether a change helped. Every number is in `Assets/Resources/GameConfig.xml`. Three tools work on it, from seconds to hours. Each prints a short summary, so a change can be judged (by you or by Claude) without reading match logs:

| Step | Tool | Takes | Tells you |
| --- | --- | --- | --- |
| Look | `node tools/balance-sheet.js` | under a second, no build | unit numbers, equal-cost fights, turret checks, flagged outliers |
| Measure | `tools/ai-bench.sh --brief` | minutes | AI-vs-AI win rates with their uncertainty, unfinished matches, money left unspent |
| Tune | `node tools/ai-tune.js <spec>` | hours, unattended | the best of the values you list against the saved champion, confirmed on fresh seeds and guarded by a mirror bench |

The bench and the tuner need a Linux build (`Builds/Linux/WAR-2D.x86_64`, any build has the bench: it runs with `-perf`), `python3` (the full report) and `node`. The balance sheet needs only `node`.

## Where the numbers are

| Section | What it sets |
| --- | --- |
| `<Resources>` | Starting resources, passive and Miner income, decay while upkeep is unpaid |
| `<Units>` | Per unit: `Health`, `Damage`, `Range`, `AttackInterval`, `MoveSpeed`, `UpfrontCost`, `RunningCost` (upkeep per second), `Radius`, `SizeClass`, `Sight`, `Armour`, `BuildSeconds`, and `Splash`, `MinRange`, `BlastRadius`/`BlastDamage` where they apply |
| `<DamageTable>` | A multiplier per attacker and target class (`LightUnit`, `HeavyUnit`, `Building`, `Wall`; `Unit` means both unit classes; 1.0 when missing) |
| `<Buildings>` | Per building: health, footprint, price, upkeep, sight, optional `BuildSeconds` (v0.20); the Gun turret's `Damage`, `Range` and `AttackInterval` |
| `<Siege>` | Walls, Mines (v0.20: renamed from bombs; `MineTriggerRadius`, `MineFriendlyDamage`), Builders' build power, repair, digging, gem payout, Radar, Jammer |
| `<Combat>`, `<Burn>`, `<Artillery>`, `<Sniper>`, `<Bomber>` | v0.20: the least hit after armour (`MinHit`); fire (`Dps`, `Seconds`, rate per class); shells (`ShellSpeed`, `LeadAim`, `LeadCapTiles`, `FriendlyDamage`, `IncomingSeconds`); the Sniper's `AimSeconds`; the Bomber's last gasp, chain and leap (`LeapReach`, `LeapSeconds`, `ArmyTiles`). Per unit `FlatArmour` and `BlastResist`, per building `BuildSeconds` |
| `<Effects>` | v0.20 client presentation (not balance): most fires drawn (`MaxFires`) |
| `<Match><Map>` | Map generation: start sites, expansions, lanes, chokepoints, gems |
| `<Lobby>` | What the host may pick (map sizes, starting resources, start options, pick time) |
| `<Formation>` | v0.16 formations: slot `Spacing`, `LooseTiles` (no speed cap this near the slot), `SlotTiles` (steer to the slot this near the goal), `LostTiles` (catch up this far behind the leader) |
| `<AutoWork>` | v0.16 idle Builders: `Radius` they look for blueprints and repairs, `RepairBelow` (health share), `SliceTicks` between looks |
| `<TargetLines>`, `<MinimapCombat>`, `<PlacementMinimap>` | v0.16 client presentation (not balance): target-line hold and cap, minimap pulse cell, timing and cap, the HQ-placement ring size |
| `<Ai><Policy>` | The one policy every difficulty plays (AI overhaul): Builders, `IncomePerProducer`, the building upkeep share and bank rule, the fight model (`AttackAdvantage`, `RetreatAdvantage`, `RangeWeight`, `SplashTargets`), target worth (`HqValue`, `MinerIncomeValue`), raid size and speed, home guard, adaptation (trades, caution, enemy models), variation, the budget's `EconomyShare`. Moving one moves every difficulty. `AvoidSeconds` is shared: it is how long the attack memory avoids a region where attacks failed `GiveUpAttempts` times, and (v0.21.3 stall fix 3) how long a region whose Take region was dropped at its deadline or for want of a method scores 0, so tuning one moves the other. `EarlyTurrets` only sets the enemy model's Turtle guess (a dev readout) since v0.21.3 |
| `<Ai><Policy><Mistakes>` | v0.21.3: one entry per mistake kind (`Misjudge`, `Misread`, `Stale`, `Forget`, `Choice`, `Timing`, `Commit`, `Upkeep`, `Skip`, `Late`, `Idle`). `Rate`: the kind fires with chance `1 - e^(-Rate x Mistakes)`, so the dial `Mistakes` is how often it is wrong and `Rate` is how much each kind counts (about `Rate x Mistakes` while small). `MaxSpread` (Misjudge, Misread) is how far off at most, a share; `Seconds` (Stale, Commit, Late, Idle) how long at most. Both scale by the same chance. The rates are set so Easy (0.25) and Normal (0.1) slip about as often as before v0.21.3; no mistake kind is ever a phantom (it only bends what the AI saw) |
| `<Ai><Difficulty>` | Each level is two numbers, `<Speed>` and `<Mistakes>` (Easy 0 and 0.25, Normal 0.5 and 0.1, Hard 1 and 0), and nothing else: any finite number works for either (NaN or infinity is a config error; a negative `Mistakes` counts as 0) and `AiOverhaulTests.DifficultiesDifferOnlyInSpeedAndMistakes` and the dial sweep tests fail if a level resolves to anything else. **Speed** is resolved through `<Brain><Speed>` (below). `tools/ai-bench.sh` with `AI_BENCH_SPEED` and `AI_BENCH_MISTAKES` (any number) plays every seat at those dials; `AI_BENCH_CHAMPION=<name>` makes side B play `tools/ai-champion/<name>.xml`'s `<Ai>`. There is no ladder: no bench target says one level must beat another, and the dials aren't tuned (the tuner plays Speed 1, Mistakes 0) |
| `<Ai><Brain><Speed>` | v0.21.3: the four numbers Speed sets, `ThinkSeconds`, `ActionsPerMinute`, `ReactionSeconds` and `PlanSteps` (methods tried and plans checked per think). Each has `At0` and `At1` (its value at Speed 0 and 1) and `Min` and `Max` (hard limits), and resolves to `clamp(At0 x (At1/At0)^Speed, Min, Max)`, integers rounded: Easy 1 s, 30 a minute, 6 s and 8; Normal 0.5 s, 95, 1.7 s and 23; Hard 0.25 s, 300, 0.5 s and 64. Moving an end moves every level between and beyond. `<Brain>`'s other numbers (`BudgetBurstSeconds`, `ThreatRadius`, the memories) are the same at every level |
| `<Ai><Style>` | What a style builds and when it attacks: its first producer, army mix, producers, Miners, first attack, attack size and interval, turrets per held lane, walls, and (v0.21.3) its leaning: `<Lean><Ambitions>` (a factor per ambition, missing is 1) and `<Opening>` (factors for the first `OpeningSeconds`); v0.21.4: `<Lean><Develop>` (a factor per Develop region upgrade: `Defences`, `Producers`, `Intel`, `Restore`; missing is 1). Each AI varies these by up to `Policy.Variation` per match |
| `<Ai><Play>` | Sizes and pacing shared by every AI (placement, queues, upkeep model, gathering, staging, retreats, scouting). v0.21 second round: `StageMinShare` (the share of the group the staging timer needs to start a fight), `StragglerRadius` (army radii past which late units are let go), `RetreatLossShare` (the loss share at a bad trade that ends an attack); v0.21.3 removed `DefenceWeight` (Eliminate's own `DefenceWeight` is its use) |
| `<Ai><Reach>`, `<Ai><Warpath>` | v0.21: the reach map's relabel pace and breaches (`BreachSeconds`, `BreachStage`); threat axes' memory (`AxisHalfLifeSeconds`); a post's size (`PostRadius`, `PostSeconds`), forward bases (`MaxForwardBases`), expansion safety (`SafetyWeight`), walls (`WallCheckSeconds`, `WallGraceSeconds` to keep a line after its lane stops wanting one, `WallBuilderWaitSeconds` before a waiting line or blueprint gets High priority, a Builder and a look). Per style: `IdlePatienceSeconds` and `IdleFloor` (the attack bar falling while the army idles), `WallLanes` |
| `<Ai><Commander><Develop>`, `<Backline>` | v0.21.4. **`<Develop>`** (the Develop region objectives; each is worth ambition × its `Worth` × need × style lean × 1 / (1 + level / `LevelRef`)): `Candidates` (regions proposed per upgrade each round), `DefencesWorth`, `ProducersWorth`, `IntelWorth`, `RestoreWorth` (Restore isn't decayed by level), `LevelRef` (worth halves at this many finished buildings), `MineLevel` (a Mine's share of a building in the level), `DefencePressure`, `MaxTurrets` and `TurretsPerPlan` (turrets wanted = style `Turrets` × (1 + `DefencePressure` × enemy pressure), at most `MaxTurrets`, so many a plan), `ForwardRatio` and `MaxProducers` (producers only at most this share of home's distance from the enemy, so many a region), `MinesPerLane`, `MineAhead`, `MineSpacing`, `JammerReach`. The seven `Develop.*` method weights (`Turrets`, `Wall`, `Mines`, `Producer`, `Jammer`, `Radar`, `Rebuild`) are in `<Methods>`. **`<Backline>`**: `Units` (type and share of its range, `Artillery:0.8 Sniper:0.8`), `TrailTiles` (behind the front when no enemy is within reach), `Seconds` (most often a force's backline type is reordered) and `Slack` (tiles from its spot before a unit is reordered). Lower a share to bring them closer. |
| `<Ai><Commander>` | v0.21.3, objectives and plans: `MaxObjectives` (running at once, Defend besides), `AmbitionSeconds` (between ambition rounds), `SwitchMargin` (a newcomer must beat the weakest running objective by this share), `CommitSeconds` and `CommitMaxSeconds` (how long a running or committed objective is safe from outscoring, and how long a committed one outlives its deadline, counted from when it first committed), `DeadlineSlack` (deadline = the plan's estimate times this), `RestSeconds` (a dropped objective's rest), `PlaceRefusals` and `ProducerWaitSeconds` (a step fails after so many refusals or so long without a producer), `GoalHorizonSeconds` and `BucketSeconds` (the projection: 240 s in 10 s buckets), `OpeningScoutSeconds`, `ClaimMargin`, `ClaimLosses` (v0.21.3: a Take region's claim gives up once this many of its claimed Builders died, then its region is avoided for `AvoidSeconds`; 2, `ExpansionBuilders`: a whole claim lost), `CapabilityFirstUnits`, `ProbeStrength`, `DefendClearSeconds`. **`<Methods>`** holds one weight per method by name (`TakeRegion.Full` and the 27 others, every one once and only those; each is multiplied by the situation, as its comment says) and **`<Ambitions>`** the numbers of each ambition's value: `OpeningSeconds`; Eliminate (`Base`, `DefenceWeight`, `AllyPushBonus`, `ArmyLeadSeconds`, `KnowFreshSeconds`, and the worth of its objectives `ArmyWorth`, `KnowWorth`, `StrikeWorth`, `BreachWorth`); Survive (`Base`, `ThreatWeight`, `ForecastWeight`, `LossWeight`, `ThreatMin`, `HoldThreat`, `DefendMargin`, `DefendValue`, `RecoverSeconds`); Prosper (`Base`, `IncomeWantAt0`, `IncomeWantPerMinute`, `BankWeight`, `BankRef`, `ExpandCandidates`); Support (`AllyAttacked`, `AllyPush`). **Builders (the three numbers added in v0.21.3 task 6.2):** `BuilderHorizonSeconds` (the Builder target counts the plans' Builder work this far ahead), `BuilderWorkShare` (the share of a Builder's time that is work, the rest walking and waiting) and `RepairShare` (Builder-seconds of repair held per own building over the horizon); the target is clamped between `<Policy><Builders>` and `MaxBuilders`, and with the defaults plan work is usually under the floor of 7 until plans get heavy, so raising `BuilderWorkShare` lowers the target and lowering it raises it. Unchanged from part 3: unit control (`PullBackHealth`, `KiteMargin`, `KiteSeconds`); `ExpansionBuilders`; walls (`WallReach`, `MaxWallSpan`); `PincerSlack`; forecasts (`ForecastSeconds`, `ForecastConfidence`, `ForecastTrust`); the attack memory (`FailedRaise`, `GiveUpAttempts`); allies (`JoinStrength`, `JoinSeconds`). `MaxGoals`, `MaxForces`, `BuilderUse`, `EscortRadius` and `PincerShare` are gone (the parser refuses them) |
| `<Ai><Planner>`, `<Ai><Layout>`, `<Ai><Defence>` | v0.21 part 2: the decision log (`LogSize`), the blueprint rule (`UnreachableTries`) and the opening's length (`OpenSeconds`); base layouts (`CorridorWidth`, `DefenceReach`, `PlotFailLimit`, `LayoutSeconds`, `LayoutTilesPerThink`); alarms and expansion turrets (`AlarmRadius`, `AlarmQuietSeconds`, `ResponseAdvantage`, `MainResponseShare`, `ExpansionTurretAfter`). v0.21.3 removed the timeline, the goal triggers and `<BaseWeights>` (`HoldRatio`, `RecoverLoss`, `TechIncome`, `TimelineLength`, `ProjectSeconds`, `StartWithinSeconds`, `BuilderWaitSeconds`; the parser refuses them: the commander plans this). Per style: `FirstProducer` |
| `<Ai><Counters>`, `<Concede>`, `<Diplomacy>`, `<Brain>` | What the AI builds against what it has seen; when it surrenders; peace and gifts; its memory |

The comments in the file say what each value means, and [architecture.md](architecture.md) (AI managers) says how the AI uses them. Two things are code, not config: which building makes which unit (`SpawnerRules.Produces`) and the rules themselves (splash falling from 100% to 50% at the edge, for example).

`Config.ConfigParser` reads the file strictly, with a range for every number. An invalid file refuses to host. In the bench, every match then ends as an error "GameConfig.xml is invalid", the brief prints that message, and the match's log (kept in the results directory) names the value. The tuner stops at the first run whose matches all fail.

## The loop

1. **Look.** Run `node tools/balance-sheet.js` and read its Flags. To try a change, edit a copy and pass it: `node tools/balance-sheet.js my.xml`. Whatever the sheet flags is a lead, not a verdict (see [the model](#the-balance-sheet)).
2. **Measure.** Play a small slice with the change: `AI_BENCH_CONFIG=my.xml AI_BENCH_SIZES=512 AI_BENCH_PAIRINGS=Hard-Normal AI_BENCH_STYLES=Balanced tools/ai-bench.sh --brief 12`. Compare it with the same slice of the unchanged config (same seeds, so the same maps).
3. **Tune.** When the right value isn't obvious, list a few and let `tools/ai-tune.js` play them against the champion overnight (Speed 1, Mistakes 0, the top AI; the difficulty dials aren't tuned). Then `node tools/ai-tune.js apply <dir>` writes the winner into `GameConfig.xml`, or `promote` saves it as the new champion (the owner's decision).
4. **Confirm.** Run the full bench: `tools/ai-bench.sh 12` (all sizes, pairings and styles; it rewrites [perf/v0.14/ai-bench.md](perf/v0.14/ai-bench.md)). The v0.14 exit criteria are every match finishing and a mirror bench that stays healthy (few capped matches, expansions and walls built); since v0.21.3 there is no target between levels. Tuning one slice can break another, so this run is the one that counts.
5. **Play.** The bench says who wins, not whether it is fun or fair to a human. Play the AI in a Private lobby (Single-player), or run a playtest ([playtesting.md](playtesting.md)).
6. **Land.**
   - Run `tools/unity-test.sh EditMode` and `PlayMode`. Most tests read the config, but a few pin a number (`RejoinTests` pins `ReconnectSeconds` 60), and the AI tests play on it (`AiSandbox`).
   - If the change makes the AI do more work per think (`ThinkSeconds`, `PlacementTriesPerThink`, `ActionsPerMinute`), run the perf gate's AI form (`WAR_PERF_AI=Hard tools/perf-run.sh 3`, `perf.part.ai` ≤ 8 ms p95). If it changes unit counts, ranges or sight in big fights, run the full gate.
   - Update [gameplay.md](gameplay.md): its unit, building and economy tables and its AI section repeat the config's numbers. Update [known-issues.md](known-issues.md) when an issue is fixed or found.
   - Put the tune's `summary.md` table (or the brief before and after) in the commit message, so the reason for a number stays with it.

## Reading results

**Small samples lie.** A win rate from a few games has a wide 95% interval (the brief prints it as `95% lo–hi`):

| Wins / games | Win rate | 95% interval |
| --- | --- | --- |
| 4 / 6 | 67% | 30–90% |
| 8 / 10 | 80% | 49–94% |
| 16 / 20 | 80% | 58–92% |
| 32 / 40 | 80% | 65–90% |
| 36 / 40 | 90% | 77–96% |
| 72 / 80 | 90% | 81–95% |

The six games per cell of the default bench can't tell 50% from 80%. Two results whose intervals overlap a lot are not different yet. To claim "at least 80%", you need the interval's lower end near 80%, which takes about 40 games at 90%.

**Change one thing at a time.**
- For a difficulty question, give both seats the same style (`AI_BENCH_STYLES=Balanced`), so only the difficulty differs.
- For a style question, use a mirror pairing (`Normal-Normal`), so only the style differs.
- The current report shows why this matters: the style matchup decides more games than the difficulty (Hard as a Rusher beat Normal 6 of 7 times; Hard as a Turtle won 0 of 4).

**Same seeds, same maps.** The bench draws each seat's style from the seed and alternates the seat order, so two runs with the same `AI_BENCH_SEED0` and seed count play the same maps and pairings. Check once whether a seed also replays to the same winner:

```bash
for d in a b; do AI_BENCH_DIR=PerfResults/det-$d AI_BENCH_SIZES=256 AI_BENCH_PAIRINGS=Hard-Normal tools/ai-bench.sh --brief 4; done
node -e 'const f=require("fs"),p=require("path"),[a,b]=process.argv.slice(1);for(const n of f.readdirSync(a).filter(x=>x.endsWith(".json"))){const r=(d)=>JSON.parse(f.readFileSync(p.join(d,n))),x=r(a),y=r(b);console.log(n,Math.round(x.matchSeconds),Math.round(y.matchSeconds),x.seats.map(s=>s.won)+""===y.seats.map(s=>s.won)+""?"same":"DIFFERENT")}' PerfResults/det-a PerfResults/det-b
```

If every match is "same", a before-and-after comparison on the same seeds is a paired test: a difference in even a few games means something. If not, the timing of the fast-forwarded run is part of the result, and only more games help.

**Look past the win rate.** The brief also gives:
- the median match length (pacing);
- unfinished matches (caps at `AI_BENCH_CAP` minutes are failures, usually an army stuck at a turret line or a base never found);
- the stronger side's wins by its style;
- per difficulty, the economy at minute 10 (bank, income, upkeep, army) and the mean highest balance;
- for each capped match, both seats' state at the end (army, buildings, enemy bases known, army mode) and the army's last log line, so a cap can be told apart as "never found the base" (knows 0), "stuck or held off" (an Attack that goes nowhere) or "never attacked" (Gather);
- which config it played, and the values that differ from the repo's.

A rising balance with flat win rates points at spending (producers, queues, `IncomePerProducer`, `BankHigh`), not fighting. Bench results from after the AI overhaul also give, per difficulty, what it killed over what it lost, its final caution and raids per seat; each seat's `trades` in its result file says why.

## Recipes

**Beating the champion.** [tools/ai-tune.example.json](../tools/ai-tune.example.json) is a starting spec: the candidate plays the saved champion `v0213-0` on 512, Hard-Hard at Speed 1 and Mistakes 0, and tries `Play.RetreatLossShare` and `Play.StageMinShare`. Tuning tunes the top AI: there is no per-difficulty tuning, and a `Difficulty.*` knob is refused under the champion objective. A difficulty is only the two dials (`Speed`, `Mistakes`), so to see a level play, set `AI_BENCH_SPEED` / `AI_BENCH_MISTAKES` (below), don't tune it.

**One style too weak or too strong.** Use `"pairings": "Normal-Normal"`, all four styles, and `"objective": { "kind": "style", "style": "Turtle" }` (or `"*"` for whichever style is furthest from 50%). The knobs are `Style.<name>.*`: `FirstAttackSeconds`, `AttackArmySize`, `AttackRatioScale`, `AttackIntervalSeconds`, `Miners`, `MinersPerExpansion`, `Turrets`, `Walls`, `WallLanes`, `IdlePatienceSeconds`, `IdleFloor`, `FirstProducer`, `ArmyMix`, `Producers` (strings work too, e.g. `"Style.Turtle.ArmyMix": ["Tank:4 Heavy:3 Artillery:2", "Tank:6 Heavy:2 Artillery:1"]`). Turtles lose the most games and cause the most caps (see [known-issues.md](known-issues.md)).

**A unit's numbers.**
1. Start in the balance sheet with a copy of the config. It shows at once what the change does to every equal-cost fight and to the turret checks.
2. Then play the copy in the bench (`AI_BENCH_CONFIG`) to check that matches still finish.

The AI builds units by its style's `ArmyMix` and its `<Counters>`, so the bench sees a unit only as far as the AIs build it. A tune spec can take `Unit.*` and `DamageTable.*` knobs, but its objectives measure the AI, not whether a unit is worth its price: use them as a check, not as the judge.

**Pacing and economy.** Starting resources, income (`Resources.MiningRate`, `Resources.PassiveGenerationRate`, and since v0.17 `Resources.RichGemMultiplier` with the map's `CentralRichGemTiles`: how much the middle is worth), prices and upkeep set how long a match runs and how big armies get. Watch the brief's median length and highest balance, and the sheet's "per Miner" column (how many of a unit one Miner's income carries).

## The balance sheet

`node tools/balance-sheet.js [config] [--budget 3000] [--packing 0.2] [--horizon 300] [--out <file>]` works out a one-page sheet from the config alone, with no Unity or build:

- **Units:** for each unit:
  - the producer (from a copy of `SpawnerRules.Produces` in the script: keep the two in step), armour and health;
  - damage per second against light units, heavy units, buildings and walls (the damage table applied);
  - range and minimum range, speed, price, upkeep, cost over `--horizon` seconds;
  - how many one Miner's income carries, and build time;
  - seconds for `--budget` of it to destroy an HQ, and seconds one unit takes per wall segment.
- **Economy:** income, producer and defence prices and upkeep in Miners, and the most a producer can spend (cost ÷ build time).
- **Equal-cost fights:** every pair of army units, `--budget` resources a side. `+62` means the row wins with 62% of its health left, `-40` that the column wins with 40% left.
- **Against a Gun turret:** the fewest units that kill one, and what they lose.
- **Suicide bomber:** what one blast reaches in a Tank clump.
- **Flags:** the list to read first. It flags:
  - a unit that wins or loses every fight;
  - a fight that splash decides (it comes out differently with `--packing 0`);
  - a unit that is no worse than another in every number;
  - a unit that out-ranges the turret, or that the turret holds off at 3× its cost;
  - an AI `IncomePerProducer` above what a Barracks or Heavy factory can spend.

The fights are a model, not the game:
- open ground, with the shorter-ranged side walking in under fire;
- every unit then fires per shot at the enemy's front unit, and the excess of a killing shot is wasted;
- no fire inside `MinRange`;
- splash hits the units behind the target, 100% falling to 50% at the edge, as many as `--packing` puts in the radius (the share of the ground an army's bodies cover).

There is no formation depth, kiting, retreat or focus fire, so fights between armies of one unit type undervalue support units such as Snipers and Artillery. Use it to find what to look at, then confirm in the bench.

## The brief bench

`tools/ai-bench.sh --brief [seeds] [jobs] [player]` is the bench ([debugging.md](debugging.md#the-ai-bench-v014)) with an eight-line summary instead of the full report:
- per pairing, the stronger side's win rate with its interval (per map size when there are several) and the unfinished matches;
- the stronger side's wins by its style, and mirror wins by style;
- per difficulty, the economy at minute 10, the mean highest balance and unpaid seconds;
- the error messages, if any matches errored;
- for each capped match, both seats' state at the end and the army's last log line;
- which config it played (the build's own, or an `AI_BENCH_CONFIG` copy and the values that differ from the repo's).

Its exit code is the full report's (0 when the exit criteria are met, 2 when not). The full report goes to `report.md` in the results directory, so a quick run never overwrites [perf/v0.14/ai-bench.md](perf/v0.14/ai-bench.md) (set `AI_BENCH_OUT` to choose). `tools/ai-bench.sh brief <dir>...` prints the brief of finished runs, merged.

## The tuner

`node tools/ai-tune.js <spec.json> [--out <dir>] [--dry-run]` tunes config values unattended:
- **Candidates:** each is a copy of the base config with the spec's knobs set. `tools/lib/config-xml.js` changes only those values and keeps the comments and layout.
- **Scoring:** each candidate plays a brief bench run with `AI_BENCH_CONFIG` (no rebuild) and gets a score. With the champion objective the run sets `AI_BENCH_SPEED=1`, `AI_BENCH_MISTAKES=0` and `AI_BENCH_CHAMPION=<name>` (side B plays `tools/ai-champion/<name>.xml`'s `<Ai>`; the candidate is side A), pairing Hard-Hard. The score is the candidate's win rate minus `failurePenalty` times the unfinished share, a tie broken by the finished share.
- **Search:** each pass tries every listed value of one knob, with the other knobs at their best values so far. It stops early when a pass changes nothing.
- **Confirm stage:** it replays the best few candidates and the base config on fresh seeds, because the best of many noisy screens is usually lucky.
- **Guards (champion objective):** a win rate isn't enough. Each confirmed candidate then plays a **mirror** bench (no champion, both seats its own config, Speed 1, Mistakes 0, the confirm seeds), compared with the champion's own mirror on the same seeds (played once, cached in the tune dir). A candidate is rejected when it is worse beyond noise on: the capped share (its Wilson 95% interval and the champion's don't overlap and its is entirely above), expansions built of started and walls finished of wanted (the intervals don't overlap and its is entirely below), or the think time p95 (above the champion's × 1.1; per seat the sum of its managers' mean ms a think, the brain's view/reach/state entry included). Pooled seat-level counts aren't independent, so the intervals are optimistic. Guards fail closed: no data means "unmeasured" and a rejection, and an empty champion mirror aborts the tune. Results are cached by a fingerprint of the champion file, seeds, bench shape, base config and candidate values, so a changed champion or spec re-plays instead of reusing old runs. `summary.md` has the guard table, and its "Best accepted" line skips rejected candidates.
- **Promotion:** `node tools/ai-tune.js promote <dir> <id> <name>` applies that run's values to a temp copy of the config and runs `node tools/ai-champion.js save <name>` (only the `<Ai>` block is saved). Promotion is the owner's decision: the tuner prints a reminder, and nothing is committed.
- **Old champions:** a champion is a saved `<Ai>` block, and `merge` swaps it in whole, so it must parse with today's config rules. The v0.21.3 final review removed the AI numbers nothing read any more (the style's `Expansions`, `ExpandTiming`, `HomeTurrets`, `DefenceStart`, `Jammers`, `Mines`, `Radar`, `PostShare` and `MaxWallLayers`, and 22 in `<Policy>`, `<Play>`, `<Commander>`, `<Reach>` and `<Warpath>`; the list is `ConfigParser`'s `Unread(...)` calls). A champion saved before that fails to load with "`<Name>` was removed in v0.21.3 (nothing read it): delete it." Delete those elements from the champion file: they had no effect, so it plays the same (`v0213-0` was stripped this way). `ConfigParserTests.TheTuneSpecsChampionsLoad` checks that every champion a `tools/ai-tune*.json` names still loads. `part3.xml` is older still (it has `<Hands>` and the timeline) and doesn't load. **v0.21.4:** `<Play><BacklineDistance>` is gone too (the backline is `<Commander><Backline>` now), and a config that still has it is refused.

It prints where it plays, one line per run as each finishes (on a terminal, a line below counts the current run's finished matches) and a short ranked table. Under `PerfResults/ai-tune-<date-time>` (or `--out`) it writes:
- `<id>.xml`, the candidate config;
- `<id>/`, its bench results and full report;
- `tune.jsonl`, one line per run;
- `summary.md`.

Other ways to run it:
- Re-run with the same `--out` to skip the runs already played, so an interrupted tune resumes.
- `--dry-run` checks every knob path and the objective against the pairings and styles, and prints how many matches it will play at most, without playing.
- `node tools/ai-tune.js apply <dir> [id]` writes the best confirmed candidate's values (or run `id`'s) into the base config.
- `node tools/ai-tune.js promote <dir> <id> <name>` saves a candidate as the champion `<name>` (see Promotion above).
- `AI_BENCH_SPEED` and `AI_BENCH_MISTAKES` (for `tools/ai-bench.sh` by hand) play every seat at those dial values; `AI_BENCH_CHAMPION=<name>` makes side B play a saved champion.

The spec is JSON; the header of `tools/ai-tune.js` lists every field and default.

- `knobs`: `{ "<path>": [values] }`. A path is dot-separated element names and key attribute values, and must name exactly one value (an error lists the matches otherwise). The base value is always tried too. Examples:
  - `Policy.AttackAdvantage`, `Play.RetreatLossShare`, `Style.Turtle.FirstAttackSeconds`, `Play.StageShare`;
  - `Unit.Tank.Damage`, `Building.GunTurret.Range`;
  - `DamageTable.Tank.Wall` (the `<Entry attacker="Tank" target="Wall">`), `Counter.Heavy`.
- `bench`: the screen runs' `sizes`, `pairings`, `styles`, `seeds`, `jobs`, `cap`, `scale` and `seed0` (the `AI_BENCH_*` variables), plus `step` and `maxSeeds` for sequential stopping. Defaults: `512`, `Hard-Hard` (forced under the champion objective), the four styles, 8, 4, 40, 32, 101, 8, 32.
- **Paired and sequential:** a candidate and the best so far always play the same seeds. With the `stronger` objective, when their 95% intervals overlap after `seeds` games each, both play `step` more seeds (the same ones), until the intervals separate or `maxSeeds` is reached; set `maxSeeds` equal to `seeds` to turn it off. Clear losers cost one run; close calls get the games to tell them apart (with 8 games a cell, runs differ by ±30 points).
- `objective`:
  - `{ "kind": "champion", "champion": "v0213-0" }` (default) scores the candidate's win rate against the saved champion (see Scoring and Guards above); `Difficulty.*` knobs are refused.
  - `{ "kind": "stronger" }` scores the stronger side's win rate over the non-mirror pairings.
  - `{ "kind": "style", "style": "Turtle", "target": 0.5 }` scores how close a style's win rate against other styles, in the mirror pairings (same difficulty), gets to `target`. With `"style": "*"` it scores the worst style.
  - Both subtract `failurePenalty` (default 0.5) times the share of matches that didn't finish.
- `passes` (default 2), `minGain` (how much a score must beat the best to replace it, default 0) and `confirm` (`top`, `seeds`, `seed0`: default 3, 32, 1001; `top` 0 skips the confirm stage; the base config is confirmed on the same seeds, so the comparison is paired). Screen runs tied with the last pick are confirmed too (up to twice `top`), and the summary says when the top of the screen tied: a screen that saturates (several candidates at 100%) can't rank them, so use more seeds or a harder slice next time.

**Cost:** a run's matches are seeds × sizes × pairings, so a screen run is cheap at 8 seeds, one size and one pairing. `--dry-run` prints the most matches a spec can play, and the planned runs with their champion environment, and each result line ends with that run's wall time.

## Tuning with Claude

Claude can't run the game in a cloud session, so give it summaries, not raw output: the brief, or a tune's `summary.md`. Never paste match logs or the full report unless it asks for a specific part. It can run the balance sheet and `--dry-run` itself, write a spec, and read `tune.jsonl` if you commit or paste it. `CLAUDE.md` tells it the same.

## v0.17 Heartland numbers

| Number | Where | Default | What it does |
| --- | --- | --- | --- |
| `RichGemMultiplier` | `<Resources>` | 15 | A Miner facing a rich gem earns `MiningRate` × this (375/s). |
| `RichGemPayout` | `<Siege>` | 375 | Digging a rich gem pays this once (the tile is gone). |
| `CentralRichGemTiles` | `<Match><Map>` | 16 24 32 64 | Rich gem tiles per chosen central area, per `LayoutSizes` row. |
| `RichMinStartDistance` | `<Match><Map>` | 0.15 | No rich field within this lane distance (share of map size) of a start site. |
| `ExpansionDistanceScale` | `<Ai><Play>` | 120 | Tiles from home that halve an expansion candidate's score (its gem worth); lower makes the AI stay nearer home, higher sends it to the rich middle sooner. |


## v0.21 Warpath numbers

Starting values from the spec's §11, not tuned yet. What to watch in the brief's v0.21 lines: idle army minutes and give-ups per seat (both should fall against the baseline in [perf/v0.21](perf/v0.21/README.md)), and posts, forward bases and breaches per seat (they should be above 0 for Normal and Hard). The idle bar is the strongest lever on how often an AI attacks: a lower `IdleFloor` or a shorter `IdlePatienceSeconds` attacks sooner into worse odds. (`BreachCostScale`, which set how much it preferred an open target to a walled one, was removed in v0.21.3: nothing read it.)

## v0.21.3 tune: what it taught

The first champion tune (`PerfResults/ai-tune-v0213`, 2026-11-28; results in the v0.21.3 [spec](superpowers/specs/2026-11-25-v0.21.3-goal-commander-design.md)'s §14) found nothing that beats `v0213-0`. Three lessons for the next one:

- **A champion objective is weak when most matches cap.** The score counts wins, and a capped match is no win for either side. With 60 to 65% of the confirm's matches capped, c071's lead of 15 wins to 2 came from 17 finished matches of 48, 11 of them on 256 maps. Read the finished count next to the win rate, and fix what caps the matches (in v0.21.3 the big-map stalemate, [known-issues.md](known-issues.md)) before tuning the win rate.
- **Confirm a lead on fresh seeds.** The confirm stage replays on new seeds, but a lead from a few finished matches still needs its own bench. On 90 fresh seeds c071 won 11 of 27 finished (41%). In the same confirm the base config, which has the champion's own values, won 11 to 8 against it: that is how big the noise is.
- **Keep `AttackAdvantage` × `AttackRatioScale` × `IdleFloor` at or under 1 for a style that should attack at parity.** That product is the lowest bar a push waits for (`Caution` 1). Over 1, the style never attacks an army it believes equal, nor one it hasn't seen (counted as its equal), however long it idles. The tune's `AttackAdvantage` 1.6 put Balanced at 1.6 × 0.75 = 1.2 (its limit is 1 / 0.75 = 1.33), and the guards (caps, expansions, walls, think time) didn't catch it; two EditMode tests did. At 1.3, Rusher (0.62) and Balanced (0.975) push at parity and Expander (1.25) and Turtle (1.76) don't. Work the products out before putting any of the three in a spec.

## v0.20 Onslaught numbers

The spec's §11 starting values are in. `balance-sheet.js` (and `manual-mock.js` and `ManualRules`, which share its fight) now work a shot out with flat armour and `Combat/MinHit`, a Flamethrower's fire between shots, a Sniper's aim added to its reload, and a shell as a blast less the target's resistance times `Ai/Policy/ShellHitShare` (0.7). Against the v0.19 sheet its new flags are all "splash decides it" (the wider flame and the 3.5-tile shell, by design); "one Heavy kills a Gun turret without a loss" was already there (the turret's 0.5 against heavy units is cut to the least hit by armour, spec D18). `ai-bench` hasn't been run on these numbers yet.
