#!/usr/bin/env bash
# Runs the performance gate (spec §4.1) against an existing Linux player build.
# Usage: tools/perf-run.sh [runs=3] [player=Builds/Linux/WAR-2D.x86_64] [clients=7]
# Build first (non-development, Linux profile) and close the editor. Uses the `performance` CPU
# governor when cpupower is available. Each run starts the host plus `clients` headless players that
# join over KCP on loopback and measure the raw UDP bytes they receive (v0.5); with clients=0 the
# bandwidth comes from the host's virtual bot clients (v0.4). Prints, per metric, the run with the
# median value of its gated statistic, against the budget.
# WAR_PERF_AI=Hard (or Normal, Easy) runs v0.14's second gate instead: seven lobby AIs of that difficulty play a real
# Free-for-all on the 1024 map (seed 1, the host sitting out), fast-forwarded through WAR_PERF_AI_WARMUP minutes of play
# (default 12), then sampled at normal speed; perf.part.ai is budgeted (8 ms p95, v0.21 part 3). No clients join (clients is forced to 0).
set -euo pipefail
cd "$(dirname "$0")/.."
runs="${1:-3}"
player="${2:-Builds/Linux/WAR-2D.x86_64}"
clients="${3:-7}"
aiArgs=()
if [[ -n "${WAR_PERF_AI:-}" ]]; then
  clients=0
  aiArgs=(-perfAi "$WAR_PERF_AI" -perfAiWarmupMinutes "${WAR_PERF_AI_WARMUP:-12}")
