using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>v0.21 part 3 §7: what a force is for (v0.21.3: <see cref="Probe"/>, a Know objective's small force there and back).</summary>
    public enum ForceKind : byte { Guard, Main, Raid, Post, Response, Escort, Clear, Pincer, Help, Join, Probe }

    /// <summary>Where a force the commander runs is in its task.</summary>
    public enum ForceStage : byte { Gather, Wait, March, Fight, Return }

    /// <summary>
    /// v0.21 part 3 §7: a group of its units with one task: where it goes, what it attacks, the goal it serves, the
    /// strength it was filled to, and the squad it is (whole-force orders are one action).
    /// </summary>
    public sealed class ForceGroup
    {
        public int Id;
        public ForceKind Kind;
        public int Squad;
        public readonly HashSet<int> Units = new HashSet<int>();
        public int2 Target;
        public int TargetId, TargetOwner, GoalId;
        /// <summary>The fight-model value it was asked for, and what it has.</summary>
        public float Wanted, Strength;
        public ForceStage Stage;
        public double Since, OrderedAt = double.NegativeInfinity;
        /// <summary>Where it gathers before it marches (a pincer: its own approach), and a line for the panel.</summary>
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
    /// Units in no force are the home guard (the Army manager gathers them and meets threats at home with them). Besides
    /// those it runs forces of its own: an <b>Escort</b> for an expansion's Builders on a dangerous route, a
    /// <b>Clear</b> force per last enemy building, a <b>Pincer</b> (a second force at the Main force's target from another
    /// side, arriving with it), and from part 3 §12 <b>Help</b> for an ally and <b>Join</b> for an ally's push. A force is
    /// filled by strength (fight-model value), nearest free units first, and is one squad. Up to the difficulty's
    /// <c>MaxForces</c> of its own run besides the guard and the objectives' forces. Every unit in a force it runs is in
    /// <see cref="AiState.Tasked"/>, which every other manager leaves alone.
    /// </summary>
    public sealed partial class ForceCommander : IAiManager, IAiSections, IStepExecutor
    {
        private readonly List<ForceGroup> forces = new List<ForceGroup>(8);
        private readonly HashSet<int> alive = new HashSet<int>();
        private readonly List<int> ids = new List<int>(64);
        private readonly List<(int id, float d)> free = new List<(int, float)>(128);
        private readonly List<ForceGroup> ended = new List<ForceGroup>(4);
        private int nextId = 1;
        private double nextClearCheck;

        /// <summary>Forces it runs (dev reads).</summary>
        public IReadOnlyList<ForceGroup> Groups => forces;
        /// <summary>Forces formed by kind so far, and pincers that arrived within the slack (dev reads).</summary>
        public readonly Dictionary<ForceKind, int> Formed = new Dictionary<ForceKind, int>();
        public int PincersTimed { get; private set; }
        /// <summary>Force-seconds with units and nothing to do (a force of its own waiting more than a minute) (dev reads).</summary>
        public double IdleForceSeconds { get; private set; }
        private double lastThink = double.NaN;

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

        /// <summary>The running force for a goal of a kind, or null.</summary>
        public ForceGroup ForGoal(ForceKind kind, int goalId)
        {
            foreach (ForceGroup f in forces) if (f.Objective == 0 && f.Kind == kind && f.GoalId == goalId) return f;
            return null;
        }

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) { state.Tasked.Clear(); return; }
            Refresh(ai);

            ArmyManager army = ai.Brain?.Manager<ArmyManager>();
            ProposeClear(ai, view, state, army);
            Request(ai, view, state, army);
            ended.Clear();
            foreach (ForceGroup f in forces)
            {
                if (f.Objective != 0) Maintain(ai, view, state, f);
                else Step(ai, view, state, army, f);
            }
            foreach (ForceGroup f in ended) Release(ai, f);

            state.Tasked.Clear();
            foreach (ForceGroup f in forces) foreach (int id in f.Units) state.Tasked.Add(id);
            if (!double.IsNaN(lastThink))
                foreach (ForceGroup f in forces)
                    if (f.Objective == 0 && f.Units.Count > 0 && f.Stage == ForceStage.Wait && ai.Now - f.Since > 60) IdleForceSeconds += ai.Now - lastThink;
            lastThink = ai.Now;
        }

        // ---- forming ----

        /// <summary>Forms the forces its goals and allies want that it doesn't run yet.</summary>
        private void Request(AiContext ai, TeamView view, AiState state, ArmyManager army)
        {
            int max = ai.Difficulty.MaxForces;
            // Escorts for expansions whose Builders walk a dangerous route.
            foreach (KeyValuePair<int, float2> e in state.EscortWanted)
            {
                if (ForGoal(ForceKind.Escort, e.Key) != null || OwnCount() >= max) continue;
                // One escort a goal at a time, and not again within 30 s of the last (the route's danger flickers).
                if (escortAt.TryGetValue(e.Key, out double last) && ai.Now - last < 30.0) continue;
                escortAt[e.Key] = ai.Now;
                float enemy = StrongestNear(ai, state.Home, e.Value, ai.Config.Commander.EscortRadius);
                Form(ai, view, state, ForceKind.Escort, e.Key, (int2)math.floor(e.Value), 0, 0, math.max(enemy * 1.2f, 1f), e.Value);
            }
            // Clear forces: one per known last building of a Clear goal's owner.
            foreach (Goal g in ai.Goals.All)
            {
                if (!g.Running || g.Kind != GoalKind.Clear) continue;
                foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
                {
                    if (OwnCount() >= max) break;
                    if (b.OwnerId != g.Owner || Targeted(b.Id)) continue;
                    float2 at = state.CentreOf(b);
                    Force near = AiForces.EnemyNear(ai, at, ai.Config.Play.ArmyRadius);
                    float wanted = math.max(near.Value * ai.Difficulty.AttackAdvantage, 1f);
                    Form(ai, view, state, ForceKind.Clear, g.Id, b.Anchor, b.Id, b.OwnerId, wanted, at);
                }
            }
            // A pincer: while the Main force marches on a target, a second force from another side (Hard, by MaxForces).
            if (army != null && army.Mode == ArmyMode.Attack && !army.Engaged && max >= 3 && ai.Config.Commander.PincerShare > 0f)
            {
                Goal push = ai.Goals.Find(GoalKind.Push);
                if (push != null && ForGoal(ForceKind.Pincer, push.Id) == null && OwnCount() < max && !pincerTried.Contains(push.Id))
                {
                    pincerTried.Add(push.Id);
                    float2 target = (float2)army.Target + 0.5f;
                    float2 home = state.HasGatherPoint ? (float2)state.GatherPoint + 0.5f : state.Home;
                    float2 d = target - home;
                    float len = math.length(d);
                    if (len > 40f)
                    {
                        float2 n = d / len, side = new float2(-n.y, n.x) * ((push.Id & 1) == 0 ? 1f : -1f);
                        float2 approach = target - n * ai.Config.Play.StageDistance + side * math.min(30f, len * 0.4f);
                        float wanted = AiForces.Own(ai, army.Group as ICollection<int>).Value * ai.Config.Commander.PincerShare;
                        ForceGroup f = Form(ai, view, state, ForceKind.Pincer, push.Id, army.Target, army.TargetId, army.TargetOwner, math.max(1f, wanted), state.GroundNear(approach, 6));
                        if (f != null) f.Stage = ForceStage.Gather;
                    }
                }
            }
            // Allies (part 3 §12): help and joint pushes the ally manager asked for.
            foreach (ForceAsk ask in state.ForceAsks)
            {
                if (OwnCount() >= max) break;
                bool have = false;
                foreach (ForceGroup g in forces) if (g.Kind == ask.Kind && g.Target.Equals(ask.Target)) have = true;
                if (have) continue;
                ForceGroup formed = Form(ai, view, state, ask.Kind, ask.GoalId, ask.Target, ask.TargetId, ask.TargetOwner, ask.Strength, ask.Stage);
                if (formed != null && formed.Kind == ForceKind.Join) { formed.Stage = ForceStage.Wait; formed.Since = ai.Now; }
            }
            state.ForceAsks.Clear();
        }

        private readonly HashSet<int> pincerTried = new HashSet<int>();
        private readonly Dictionary<int, double> escortAt = new Dictionary<int, double>();
        private readonly Dictionary<int, int> peakBuildings = new Dictionary<int, int>();

        /// <summary>Forces it runs of its own (not an objective's): what <c>MaxForces</c> counts.</summary>
        private int OwnCount()
        {
            int n = 0;
            foreach (ForceGroup f in forces) if (f.Objective == 0) n++;
            return n;
        }

        private bool Targeted(int buildingId)
        {
            foreach (ForceGroup f in forces) if (f.TargetId == buildingId) return true;
            return false;
        }

        /// <summary>
        /// Fills a force to <paramref name="wanted"/> fight-model value from free units, nearest first (never the Main
        /// force while it attacks, nor any other force); null when no free unit is left.
        /// </summary>
        private ForceGroup Form(AiContext ai, TeamView view, AiState state, ForceKind kind, int goal, int2 target, int targetId, int targetOwner, float wanted, float2 stage)
        {
            free.Clear();
            foreach (int i in state.Combat)
            {
                AiUnit u = view.OwnUnits[i];
                if (u.Type == UnitType.Bomber || u.Type == UnitType.Digger) continue;
                if (state.Scouts.Contains(u.Id) || state.Raiders.Contains(u.Id) || state.Posted.Contains(u.Id) || state.Responding.Contains(u.Id)
                    || state.InAttack.Contains(u.Id) || state.Tasked.Contains(u.Id) || Of(u.Id) != null) continue;
                free.Add((u.Id, math.distancesq(u.Position, stage)));
            }
            if (free.Count == 0) return null;
            free.Sort((a, b) => a.d.CompareTo(b.d));
            var f = new ForceGroup { Id = nextId++, Kind = kind, GoalId = goal, Target = target, TargetId = targetId, TargetOwner = targetOwner, Wanted = wanted, Since = ai.Now, Stage2 = stage, Stage = ForceStage.March };
            ids.Clear();
            float have = 0f;
            // Keep at least a third of the free units home (the guard and the next wave).
            int most = math.max(1, free.Count * 2 / 3);
            foreach (var (id, _) in free)
            {
                if (have >= wanted || f.Units.Count >= most) break;
                f.Units.Add(id);
                ids.Add(id);
                have = AiForces.Own(ai, f.Units).Value;
            }
            f.Strength = have;
            f.Squad = FreeSquad();
            forces.Add(f);
            foreach (int id in f.Units) state.Tasked.Add(id);
            Formed.TryGetValue(kind, out int n);
            Formed[kind] = n + 1;
            ForceGroup shown = f;
            ai.Log.Add(ai.Now, AiLogKind.Force, "Forces", f.Id, target, () => $"{shown.Kind} force {shown.Id}: {shown.Units.Count} units ({shown.Strength:0} of {shown.Wanted:0} wanted)");
            return f;
        }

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
            // Back to the gathering point (the Army takes them in again).
            if (f.Units.Count > 0 && ai.State.HasGatherPoint)
            {
                ids.Clear();
                ids.AddRange(f.Units);
                ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.Move, ai.State.GatherPoint), AiKeys.Of(AiKeys.Army, 9000 + f.Id));
            }
        }

        // ---- running ----

        private void Step(AiContext ai, TeamView view, AiState state, ArmyManager army, ForceGroup f)
        {
            AiPlayConfig play = ai.Config.Play;
            if (f.Units.Count == 0) { f.Text = "no units left"; ended.Add(f); return; }
            float2 centre = Centre(view, f);
            float2 target = (float2)f.Target + 0.5f;
            f.Strength = AiForces.Own(ai, f.Units).Value;
            if (f.SquadDirty && f.Squad > 0)
            {
                ids.Clear();
                ids.AddRange(f.Units);
                ai.Propose(AiPriority.Normal + 1f, AiAction.AssignSquad(f.Squad, ids), AiKeys.Of(AiKeys.Army, 8000 + f.Squad));
                f.SquadDirty = false;
            }

            // A force losing its fight goes home (Escort and Help too: a lost escort saves nobody).
            if (f.Stage == ForceStage.Fight || f.Stage == ForceStage.March)
            {
                Force theirs = AiForces.EnemyNear(ai, centre, play.ArmyRadius);
                if (!theirs.Empty && ai.Difficulty.Retreats)
                {
                    Force ours = AiForces.Own(ai, f.Units, centre, 2f * play.ArmyRadius);
                    if (AiForces.Advantage(ai, ours, theirs) < ai.Difficulty.RetreatAdvantage) { f.Text = "losing its fight"; ended.Add(f); return; }
                }
            }

            switch (f.Kind)
            {
                case ForceKind.Escort:
                {
                    if (!state.EscortWanted.TryGetValue(f.GoalId, out float2 to))
                    {
                        if (ai.Goals.ById(f.GoalId) == null || ai.Now - f.Since > 20.0) { f.Text = "its Builders are there"; ended.Add(f); return; }
                        to = (float2)f.Target + 0.5f;
                    }
                    else f.Since = ai.Now;
                    // Walk with the claimed Builders: between them and where they go.
                    float2 builders = to;
                    int n = 0;
                    float2 sum = 0f;
                    foreach (int i in state.Builders)
                    {
                        AiUnit u = view.OwnUnits[i];
                        if (state.ClaimedBuilders.TryGetValue(u.Id, out int g) && g == f.GoalId) { sum += u.Position; n++; }
                    }
                    if (n > 0) builders = sum / n;
                    f.Target = (int2)math.floor(math.lerp(builders, to, 0.3f));
                    f.Text = $"escorting {n} Builder(s)";
                    Order(ai, f, OrderKind.AttackMove, f.Target, play.OrderSeconds);
                    break;
                }
                case ForceKind.Clear:
                {
                    if (f.TargetId != 0 && !ai.Beliefs.Knows(f.TargetId))
                    {
                        // Its building is gone: the next of that owner no force has.
                        AiBuilding next = default;
                        float best = float.MaxValue;
                        bool found = false;
                        foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
                        {
                            if (b.OwnerId != f.TargetOwner || Targeted(b.Id)) continue;
                            float d = math.distancesq(state.CentreOf(b), centre);
                            if (d < best) { best = d; next = b; found = true; }
                        }
                        if (!found) { f.Text = "nothing left it knows"; ended.Add(f); return; }
                        f.TargetId = next.Id;
                        f.Target = next.Anchor;
                        f.OrderedAt = double.NegativeInfinity;
                    }
                    if (ai.Goals.ById(f.GoalId) == null) { f.Text = "its Clear goal ended"; ended.Add(f); return; }
                    f.Stage = math.distancesq(centre, target) < play.ArmyRadius * play.ArmyRadius ? ForceStage.Fight : ForceStage.March;
                    f.Text = $"clearing {f.TargetId} at {f.Target.x},{f.Target.y}";
                    Order(ai, f, OrderKind.AttackMove, f.Target, play.OrderSeconds);
                    break;
                }
                case ForceKind.Pincer:
                {
                    if (army == null || army.Mode != ArmyMode.Attack || ai.Goals.ById(f.GoalId) == null) { f.Text = "the push is over"; ended.Add(f); return; }
                    f.Target = army.Target;
                    float speed = Speed(ai, view, f);
                    if (f.Stage == ForceStage.Gather)
                    {
                        // To its own approach first.
                        if (math.distancesq(centre, f.Stage2) > 36f) { f.Text = "to its approach"; Order(ai, f, OrderKind.Move, (int2)math.floor(f.Stage2), play.OrderSeconds); break; }
                        f.Stage = ForceStage.Wait;
                        f.Since = ai.Now;
                    }
                    if (f.Stage == ForceStage.Wait)
                    {
                        // Waits until the Main force's front is due at the target within the slack of its own arrival.
                        float mine = math.distance(centre, target) / speed;
                        float2 front = MainFront(view, army);
                        float theirs = math.distance(front, target) / math.max(0.5f, speed);
                        f.Text = $"waiting: it {mine:0} s out, the main force {theirs:0} s";
                        if (theirs - mine > ai.Config.Commander.PincerSlack && ai.Now - f.Since < 90 && !army.Engaged) break;
                        if (math.abs(theirs - mine) <= ai.Config.Commander.PincerSlack) PincersTimed++;
                        f.Stage = ForceStage.March;
                        f.OrderedAt = double.NegativeInfinity;
                    }
                    f.Text = "closing in from its side";
                    Order(ai, f, OrderKind.AttackMove, f.Target, play.OrderSeconds);
                    break;
                }
                case ForceKind.Help:
                case ForceKind.Join:
                {
                    if (!state.AllyTaskLive(f)) { f.Text = f.Kind == ForceKind.Help ? "the ally's base is safe" : "the ally's push is over"; ended.Add(f); return; }
                    if (f.Stage == ForceStage.Wait)
                    {
                        // A joint push waits for the ally's arrival (the slack).
                        f.Text = "waiting to arrive with its ally";
                        if (!state.AllyGo(f)) break;
                        f.Stage = ForceStage.March;
                        f.OrderedAt = double.NegativeInfinity;
                    }
                    f.Text = f.Kind == ForceKind.Help ? $"helping an ally at {f.Target.x},{f.Target.y}" : $"pushing with an ally at {f.Target.x},{f.Target.y}";
                    Order(ai, f, OrderKind.AttackMove, f.Target, play.OrderSeconds);
                    break;
                }
            }
            // v0.21 part 3 §9: its fights get the same unit control as the Main force's.
            if (f.Stage != ForceStage.Gather && f.Stage != ForceStage.Wait) UnitControl.Fight(ai, view, state, f.Units, centre, AiKeys.Of(AiKeys.Focus, 500 + f.Id));
        }

        /// <summary>Orders the whole force (its squad: one action), at most once per <paramref name="every"/> seconds.</summary>
        private void Order(AiContext ai, ForceGroup f, OrderKind kind, int2 at, float every)
        {
            if (ai.Now - f.OrderedAt < every) return;
            f.OrderedAt = ai.Now;
            int key = AiKeys.Of(AiKeys.Army, 7000 + f.Id);
            if (f.Squad > 0 && !f.SquadDirty) ai.Propose(AiPriority.Normal + 2f, AiAction.OrderSquad(f.Squad, kind, at), key);
            else
            {
                ids.Clear();
                ids.AddRange(f.Units);
                ai.Propose(AiPriority.Normal + 2f, AiAction.OrderUnits(ids, kind, at), key);
            }
        }

        private static float2 Centre(TeamView view, ForceGroup f)
        {
            float2 sum = 0f;
            int n = 0;
            foreach (AiUnit u in view.OwnUnits) if (f.Units.Contains(u.Id)) { sum += u.Position; n++; }
            return n > 0 ? sum / n : 0f;
        }

        private static float2 MainFront(TeamView view, ArmyManager army)
        {
            float2 target = (float2)army.Target + 0.5f, best = target;
            float bestD = float.MaxValue;
            foreach (AiUnit u in view.OwnUnits)
            {
                if (!((ICollection<int>)army.Group).Contains(u.Id)) continue;
                float d = math.distancesq(u.Position, target);
                if (d < bestD) { bestD = d; best = u.Position; }
            }
            return best;
        }

        private static float Speed(AiContext ai, TeamView view, ForceGroup f)
        {
            float slowest = float.MaxValue;
            foreach (AiUnit u in view.OwnUnits)
                if (f.Units.Contains(u.Id) && ai.Game.Units.TryGetValue(u.Type, out UnitConfig c)) slowest = math.min(slowest, c.MoveSpeed);
            return slowest == float.MaxValue ? 4f : math.max(0.5f, slowest);
        }

        /// <summary>The strongest enemy army it knows near the straight route from <paramref name="a"/> to <paramref name="b"/> (fight-model value).</summary>
        private static float StrongestNear(AiContext ai, float2 a, float2 b, float radius)
        {
            float2 ab = b - a;
            float len2 = math.max(1e-3f, math.lengthsq(ab)), best = 0f;
            foreach (ArmySighting s in ai.Beliefs.Armies)
            {
                if (!ai.View.IsEnemy(s.OwnerId)) continue;
                float t = math.saturate(math.dot(s.Centre - a, ab) / len2);
                if (math.distancesq(s.Centre, a + ab * t) > radius * radius) continue;
                best = math.max(best, ai.Beliefs.StrengthOf(s));
            }
            return best;
        }

        /// <summary>
        /// v0.21 part 3 §4: a Clear goal for an enemy it knows has no army left (none seen for <c>ArmyMemorySeconds</c>) and
        /// at most a few buildings, while its own Main force isn't attacking someone else; each last building gets a force.
        /// </summary>
        private void ProposeClear(AiContext ai, TeamView view, AiState state, ArmyManager army)
        {
            if (ai.Now < nextClearCheck) return;
            nextClearCheck = ai.Now + ai.Config.Commander.GoalSeconds;
            if (!state.OpeningDone || state.Holding) return;
            counts.Clear();
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
            {
                if (!view.IsEnemy(b.OwnerId)) continue;
                counts.TryGetValue(b.OwnerId, out int n);
                counts[b.OwnerId] = n + 1;
            }
            foreach (KeyValuePair<int, int> c in counts)
            {
                peakBuildings.TryGetValue(c.Key, out int peak);
                if (c.Value > peak) peakBuildings[c.Key] = peak = c.Value;
                // The end-game only: few left, and at most half of the most it ever knew (not an enemy still building up).
                if (c.Value > ClearBuildings || peak < 4 || c.Value * 2 > peak) continue;
                bool army2 = false;
                foreach (ArmySighting s in ai.Beliefs.Armies) if (s.OwnerId == c.Key && StrengthEstimate.Of(ai.Game, s) > 0f) army2 = true;
                if (army2) continue;
                AiBuilding first = default;
                foreach (AiBuilding b in ai.Beliefs.EnemyBuildings) if (b.OwnerId == c.Key) { first = b; break; }
                ai.Goals.Propose(GoalKind.Clear, first.Anchor, 1.8f, 300f, state.RegionAt(state.CentreOf(first)), target: c.Key, owner: c.Key, detail: $"{c.Value} building(s) left, no army seen");
            }
        }

        private const int ClearBuildings = 8;
        private readonly Dictionary<int, int> counts = new Dictionary<int, int>();

        /// <summary>v0.21 part 3 §14: the panel's Forces section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            AiState state = ai.State;
            ArmyManager army = ai.Brain?.Manager<ArmyManager>();
            if (army != null) into.Add($"Main: {army.Group.Count} units, {army.Mode}{(army.Mode == ArmyMode.Attack ? $" at {army.Target.x},{army.Target.y}" : "")}, guard {army.GuardCount}");
            into.Add($"Raid {state.Raiders.Count} · Post {state.Posted.Count} · Response {state.Responding.Count} · scouts {state.Scouts.Count}");
            foreach (ForceGroup f in forces)
                into.Add($"{f.Kind} {f.Id}{(f.Objective != 0 ? $" (objective {f.Objective}{(f.TakenBy != 0 ? $", taken by {f.TakenBy}" : "")})" : "")}: {f.Units.Count} units, {f.Strength:0} of {f.Wanted:0}, {f.Stage}: {f.Text}");
            return "Forces";
        }
    }
}
