using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// The goal planner (v0.21 part 3 §4; replaces part 2's stance). Managers propose goals as they think
    /// (<see cref="Propose"/>: the Economy its expansions, the Builder its lanes to fortify, the Army its pushes); the
    /// planner proposes Open, Staff, Defend, Recover and Tech itself. Every <c>GoalSeconds</c> it chooses: Open, Staff,
    /// Defend and Recover always run; the rest compete by score for the difficulty's <c>MaxGoals</c>, and a newcomer must
    /// beat the weakest running goal by <c>SwitchMargin</c>. A started goal gets a deadline (its estimated seconds times
    /// <c>DeadlineSlack</c>). A running goal no proposer still sees is done (its kind's test) or dropped; one past its
    /// deadline is dropped, and its place rests for a while. Every start, finish and drop is logged with its reason. The
    /// timeline weighs a want by the goal it serves (<see cref="For"/>).
    /// </summary>
    public sealed class GoalPlanner : IAiManager
    {
        private static readonly BuildingType[] Producers = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };

        private readonly List<Goal> goals = new List<Goal>(16);
        private readonly Dictionary<long, Goal> proposed = new Dictionary<long, Goal>();
        private readonly Dictionary<long, double> resting = new Dictionary<long, double>();
        private readonly Queue<(double time, float worth)> worth = new Queue<(double, float)>(64);
        private readonly List<Goal> scratch = new List<Goal>(16);
        private int nextId = 1;
        private double nextChoose;
        private AiContext context;

        /// <summary>Running goals and goals that ended in the last minute (dev reads, the panel).</summary>
        public IReadOnlyList<Goal> All => goals;

        /// <summary>Goals started, done and dropped so far, and drops by reason (dev reads).</summary>
        public int Started { get; private set; }
        public int Finished { get; private set; }
        public int Dropped { get; private set; }
        public readonly Dictionary<GoalDrop, int> Drops = new Dictionary<GoalDrop, int>();
        /// <summary>Goals started per kind (dev reads).</summary>
        public readonly Dictionary<GoalKind, int> StartedByKind = new Dictionary<GoalKind, int>();
        public readonly Dictionary<GoalKind, int> DoneByKind = new Dictionary<GoalKind, int>();

        private const double KeepEndedSeconds = 60;

        /// <summary>
        /// A manager proposes a goal (any number of times a round; the best score is kept). <paramref name="seconds"/> is its
        /// estimated time to done, for the deadline (0: none).
        /// </summary>
        public void Propose(GoalKind kind, int2 at, float score, float seconds, int region = -1, int lane = -1, int target = 0, BuildingType building = BuildingType.None, string detail = "", int owner = 0, bool ally = false)
        {
            if (ally) target = owner; // an ally's Defend is its own goal, apart from its home's
            long key = Goal.KeyOf(kind, region, lane, target, building);
            if (proposed.TryGetValue(key, out Goal g))
            {
                if (score > g.Score) { g.Score = score; g.Detail = detail; g.At = at; }
                return;
            }
            proposed[key] = new Goal { Kind = kind, At = at, Score = score, Region = region, Lane = lane, TargetId = target, Building = building, Detail = detail, Owner = owner, Deadline = seconds, Ally = ally };
        }

        /// <summary>True while a goal of this kind runs (at this region and lane when given).</summary>
        public bool Has(GoalKind kind, int region = -2, int lane = -2) => Find(kind, region, lane) != null;

        /// <summary>The running goal of this kind (at this region and lane when given, -2 any), or null.</summary>
        public Goal Find(GoalKind kind, int region = -2, int lane = -2)
        {
            foreach (Goal g in goals)
                if (g.Running && g.Kind == kind && (region == -2 || g.Region == region) && (lane == -2 || g.Lane == lane)) return g;
            return null;
        }

        /// <summary>A running goal by id, or null.</summary>
        public Goal ById(int id)
        {
            if (id == 0) return null;
            foreach (Goal g in goals) if (g.Id == id && g.Running) return g;
            return null;
        }

        /// <summary>
        /// The running goal a want serves, or null (part 3 §4: a goal's steps outrank a stray want): by its goal id, else by
        /// kind and place (an expansion's Miners and turret its Expand goal; a lane's defences its Defend or Fortify goal;
        /// a producer its Tech goal, or Open's first; home Miners Open, Recover or Staff).
        /// </summary>
        public Goal For(in Want w)
        {
            if (w.GoalId != 0) { Goal byId = ById(w.GoalId); if (byId != null) return byId; }
            AiContext ai = context;
            switch (w.Category)
            {
                case WantCategory.Expansion:
                {
                    int region = ai != null ? ai.State.RegionAt((float2)w.Near + 0.5f) : -1;
                    foreach (Goal g in goals)
                        if (g.Running && g.Kind == GoalKind.Expand && (g.Region == region || math.distancesq((float2)g.At, (float2)w.Near) <= w.Radius * w.Radius + 64f)) return g;
                    return null;
                }
                case WantCategory.Defence:
                    return Find(GoalKind.Defend, -2, w.Lane) ?? Find(GoalKind.Fortify, -2, w.Lane) ?? Find(GoalKind.Defend);
                case WantCategory.Production:
                    foreach (Goal g in goals) if (g.Running && g.Kind == GoalKind.Tech && g.Building == w.Type) return g;
                    return Find(GoalKind.Open) ?? Find(GoalKind.Recover);
                case WantCategory.Economy:
                    return Find(GoalKind.Open) ?? Find(GoalKind.Recover) ?? Find(GoalKind.Staff);
                case WantCategory.Army:
                    return Find(GoalKind.Push) ?? Find(GoalKind.Defend);
                default:
                    return null;
            }
        }

        public void Think(AiContext ai)
        {
            context = ai;
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) return;
            AiPlannerConfig cfg = ai.Config.Planner;

            // Its buildings' worth, sampled every think, for Recover.
            float now = 0f;
            foreach (AiBuilding b in view.Buildings)
                if (b.OwnerId == ai.Owner && !b.Ghost && b.Progress >= 100) now += state.CostOf(b.Type);
            worth.Enqueue((ai.Now, now));
            while (worth.Count > 0 && ai.Now - worth.Peek().time > cfg.RecoverSeconds) worth.Dequeue();

            ProposeOwn(ai, view, state, cfg, now);
            if (ai.Now >= nextChoose)
            {
                nextChoose = ai.Now + ai.Config.Commander.GoalSeconds;
                Choose(ai);
            }
            ApplyFlags(state);
        }

        /// <summary>The goals the planner proposes itself: Open, Recover, Defend at home, Tech, Staff.</summary>
        private void ProposeOwn(AiContext ai, TeamView view, AiState state, AiPlannerConfig cfg, float worthNow)
        {
            float2 home = state.Home;
            int2 hq = (int2)math.floor(home);
            int homeRegion = state.RegionAt(home);
            if (!state.OpeningDone)
            {
                int producers = 0;
                foreach (BuildingType t in Producers) producers += state.CompleteCount[(int)t];
                // Its Miners anywhere (home gems short of the style's count kept part 2's Open for its whole OpenSeconds).
                int miners = state.CompleteCount[(int)BuildingType.Miner];
                bool timeUp = state.PlayingSeconds >= cfg.OpenSeconds;
                if ((producers == 0 || miners < ai.Style.Miners) && !timeUp)
                    Propose(GoalKind.Open, hq, 3f, cfg.OpenSeconds, homeRegion, detail: $"{producers} producer(s), {miners}/{ai.Style.Miners} Miners");
                else
                {
                    state.OpeningDone = true;
                    ai.Log.Add(ai.Now, AiLogKind.Goal, "Goals", 0, hq, () => timeUp ? "opening over (time)" : "opening done");
                }
            }

            // Staff (§5): always, its Builders and Miners kept up.
            Propose(GoalKind.Staff, hq, 1.5f, 0f, homeRegion, detail: state.StaffText);

            float peak = worthNow;
            foreach (var w in worth) peak = math.max(peak, w.worth);
            if (peak > 0f && worthNow < peak * (1f - cfg.RecoverLoss))
                Propose(GoalKind.Recover, hq, 2.5f, cfg.RecoverSeconds * 2f, homeRegion, detail: $"lost {(1f - worthNow / peak) * 100f:0}% of its buildings' worth");

            if (state.RushExpected) Propose(GoalKind.Defend, hq, 2.5f, 0f, homeRegion, detail: "rush expected");
            Force theirs = EnemyNearBases(ai, view, state);
            if (!theirs.Empty)
            {
                Force ours = AiForces.Own(ai);
                float adv = ours.Empty ? 0f : AiForces.Advantage(ai, ours, theirs);
                if (adv < 1f / cfg.HoldRatio) Propose(GoalKind.Defend, hq, 2.5f, 0f, homeRegion, detail: $"enemy army near its bases ({adv:0.00} advantage)");
            }

            // Tech: income to spare, no threat, a producer type its style wants missing.
            if (state.OpeningDone)
            {
                int have = 0;
                BuildingType missing = BuildingType.None;
                foreach (BuildingType t in Producers)
                {
                    have += state.BuildingCount[(int)t];
                    if (missing == BuildingType.None && ai.Style.Producers.TryGetValue(t, out int w) && w > 0 && state.BuildingCount[(int)t] == 0) missing = t;
                }
                if (missing != BuildingType.None && theirs.Empty && have > 0 && state.Income >= cfg.TechIncome * have)
                    Propose(GoalKind.Tech, hq, 1.6f, 120f, homeRegion, building: missing, detail: "income to spare and a producer type missing");
                if (state.TechWanted != BuildingType.None && state.BuildingCount[(int)state.TechWanted] == 0)
                    Propose(GoalKind.Tech, hq, 1.8f, 120f, homeRegion, building: state.TechWanted, detail: "its best counter needs it");
            }
        }

        private void Choose(AiContext ai)
        {
            AiCommanderConfig cfg = ai.Config.Commander;
            double now = ai.Now;
            // Forget ended goals after a minute, and expired rests.
            goals.RemoveAll(g => !g.Running && now - g.Ended > KeepEndedSeconds);
            if (resting.Count > 64) resting.Clear();

            // Running goals: proposed again (score kept up to date), done, dropped, or past their deadline.
            foreach (Goal g in goals)
            {
                if (!g.Running) continue;
                g.Seen = proposed.TryGetValue(g.Key, out Goal again);
                if (g.Seen) { g.Score = again.Score; g.Detail = again.Detail; g.At = again.At; proposed.Remove(g.Key); }
                if (!g.Seen)
                {
                    if (IsDone(ai, g)) End(ai, g, GoalState.Done, GoalDrop.None, "done");
                    else End(ai, g, GoalState.Dropped, GoalDrop.NoLongerNeeded, "no longer proposed");
                    continue;
                }
                if (now > g.Deadline)
                {
                    End(ai, g, GoalState.Dropped, GoalDrop.Deadline, $"deadline passed ({now - g.Started:0} s)");
                    resting[g.Key] = now + cfg.GoalSeconds * 20f;
                }
            }

            // Newcomers: the always-kept kinds start at once; the rest compete for MaxGoals.
            scratch.Clear();
            foreach (Goal g in proposed.Values)
            {
                if (resting.TryGetValue(g.Key, out double until) && now < until) continue;
                if (AlwaysKept(g.Kind)) Start(ai, g);
                else scratch.Add(g);
            }
            scratch.Sort((a, b) => b.Score.CompareTo(a.Score));
            int max = ai.Difficulty.MaxGoals;
            foreach (Goal g in scratch)
            {
                int running = 0;
                Goal weakest = null;
                foreach (Goal r in goals)
                {
                    if (!r.Running || AlwaysKept(r.Kind)) continue;
                    running++;
                    // A goal is committed to for CommitSeconds: only one past that may be outscored.
                    if (now - r.Started < cfg.CommitSeconds || r.Committed) continue;
                    if (weakest == null || r.Score < weakest.Score) weakest = r;
                }
                if (running < max) { Start(ai, g); continue; }
                if (weakest != null && g.Score > weakest.Score * (1f + cfg.SwitchMargin))
                {
                    End(ai, weakest, GoalState.Dropped, GoalDrop.Outscored, $"outscored by {g} ({g.Score:0.00} over {weakest.Score:0.00})");
                    Start(ai, g);
                }
            }
            proposed.Clear();
        }

        private static bool AlwaysKept(GoalKind k) => k == GoalKind.Open || k == GoalKind.Staff || k == GoalKind.Defend || k == GoalKind.Recover;

        private void Start(AiContext ai, Goal g)
        {
            g.Id = nextId++;
            g.State = GoalState.Running;
            g.Started = ai.Now;
            g.Proposed = ai.Now;
            float seconds = (float)g.Deadline; // Propose carries the estimate here
            g.Deadline = seconds > 0f ? ai.Now + seconds * ai.Config.Commander.DeadlineSlack : double.PositiveInfinity;
            goals.Add(g);
            Started++;
            StartedByKind.TryGetValue(g.Kind, out int n);
            StartedByKind[g.Kind] = n + 1;
            Goal shown = g;
            ai.Log.Add(ai.Now, AiLogKind.Goal, "Goals", g.Id, g.At, () => $"start {shown} ({shown.Score:0.00}): {shown.Detail}");
        }

        /// <summary>Ends a goal (done or dropped) with its reason, logged.</summary>
        public void End(AiContext ai, Goal g, GoalState how, GoalDrop why, string text)
        {
            if (!g.Running) return;
            g.State = how;
            g.Why = why;
            g.Ended = ai.Now;
            g.Detail = text;
            if (how == GoalState.Done)
            {
                Finished++;
                DoneByKind.TryGetValue(g.Kind, out int n);
                DoneByKind[g.Kind] = n + 1;
            }
            else
            {
                Dropped++;
                Drops.TryGetValue(why, out int n);
                Drops[why] = n + 1;
            }
            Goal shown = g;
            ai.Log.Add(ai.Now, AiLogKind.Goal, "Goals", g.Id, g.At, () => $"{(how == GoalState.Done ? "done" : "drop")} {shown}: {(how == GoalState.Done ? "" : shown.Why + ", ")}{text}");
        }

        /// <summary>A manager drops a running goal of its own for a reason (a step failed, an assumption broke).</summary>
        public void Drop(Goal g, GoalDrop why, string text, double rest = 0)
        {
            if (context == null || g == null || !g.Running) return;
            End(context, g, GoalState.Dropped, why, text);
            if (rest > 0) resting[g.Key] = context.Now + rest;
        }

        /// <summary>A manager marks a running goal of its own done.</summary>
        public void Done(Goal g, string text)
        {
            if (context == null || g == null || !g.Running) return;
            End(context, g, GoalState.Done, GoalDrop.None, text);
            // 2026-11-24: its proposal this round (made before it was done) must not start it again.
            proposed.Remove(g.Key);
        }

        /// <summary>Whether a running goal its proposer no longer proposes was reached.</summary>
        private static bool IsDone(AiContext ai, Goal g)
        {
            AiState state = ai.State;
            switch (g.Kind)
            {
                case GoalKind.Open: return state.OpeningDone;
                case GoalKind.Tech: return g.Building != BuildingType.None && state.CompleteCount[(int)g.Building] > 0;
                case GoalKind.Recover:
                case GoalKind.Defend:
                case GoalKind.Fortify:
                case GoalKind.Staff:
                    return true; // its trigger passed: the threat is gone, the lane is defended, the Builders are there
                case GoalKind.Expand: return g.Region >= 0 && state.PackagedExpansions.Contains(g.Region);
                default: return false;
            }
        }

        /// <summary>The state flags other managers read (part 2 read the stance).</summary>
        private void ApplyFlags(AiState state)
        {
            state.Holding = Has(GoalKind.Recover);
            foreach (Goal g in goals) if (g.Running && g.Kind == GoalKind.Defend && !g.Ally) state.Holding = true;
            Goal tech = Find(GoalKind.Tech);
            state.TechProducer = tech != null ? tech.Building : BuildingType.None;
        }

        /// <summary>One line per goal for the panel and <c>aistate</c>: running first, then ended ones with why.</summary>
        public void Describe(List<string> into)
        {
            double now = context?.Now ?? 0;
            foreach (Goal g in goals)
                if (g.Running)
                {
                    string deadline = double.IsInfinity(g.Deadline) ? "" : $", {g.Deadline - now:0} s left";
                    into.Add($"{g} ({g.Score:0.00}{deadline}){(g.StepText.Length > 0 ? ": " + g.StepText : g.Detail.Length > 0 ? ": " + g.Detail : "")}");
                }
            foreach (Goal g in goals)
                if (!g.Running) into.Add($"{(g.State == GoalState.Done ? "done" : "dropped")} {g} {now - g.Ended:0} s ago{(g.State == GoalState.Dropped ? $" ({g.Why})" : "")}: {g.Detail}");
        }

        /// <summary>The enemy armies it saw lately near any of its bases (its HQ and its forward bases).</summary>
        internal static Force EnemyNearBases(AiContext ai, TeamView view, AiState state)
        {
            var f = new Force();
            float r = ai.Config.Play.BaseRadius * 2f;
            double recent = ai.Config.Brain.EventMemorySeconds;
            foreach (ArmySighting s in ai.Beliefs.Armies) // v0.21.3 §7: as believed (Forget spares only armies inside its bases' areas, not this wider ring)
            {
                if (!view.IsEnemy(s.OwnerId) || ai.Now - s.Time > recent) continue;
                bool near = math.distance(s.Centre, state.Home) <= r;
                foreach (int region in state.ForwardRegions)
                    if (region >= 0 && region < view.Regions.Length && math.distance(s.Centre, (float2)view.Regions[region].Centre) <= r) near = true;
                if (!near || s.ByType == null) continue;
                for (int t = 0; t < s.ByType.Length; t++)
                    for (int k = 0; k < s.ByType[t]; k++) FightModel.AddUnit(ref f, ai.Game, (UnitType)t, 1f, ai.Policy);
            }
            return f;
        }
    }
}
