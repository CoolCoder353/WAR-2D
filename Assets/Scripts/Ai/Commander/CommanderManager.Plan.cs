using System.Collections.Generic;
using Config;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.1 steps 3 and 4, §6.3: spending the think's plan steps on methods and plan checks.</summary>
    public sealed partial class CommanderManager
    {
        /// <summary>Times a step may fail and be redone in place before it counts as a broken assumption.</summary>
        private const int StepFailLimit = 3;

        private static readonly System.Comparison<Objective> QueueOrder = (a, b) =>
        {
            int ra = QueueRank(a), rb = QueueRank(b);
            if (ra != rb) return ra.CompareTo(rb);
            bool pa = a.Plan == null, pb = b.Plan == null;
            if (pa != pb) return pa ? -1 : 1; // within Defend: without a plan first
            int c = pa ? b.Started.CompareTo(a.Started) : a.Checked.CompareTo(b.Checked); // newest first; oldest checked first
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        };

        private readonly List<Objective> queue = new List<Objective>(16);
        private readonly List<IMethod> candidates = new List<IMethod>(8);
        private readonly List<float> weights = new List<float>(8);

        private static int QueueRank(Objective o) => o.Kind == ObjectiveKind.Defend ? 0 : o.Plan == null ? 1 : 2;

        /// <summary>
        /// Spends this think's plan steps (<c>PlanSteps</c>): Defend first, then objectives without a plan (newest first,
        /// one step per method tried), then running plans checked oldest first (one step each). What the budget doesn't
        /// reach waits for the next think; an unchecked plan carries on unchanged.
        /// </summary>
        private void SpendPlanSteps(AiContext ai)
        {
            int budget = System.Math.Max(1, ai.Difficulty.PlanSteps);
            int spent = 0;
            queue.Clear();
            foreach (Objective o in objectives) if (o.Running) queue.Add(o);
            queue.Sort(QueueOrder);
            foreach (Objective o in queue)
            {
                if (spent >= budget) break;
                if (!o.Running) continue;
                if (o.Plan == null) spent += TryMethods(ai, o, budget - spent);
                else
                {
                    spent++;
                    Check(ai, o);
                }
            }
            StepsSpentLastThink = spent;
        }

        /// <summary>
        /// Looks for a plan: the methods for its kind that apply and haven't failed it, best weight first (a Choice slip picks
        /// among the top three). Each is built (keeping steps done under the plan it replaces) and the first that fits the
        /// projection before the deadline is kept. When none fits the best built waits unfitted; when no method can be used
        /// at all the objective ends NoMethod. Returns the plan steps it used (at most <paramref name="allowance"/>; a
        /// search cut short goes on next think with the methods not yet tried).
        /// </summary>
        private int TryMethods(AiContext ai, Objective o, int allowance)
        {
            candidates.Clear();
            weights.Clear();
            IReadOnlyList<IMethod> methods = Methods.For(o.Kind);
            for (int k = 0; k < methods.Count; k++)
            {
                IMethod m = methods[k];
                if (o.Failed.Contains(m.Name) || o.Tried.Contains(m.Name) || !m.Applies(ai, o)) continue;
                float w = m.Weight(ai, o);
                int at = 0;
                while (at < weights.Count && weights[at] >= w) at++;
                candidates.Insert(at, m);
                weights.Insert(at, w);
            }

            int used = 0;
            while (candidates.Count > 0 && used < allowance)
            {
                int pick = 0;
                if (candidates.Count > 1 && CanSlip(ai, AiMistake.Choice) && ai.Mistake(AiMistake.Choice, $"method for {o}")) pick = PickTop(ai, candidates.Count, i => weights[i]);
                IMethod m = candidates[pick];
                candidates.RemoveAt(pick);
                weights.RemoveAt(pick);
                used++;
                o.Tried.Add(m.Name);
                Plan p = m.Build(ai, o);
                if (p == null || p.Steps.Count == 0) continue;
                p.KeepDone(o.Replaced);
                if (FitsNew(ai, o, p))
                {
                    Adopt(ai, o, p, fits: true);
                    return used;
                }
                o.Waiting ??= p;
            }
            if (candidates.Count > 0) return used; // out of plan steps: the search goes on next think

            if (o.Waiting != null)
            {
                Adopt(ai, o, o.Waiting, fits: false);
                dirty = true; // step 5 tries it in the projection and counts the failure
            }
            else End(ai, o, ObjectiveEnd.NoMethod);
            return used;
        }

        /// <summary>Makes a plan the objective's own.</summary>
        private void Adopt(AiContext ai, Objective o, Plan p, bool fits)
        {
            o.Plan = p;
            o.Replaced = null;
            o.Waiting = null;
            o.Tried.Clear();
            o.Checked = ai.Now;
            ai.Log.Add(ai.Now, AiLogKind.Method, Name, o.Id, o.At, () => $"{o}: {p.Method.Name}{(fits ? "" : " (waits: doesn't fit yet)")}");
        }

        /// <summary>
        /// Checks a running plan (one plan step): a Skip slip leaves it unchecked this think. A broken assumption is
        /// tolerated while a Commit slip's grace lasts; else the method is switched. A failed step is redone in place up to
        /// <see cref="StepFailLimit"/> times, then counts as broken.
        /// </summary>
        private void Check(AiContext ai, Objective o)
        {
            if (CanSlip(ai, AiMistake.Skip) && ai.Mistake(AiMistake.Skip, o.ToString(), windowed: false)) return;
            double now = ai.Now;
            o.Checked = now;
            Plan plan = o.Plan;
            string broken = null, cause = null;
            // Stall 2 (G3): before its main force forms, a Destroy base's plan is resized to what the attack needs now (the
            // enemy it believes in grew, or the idle clock lowered the advantage it wants), and a "stronger there" break then
            // is no failed method: it waits for its army. A method fails for good only once its force formed and engaged.
            bool preForm = o.Kind == ObjectiveKind.DestroyBase && Assumptions.FormStep(o) is Step form && !form.Done;
            if (preForm && DestroyBaseMethod.Resize(ai, o))
            {
                dirty = true; // refitted at its new size (not a repair: the plan follows its need every check)
                Objective resized = o;
                ai.Log.Add(now, AiLogKind.Plan, Name, o.Id, o.At, () => $"{resized}: resized to {Assumptions.FormStep(resized)?.Needs.Strength:0} before its force formed");
            }
            IReadOnlyList<IAssumption> assumptions = plan.Method.Assumptions;
            if (assumptions != null)
                for (int k = 0; k < assumptions.Count; k++)
                {
                    IAssumption a = assumptions[k];
                    if (a.Holds(ai, o) || now < o.GraceUntil) continue;
                    if (preForm && a == Assumptions.StrongerProjected) continue;
                    if (CanSlip(ai, AiMistake.Commit) && ai.Mistake(AiMistake.Commit, $"{o} keeps {plan.Method.Name} past {a.Name}"))
                    {
                        o.GraceUntil = now + ai.Dice.Seconds(AiMistake.Commit);
                        continue;
                    }
                    broken = a.Name;
                    cause = a.Name;
                    break;
                }
            if (broken == null)
                foreach (Step s in plan.Steps)
                {
                    if (s.State != StepState.Failed) continue;
                    if (s.Fails < StepFailLimit)
                    {
                        s.State = StepState.Due;
                        Repairs++;
                        Step step = s;
                        Objective obj = o; // locals only in the closure: capturing the parameter would allocate on every check
                        ai.Log.Add(now, AiLogKind.Repair, Name, o.Id, o.At, () => $"{obj}: redo {step.Kind} {step.Text} (failed {step.Fails})");
                        continue;
                    }
                    broken = $"{s.Kind} {s.Text} failed {s.Fails} times";
                    cause = $"{s.Kind} failed";
                    break;
                }
            if (broken == null) return;
            // Stall fix 3 (F7): what broke a Take region's plan (by assumption, or the kind of step that failed).
            if (o.Kind == ObjectiveKind.TakeRegion)
            {
                TakeRegionBreaks.TryGetValue(cause, out int n);
                TakeRegionBreaks[cause] = n + 1;
            }
            SwitchMethod(ai, o, broken);
        }

        /// <summary>
        /// The plan broke: lets go of its running steps, marks its method failed for this objective and clears the plan, so
        /// the next plan steps try the other methods (keeping this plan's done steps where they share them).
        /// </summary>
        private void SwitchMethod(AiContext ai, Objective o, string why)
        {
            Plan plan = o.Plan;
            ReleaseRunning(ai, o, plan);
            dirty = true;
            o.Failed.Add(plan.Method.Name);
            o.Replaced = plan;
            o.Plan = null;
            o.Waiting = null;
            o.Tried.Clear();
            Switches++;
            ai.Log.Add(ai.Now, AiLogKind.Repair, Name, o.Id, o.At, () => $"{o}: {why}, {plan.Method.Name} given up");
        }
    }
}
