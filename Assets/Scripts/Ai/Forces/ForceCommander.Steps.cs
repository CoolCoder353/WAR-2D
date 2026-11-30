using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §6.4: the force commander as the executor of <c>FormForce</c> and <c>Move</c> (the Army manager carries out
    /// <c>Attack</c> with the forces made here). One force per objective's <c>FormForce</c> (its share key keeps it across a
    /// method switch); its <c>Handle</c> is the force's id, which the steps after it, and the Destroy base's "stronger
    /// there" check, find it by. A Defend's Recall names its force (<c>ForceId</c>) and takes it over while it runs.
    /// <list type="bullet">
    /// <item><b>FormForce</b>: free units (in no force, not scouting or answering an alarm), nearest its spot first, up to
    /// <c>Needs.Strength</c> of fight-model value. A Raid or Post takes fast units (move speed at least <c>RaidMinSpeed</c>)
    /// while they are enough for its strength (else any unit); every kind but Main and Response keeps a third of the free units home (part 3's rule); Main keeps
    /// <c>HomeGuardShare</c> home after a threat at its base (<c>HomeGuardSeconds</c>). Done once it has the strength, or
    /// once it has units and no free unit is left to take (it goes with what the pool had); it tops up meanwhile.</item>
    /// <item><b>Move</b>: the staging march to <c>At</c> (<see cref="March"/>: <c>StageShare</c>, <c>StageMinShare</c>,
    /// <c>MarchSlack</c>, stragglers let go), an attack-move, or a move when <c>At</c> is home. Done once it is there
    /// (the staging rules decide that its centre is); Failed when nobody reached it, when it retreats from a fight it is
    /// losing (<c>RetreatAdvantage</c>, on attentive thinks, with the Timing mistake), when its force is taken over by a
    /// Recall, or when its force is lost (then its FormForce forms a new one before the step is tried again).</item>
    /// </list>
    /// Between steps a force's kind decides what it does: a Post holds its spot and denies it (part 3's posts), a Guard
    /// stays at its post, a retreating force walks home (<c>RetreatSeconds</c>, or until half of it is there). A force is let
    /// go (back to the gathering point) when its objective ends, when its plan no longer has it, or when a later force of
    /// its plan formed and no step left needs it; a Recall's hold ends with the Recall.
    /// </summary>
    public sealed partial class ForceCommander
    {
        private readonly HashSet<int> backline = new HashSet<int>();
        private readonly Dictionary<int, March> marches = new Dictionary<int, March>();
        /// <summary>Free units a FormForce may take: id, distance² to its spot, to the gathering point, fast, value.</summary>
        private readonly List<(int id, float d, float g, bool fast, float v)> candidates = new List<(int, float, float, bool, float)>(128);
        private static readonly System.Comparison<(int id, float d, float g, bool fast, float v)> NearSpot = (a, b) => a.d.CompareTo(b.d);
        private static readonly System.Comparison<(int id, float d, float g, bool fast, float v)> NearGather = (a, b) => a.g.CompareTo(b.g);
        private static readonly System.Predicate<(int id, float d, float g, bool fast, float v)> Slow = x => !x.fast;
        private readonly List<int> dropped = new List<int>(32);
        private int nextMarch = 1;
        private double refreshed = double.NaN;

        /// <summary>Plan forces that retreated from a losing fight on the march (dev reads).</summary>
        public int MarchRetreats { get; private set; }

        /// <inheritdoc/>
        public bool Handles(StepKind kind) => kind == StepKind.FormForce || kind == StepKind.Move;

        /// <inheritdoc/>
        public StepState Run(AiContext ai, Objective o, Step s)
        {
            if (ai.View == null || ai.State == null || ai.View.State != GameState.Playing || !ai.State.HasHq) return StepState.Running;
            bool pool = ai.ArmyPool;
            ai.ArmyPool = true; // its orders are army orders, whoever dispatched them
            try
            {
                Refresh(ai);
                return s.Kind == StepKind.FormForce ? RunForm(ai, o, s) : RunMove(ai, o, s);
            }
            finally { ai.ArmyPool = pool; }
        }

        /// <inheritdoc/>
        public void Release(AiContext ai, Objective o, Step s)
        {
            if (s.Kind == StepKind.FormForce)
            {
                // Still forming when its objective ended or switched: the part-formed force goes back.
                ForceGroup f = ById(s.Handle);
                if (f != null && f.Objective == o.Id) Disband(ai, f, "its objective let go of it while forming");
                return;
            }
            marches.Remove(s.Handle);
            Untake(ForceIdOf(o, s), o.Id);
        }

        /// <summary>
        /// The one proposal key of a force's whole-force orders (its Moves, its attack's stage, march and engage orders, a
        /// retreat, its release), so the latest order replaces a waiting one, as part 3's single Army key did.
        /// </summary>
        internal static int OrderKey(ForceGroup f) => AiKeys.Of(AiKeys.Army, 7000 + f.Id);

        // ---- lookups (the Army manager and the assumptions use these too) ----

        /// <summary>The force it runs with this id, or null.</summary>
        public ForceGroup ById(int id)
        {
            if (id == 0) return null;
            foreach (ForceGroup f in forces) if (f.Id == id) return f;
            return null;
        }

        /// <summary>
        /// The force a Move or Attack step drives: its <c>ForceId</c> when it names one (a Recall), else the force of the
        /// <c>FormForce</c> it follows in its plan (<see cref="FormStepOf"/>); 0 when that has made none.
        /// </summary>
        public static int ForceIdOf(Objective o, Step s)
        {
            if (s.ForceId != 0) return s.ForceId;
            Step form = FormStepOf(o, s);
            return form != null ? form.Handle : 0;
        }

        /// <summary>
        /// The <c>FormForce</c> a step follows in its objective's plan (walking back the steps it comes after), else the plan's
        /// FormForce under <c>ShareKeys.Force(o.Id)</c>; null when there is none.
        /// </summary>
        public static Step FormStepOf(Objective o, Step s)
        {
            Plan plan = o?.Plan;
            if (plan == null) return null;
            if (plan.Steps.Contains(s))
                for (int i = s.After, guard = 0; i >= 0 && i < plan.Steps.Count && guard < plan.Steps.Count; guard++)
                {
                    Step p = plan.Steps[i];
                    if (p.Kind == StepKind.FormForce) return p;
                    i = p.After;
                }
            return Assumptions.FormStep(o);
        }

        // ---- the per-think upkeep ----

        /// <summary>Once a think (whoever asks first: a step or its own think): drops dead units from every force.</summary>
        internal void Refresh(AiContext ai)
        {
            if (refreshed == ai.Now) return;
            refreshed = ai.Now;
            alive.Clear();
            foreach (int i in ai.State.Combat) alive.Add(ai.View.OwnUnits[i].Id);
            foreach (ForceGroup f in forces) f.Units.RemoveWhere(id => !alive.Contains(id));
        }

        /// <summary>An objective's force each think: let go when nothing needs it, its squad, and its kind's idle behaviour.</summary>
        private void Maintain(AiContext ai, TeamView view, AiState state, ForceGroup f)
        {
            if (Unneeded(ai, f, out string why)) { f.Text = why; ended.Add(f); return; }
            f.Strength = AiForces.Own(ai, f.Units).Value;
            if (f.SquadDirty && f.Squad > 0 && f.Units.Count > 0)
            {
                ids.Clear();
                ids.AddRange(f.Units);
                ai.Propose(AiPriority.Normal + 1f, AiAction.AssignSquad(f.Squad, ids), AiKeys.Of(AiKeys.Army, 8000 + f.Squad));
                f.SquadDirty = false;
            }
            if (f.DrivenAt == ai.Now) return; // a step drove it this think
            if (f.Stage == ForceStage.Return)
            {
                if (ReturnOver(ai, f)) { f.Stage = ForceStage.Wait; f.Since = ai.Now; f.Text = "back from a retreat"; }
                return;
            }
            if (!f.HasStation || f.Units.Count == 0) return;
            if (f.Kind == ForceKind.Post) HoldPost(ai, view, f);
            else if (f.Kind == ForceKind.Guard) HoldGuard(ai, view, state, f);
        }

        /// <summary>
        /// True when an objective's force should go: its objective (and any Recall holding it) ended; its plan no longer has
        /// it; a later force of its plan is forming or formed and no step left drives it; or it is empty and formed (the
        /// next step on it forms a new one). Kept while its objective is between methods (the next may keep it).
        /// </summary>
        private bool Unneeded(AiContext ai, ForceGroup f, out string why)
        {
            why = "";
            CommanderManager c = ai.Commander;
            if (c == null) return false;
            Objective owner = null, taker = null;
            IReadOnlyList<Objective> all = c.All;
            for (int i = 0; i < all.Count; i++)
            {
                if (!all[i].Running) continue;
                if (all[i].Id == f.Objective) owner = all[i];
                if (f.TakenBy != 0 && all[i].Id == f.TakenBy) taker = all[i];
            }
            if (f.TakenBy != 0 && taker == null) f.TakenBy = 0;
            if (taker != null) return false;
            if (owner == null) { why = "its objective ended"; return true; }
            Plan plan = owner.Plan;
            if (plan == null) return false;
            int index = -1;
            for (int i = 0; i < plan.Steps.Count; i++)
                if (plan.Steps[i].Kind == StepKind.FormForce && plan.Steps[i].Handle == f.Id) { index = i; break; }
            if (index < 0) { why = "its plan no longer has it"; return true; }
            Step form = plan.Steps[index];
            if (f.Units.Count == 0 && form.Done) { why = "no units left"; return true; }
            // A force carried over a method switch (KeepDone) becomes the new method's kind (a Raid's force for a Post).
            f.Kind = KindFor(owner, form);
            bool later = false;
            for (int i = index + 1; i < plan.Steps.Count; i++)
            {
                Step s = plan.Steps[i];
                if (s.Kind == StepKind.FormForce && (s.Done || s.State == StepState.Running)) later = true;
            }
            if (later && !Used(owner, f, index)) { why = "a later force of its plan took over"; return true; }
            return false;
        }

        /// <summary>True when a Move or Attack of <paramref name="o"/>'s plan after its FormForce at <paramref name="index"/> that isn't done drives <paramref name="f"/>.</summary>
        private static bool Used(Objective o, ForceGroup f, int index)
        {
            Plan plan = o.Plan;
            for (int i = index + 1; i < plan.Steps.Count; i++)
            {
                Step s = plan.Steps[i];
                if ((s.Kind == StepKind.Move || s.Kind == StepKind.Attack) && !s.Done && ForceIdOf(o, s) == f.Id) return true;
            }
            return false;
        }

        /// <summary>
        /// Review I1: true when <paramref name="f"/> is a force of <paramref name="o"/>'s (a Starve method's expansion strike)
        /// whose work is done (formed, no step left that drives it) and no Recall holds: its units are free for the
        /// objective's main force (it is let go once that forms).
        /// </summary>
        internal static bool DoneWith(Objective o, ForceGroup f)
        {
            if (o?.Plan == null || f == null || f.Objective != o.Id || f.TakenBy != 0 || f.Kind == ForceKind.Main) return false;
            Plan plan = o.Plan;
            for (int i = 0; i < plan.Steps.Count; i++)
                if (plan.Steps[i].Kind == StepKind.FormForce && plan.Steps[i].Handle == f.Id) return plan.Steps[i].Done && !Used(o, f, i);
            return false;
        }

        // ---- FormForce ----

        private StepState RunForm(AiContext ai, Objective o, Step s)
        {
            ForceGroup f = ById(s.Handle);
            if (f == null || f.Objective != o.Id)
            {
                f = new ForceGroup
                {
                    Id = nextId++, Kind = KindFor(o, s), Objective = o.Id, Target = o.At, TargetId = o.Target, TargetOwner = o.Owner,
                    Since = ai.Now, Stage = ForceStage.Gather, Stage2 = (float2)s.At + 0.5f,
                };
                f.Squad = FreeSquad();
                f.Text = "forming";
                forces.Add(f);
                s.Handle = f.Id;
                Formed.TryGetValue(f.Kind, out int n);
                Formed[f.Kind] = n + 1;
            }
            float wanted = math.max(1f, math.isfinite(s.Needs.Strength) ? s.Needs.Strength : 1f);
            f.Wanted = wanted;
            f.DrivenAt = ai.Now;
            int before = f.Units.Count;
            bool spent = Fill(ai, f, (float2)s.At + 0.5f, wanted, o);
            f.Strength = AiForces.Own(ai, f.Units).Value;
            foreach (int id in f.Units) ai.State.Tasked.Add(id);
            if (f.Units.Count != before) f.SquadDirty = true;
            bool formed = f.Strength >= wanted || (spent && f.Units.Count > 0 && f.Strength >= wanted * SpentShare(ai, f));
            if (formed)
            {
                f.Stage = ForceStage.Wait;
                f.Text = "formed";
                ForceGroup shown = f;
                ai.Log.Add(ai.Now, AiLogKind.Force, "Forces", f.Id, o.At, () => $"{shown.Kind} force {shown.Id} for objective {shown.Objective}: {shown.Units.Count} units ({shown.Strength:0} of {shown.Wanted:0} wanted)");
                return StepState.Done;
            }
            return StepState.Running;
        }

        /// <summary>
        /// The share of its wanted strength a force must have to go when the pool is spent: a Destroy base's Main force
        /// <c>RetreatAdvantage</c> / <c>AttackAdvantage</c> (under that it would be past its retreat line on arrival, so it
        /// waits for the units being made); any other force goes with what the pool had (0).
        /// </summary>
        private static float SpentShare(AiContext ai, ForceGroup f) =>
            f.Kind == ForceKind.Main ? math.max(0f, ai.Policy.RetreatAdvantage) / math.max(1e-3f, ai.Policy.AttackAdvantage) : 0f;

        /// <summary>The kind of force an objective's FormForce makes.</summary>
        private static ForceKind KindFor(Objective o, Step s)
        {
            if (ShareKeys.IsForceFor(s.ShareKey)) return ForceKind.Raid; // a Starve method's expansion strike
            return o.Kind switch
            {
                ObjectiveKind.DestroyBase => ForceKind.Main,
                ObjectiveKind.Strike => o.Plan?.Method is StrikePost ? ForceKind.Post : ForceKind.Raid,
                ObjectiveKind.Defend => ForceKind.Response,
                ObjectiveKind.HoldLane => ForceKind.Guard,
                ObjectiveKind.Know => ForceKind.Probe,
                _ => ForceKind.Raid,
            };
        }

        /// <summary>
        /// Adds free units to a force, nearest <paramref name="at"/> first, until it has <paramref name="wanted"/>; true when
        /// the pool is spent (no free unit it may take is left). A main force also takes the units of its objective's forces
        /// whose work is done (<see cref="DoneWith"/>: a Starve strike's, review I1: its whole free army goes).
        /// </summary>
        private bool Fill(AiContext ai, ForceGroup f, float2 at, float wanted, Objective o = null)
        {
            AiState state = ai.State;
            TeamView view = ai.View;
            float have = AiForces.Own(ai, f.Units).Value;
            if (have >= wanted) return false;
            bool main = f.Kind == ForceKind.Main;
            bool fastWanted = f.Kind == ForceKind.Raid || f.Kind == ForceKind.Post;
            float minSpeed = ai.Policy.RaidMinSpeed;
            float2 gather = state.HasGatherPoint ? (float2)state.GatherPoint + 0.5f : state.Home;
            candidates.Clear();
            int fastCount = 0;
            foreach (int i in state.Combat)
            {
                AiUnit u = view.OwnUnits[i];
                if (!main && (u.Type == UnitType.Bomber || u.Type == UnitType.Digger)) continue;
                if (state.Scouts.Contains(u.Id) || state.Responding.Contains(u.Id)) continue;
                ForceGroup other = Of(u.Id);
                if (other != null ? !(main && other != f && DoneWith(o, other)) : state.Tasked.Contains(u.Id)) continue;
                UnitConfig c = state.UnitOf(u.Type);
                bool fast = c != null && c.MoveSpeed >= minSpeed;
                if (fast) fastCount++;
                // Its value as the fight model counts it (Force.Value: cost × health share), so the sum is what Own would give.
                candidates.Add((u.Id, math.distancesq(u.Position, at), math.distancesq(u.Position, gather), fast, StrengthEstimate.Of(ai.Game, u)));
            }
            // A raid or a post takes its fast units while they are enough for it (stall 2, G2: with fewer, one Scout went alone
            // while Tanks stood by); else any unit.
            if (fastWanted && fastCount > 0)
            {
                float fast = 0f;
                foreach (var c in candidates) if (c.fast) fast += c.v;
                if (have + fast >= wanted) candidates.RemoveAll(Slow);
            }
            if (candidates.Count == 0) return true;
            int most = candidates.Count;
            if (main) KeepHomeGuard(ai);
            else if (f.Kind != ForceKind.Response)
            {
                // Part 3's rule: at least a third of the free units stay home (the guard and the next force).
                most = (candidates.Count + f.Units.Count) * 2 / 3 - f.Units.Count;
                if (f.Units.Count == 0) most = math.max(1, most);
            }
            if (candidates.Count == 0 || most <= 0) return true;
            candidates.Sort(NearSpot);
            int added = 0;
            foreach (var c in candidates)
            {
                if (have >= wanted || added >= most) break;
                Of(c.id)?.Units.Remove(c.id); // from its objective's done strike force
                f.Units.Add(c.id);
                added++;
                have += c.v;
            }
            return added >= candidates.Count || added >= most;
        }

        /// <summary>
        /// After a threat at its base (within <c>HomeGuardSeconds</c>), the candidates nearest its gathering point worth
        /// <c>HomeGuardShare</c> of them all stay home (AI overhaul §3.5); at least one is left to go.
        /// </summary>
        private void KeepHomeGuard(AiContext ai)
        {
            AiPolicyConfig policy = ai.Policy;
            if (policy.HomeGuardShare <= 0f || ai.Now - ai.Board.LastBaseThreat > policy.HomeGuardSeconds || candidates.Count < 2) return;
            float total = 0f;
            foreach (var c in candidates) total += c.v;
            candidates.Sort(NearGather);
            float kept = 0f, keep = total * policy.HomeGuardShare;
            int k = 0;
            while (k < candidates.Count - 1 && kept < keep) kept += candidates[k++].v;
            candidates.RemoveRange(0, k);
        }

        /// <summary>
        /// A lost force's step is tried again with a new one: the FormForce it follows is due again (the empty force goes).
        /// Not for a Recall's steps (they name a force they don't form).
        /// </summary>
        internal void ReForm(AiContext ai, Objective o, Step s)
        {
            if (s.ForceId != 0) return;
            Step form = FormStepOf(o, s);
            if (form == null) return;
            ForceGroup f = ById(form.Handle);
            if (f != null && f.Units.Count == 0) forces.Remove(f);
            form.Handle = 0;
            form.State = StepState.Due;
        }

        // ---- Move ----

        private StepState RunMove(AiContext ai, Objective o, Step s)
        {
            int forceId = ForceIdOf(o, s);
            ForceGroup f = ById(forceId);
            marches.TryGetValue(s.Handle, out March march);
            if (f == null || f.Units.Count == 0)
            {
                marches.Remove(s.Handle);
                ReForm(ai, o, s);
                return StepState.Failed;
            }
            if (!Drive(f, o, s))
            {
                marches.Remove(s.Handle);
                // A Recall holds its force: the objective's own Move waits (no failure) and marches anew once it comes back;
                // another Recall's step can't have it.
                return s.ForceId != 0 ? StepState.Failed : StepState.Running;
            }
            f.DrivenAt = ai.Now;
            AiPlayConfig play = ai.Config.Play;
            bool home = math.distancesq((float2)s.At + 0.5f, ai.State.Home) <= play.BaseRadius * play.BaseRadius;
            int key = OrderKey(f);
            if (home) backline.Clear(); else Backline.Collect(ai, f.Units, backline);
            if (march == null)
            {
                // A retreating force gets home before it sets off again (unless home is where it goes).
                if (f.Stage == ForceStage.Return && !home && !ReturnOver(ai, f)) return StepState.Running;
                march = new March();
                s.Handle = nextMarch++;
                marches[s.Handle] = march;
                march.Begin(ai, f.Units, Centre(ai.View, f), s.At, home ? OrderKind.Move : OrderKind.AttackMove, play.MarchSeconds, AiPriority.High, key, home ? null : backline);
                f.Stage = ForceStage.March;
                f.Since = ai.Now;
                f.HasStation = false;
                f.Text = $"to {s.At.x},{s.At.y}";
                if (Commits(o)) o.Committed = true;
            }
            float2 centre = Centre(ai.View, f);
            if (!home && Losing(ai, f, centre))
            {
                marches.Remove(s.Handle);
                Retreat(ai, f, "losing its fight on the march");
                MarchRetreats++;
                return StepState.Failed;
            }
            March.Result r = march.Tick(ai, f.Units, dropped, AiPriority.Normal, key, home ? null : backline);
            if (dropped.Count > 0)
            {
                f.SquadDirty = true;
                ai.Brain?.Manager<ArmyManager>()?.LetGo(ai, dropped, AiKeys.Of(AiKeys.Army, 7500 + f.Id));
            }
            if (march.Order == OrderKind.AttackMove && f.Units.Count > 0) UnitControl.Fight(ai, ai.View, ai.State, f.Units, centre, AiKeys.Of(AiKeys.Focus, 500 + f.Id));
            if (!home && backline.Count > 0) Backline.Keep(ai, f.Units, Backline.FrontCentre(ai, f.Units, centre), (float2)s.At + 0.5f, f.Id);
            switch (r)
            {
                case March.Result.Arrived:
                    marches.Remove(s.Handle);
                    f.Stage = ForceStage.Wait;
                    f.Since = ai.Now;
                    f.Station = s.At;
                    f.HasStation = true;
                    Arrived(f);
                    f.Text = $"at {s.At.x},{s.At.y}";
                    return StepState.Done;
                case March.Result.NotReached:
                    marches.Remove(s.Handle);
                    f.Stage = ForceStage.Wait;
                    f.Text = $"didn't reach {s.At.x},{s.At.y} in {march.Limit:0} s";
                    return StepState.Failed;
                case March.Result.Lost:
                    marches.Remove(s.Handle);
                    ReForm(ai, o, s);
                    return StepState.Failed;
                default:
                    return StepState.Running;
            }
        }

        /// <summary>
        /// Whether this step may drive the force: a Recall's step (it names the force) takes it over; its own objective's steps
        /// wait while a Recall holds it.
        /// </summary>
        internal static bool Drive(ForceGroup f, Objective o, Step s)
        {
            if (s.ForceId != 0)
            {
                if (f.TakenBy == 0 || f.TakenBy == o.Id) { f.TakenBy = o.Id; return true; }
                return false;
            }
            return f.TakenBy == 0 || f.TakenBy == o.Id;
        }

        /// <summary>A Recall that ended lets go of the force it took.</summary>
        private void Untake(int forceId, int objective)
        {
            ForceGroup f = ById(forceId);
            if (f != null && f.TakenBy == objective) f.TakenBy = 0;
        }

        /// <summary>A force on its way to the enemy commits its objective (it can't be outscored then, §6.1).</summary>
        internal static bool Commits(Objective o) => o.Kind == ObjectiveKind.DestroyBase || o.Kind == ObjectiveKind.Strike || o.Kind == ObjectiveKind.Know;

        /// <summary>
        /// Part 3's retreat rule for a force on the move: on attentive thinks, with retreats in its difficulty, the enemy it
        /// sees near it beats its units within two army radii under <c>RetreatAdvantage</c>; a Timing mistake misses it.
        /// </summary>
        private static bool Losing(AiContext ai, ForceGroup f, float2 centre)
        {
            if (!ai.Difficulty.Retreats || !ai.Attentive) return false;
            AiPlayConfig play = ai.Config.Play;
            Force theirs = AiForces.EnemyNear(ai, centre, play.ArmyRadius);
            if (theirs.Empty) return false;
            Force ours = AiForces.Own(ai, f.Units, centre, 2f * play.ArmyRadius);
            return AiForces.Advantage(ai, ours, theirs) < ai.Difficulty.RetreatAdvantage && !ai.Mistake(AiMistake.Timing, "retreat check missed");
        }

        /// <summary>A force pulls back to the gathering point (a retreat outranks routine orders).</summary>
        internal void Retreat(AiContext ai, ForceGroup f, string why)
        {
            f.Stage = ForceStage.Return;
            f.Since = ai.Now;
            f.HasStation = false;
            f.Text = why;
            ids.Clear();
            ids.AddRange(f.Units);
            int2 to = ai.State.HasGatherPoint ? ai.State.GatherPoint : (int2)math.floor(ai.State.Home);
            if (ids.Count > 0) ai.Propose(AiPriority.High + 5f, AiAction.OrderUnits(ids, OrderKind.Move, to), OrderKey(f));
            ForceGroup shown = f;
            ai.Log.Add(ai.Now, AiLogKind.Force, "Forces", f.Id, f.Target, () => $"{shown.Kind} force {shown.Id} retreats: {shown.Text}");
        }

        /// <summary>A retreat is over after <c>RetreatSeconds</c>, or once half the force is at the gathering point.</summary>
        internal bool ReturnOver(AiContext ai, ForceGroup f)
        {
            if (ai.Now - f.Since > ai.Config.Play.RetreatSeconds) return true;
            float2 g = ai.State.HasGatherPoint ? (float2)ai.State.GatherPoint + 0.5f : ai.State.Home;
            float r2 = ai.Config.Play.ArmyRadius * ai.Config.Play.ArmyRadius;
            int home = 0;
            foreach (AiUnit u in ai.View.OwnUnits) if (f.Units.Contains(u.Id) && math.distancesq(u.Position, g) <= r2) home++;
            return home * 2 >= f.Units.Count;
        }

        /// <summary>Units join a force (the Army's reinforcements); they become its squad's.</summary>
        internal void Add(ForceGroup f, List<int> units)
        {
            foreach (int id in units) f.Units.Add(id);
            f.SquadDirty = true;
        }

        /// <summary>Lets an objective's force go now (its units back to the gathering point).</summary>
        private void Disband(AiContext ai, ForceGroup f, string why)
        {
            if (!forces.Contains(f)) return;
            f.Text = why;
            Release(ai, f);
        }

        // ---- between steps ----

        /// <summary>
        /// A post (part 3's posts) holds its spot: from a fight it is losing it falls back; else it
        /// attack-moves onto the enemy Builder, blueprint or Miner it sees nearest the spot within <c>PostRadius</c>, and
        /// units that strayed come back.
        /// </summary>
        private void HoldPost(AiContext ai, TeamView view, ForceGroup f)
        {
            float2 site = (float2)f.Station + 0.5f;
            float radius = ai.Config.Warpath.PostRadius;
            Force ours = AiForces.Own(ai, f.Units);
            Force theirs = AiForces.EnemyNear(ai, site, radius + ai.Config.Play.ArmyRadius * 0.5f);
            if (!theirs.Empty && AiForces.Advantage(ai, ours, theirs) < 1f)
            {
                Retreat(ai, f, "its post is lost");
                return;
            }
            UnitControl.Fight(ai, view, ai.State, f.Units, site, AiKeys.Of(AiKeys.Focus, 500 + f.Id));
            KeepBackline(ai, f, site);
            if (ai.Now - f.OrderedAt < ai.Config.Play.OrderSeconds) return;
            int2 goal = f.Station;
            float best = float.MaxValue, r2 = radius * radius;
            foreach (AiUnit u in view.OtherUnits)
            {
                if (!view.IsEnemy(u.OwnerId) || u.Type != UnitType.Builder) continue;
                float d = math.distancesq(u.Position, site);
                if (d <= r2 && d < best) { best = d; goal = (int2)math.floor(u.Position); }
            }
            if (best == float.MaxValue)
                foreach (AiBuilding b in view.Buildings)
                {
                    if (b.Ghost || !view.IsEnemy(b.OwnerId) || (b.Progress >= 100 && b.Type != BuildingType.Miner)) continue;
                    float d = math.distancesq((float2)b.Anchor, site);
                    if (d <= r2 && d < best) { best = d; goal = b.Anchor; }
                }
            bool attack = best < float.MaxValue;
            ids.Clear();
            foreach (AiUnit u in view.OwnUnits)
                if (f.Units.Contains(u.Id) && !backline.Contains(u.Id) && (attack || (!u.HasOrder && math.distancesq(u.Position, site) > r2 * 0.25f))) ids.Add(u.Id);
            if (ids.Count == 0) return;
            ai.Propose(AiPriority.Normal - 2f, AiAction.OrderUnits(ids, OrderKind.AttackMove, goal), OrderKey(f));
            f.OrderedAt = ai.Now;
            f.Text = attack ? $"denying {goal.x},{goal.y}" : $"holding {f.Station.x},{f.Station.y}";
        }

        /// <summary>Collects the force's backline into the scratch set and keeps it at its stand-off behind <paramref name="site"/>, facing away from home.</summary>
        private void KeepBackline(AiContext ai, ForceGroup f, float2 site)
        {
            Backline.Collect(ai, f.Units, backline);
            if (backline.Count == 0) return;
            float2 outward = site + math.normalizesafe(site - ai.State.Home) * ai.Config.Play.ArmyRadius;
            Backline.Keep(ai, f.Units, Backline.FrontCentre(ai, f.Units, site), outward, f.Id);
        }

        /// <summary>A guard stays at its post: units without an order farther than an army radius come back; its fights get unit control.</summary>
        private void HoldGuard(AiContext ai, TeamView view, AiState state, ForceGroup f)
        {
            float2 post = (float2)f.Station + 0.5f;
            UnitControl.Fight(ai, view, state, f.Units, post, AiKeys.Of(AiKeys.Focus, 500 + f.Id));
            KeepBackline(ai, f, post);
            if (ai.Now - f.OrderedAt < ai.Config.Play.OrderSeconds) return;
            float r2 = ai.Config.Play.ArmyRadius * ai.Config.Play.ArmyRadius;
            ids.Clear();
            foreach (AiUnit u in view.OwnUnits)
                if (f.Units.Contains(u.Id) && !backline.Contains(u.Id) && !u.HasOrder && math.distancesq(u.Position, post) > r2) ids.Add(u.Id);
            if (ids.Count == 0) return;
            ai.Propose(AiPriority.Normal - 2f, AiAction.OrderUnits(ids, OrderKind.AttackMove, f.Station), OrderKey(f));
            f.OrderedAt = ai.Now;
        }
    }
}
