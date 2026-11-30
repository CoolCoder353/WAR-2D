using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §6.1: the commander, first manager of every think. Each ambition round the ambitions propose objectives and
    /// it chooses which run (<c>MaxObjectives</c>, Defend besides; a newcomer must beat the weakest by <c>SwitchMargin</c>).
    /// Then it spends the think's plan steps (<c>PlanSteps</c>): one per method tried for an objective without a plan, one
    /// per running plan checked (broken assumption: repair, else switch method, else drop). It ends objectives past their
    /// deadline, fits every plan into the projection (§6.2) and hands the steps due now to their executors (§6.4).
    /// Every start, method, repair, finish and drop is logged with its reason. The loop lives in three files:
    /// this one (the API, choosing and ending), <c>CommanderManager.Plan.cs</c> (methods and checks) and
    /// <c>CommanderManager.Fit.cs</c> (the projection and dispatch).
    /// </summary>
    public sealed partial class CommanderManager : IAiManager, IAiSections
    {
        private const string Name = "Commander";
        /// <summary>Seconds an ended objective stays listed for the panel.</summary>
        private const double KeepEndedSeconds = 60;
        /// <summary>Step lateness samples kept.</summary>
        private const int LatenessKept = 200;
        /// <summary>A choice slip picks among this many of the best.</summary>
        private const int ChoiceTop = 3;

        private static readonly System.Comparison<Objective> ByValue = (a, b) =>
        {
            int c = b.Value.CompareTo(a.Value);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        };

        private readonly List<Objective> objectives = new List<Objective>(16);
        private readonly Dictionary<long, Objective> proposed = new Dictionary<long, Objective>();
        private readonly Dictionary<long, double> resting = new Dictionary<long, double>();
        /// <summary>Keys of objectives that ended Done while still proposed: not started again until a round passes without them.</summary>
        private readonly HashSet<long> doneKeys = new HashSet<long>();
        private readonly List<long> keyScratch = new List<long>(8);
        private readonly List<IStepExecutor> executors = new List<IStepExecutor>(8);
        private readonly List<Objective> scratch = new List<Objective>(16);
        private int nextId = 1;
        private double nextAmbitions;
        private AiContext context;
        private Projection projection;

        /// <summary>Objectives started, done and dropped so far; step repairs and method switches; plan steps spent last think (dev reads).</summary>
        public int Started, Finished, Dropped, Repairs, Switches, StepsSpentLastThink;
        /// <summary>Objectives ended so far by reason (dev reads).</summary>
        public readonly Dictionary<ObjectiveEnd, int> Ends = new Dictionary<ObjectiveEnd, int>();
        /// <summary>Objectives started and done so far per kind (dev reads).</summary>
        public readonly Dictionary<ObjectiveKind, int> StartedByKind = new Dictionary<ObjectiveKind, int>(), DoneByKind = new Dictionary<ObjectiveKind, int>(), DroppedByKind = new Dictionary<ObjectiveKind, int>();
        /// <summary>Objectives ended, by kind and by reason (Done included; stall 2, G6: the bench's ends by reason per kind).</summary>
        public readonly Dictionary<ObjectiveKind, Dictionary<ObjectiveEnd, int>> EndsByKind = new Dictionary<ObjectiveKind, Dictionary<ObjectiveEnd, int>>();
        /// <summary>Stall fix 3 (F7): Know proposals the Done-block held (choose rounds), and what broke its Take regions' plans (assumption or failed step kind; dev reads).</summary>
        public int KnowBlocked;
        public readonly Dictionary<string, int> TakeRegionBreaks = new Dictionary<string, int>();
        /// <summary>How late steps finished against their estimate (finish − estimate, seconds), the last 200 (dev reads).</summary>
        public readonly List<float> StepLateness = new List<float>(LatenessKept);

        /// <summary>Running objectives and those that ended in the last minute (dev reads, the panel).</summary>
        public IReadOnlyList<Objective> All => objectives;

        /// <summary>This think's projection (null before its first think while playing).</summary>
        public Projection Projection => projection;

        /// <summary>Methods (tests may replace the library).</summary>
        internal MethodLibrary Methods { get; set; } = MethodLibrary.Standard();

        /// <summary>Ambitions (tests may replace them).</summary>
        internal Ambitions Ambitions { get; set; } = new Ambitions();

        /// <summary>An ambition's weight now.</summary>
        public float AmbitionValue(AmbitionKind kind) => Ambitions?.Value(kind) ?? 0f;

        /// <summary>Executors by step kind (filled by the brain from its managers that implement IStepExecutor).</summary>
        internal void Register(IStepExecutor executor)
        {
            if (executor != null && !executors.Contains(executor)) executors.Add(executor);
        }

        /// <summary>
        /// An ambition (or a test) proposes an objective this round; the best value per key is kept, and
        /// <paramref name="joint"/> is kept from any proposal of the key (Support's joint push under Eliminate's key).
        /// </summary>
        public Objective Propose(ObjectiveKind kind, AmbitionKind ambition, float value, int2 at, int region = -1, int lane = -1,
                                 int owner = 0, int target = 0, CapabilityKind capability = CapabilityKind.None, bool ally = false,
                                 float strength = 0f, double by = double.PositiveInfinity, int parent = 0, string detail = "", bool joint = false,
                                 BuildingType producer = BuildingType.None, UpgradeKind upgrade = UpgradeKind.None)
        {
            long key = Objective.KeyOf(kind, region, lane, owner, target, capability, ally, upgrade);
            if (proposed.TryGetValue(key, out Objective o))
            {
                o.Joint |= joint;
                if (value > o.Value)
                {
                    o.Value = value; o.Ambition = ambition; o.At = at; o.Strength = strength; o.By = by; o.Parent = parent; o.Detail = detail ?? ""; o.Producer = producer;
                }
                return o;
            }
            o = new Objective
            {
                Kind = kind, Ambition = ambition, Value = value, At = at, Region = region, Lane = lane, Owner = owner, Target = target,
                Capability = capability, Ally = ally, Strength = strength, By = by, Parent = parent, Detail = detail ?? "", Joint = joint, Producer = producer,
                Upgrade = upgrade,
                Proposed = context?.Now ?? 0, State = ObjectiveState.Proposed,
            };
            proposed[key] = o;
            return o;
        }

        /// <summary>Runs the next think's ambition round at once (an alarm's Defend starts without waiting for the round).</summary>
        internal void Wake() => nextAmbitions = double.NegativeInfinity;

        /// <summary>This round's proposals so far (tests: what a method's Build asked for).</summary>
        internal IReadOnlyCollection<Objective> Proposals => proposed.Values;

        /// <summary>Forgets this round's proposals (tests: to read what one ambition round proposes).</summary>
        internal void ClearProposals() => proposed.Clear();

        /// <summary>Tests: lists an objective as running (its state, id and plan as the test set them), as if it had started.</summary>
        internal void Track(Objective o)
        {
            if (o != null && !objectives.Contains(o)) objectives.Add(o);
        }

        /// <summary>True while an objective of this kind runs (at this region and lane when given; -2 any).</summary>
        public bool Running(ObjectiveKind kind, int region = -2, int lane = -2) => Find(kind, region, lane) != null;

        /// <summary>The running objective of this kind (at this region and lane when given; -2 any), or null.</summary>
        public Objective Find(ObjectiveKind kind, int region = -2, int lane = -2)
        {
            foreach (Objective o in objectives)
                if (o.Running && o.Kind == kind && (region == -2 || o.Region == region) && (lane == -2 || o.Lane == lane)) return o;
            return null;
        }

        /// <summary>One think of the loop (§6.1), in order: ambitions, choose, plan steps, deadlines, fit, dispatch.</summary>
        public void Think(AiContext ai)
        {
            context = ai;
            TeamView view = ai.View;
            if (view == null || view.State != GameState.Playing || !ai.State.HasHq) return;
            AiCommanderConfig cfg = ai.Config.Commander;
            projection ??= new Projection(cfg.GoalHorizonSeconds, cfg.BucketSeconds);
            double now = ai.Now;
            prepared = false;
            dirty = false;
            reflexesDue = false;

            if (now >= nextAmbitions)
            {
                Ambitions?.Think(ai, this);
                nextAmbitions = now + cfg.AmbitionSeconds;
                Choose(ai, cfg);
                proposed.Clear();
                Prune(now);
            }
            SpendPlanSteps(ai);
            Deadlines(ai);
            FitStep(ai);
            SetBuilderTarget(ai);
            Dispatch(ai);
        }

        /// <summary>True while the objective with this id is running.</summary>
        private bool ParentRunning(int id)
        {
            foreach (Objective p in objectives) if (p.Id == id) return p.Running;
            return false;
        }

        // ---- choose (§6.1 step 2) ----

        /// <summary>
        /// The choose round: running objectives proposed again are seen (and take the new value); a complete plan ends Done
        /// unless its kind stays running while proposed (Hold lane, Defend), or it is an Army still proposed for a strength it
        /// is short of (<see cref="Short"/>: its plan is rebuilt, <see cref="Replan"/>); one not seen ends NoLongerNeeded unless committed, and a
        /// Defend not seen ends Done (its alarm's quiet period is the attack beaten, §4.2). Then the best proposals start:
        /// Defend always, the rest while there is room, else by outscoring the weakest running objective that is past its
        /// commitment. A key that ended Done while proposed isn't started again until a round passes without it, unless it
        /// is an Army short of the strength it asks for (stall 1: losses undo an Army's goal) or a Know of the base of an
        /// enemy whose HQ it doesn't know (stall fix 3, F1). A Develop region is never held so (v0.21.4 §3.2, final review C1):
        /// its need and the region's level are read from the world each round, so it is proposed again only while there is
        /// more to build.
        /// </summary>
        private void Choose(AiContext ai, AiCommanderConfig cfg)
        {
            double now = ai.Now;
            float own = StrengthEstimate.Own(ai.Game, ai.View, float2.zero, 0f);
            // A key that ended Done while proposed stays blocked only while the proposals go on without a gap.
            keyScratch.Clear();
            foreach (long k in doneKeys) if (!proposed.ContainsKey(k)) keyScratch.Add(k);
            foreach (long k in keyScratch) doneKeys.Remove(k);

            for (int i = 0; i < objectives.Count; i++)
            {
                Objective o = objectives[i];
                if (!o.Running) continue;
                // A Know's watch lives as long as its objective (a probe may walk longer than a watch's expiry).
                if (o.Kind == ObjectiveKind.Know) ai.Board.Watch(o.At);
                long key = o.Key;
                // The parent the objective had before this round's proposal overwrites it (v0.21.3 §4.3).
                bool orphan = o.Kind == ObjectiveKind.Army && o.Parent != 0 && !ParentRunning(o.Parent);
                o.Seen = proposed.TryGetValue(key, out Objective p);
                if (o.Seen)
                {
                    o.Value = p.Value; o.Ambition = p.Ambition; o.At = p.At; o.Strength = p.Strength; o.By = p.By; o.Parent = p.Parent; o.Detail = p.Detail; o.Joint = p.Joint; o.Producer = p.Producer;
                    proposed.Remove(key);
                }
                bool complete = o.Plan != null && o.Plan.Complete;
                if (orphan || (o.Kind == ObjectiveKind.Army && o.Parent != 0 && !ParentRunning(o.Parent)))
                {
                    // v0.21.3 §4.3: an Army asked for by a parent ends when its parent isn't running.
                    End(ai, o, ObjectiveEnd.NoLongerNeeded);
                }
                else if (complete && o.Seen && Short(ai, o, own)) Replan(ai, o, own);
                else if (complete && (!o.Seen || !StaysWhileProposed(o.Kind)))
                {
                    End(ai, o, ObjectiveEnd.Done);
                    if (o.Seen && !SeeksHq(o) && o.Kind != ObjectiveKind.DevelopRegion) doneKeys.Add(key);
                }
                // v0.21.3 §4.2: a Defend no longer proposed (its alarm's quiet period passed) had its attack beaten.
                else if (!o.Seen && o.Kind == ObjectiveKind.Defend) End(ai, o, ObjectiveEnd.Done);
                else if (!o.Seen && !CommitHolds(ai, o)) End(ai, o, ObjectiveEnd.NoLongerNeeded);
            }

            scratch.Clear();
            foreach (Objective p in proposed.Values)
            {
                long key = p.Key;
                if (doneKeys.Contains(key))
                {
                    if (!Short(ai, p, own) && !SeeksHq(p))
                    {
                        if (p.Kind == ObjectiveKind.Know) KnowBlocked++;
                        continue;
                    }
                    doneKeys.Remove(key);
                }
                // Defend always runs (§4.2): its key never rests.
                if (p.Kind != ObjectiveKind.Defend && resting.TryGetValue(key, out double until) && now < until) continue;
                scratch.Add(p);
            }
            scratch.Sort(ByValue);

            for (int i = 0; i < scratch.Count; i++)
                if (scratch[i].Kind == ObjectiveKind.Defend) Start(ai, scratch[i]);
            scratch.RemoveAll(o => o.Kind == ObjectiveKind.Defend);

            while (scratch.Count > 0)
            {
                int free = cfg.MaxObjectives - RunningCount();
                int pick = 0;
                if (scratch.Count > 1 && free < scratch.Count && CanSlip(ai, AiMistake.Choice) && ai.Mistake(AiMistake.Choice, "objective")) pick = PickTop(ai, scratch.Count, i => scratch[i].Value);
                Objective p = scratch[pick];
                scratch.RemoveAt(pick);
                if (free > 0) { Start(ai, p); continue; }
                Objective weakest = Weakest(now, cfg);
                if (weakest != null && p.Value > weakest.Value * (1f + cfg.SwitchMargin))
                {
                    End(ai, weakest, ObjectiveEnd.Outscored);
                    Start(ai, p);
                }
            }
        }

        /// <summary>
        /// Stall fix 3 (F1): a Know of a start site the base guess picked (<see cref="KnowMethod.GuessedSite"/>) for the enemy
        /// Eliminate chose while it has no HQ of theirs it believes in. It is not held by the Done-block: before, the guess
        /// stayed on one site, the Know of it ended Done and was proposed again under the same key, and nothing looked for their
        /// base for the rest of the match. Review I2: only a guessed site's; Support's Know of an ally's target (no target
        /// either) is still held, or it started again every round while the ally pushed.
        /// </summary>
        private bool SeeksHq(Objective o) =>
            KnowMethod.GuessedSite(o) && Ambitions != null && Ambitions.SeekingHq && o.Owner == Ambitions.Enemy;

        /// <summary>
        /// True for an Army whose army now (<paramref name="own"/>, health-scaled) is under its strength × <c>RetreatAdvantage</c>
        /// / <c>AttackAdvantage</c>, the margin a Main force's FormForce accepts as formed: losses undo an Army's goal, but
        /// units that only lost some health don't replan the whole strength (review M4).
        /// </summary>
        private static bool Short(AiContext ai, Objective o, float own) =>
            o.Kind == ObjectiveKind.Army && o.Strength * math.max(0f, ai.Policy.RetreatAdvantage) / math.max(1e-3f, ai.Policy.AttackAdvantage) > own;

        /// <summary>
        /// Stall 1: an Army whose plan is complete while it is still proposed for a strength it is short of
        /// (<see cref="Short"/>: losses, or units another objective took) gets a new plan: the next plan steps try its methods
        /// again from scratch (none of the old plan's steps kept: they share its Produce keys and would count as done). Its
        /// deadline is set again by the next fit.
        /// </summary>
        private void Replan(AiContext ai, Objective o, float own)
        {
            ReleaseRunning(ai, o, o.Plan);
            dirty = true;
            o.Plan = null;
            o.Replaced = null;
            o.Waiting = null;
            o.Tried.Clear();
            o.Deadline = double.PositiveInfinity;
            Repairs++;
            Objective obj = o;
            float held = own;
            ai.Log.Add(ai.Now, AiLogKind.Repair, Name, o.Id, o.At, () => $"{obj}: plan done but {held:0} held: planned again");
        }

        /// <summary>Kinds that keep running while proposed even with their plan complete (re-checked instead).</summary>
        private static bool StaysWhileProposed(ObjectiveKind kind) => kind == ObjectiveKind.HoldLane || kind == ObjectiveKind.Defend;

        private int RunningCount()
        {
            int n = 0;
            foreach (Objective o in objectives) if (o.Running && o.Kind != ObjectiveKind.Defend) n++;
            return n;
        }

        /// <summary>The lowest-valued running objective that may be outscored (not Defend, not committed, past <c>CommitSeconds</c>).</summary>
        private Objective Weakest(double now, AiCommanderConfig cfg)
        {
            Objective weakest = null;
            foreach (Objective o in objectives)
            {
                if (!o.Running || o.Kind == ObjectiveKind.Defend || o.Committed || now - o.Started <= cfg.CommitSeconds) continue;
                if (weakest == null || o.Value < weakest.Value) weakest = o;
            }
            return weakest;
        }

        /// <summary>v0.21.4: Develop region objectives started, by upgrade.</summary>
        public readonly Dictionary<string, int> DevelopStarted = new Dictionary<string, int>();

        /// <summary>v0.21.4: Develop region objectives ended, by "upgrade end".</summary>
        public readonly Dictionary<string, int> DevelopEnded = new Dictionary<string, int>();

        private static void Bump(Dictionary<string, int> d, string k) => d[k] = d.TryGetValue(k, out int n) ? n + 1 : 1;

        private void Start(AiContext ai, Objective o)
        {
            o.Id = nextId++;
            o.State = ObjectiveState.Running;
            o.End = ObjectiveEnd.None;
            o.Started = ai.Now;
            if (o.Kind == ObjectiveKind.DevelopRegion) Bump(DevelopStarted, o.Upgrade.ToString());
            o.CommittedAt = double.NaN;
            o.Deadline = double.PositiveInfinity;
            o.Reestimate = false;
            o.Plan = null;
            objectives.Add(o);
            Started++;
            StartedByKind.TryGetValue(o.Kind, out int n);
            StartedByKind[o.Kind] = n + 1;
            ai.Log.Add(ai.Now, AiLogKind.Goal, Name, o.Id, o.At, () => $"start {o} ({o.Ambition}, {o.Value:0.00}){(o.Detail.Length > 0 ? ": " + o.Detail : "")}");
        }

        /// <summary>
        /// Ends an objective for any reason: lets go of its running steps, logs and counts the reason, and rests its key
        /// for <c>RestSeconds</c> unless it is done or a Defend (Defend always runs, §4.2).
        /// </summary>
        private void End(AiContext ai, Objective o, ObjectiveEnd why)
        {
            if (!o.Running) return;
            ReleaseRunning(ai, o, o.Plan);
            dirty = true;
            o.Replaced = null;
            o.Waiting = null;
            o.Tried.Clear();
            o.State = why == ObjectiveEnd.Done ? ObjectiveState.Done : ObjectiveState.Dropped;
            o.End = why;
            o.Ended = ai.Now;
            if (o.Kind == ObjectiveKind.DevelopRegion) Bump(DevelopEnded, $"{o.Upgrade} {why}");
            Ends.TryGetValue(why, out int n);
            Ends[why] = n + 1;
            if (!EndsByKind.TryGetValue(o.Kind, out Dictionary<ObjectiveEnd, int> byKind)) EndsByKind[o.Kind] = byKind = new Dictionary<ObjectiveEnd, int>();
            byKind.TryGetValue(why, out int nk);
            byKind[why] = nk + 1;
            if (why == ObjectiveEnd.Done)
            {
                Finished++;
                DoneByKind.TryGetValue(o.Kind, out int d);
                DoneByKind[o.Kind] = d + 1;
                ai.Log.Add(ai.Now, AiLogKind.Goal, Name, o.Id, o.At, () => $"done {o}{(o.Plan != null ? " by " + o.Plan.Method.Name : "")}");
            }
            else
            {
                Dropped++;
                DroppedByKind.TryGetValue(o.Kind, out int dk);
                DroppedByKind[o.Kind] = dk + 1;
                if (o.Kind != ObjectiveKind.Defend) resting[o.Key] = ai.Now + ai.Config.Commander.RestSeconds;
                // Stall fix 3 (F6): a region dropped at its deadline or for want of a method scores 0 for AvoidSeconds; so does
                // one whose claim gave up for its lost Builders (v0.21.3), whatever ended it.
                // v0.21.4 §3.4: a Develop region whose claim gave up for its lost Builders avoids its region the same way.
                if (o.Region >= 0 && ((o.Kind == ObjectiveKind.TakeRegion && (why == ObjectiveEnd.Deadline || why == ObjectiveEnd.NoMethod || o.ClaimLost))
                    || (o.Kind == ObjectiveKind.DevelopRegion && o.ClaimLost)))
                    ai.State.AvoidRegions[o.Region] = ai.Now + ai.Policy.AvoidSeconds;
                ai.Log.Add(ai.Now, AiLogKind.Drop, Name, o.Id, o.At, () => $"drop {o}: {why}");
            }
        }

        /// <summary>
        /// v0.21.3 §6.1: true while an objective's commitment (Builders or a force on their way) keeps it running past its
        /// deadline and while no longer proposed: committed, and committed at most <c>CommitMaxSeconds</c> ago (stall fix 3,
        /// F4: from the commitment, not the start: a Destroy base that waited minutes for its army was cut off on its march).
        /// The cap is still an end point: the deadline applies once it passes. Commitment blocks outscoring for as long as it
        /// lasts (<see cref="Weakest"/>).
        /// </summary>
        private static bool CommitHolds(AiContext ai, Objective o)
        {
            if (!o.Committed) return false;
            if (double.IsNaN(o.CommittedAt)) o.CommittedAt = ai.Now;
            return !(ai.Now - o.CommittedAt > ai.Config.Commander.CommitMaxSeconds);
        }

        /// <summary>
        /// Stall fix 3 (F4; review I1): the objective's deadline is estimated again from the steps still ahead. Its deadline
        /// stands until a fit fits its plan: the commander refits as soon as the wait that asked for it is done (in the same
        /// dispatch), and a fit that doesn't fit leaves the deadline it had, still an end point.
        /// </summary>
        internal void Reestimate(Objective o)
        {
            if (o == null || !o.Running) return;
            o.Reestimate = true;
            dirty = true;
        }

        /// <summary>Lets go of the running steps of a plan through their executors.</summary>
        private void ReleaseRunning(AiContext ai, Objective o, Plan plan)
        {
            if (plan == null) return;
            foreach (Step s in plan.Steps)
            {
                if (s.State != StepState.Running) continue;
                ExecutorFor(s.Kind)?.Release(ai, o, s);
            }
        }

        /// <summary>Removes objectives that ended over a minute ago and rests that are over.</summary>
        private void Prune(double now)
        {
            for (int i = objectives.Count - 1; i >= 0; i--)
                if (!objectives[i].Running && now - objectives[i].Ended > KeepEndedSeconds) objectives.RemoveAt(i);
            keyScratch.Clear();
            foreach (KeyValuePair<long, double> r in resting) if (now >= r.Value) keyScratch.Add(r.Key);
            foreach (long k in keyScratch) resting.Remove(k);
        }

        // ---- mistakes ----

        /// <summary>
        /// True when a mistake of this kind can happen at all. Callers write <c>CanSlip(ai, k) &amp;&amp; ai.Mistake(k, text)</c>
        /// so the text is only built when it can (never at Mistakes 0).
        /// </summary>
        private static bool CanSlip(AiContext ai, AiMistake kind) => ai.Dice.Chance(kind) > 0f;

        /// <summary>A Choice slip: one of the top three (of a list sorted best first) by weighted chance on their shares.</summary>
        private static int PickTop(AiContext ai, int count, System.Func<int, float> weight)
        {
            int n = System.Math.Min(ChoiceTop, count);
            float sum = 0f;
            for (int i = 0; i < n; i++) sum += math.max(0f, weight(i));
            if (sum <= 0f) return ai.Dice.Index(n);
            float r = ai.Dice.Next() * sum;
            for (int i = 0; i < n; i++)
            {
                r -= math.max(0f, weight(i));
                if (r < 0f) return i;
            }
            return n - 1;
        }

        // ---- the panel ----

        /// <summary>The panel's Commander section: ambitions with their values; each objective with its value, method and deadline, and its steps.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            double now = ai.Now;
            var sb = new System.Text.StringBuilder("ambitions:");
            foreach (AmbitionKind k in System.Enum.GetValues(typeof(AmbitionKind))) sb.Append(' ').Append(k).Append(' ').Append(AmbitionValue(k).ToString("0.00"));
            into.Add(sb.ToString());
            foreach (Objective o in objectives)
            {
                if (!o.Running) continue;
                string method = o.Plan != null ? o.Plan.Method.Name : "no method";
                string deadline = double.IsInfinity(o.Deadline) ? "no deadline" : $"{o.Deadline - now:0} s left";
                into.Add($"{o.Kind} {o} ({o.Value:0.00}) {method}, {deadline}{(o.Committed ? ", committed" : "")}");
                if (o.Plan == null) continue;
                foreach (Step s in o.Plan.Steps)
                {
                    string when = double.IsNaN(s.Start) ? "unfitted" : $"{s.Start - now:0}–{s.Finish - now:0} s{(s.Reserved || s.State == StepState.Running ? "" : " (estimated)")}";
                    into.Add($"  {s.Kind} {s.Text}: {s.State}, {when}");
                }
            }
            foreach (Objective o in objectives)
                if (!o.Running) into.Add($"{(o.State == ObjectiveState.Done ? "done" : "dropped")} {o} ({o.End}) {now - o.Ended:0} s ago");
            return Name;
        }
    }
}
