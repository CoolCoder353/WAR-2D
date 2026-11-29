using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.1 steps 4 to 6, §6.2: deadlines, fitting plans into the projection, and dispatching due steps.</summary>
    public sealed partial class CommanderManager
    {
        /// <summary>Seconds between log lines that a plan doesn't fit.</summary>
        private const double UnfitLogSeconds = 30;

        private static readonly System.Comparison<Objective> FitOrder = (a, b) =>
        {
            bool da = a.Kind == ObjectiveKind.Defend, db = b.Kind == ObjectiveKind.Defend;
            if (da != db) return da ? -1 : 1;
            int c = b.Value.CompareTo(a.Value);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        };

        private readonly Dictionary<BuildingType, int> producerCounts = new Dictionary<BuildingType, int>();
        private readonly List<double> finishes = new List<double>(8);
        private readonly List<Objective> fitScratch = new List<Objective>(16);
        /// <summary>True once this think's projection holds the running plans (for trying methods).</summary>
        private bool prepared;
        /// <summary>True when a plan was dropped, switched or left waiting since the projection was last rebuilt (step 5 rebuilds it).</summary>
        private bool dirty;
        /// <summary>True when this think's projection was rebuilt and the reflexes' work is not in it yet (step 5 adds it, after the plans).</summary>
        private bool reflexesDue;

        // ---- deadlines (step 4) ----

        /// <summary>
        /// A running objective past its deadline ends Deadline, unless its commitment holds (<see cref="CommitHolds"/>) or its
        /// plan is complete (it ends Done at the next round). A Defend has no deadline (§4.2: it ends by its "attack beaten"
        /// wait, or with the base): its plan's estimate is the wait's clear time, which says nothing of how long the attack lasts.
        /// </summary>
        private void Deadlines(AiContext ai)
        {
            double now = ai.Now;
            foreach (Objective o in objectives)
            {
                // Stall fix 3 (F4): the commit cap counts from the think it is first seen committed.
                if (o.Running && o.Committed && double.IsNaN(o.CommittedAt)) o.CommittedAt = now;
                if (!o.Running || o.Kind == ObjectiveKind.Defend || !(now > o.Deadline) || CommitHolds(ai, o)) continue;
                if (o.Plan != null && o.Plan.Complete) continue;
                NoteDeadline(ai, o);
                End(ai, o, ObjectiveEnd.Deadline);
            }
        }

        /// <summary>The last <see cref="DeadlineNotesKept"/> objectives dropped at their deadline, each with its steps then (dev reads: the bench's <c>deadlineDrops</c>).</summary>
        public readonly List<string> DeadlineNotes = new List<string>(DeadlineNotesKept);
        private const int DeadlineNotesKept = 24;

        /// <summary>Stall 2 (G6, G7): what a plan dropped at its deadline was doing: its age, and each step not done with its state and estimate.</summary>
        private void NoteDeadline(AiContext ai, Objective o)
        {
            if (DeadlineNotes.Count >= DeadlineNotesKept) DeadlineNotes.RemoveAt(0);
            var sb = new System.Text.StringBuilder();
            sb.Append($"{ai.State.PlayingSeconds / 60.0:F1}m {o} after {ai.Now - o.Started:0}s ({(o.Plan != null ? o.Plan.Method.Name : "no plan")}):");
            if (o.Plan != null)
                foreach (Step s in o.Plan.Steps)
                {
                    if (s.Done) continue;
                    sb.Append($" {s.Kind} {s.Text} {s.State}");
                    if (!double.IsNaN(s.Start)) sb.Append($" est {s.Start - ai.Now:0}..{s.Finish - ai.Now:0}s");
                    if (s.Fails > 0) sb.Append($" fails {s.Fails}");
                    // Stall fix 3 (F6): a claim's Builders (held, there, died, how far the nearest is).
                    if (s.Kind == StepKind.ClaimBuilders && ai.Brain?.Manager<BuilderManager>() is BuilderManager b) sb.Append($" ({b.ClaimNote(ai, o, s)})");
                    sb.Append(';');
                }
            DeadlineNotes.Add(sb.ToString());
        }

        // ---- the projection (step 5) ----

        /// <summary>
        /// Starts the projection from what it has now (§6.2): its bank less the money it has committed but not yet been charged
        /// (<see cref="AiState.Committed"/>: queued units and the running Produce steps' unqueued ones, stall 1 review I1), its
        /// income and upkeep, the money it keeps back for upkeep (<see cref="AiState.UpkeepReserve"/>; the policy has no other
        /// money reserve), its Builders, its finished producers by type and its army's strength. The producer reflex's
        /// blueprint holds its Builders too, but after the plans (<see cref="ReserveReflexes"/>, step 5).
        /// </summary>
        private void ResetProjection(AiContext ai)
        {
            AiState s = ai.State;
            TeamView view = ai.View;
            producerCounts.Clear();
            foreach (int i in s.Producers)
            {
                if (i < 0 || i >= view.Buildings.Count) continue;
                BuildingType t = view.Buildings[i].Type;
                producerCounts.TryGetValue(t, out int n);
                producerCounts[t] = n + 1;
            }
            float strength = StrengthEstimate.Own(ai.Game, view, float2.zero, 0f);
            projection.Reset(ai.Now, view.Resources - s.Committed, s.Income, s.Upkeep, s.UpkeepReserve, s.Builders.Count, producerCounts, strength);
            reflexesDue = true;
        }

        /// <summary>
        /// The reflexes' blueprints under way hold their Builders, best effort like a running step (review M5), once this
        /// think's plans are fitted, new ones included (review R2-1: reserved first, a reflex's two Builders put every plan's
        /// Builder step, a Defend's turret too, a bucket later at each think). Once a projection rebuild.
        /// </summary>
        private void ReserveReflexes(AiContext ai)
        {
            if (!reflexesDue) return;
            reflexesDue = false;
            foreach (IStepExecutor e in executors)
                if (e is BuilderManager b && b.ReflexWork(ai, out Needs reflex)) projection.TryReserve(reflex, ai.Now);
        }

        /// <summary>Before methods are tried this think: the projection with every running plan fitted (once a think).</summary>
        private void PrepareProjection(AiContext ai)
        {
            if (prepared) return;
            prepared = true;
            Fit(ai, forSearch: true);
        }

        /// <summary>
        /// True when a new plan for <paramref name="o"/> fits the projection beside the running plans and finishes before
        /// the objective's deadline. A plan that fits keeps its reservation and its steps' estimates (later searches this
        /// think see it, and step 5 need not rebuild the projection for it); a newly fitted objective gets its deadline.
        /// </summary>
        private bool FitsNew(AiContext ai, Objective o, Plan p)
        {
            PrepareProjection(ai);
            projection.Snapshot();
            double last = Reserve(ai, p, apply: true);
            if (!double.IsNaN(last) && last <= o.Deadline)
            {
                SetDeadline(ai, o, last);
                return true;
            }
            projection.Restore();
            ClearStarts(p);
            return false;
        }

        /// <summary>Step 5: rebuilds the projection unless the one made for this think's method search still holds.</summary>
        private void FitStep(AiContext ai)
        {
            if (!(prepared && !dirty)) Fit(ai, forSearch: false);
            ReserveReflexes(ai);
            bool plans = false;
            foreach (Objective o in objectives) if (o.Running && o.Plan != null) { plans = true; break; }
            SpareMoney = plans && projection != null ? projection.MinBank() : float.PositiveInfinity;
            ai.State.PlansLeave = SpareMoney;
        }

        /// <summary>
        /// After this think's fit: the money the running plans leave (the projection's lowest bank over the horizon, its
        /// committed money and upkeep reserve held back); infinite with no plan running. The reflexes spend only this, through
        /// one ledger a think (<see cref="AiState.ReflexBudget"/>; stall 1).
        /// </summary>
        public float SpareMoney { get; private set; } = float.PositiveInfinity;

        /// <summary>
        /// Rebuilds the projection and fits every running plan, Defend first, then by value: the steps get their estimated
        /// start and finish, and a newly fitted objective its deadline. A plan that doesn't fit holds nothing this think (it
        /// keeps its place; its steps get no start). With nothing running, nothing is rebuilt unless a method search needs it.
        /// </summary>
        private void Fit(AiContext ai, bool forSearch)
        {
            double now = ai.Now;
            fitScratch.Clear();
            foreach (Objective o in objectives) if (o.Running && o.Plan != null) fitScratch.Add(o);
            if (fitScratch.Count == 0 && !forSearch) return;
            ResetProjection(ai);
            dirty = false;
            fitScratch.Sort(FitOrder);
            ChildrenFirst(fitScratch);
            foreach (Objective o in fitScratch)
            {
                projection.Snapshot();
                double last = Reserve(ai, o.Plan, apply: true);
                if (double.IsNaN(last))
                {
                    projection.Restore(keepFailures: true);
                    ClearStarts(o.Plan);
                    if (now - o.UnfitLogged >= UnfitLogSeconds)
                    {
                        o.UnfitLogged = now;
                        Objective obj = o; // locals only in the closure: capturing a parameter would allocate on every call
                        float horizon = ai.Config.Commander.GoalHorizonSeconds;
                        ai.Log.Add(now, AiLogKind.Plan, Name, o.Id, o.At, () => $"{obj}: {obj.Plan.Method.Name} doesn't fit the next {horizon:0} s; waits");
                    }
                    continue;
                }
                SetDeadline(ai, o, last);
            }
        }

        /// <summary>
        /// Moves each objective asked for by another running one (an Army for a Destroy base) just ahead of its parent, so the
        /// strength the child's plan produces is in the projection when the parent's force is fitted (v0.21.3 §4.3).
        /// </summary>
        private static void ChildrenFirst(List<Objective> list)
        {
            for (int i = 1; i < list.Count; i++)
            {
                Objective child = list[i];
                if (child.Parent == 0) continue;
                for (int j = 0; j < i; j++)
                {
                    if (list[j].Id != child.Parent || list[j].Kind == ObjectiveKind.Defend) continue;
                    list.RemoveAt(i);
                    list.Insert(j, child);
                    break;
                }
            }
        }

        /// <summary>
        /// A newly fitted objective's deadline (or one to be estimated again, <see cref="Objective.Reestimate"/>): its plan's
        /// estimated time times <c>DeadlineSlack</c>, and at least one
        /// <c>BucketSeconds</c> past the estimate: the projection places steps by the bucket (steps sharing a producer or
        /// Builders inside one bucket are all estimated from its start), so a short plan's estimate is only good to a bucket.
        /// A Defend gets none (§4.2: it ends by its "attack beaten" wait, or with the base).
        /// </summary>
        private static void SetDeadline(AiContext ai, Objective o, double last)
        {
            if (o.Kind == ObjectiveKind.Defend) return; // a Defend has none (§4.2)
            // Stall fix 3 review (I1): a deadline to be estimated again is replaced by the first fit that fits; until then the
            // one it had stands (never none, so nothing runs for ever).
            if (o.Reestimate) o.Reestimate = false;
            else if (!double.IsPositiveInfinity(o.Deadline)) return;
            double span = last - ai.Now;
            o.Deadline = ai.Now + math.max(span * ai.Config.Commander.DeadlineSlack, span + ai.Config.Commander.BucketSeconds);
        }

        /// <summary>Clears the estimates of the steps not yet under way (a plan that doesn't fit starts nothing).</summary>
        private static void ClearStarts(Plan plan)
        {
            for (int i = 0; i < plan.Steps.Count; i++)
            {
                Step s = plan.Steps[i];
                if (!s.Done && s.State != StepState.Running) { s.Start = double.NaN; s.Finish = double.NaN; s.Reserved = false; }
            }
        }

        /// <summary>
        /// Reserves a plan's steps not yet done, in order: each at the earliest time after the step it follows. A running
        /// step's money is spent: it holds only its Builders, producer and strength for what is left of its estimate. A
        /// Miner or producer it places, planned or under way, adds its income or production from its finish. A step that can't start inside the horizon is estimated only (after
        /// the step it follows) and doesn't count against the fit. Returns the last finish (estimates included), or NaN when
        /// a step that starts inside the horizon doesn't fit.
        /// </summary>
        private double Reserve(AiContext ai, Plan plan, bool apply)
        {
            double now = ai.Now;
            double last = now;
            finishes.Clear();
            for (int i = 0; i < plan.Steps.Count; i++) finishes.Add(now);
            for (int i = 0; i < plan.Steps.Count; i++)
            {
                Step s = plan.Steps[i];
                if (s.Done) continue;
                double after = s.After >= 0 && s.After < plan.Steps.Count && !plan.Steps[s.After].Done ? finishes[s.After] : now;
                double notBefore = math.max(now, after);
                if (s.State == StepState.Running)
                {
                    double end = double.IsNaN(s.Finish) ? now : math.max(now, s.Finish);
                    Needs rest = s.Needs;
                    rest.Money = 0f;
                    rest.Seconds = (float)(end - now);
                    if (rest.Builders > 0 || rest.Strength != 0f || (rest.Producer != BuildingType.None && rest.Seconds > 0f))
                        projection.TryReserve(rest, now); // best effort: it is under way either way
                    // Final review M1: a Place under way still adds what it builds from its finish (the first producer of a
                    // type is a blueprint while the plan's Produce step waits for it: without it that step found no producer
                    // and the whole plan was rolled back every think). A building that finished this think is in the
                    // finished producers or income too until its step's dispatch marks it Done (one think counted twice).
                    AddBuilt(ai, s, end);
                    finishes[i] = end;
                    last = math.max(last, end);
                    continue;
                }
                if (!projection.Within(notBefore))
                {
                    // Starts past the horizon: estimated after the step it follows, unchecked and unreserved (not a fit
                    // failure); a later think reserves it once it comes inside.
                    double estimate = notBefore + s.Needs.Seconds;
                    if (apply) { s.Start = notBefore; s.Finish = estimate; s.Reserved = false; }
                    finishes[i] = estimate;
                    last = math.max(last, estimate);
                    continue;
                }
                double start = projection.TryReserve(s.Needs, notBefore);
                if (double.IsNaN(start)) return double.NaN;
                double finish = start + s.Needs.Seconds;
                if (apply) { s.Start = start; s.Finish = finish; s.Reserved = true; }
                AddBuilt(ai, s, finish);
                finishes[i] = finish;
                last = math.max(last, finish);
            }
            return last;
        }

        /// <summary>A Place step's Miner adds its income, and its producer (not a Base) its production seconds, from <paramref name="finish"/> on.</summary>
        private void AddBuilt(AiContext ai, Step s, double finish)
        {
            if (s.Kind != StepKind.Place) return;
            if (s.Building == BuildingType.Miner) projection.AddIncome(finish, ai.Game.Resources.MiningRate);
            else if (SpawnerRules.IsProducer(s.Building) && s.Building != BuildingType.Base) projection.AddProducer(finish, s.Building);
        }

        /// <summary>
        /// v0.21.3 §5: after the fit, the Builders and Miners it wants (<see cref="BuilderNeed"/>), for the Economy's Builder
        /// request. The projection holds Builder work only when a plan was fitted this think; with none running there is none.
        /// </summary>
        private void SetBuilderTarget(AiContext ai)
        {
            AiState s = ai.State;
            bool plans = false;
            foreach (Objective o in objectives) if (o.Running && o.Plan != null) { plans = true; break; }
            int own = 0;
            foreach (AiBuilding b in ai.View.Buildings) if (b.OwnerId == ai.View.Owner && !b.Ghost) own++;
            s.BuilderTarget = BuilderNeed.Builders(ai, plans ? projection : null, 0f, own);
            s.MinerTarget = BuilderNeed.Miners(ai);
        }

        // ---- dispatch (step 6) ----

        /// <summary>
        /// Hands every ready step whose start has come (or that is under way) to the executor for its kind and takes the
        /// state it returns. A step with no executor yet waits. A finished step records how late it was against its estimate.
        /// </summary>
        private void Dispatch(AiContext ai)
        {
            double now = ai.Now;
            foreach (Objective o in objectives)
            {
                if (!o.Running || o.Plan == null) continue;
                Plan plan = o.Plan;
                foreach (Step s in plan.Steps)
                {
                    if (s.State == StepState.Done || s.State == StepState.Failed) continue;
                    bool running = s.State == StepState.Running;
                    if (!running)
                    {
                        if (!plan.Ready(s)) { s.State = StepState.Waiting; continue; }
                        s.State = StepState.Due;
                        if (!(s.Start <= now)) continue;
                    }
                    if (s.Kind == StepKind.WaitUntil)
                    {
                        // The commander owns waits: running until the condition holds (none: at once), then done.
                        if (double.IsNaN(s.Start)) s.Start = now;
                        bool holds;
                        try
                        {
                            holds = s.Until == null || s.Until(ai);
                        }
                        catch (System.Exception ex)
                        {
                            Threw(ai, o, s, null, ex);
                            continue;
                        }
                        if (holds)
                        {
                            s.State = StepState.Done;
                            s.Finish = now;
                            // Stall fix 3 review (I1): a wait that asked for its deadline to be estimated again gets it now,
                            // from the steps after it (a fit that doesn't fit keeps the deadline it had).
                            if (o.Reestimate) { Fit(ai, forSearch: false); ReserveReflexes(ai); }
                        }
                        else s.State = StepState.Running;
                        continue;
                    }
                    IStepExecutor e = ExecutorFor(s.Kind);
                    if (e == null) continue;
                    StepState r;
                    try
                    {
                        r = e.Run(ai, o, s);
                    }
                    catch (System.Exception ex)
                    {
                        Threw(ai, o, s, e, ex);
                        continue;
                    }
                    if (r == StepState.Failed) s.Fails++;
                    s.State = r;
                    if (r == StepState.Done && !double.IsNaN(s.Finish))
                    {
                        if (StepLateness.Count >= LatenessKept) StepLateness.RemoveAt(0);
                        StepLateness.Add((float)(now - s.Finish));
                    }
                }
            }
        }

        /// <summary>Exceptions steps threw so far (their condition or their executor); each failed its step (final review I2; dev reads).</summary>
        public int StepThrows => stepFaults.Count;

        private FaultLog stepFaults;

        /// <summary>
        /// Final review I2: a step whose condition or executor threw fails, through the usual path (the plan check redoes it
        /// up to <see cref="StepFailLimit"/> times, then switches method), so one bug costs a step, not the seat's think. Its
        /// executor lets go of whatever the step held (best effort: the throw left it unknown), so a redo starts clean. The
        /// log line names the objective and the step, rate-limited across the commander's steps (<see cref="FaultLog"/>).
        /// </summary>
        private void Threw(AiContext ai, Objective o, Step s, IStepExecutor executor, System.Exception ex)
        {
            s.Fails++;
            s.State = StepState.Failed;
            System.Exception released = null;
            if (executor != null)
            {
                try { executor.Release(ai, o, s); }
                catch (System.Exception rex) { released = rex; }
            }
            string step = $"{s.Kind} {s.Text}";
            if (stepFaults.Due(ai.Now, out int skipped))
            {
                AiBrain.LogFault($"AI {ai.Owner} {Name} step {step} of {o} ({o.Plan?.Method.Name})", stepFaults.Count, skipped, ex);
                if (released != null) AiBrain.LogFault($"AI {ai.Owner} {Name} release of step {step} of {o}", stepFaults.Count, skipped, released);
            }
            ai.Log.Add(ai.Now, AiLogKind.Repair, Name, o.Id, o.At, $"{o}: {step} threw {ex.GetType().Name} (failed {s.Fails})");
        }

        /// <summary>The registered executor that carries out steps of this kind, or null.</summary>
        private IStepExecutor ExecutorFor(StepKind kind)
        {
            foreach (IStepExecutor e in executors) if (e.Handles(kind)) return e;
            return null;
        }
    }
}