fi
[[ -x "$player" ]] || { echo "No player at $player - make a Linux release build first."; exit 1; }
# WAR_PERF_PIN=1 (perf-100k.sh sets it): the host and the clients each get half of the machine's cores (both hardware threads of a core
# stay together), so they don't fight for CPU and the run reads the same twice. WAR_PERF_HOST_CPUS / WAR_PERF_CLIENT_CPUS ("0-5") override
# the split. The job worker count follows the cores a process has. Unpinned runs on one machine swung 2x in bandwidth and 30 to 65 fps.
hostPin=(); clientPin=(); hostJobs=(); clientJobs=()
if [[ "${WAR_PERF_PIN:-0}" == "1" ]] && command -v taskset >/dev/null 2>&1; then
  hostCpus="${WAR_PERF_HOST_CPUS:-}"; clientCpus="${WAR_PERF_CLIENT_CPUS:-}"
  if [[ -z "$hostCpus" || -z "$clientCpus" ]]; then
    mapfile -t cores < <(lscpu -p=CORE,CPU | grep -v '^#' | awk -F, '{a[$1]=($1 in a)?a[$1]","$2:$2} END{for(c in a) print c" "a[c]}' | sort -n | cut -d' ' -f2)
    half=$(( ${#cores[@]} / 2 ))
    hostCpus="$(IFS=,; echo "${cores[*]:0:$half}")"; clientCpus="$(IFS=,; echo "${cores[*]:$half}")"
  fi
  hostPin=(taskset -c "$hostCpus"); clientPin=(taskset -c "$clientCpus")
  hostJobs=(-job-worker-count "$(( $(echo "$hostCpus" | tr ',' '\n' | wc -l) - 1 ))")
  clientJobs=(-job-worker-count "$(( $(echo "$clientCpus" | tr ',' '\n' | wc -l) - 1 ))")
  echo "Pinned: host on CPUs $hostCpus, clients on $clientCpus"
fi
stamp="$(date +%Y%m%d-%H%M%S)"
out="PerfResults/$stamp"
mkdir -p "$out"
if command -v cpupower >/dev/null 2>&1; then sudo -n cpupower frequency-set -g performance >/dev/null 2>&1 || true; fi

for run in $(seq 1 "$runs"); do
  dir="$(pwd)/$out/run$run"
  mkdir -p "$dir"
  echo "Run $run/$runs..."
  # WAR_PERF_HEADLESS_HOST=1 runs the host without a window too (when no display can open one); fps is then meaningless.
  hostArgs=(-screen-width 1920 -screen-height 1080 -screen-fullscreen 0)
  if [[ "${WAR_PERF_HEADLESS_HOST:-0}" == "1" ]]; then hostArgs=(-batchmode -nographics); fi
  # WAR_PERF_HOST_ARGS: extra host arguments for experiments (e.g. "-configFile /path/GameConfig.xml", dev only).
  if [[ -n "${WAR_PERF_HOST_ARGS:-}" ]]; then read -r -a extraHost <<< "$WAR_PERF_HOST_ARGS"; hostArgs+=("${extraHost[@]}"); fi
  "${hostPin[@]}" "$player" "${hostJobs[@]}" -perf -perfRecord -perfClients "$clients" "${aiArgs[@]}" -perfOut "$dir" "${hostArgs[@]}" -logFile "$dir/player.log" &
  host=$!
  sleep 5
  for c in $(seq 1 "$clients"); do
    # WAR_PERF_VIEW=1: the first client renders and measures its frames (PerfClient -perfView; tools/perf-10k.sh).
    clientArgs=(-batchmode -nographics)
    if [[ "${WAR_PERF_VIEW:-0}" == "1" && "$c" == "1" ]]; then clientArgs=(-perfView -screen-width 1920 -screen-height 1080 -screen-fullscreen 1); fi
    # WAR_PERF_CLIENT_ARGS: extra arguments for every client (e.g. "-job-worker-count 11" for a simulated 12-thread machine).
    if [[ -n "${WAR_PERF_CLIENT_ARGS:-}" ]]; then read -r -a extraClient <<< "$WAR_PERF_CLIENT_ARGS"; clientArgs+=("${extraClient[@]}"); fi
    "${clientPin[@]}" "$player" "${clientJobs[@]}" "${clientArgs[@]}" -perf -perfClient 127.0.0.1 -perfOut "$dir/client$c" -logFile "$dir/client$c.log" &
  done
  gpu=""
  if [[ "${WAR_PERF_VIEW:-0}" == "1" ]] && command -v nvidia-smi >/dev/null 2>&1; then
    nvidia-smi --query-gpu=utilization.gpu,memory.used --format=csv,noheader,nounits -l 1 > "$dir/gpu.csv" &
    gpu=$!
  fi
  wait "$host" || true
  [[ -n "$gpu" ]] && kill "$gpu" 2>/dev/null || true
  wait || true # the clients quit once the host has gone
  [[ -f "$dir/perf.csv" ]] || { echo "Run $run produced no perf.csv (see $dir/player.log)"; exit 1; }
  for c in $(seq 1 "$clients"); do
    [[ -f "$dir/client$c/perf.csv" ]] || { echo "Run $run client $c produced no perf.csv (see $dir/client$c.log)"; exit 1; }
  done
done

python3 - "$out" "$runs" "$clients" <<'PY'
import csv, statistics, sys, os
out, runs, clients = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
tables = []
for r in range(1, runs + 1):
    with open(os.path.join(out, f"run{r}", "perf.csv")) as f:
        table = {row["metric"]: row for row in csv.DictReader(f)}
    # Real clients: the bandwidth rows are the mean of their means and the worst of their peaks.
    rows = {}
    for c in range(1, clients + 1):
        with open(os.path.join(out, f"run{r}", f"client{c}", "perf.csv")) as f:
            for row in csv.DictReader(f):
                rows.setdefault(row["metric"], []).append(row)
    for metric, list_ in rows.items():
        merged = dict(list_[0])
        means = [float(x["mean"]) for x in list_ if x["mean"]]
        merged["mean"] = str(statistics.mean(means)) if means else ""
        for col in ("p95", "p99", "max"):
            vals = [float(x[col]) for x in list_ if x[col]]
            merged[col] = str(max(vals)) if vals else ""
        table[metric] = merged
    tables.append(table)
stat_col = {"mean": "mean", "p95": "p95", "max": "max"}
print(f"{'metric':22} {'stat':5} {'median':>12} {'budget':>12}  result   (min .. max over {runs} runs)")
failed = False
for metric, row in tables[0].items():
    stat = row["budget_stat"] or "p95"
    values = sorted(float(t[metric][stat_col[stat]]) for t in tables if t.get(metric) and t[metric][stat_col[stat]])
    if not values: continue
    median = values[len(values) // 2]
    budget = row["budget"]
    result = ""
    if budget:
        upper = metric not in ("perf.fps", "perf.client.fps", "perf.client.low1")
        ok = median <= float(budget) if upper else median >= float(budget)
        result = "PASS" if ok else "FAIL"
        failed |= not ok
    print(f"{metric:22} {stat:5} {median:12.3f} {budget:>12}  {result:6}   ({values[0]:.3f} .. {values[-1]:.3f})")
sys.exit(1 if failed else 0)
PY
