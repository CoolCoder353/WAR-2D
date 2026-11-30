using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>v0.21 part 3 §7: what a force is for (v0.21.3: <see cref="Probe"/>, a Know objective's small force there and back).</summary>
    public enum ForceKind : byte { Guard, Main, Raid, Post, Response, Probe }

    /// <summary>Where a force the commander runs is in its task.</summary>
    public enum ForceStage : byte { Gather, Wait, March, Fight, Return }

    /// <summary>
    /// v0.21 part 3 §7: a group of its units with one task: where it goes, what it attacks, the objective it serves, the
    /// strength it was filled to, and the squad it is (whole-force orders are one action).
    /// </summary>
    public sealed class ForceGroup
    {
        public int Id;
        public ForceKind Kind;
        public int Squad;
        public readonly HashSet<int> Units = new HashSet<int>();
        public int2 Target;
        public int TargetId, TargetOwner;
        /// <summary>The fight-model value it was asked for, and what it has.</summary>
        public float Wanted, Strength;
        public ForceStage Stage;
        public double Since, OrderedAt = double.NegativeInfinity;
        /// <summary>Where it gathers before it marches, and a line for the panel.</summary>
        public float2 Stage2;
        public string Text = "";
        internal bool SquadDirty = true;
        /// <summary>v0.21.3 §6.4: the objective whose <c>FormForce</c> step made it (0: a force the commander forms on its own).</summary>
        public int Objective;
        /// <summary>v0.21.3 §6.4: a Defend's Recall that has taken it over (0: none); its own objective's Move and Attack steps fail meanwhile.</summary>
        public int TakenBy;
        /// <summary>Where its last Move took it (a post's or a guard's spot; valid once <see cref="HasStation"/>).</summary>
        public int2 Station;
        public bool HasStation;
        /// <summary>When a step last drove it (on thinks no step does, its kind's idle behaviour runs).</summary>
        internal double DrivenAt = double.NegativeInfinity;
    }

    /// <summary>
    /// The force commander (v0.21 part 3 §7). Its army is in forces, each unit in exactly one. v0.21.3 §6.4: with the Army
    /// manager it carries out the commander's force steps (<c>ForceCommander.Steps.cs</c>): a <c>FormForce</c> makes a
    /// force for its objective (<b>Main</b> for a Destroy base, <b>Raid</b> and <b>Post</b> for a Strike, <b>Response</b>
    /// for a Defend, <b>Guard</b> for a Hold lane, <b>Probe</b> for a Know), a <c>Move</c> marches it, and the Army
    /// manager's <c>Attack</c> fights with it (part 1's fight logic: stage, march, breach, siege, regroup, retreat).
    /// Units in no force are the home guard (the Army manager gathers them and meets threats at home with them). A force is
    /// filled by strength (fight-model value), nearest free units first, and is one squad. v0.21.3 §2: it runs no forces of
    /// its own any more (part 3's escorts, clears, pincers and ally help served the goal planner's goals). Every unit in a
    /// force it runs is in <see cref="AiState.Tasked"/>, which every other manager leaves alone.
    /// </summary>
    public sealed partial class ForceCommander : IAiManager, IAiSections, IStepExecutor
    {
        private readonly List<ForceGroup> forces = new List<ForceGroup>(8);
        private readonly HashSet<int> alive = new HashSet<int>();
        private readonly List<int> ids = new List<int>(64);
        private readonly List<ForceGroup> ended = new List<ForceGroup>(4);
        private readonly HashSet<int> postsArrived = new HashSet<int>();
        private int nextId = 1;

        /// <summary>Forces it runs (dev reads).</summary>
        public IReadOnlyList<ForceGroup> Groups => forces;
        /// <summary>Forces formed by kind so far (dev reads).</summary>
        public readonly Dictionary<ForceKind, int> Formed = new Dictionary<ForceKind, int>();
        /// <summary>Raid forces formed so far (a Strike objective's Raid method; dev reads).</summary>
        public int Raids => Formed.TryGetValue(ForceKind.Raid, out int n) ? n : 0;
        /// <summary>Post forces that reached their spot so far (a Strike objective's Post method; dev reads).</summary>
        public int PostsTaken { get; private set; }
        /// <summary>Stall fix 3 (F7): forces a Defend's Recall took over, and the seconds forces were held so, in all (dev reads).</summary>
        public int RecallHolds { get; private set; }
        public double RecallSeconds { get; private set; }
        private readonly HashSet<int> heldNow = new HashSet<int>(), heldScratch = new HashSet<int>();
        private double heldTickedAt = double.NaN;

        /// <summary>Tests: adds a force as if it had been formed (its id as the test set it).</summary>
        internal void Track(ForceGroup f)
        {
            if (f != null && !forces.Contains(f)) forces.Add(f);
        }

        /// <summary>The force a unit is in that the commander runs, or null.</summary>
        public ForceGroup Of(int unitId)
        {
            foreach (ForceGroup f in forces) if (f.Units.Contains(unitId)) return f;
            return null;
        }

        public void Think(AiContext ai)
        {
            Backline.Track(ai);
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) { state.Tasked.Clear(); return; }
            Refresh(ai);

            CountRecalls(ai);
            ended.Clear();
            foreach (ForceGroup f in forces) if (f.Objective != 0) Maintain(ai, view, state, f);
            foreach (ForceGroup f in ended) Release(ai, f);

            state.Tasked.Clear();
            foreach (ForceGroup f in forces) foreach (int id in f.Units) state.Tasked.Add(id);
        }

        /// <summary>Stall fix 3 (F7): counts each force a Recall takes over, and the seconds forces stay held.</summary>
        private void CountRecalls(AiContext ai)
        {
            double dt = double.IsNaN(heldTickedAt) ? 0.0 : ai.Now - heldTickedAt;
            heldTickedAt = ai.Now;
            heldScratch.Clear();
            foreach (ForceGroup f in forces)
            {
                if (f.TakenBy == 0) continue;
                heldScratch.Add(f.Id);
                if (heldNow.Contains(f.Id)) RecallSeconds += dt;
                else RecallHolds++;
            }
            heldNow.Clear();
            foreach (int id in heldScratch) heldNow.Add(id);
        }

        /// <summary>Counts a post force's first arrival at its spot (<see cref="PostsTaken"/>).</summary>
        private void Arrived(ForceGroup f)
        {
            if (f.Kind == ForceKind.Post && postsArrived.Add(f.Id)) PostsTaken++;
        }

        // ---- forming ----

        /// <summary>Squads 1 to 8 (0 and 9 stay free); the lowest no force uses, else 0 (no squad: orders name the units).</summary>
        private int FreeSquad()
        {
            for (int s = 1; s <= 8; s++)
            {
                bool used = false;
                foreach (ForceGroup f in forces) if (f.Squad == s) used = true;
                if (!used) return s;
            }
            return 0;
        }

        private void Release(AiContext ai, ForceGroup f)
        {
            forces.Remove(f);
            ForceGroup shown = f;
            ai.Log.Add(ai.Now, AiLogKind.Force, "Forces", f.Id, f.Target, () => $"{shown.Kind} force {shown.Id} released: {shown.Text}");
            // Back to the gathering point (the Army takes them in again); a force already pulling back from a lost fight
            // keeps its retreat's priority (this order replaces the retreat's under the same key).
            if (f.Units.Count > 0 && ai.State.HasGatherPoint)
            {
                ids.Clear();
                ids.AddRange(f.Units);
                float priority = f.Stage == ForceStage.Return ? AiPriority.High + 5f : AiPriority.Normal;
                ai.Propose(priority, AiAction.OrderUnits(ids, OrderKind.Move, ai.State.GatherPoint), OrderKey(f));
            }
        }

        // ---- running ----

        private static float2 Centre(TeamView view, ForceGroup f)
        {
            float2 sum = 0f;
            int n = 0;
            foreach (AiUnit u in view.OwnUnits) if (f.Units.Contains(u.Id)) { sum += u.Position; n++; }
            return n > 0 ? sum / n : 0f;
        }

        /// <summary>v0.21 part 3 §14: the panel's Forces section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            AiState state = ai.State;
            ArmyManager army = ai.Brain?.Manager<ArmyManager>();
            if (army != null) into.Add($"Main: {army.Group.Count} units, {army.Mode}{(army.Mode == ArmyMode.Attack ? $" at {army.Target.x},{army.Target.y}" : "")}, guard {army.GuardCount}");
            into.Add($"Raids {Raids} · posts taken {PostsTaken} · Response {state.Responding.Count} · scouts {state.Scouts.Count}");
            foreach (ForceGroup f in forces)
                into.Add($"{f.Kind} {f.Id}{(f.Objective != 0 ? $" (objective {f.Objective}{(f.TakenBy != 0 ? $", taken by {f.TakenBy}" : "")})" : "")}: {f.Units.Count} units, {f.Strength:0} of {f.Wanted:0}, {f.Stage}: {f.Text}");
            return "Forces";
        }
    }
}
