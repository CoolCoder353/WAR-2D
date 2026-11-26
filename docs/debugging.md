# Debugging and developer tools (v0.10)

For Claude and the owner. Everything here is dev-only: nothing is compiled out, but it is gated at run time, and a release build never opens the API.

## Turning the control API on

- **Editor:** it listens on `127.0.0.1:7790` whenever play mode runs.
- **Development build:** `WAR-2D > Build > Linux (Dev)` (to `Builds/Dev/`), then start it with `-debugApi [port]`.
- It binds loopback only. Each process writes `<persistentDataPath>/debugapi/<port>.json` (`port`, `pid`, `token`, `role`); every request carries that token. The file is deleted on exit.
- Commands run on the main thread inside a `DevApi.Scope()`, so the dev APIs (free units/buildings, bots) work during a command and at no other time.

## The CLI

```bash
tools/war2d list                       # running instances
tools/war2d help                       # every command and its role
tools/war2d --port 7790 units owner=1  # one-shot; key=value, values are JSON when they parse
tools/war2d shell                      # interactive
tools/war2d launch --clients 1         # host + joiner from Builds/Dev, ports 7790, 7791
tools/war2d --json state               # raw reply
```

## Commands

| Group | Commands |
| --- | --- |
| Session | `ping`, `info`, `host`, `join route=…`, `leave`, `start [size seed mode options pick team]` (`pick=-1` is Unlimited; `team=0` puts every player on one team, Teams mode only), `quit` |
| Read | `state`, `players`, `units` (`count` is every match; `truncated` says the list stopped at `limit`, 200 by default), `unit id=…`, `buildings` (a server answers for the whole match, with `queued` placements waiting for the next tick; a client with what it knows), `tiles box=[x0,y0,x1,y1]`, `fog owner box`, `orders`, `perf`, `log`, `loglevel` |
| Scenario | `ai difficulty [style] [team] [colour]` (a lobby AI seat), `aistate [owner]` (each AI's style, plans, counts, actions and unpaid seconds; v0.21 part 2: `cancels` by reason, `unstarted` blueprints and how long each has waited, `waitFirstMean`/`waitFirstMax` seconds from placement to first progress, `ambitions` (the four values), `objectives` (each running objective: kind, state, method, value, step and deadline) and, from the commander (v0.21.3), `objectivesStarted`/`objectivesDone`/`objectivesDropped` with `objectiveEnds` (by reason), `objectiveStarts` and `objectivesDroppedByKind`, `objectiveRepairs`, `objectiveSwitches`, `latenessMean`/`latenessP90` (step finish against its estimate, seconds), `fitFailures` (plans the projection couldn't fit), `mistakes` by kind and `mistakesTotal`, and the resolved dials (`speed`, `mistakesDial`, `thinkSeconds`, `actionsPerMinute`, `reactionSeconds`, `planSteps` and `planStepsSpent` last think), `builderTarget`/`minerTarget`, `layouts`, `part3` (Builders against their target, expansions started/built/dropped and start-to-package seconds, walls wanted/finished/missing/removed, forces formed, forecasts made/hit and lead, unit-control actions, model picks, repeat failures, ally help and joined pushes), `expansionsTurreted`/`expansionsHeld`, `claimToTurret`, `alarmsOpened`/`alarmsOpen` and `alarmResponse`/`alarmArrival` (mean seconds), and `managerMs`/`builderPartsMs`: each manager's and each Builder step's mean milliseconds per think, for the perf gate's AI part), `ailog owner [since] [kind] [limit]` (that AI's decision log, oldest first: Place, Cancel with its reason, Order, Dropped proposals, and from part 3 Goal (start, step, done, drop with why), Force, Forecast, Lesson and Ally, and from v0.21.3 Repair, Method, Drop and Mistake; reading it turns its log on, so it holds what happened since), `timescale [n]` (run the match n times faster, 0.1–32; the tick catches up several ticks per frame; dev only), `bots n` (Scripted AI seats, owner ids from `AiOwnerIds`), `spawn owner type tile count`, `build owner type tile` (an HQ placed this way doesn't count as the owner's pick: use `pick=15` and let the timer place yours), `produce owner ids type [count]` (set producers' type and queue units, as their owner), `digarea owner ids from to [queue]` (a Dig drag), `resources`, `order`, `diplomacy`, `kill ids`, `pause`, `resume`, `step`, `wait` |
| View | `camera [x y] [zoom]` (no arguments reads it; works in a replay), `select`, `screenshot`, `ui`, `uiclick`, `overlay layer on` |
| Input | `mouse`, `scroll`, `key`, `text`, `inputstate` (what the Input System sees: pointer, buttons, focus, pointer-over-UI and the UI hits; check here when a click seems ignored) |
| Replays | `record`, `replays`, `replay do=open/seek/speed/play/pause/stop/status` |

Server-role commands refuse on a client. A client answers `units`/`buildings` only from what it was sent, which is how you check for leaks across two processes.

## Seeing and driving the game (screenshots, mouse, keyboard)

Input is injected through the Input System, so hotkeys, box-select, orders, the minimap and UI Toolkit panels react as for a person, even when the window is unfocused. **Screen coordinates are pixels from the top left, the same as a screenshot image**, so what you read off a picture goes straight into `mouse`.

```bash
tools/war2d shot /tmp/a.png            # whole screen, world and UI (path is printed); then look at the PNG
tools/war2d shot box=[0,0,480,270] scale=0.5
tools/war2d shot box=[300,40,620,90] scale=3   # enlarged by whole pixels, to read small text
tools/war2d ui Start                   # visible UI elements matching "Start": name, text, rect, centre
tools/war2d ui compact=true            # one 'name "text" x,y' line each
tools/war2d ui all=true                # every named element too, and what is scrolled out of view
tools/war2d click 960 540              # left click at a screen pixel ("click 960 540 right" for the right button)
tools/war2d tile 60 60 right           # right-click the centre of a map tile (needs a match camera)
tools/war2d drag 400 300 700 500       # box-select
tools/war2d key ctrl+a                 # tap keys: F1, Escape, Digit1/1, leftShift/shift ...
tools/war2d key shift action=down      # hold, then action=up
tools/war2d type "hello"               # characters into the focused text field
tools/war2d scroll dy=1                # zoom in one notch (optionally x= y=)
tools/war2d mouse x=10 y=10 space=world action=move
```

`screenshot` captures at the end of the frame, so UI Toolkit panels are in the picture; `box` crops and `scale` (0.1–8) resizes it, and the reply gives the saved size and the screen size. `ui` lists what is on screen with `center` coordinates to click, open dropdown menus included (doc `popup`), and `covered` marks an element with something else on top; `uiclick name=…` presses a button by name instead. `mouse` replies in the pixels you sent. A screenshot needs a graphical player (not `-nographics`), and doesn't show the hardware cursor. Under `-batchmode` no frame reaches its end, so `screenshot` draws the cameras on request: the picture has no UI Toolkit panels. In the editor keep the Game view's size even: at an odd size the Pixel Perfect package prints a warning across the top bar.

**Playing a match as an agent.** The match doesn't wait for you, so `pause`, read and act, then `step ticks=N`, and repeat. Input commands work while paused; orders and placements apply on the next tick (`buildings` shows those as `queued`). Move the pointer into the view first (`mouse x=… y=… action=move`): with Edge scrolling on and the window focused, an injected pointer still at (0,0) scrolls the camera to the map's corner.

## Overlays

`overlay layer=Fog on=true owner=1`, or hotkeys: Flow F1, Routes F2, Targets F3, Fog F4, Sectors F5, Hash F6, Footprints F7, Interest F8, Terrain F9, AI F10. **AI (F10, host only; v0.21 part 2):** one AI seat's plans on the map (Shift+F10 the next seat, `owner=…` picks one): its blueprints coloured by state (grey waiting for money, yellow no Builder yet, white Builder on its way, green being built, red crossed out cancelled in the last 20 s), threat lanes (orange, longer for higher scores), its HQ, gathering point (blue), attack target and route (red), breach tiles, posts (purple), raids (orange) and expansions (teal), plus a side panel with its state, cancels by reason and its last 30 decisions. v0.21.3 adds the commander: each running objective is a white ring at its place labelled `Kind · method · value`, planned Place steps not yet placed are cyan outlines (a Miner step, whose site isn't chosen, is a cyan ring "Miner (region)" near the region, and a wall step a grey ring "wall (centre)"), a yellow line runs from each force to the place of its running step, and enemy buildings it believes only through a Stale mistake are magenta hollow outlines (none are drawn for true ghosts); the panel gains the commander's section (ambitions, objectives with method, deadline and steps, "(estimated)" when unreserved) and a Mistakes section (counts by kind this minute and in all (the dice's own counters), and "believes N things that aren't so"). Part 3 adds goals (white rings at their place), its forces (green, with a line to each force's target), attack forecasts (orange, with a countdown), regions its allies claim (teal) and its wall lines (grey tiles built, red tiles missing), and panel sections for Goals, Builders and walls, Expansions, Production, Forecasts, Allies, Forces and the Attack memory. Showing an AI turns its decision log on; nothing is logged or captured for an AI nobody shows. Layers that read server data (all but Routes and, on a client, Fog) draw only in the host process. With every layer off nothing is captured or drawn. Interest (`owner=…`) reads the replication service's real per-client sets, snapshot pacing included, so it shows what that owner's client was actually sent; it draws nothing when no client is replicated for the owner.

## Logs

`WarLog` has categories (Sim, Net, Replication, Steam, Lobby, Match, UI, Audio, Art, Replay, Dev, Unity) and levels. Unity's own log is captured into `Unity`. A per-session file goes to `<persistentDataPath>/logs/` (10 kept). Read it live with `war2d log max=50 category=Net level=Warn`.

## Replays

The host records every match from a fog-free virtual spectator (`MatchRecorder`) into `<persistentDataPath>/Replays/*.war2drec` (GZip: header JSON, then tick-stamped records). Only the host saves a replay; joined players get none (the old host-to-player transfer was removed on 2026-10-27, since its 16 KiB chunks exceeded Mirror's Direct batch limit). The host keeps the newest `<KeepCount>` recordings. The recorder stops replicating once its file is finished. Nothing is sent before *GameOver*. `ReplayPlayer` plays a file offline with speed and seeking (`war2d replay do=open path=…`). Config: `<Replays>` in `GameConfig.xml`.

Players watch them from the main menu's **Replays** screen (Watch, Delete, and a viewer with play/pause, speed, a seek bar and the players' numbers); see `docs/ux/v0.10-figma.md`. Hosted PlayMode tests switch recording off (`PlayModeMatch.Configure`) so they don't fill the real folder.

## Example: watch two AIs play

```bash
tools/war2d host
tools/war2d ai difficulty=Normal style=Balanced
tools/war2d ai difficulty=Easy style=Rusher
tools/war2d start size=256 seed=21 pick=15   # the host's HQ is placed at random when the pick time ends
tools/war2d wait state=Playing && tools/war2d timescale n=8
tools/war2d aistate                           # repeat; GameOver when one side is left
```

## The AI bench (v0.14)

`tools/ai-bench.sh [seeds=6] [jobs=4] [player=Builds/Linux/WAR-2D.x86_64]` plays AI-vs-AI 1v1 matches and writes [perf/v0.14/ai-bench.md](perf/v0.14/ai-bench.md): per pairing (Hard-Normal, Normal-Easy and the mirrors) and map size (256, 512, 1024), the stronger side's win rate, draws, matches still running at the time cap (40 match minutes: a failure), errors and lengths, then results by style, how each difficulty played (first attack, attacks, retreats, peak army, highest balance, unpaid seconds, concessions), the failures and the upsets. Each match is its own headless player (`-batchmode -nographics -perf -noSteam -aiBench <result.json>`, `Dev/AiBench.cs`): it hosts, adds the two AIs, starts a Free-for-all with the host sitting out (it places no HQ, so the win/loss rules drop it), fast-forwards (`AI_BENCH_SCALE`, 32) and writes the result with a minute-by-minute timeline per AI (balance, estimated income and upkeep, army, buildings, Miners, producers, turrets, army mode). `jobs` run at once, each on its own KCP port (`-port n`, dev only; the WebSocket listener moves to n + 1000). Styles are drawn per seat from a seeded generator, the same pair for a seed in every pairing; the seat order alternates by seed. Environment: `AI_BENCH_SIZES`, `AI_BENCH_PAIRINGS`, `AI_BENCH_STYLES`, `AI_BENCH_CAP`, `AI_BENCH_SCALE`, `AI_BENCH_SEED0`, `AI_BENCH_OUT` (`-` prints only), `AI_BENCH_DIR` (the results directory, default `PerfResults/ai-bench-<date-time>`), `AI_BENCH_SPEED` and `AI_BENCH_MISTAKES` (any number: every seat plays those dials instead of its difficulty's), `AI_BENCH_CHAMPION` (side B plays a saved champion from `tools/ai-champion/`) and `AI_BENCH_CONFIG` (a `GameConfig.xml to play instead of the built one, through the dev-only `-configFile <path>`: tuning `<Ai>` or any balance number without a rebuild). `tools/ai-bench.sh report <dir>...` rewrites the report from finished runs (`PerfResults/ai-bench-*`). Logs are kept only for failed matches.

**Brief mode and tuning.** `tools/ai-bench.sh --brief` prints an eight-line summary instead of a line per match and the full report, and writes the full report into the results directory; `tools/ai-bench.sh brief <dir>...` summarises finished runs. `tools/ai-tune.js` tunes config values against it unattended, and `tools/balance-sheet.js` works out unit numbers and equal-cost fights from the config alone. How to use them, and how to read the results: [tuning.md](tuning.md).

## Perf runs (v0.14 additions)

`WAR_PERF_AI=Hard tools/perf-run.sh 3` runs the gate's AI form (seven lobby AIs on the 1024 map, the host sitting out, `perf.part.ai` ≤ 8 ms p95; `WAR_PERF_AI_WARMUP` minutes of fast-forwarded play first, default 12). `WAR_PERF_HOST_ARGS="…"` adds host arguments for experiments, e.g. `-configFile <path>` to try a config without a rebuild. Results: [perf/v0.14](perf/v0.14/README.md).

## Example: reproduce a pathing bug

```bash
tools/war2d host && tools/war2d start size=256 seed=5
tools/war2d wait state=PlacingHQ
tools/war2d build owner=<id> type=Base tile=[x,y]
tools/war2d spawn owner=<id> type=Tank tile=[60,60] count=20
tools/war2d order owner=<id> box=[55,55,65,65] kind=Move goal=[120,120]
tools/war2d overlay layer=Flow on=true
tools/war2d screenshot
```
