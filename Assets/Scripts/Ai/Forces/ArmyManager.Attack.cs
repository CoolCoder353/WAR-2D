using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §6.4: the Army manager as the executor of <c>Attack</c> steps, with the force the step's plan formed (the
    /// <c>FormForce</c> it follows, or a Recall's <c>ForceId</c>). Part 3's attack execution, one run per Attack step:
    /// <list type="bullet">
    /// <item><b>What it attacks</b>: a building (<c>Target</c>; Done once it no longer believes in it); a Destroy base's
    /// breach (<c>Count</c> wall tiles: it breaks the walls between it and the HQ; Done once the way is open); the rest of a
    /// Destroy base (its buildings it believes in within <c>BaseRadius</c> of the HQ spot, nearest first; Done once none is
    /// left); else a place (<c>At</c>: Done once its front is there and sees no enemy there).</item>
    /// <item><b>How</b>: it stages <c>StageDistance</c> short of the target on its side (another side where its attack memory
    /// failed from this one), the march by <see cref="March"/> (<c>StageShare</c>, <c>StageMinShare</c>, <c>MarchSlack</c>,
    /// stragglers let go), then engages: breaches walls (a Destroy base's), sieges turrets it out-ranges, focus fire and unit
    /// control, Artillery and Snipers behind the front with Scout spotters, Diggers on walls, Bombers on clumps; a Main force
    /// takes in the home guard's units at the gathering point as reinforcements (<c>ReinforceSize</c>), not after a threat at
    /// its base.</item>
    /// <item><b>Failed</b>: on a retreat (on attentive thinks: the fight lost under <c>RetreatAdvantage</c>, unless only its
    /// vanguard is, which regroups once a target; or bleeding: <c>RetreatLossShare</c> of its worth lost while killing less
    /// than <c>BadTrade</c> of that; a Timing mistake misses the check; maxed out it fights on), when the target isn't reached
    /// in <c>MarchSeconds</c> (or its march's time) or a breach doesn't open in <c>BreachSeconds</c> (it gives the place up),
    /// or when its force is lost (its FormForce forms a new one). A retreating force gets home before the step is tried
    /// again.</item>
    /// <item><b>A Recall</b> holding its force: the step waits (Running, no failure); its run stops without a lesson, and
    /// when the force comes back the plan resumes from the Move before the attack.</item>
    /// </list>
    /// Each run keeps its own ledger: its force's losses (its worth at the start and the reinforcements it took in, less the
    /// worth of its units alive and those let go as stragglers) against the enemy's (what its side saw die meanwhile). Only a
    /// Destroy base's Main force learns from it (caution, bad trades in a row, its attack memory), as part 3's main attack did.
    /// </summary>
    public sealed partial class ArmyManager
    {
        private readonly Dictionary<int, AttackRun> runs = new Dictionary<int, AttackRun>();
        private readonly List<int> runScratch = new List<int>(4);
        /// <summary>Attack steps whose run a Recall stopped: they resume from their Move once the force is back.</summary>
        private readonly HashSet<Step> recalled = new HashSet<Step>();
        private int nextRun = 1;
        /// <summary>The run its readouts show (a Destroy base's Main force's, the biggest; raids and responses aren't its push), as of its last think.</summary>
        private AttackRun main;

        /// <inheritdoc/>
        public bool Handles(StepKind kind) => kind == StepKind.Attack;

        /// <inheritdoc/>
        public StepState Run(AiContext ai, Objective o, Step s)
        {
            if (ai.View == null || ai.State == null || ai.View.State != GameState.Playing || !ai.State.HasHq) return StepState.Running;
            ForceCommander forces = ai.Brain?.Manager<ForceCommander>();
            if (forces == null) return StepState.Failed;
            bool pool = ai.ArmyPool;
            ai.ArmyPool = true; // its orders are army orders, whoever dispatched them
            try { return Attack(ai, forces, o, s); }
            finally { ai.ArmyPool = pool; }
        }

        /// <inheritdoc/>
        public void Release(AiContext ai, Objective o, Step s)
        {
            if (runs.TryGetValue(s.Handle, out AttackRun run))
            {
                // The plan let go of a fight its force is losing (a Destroy base dropped or repaired under the retreat line,
                // §4.2, often a plan check before the run's own attentive check): the force pulls back, as that check would.
                bool pull = ai.Difficulty.Retreats && run.Outmatched(ai);
                Stop(ai, s, run, pull ? "its objective pulled back" : "its objective let go of it");
                if (pull)
                {
                    Retreats++;
                    ai.Brain?.Manager<ForceCommander>()?.Retreat(ai, run.Force, "its objective pulled back from a lost fight");
                }
            }
            recalled.Remove(s);
            if (s.ForceId == 0) return;
            ForceGroup f = ai.Brain?.Manager<ForceCommander>()?.ById(s.ForceId);
            if (f != null && f.TakenBy == o.Id) f.TakenBy = 0;
        }

        private StepState Attack(AiContext ai, ForceCommander forces, Objective o, Step s)
        {
            forces.Refresh(ai);
            runs.TryGetValue(s.Handle, out AttackRun run);
            ForceGroup f = forces.ById(ForceCommander.ForceIdOf(o, s));
            if (f == null || f.Units.Count == 0)
            {
                Stop(ai, s, run, "its force is gone");
                forces.ReForm(ai, o, s);
                return StepState.Failed;
            }
            if (!ForceCommander.Drive(f, o, s))
            {
                // Another Recall holds the force a Recall names: that Recall's step can't have it.
                if (s.ForceId != 0) { Stop(ai, s, run, "another recall holds its force"); return StepState.Failed; }
                // A Recall holds its own objective's force: the step waits; its run stops once, without a lesson.
                Stop(ai, s, run, "a recall took its force", learn: false);
                recalled.Add(s);
                return StepState.Running;
            }
            if (recalled.Remove(s))
            {
                // The force is back: the plan resumes from the Move before this attack (it marches again first).
                Step move = MoveBefore(o, s);
                if (move != null) { move.State = StepState.Due; return StepState.Waiting; }
            }
            f.DrivenAt = ai.Now;
            if (run == null || run.Force != f)
            {
                Stop(ai, s, run, "its force changed");
                // A retreating force gets home before it tries again.
                if (f.Stage == ForceStage.Return && !forces.ReturnOver(ai, f)) return StepState.Running;
                run = new AttackRun(this, forces, f, o, s);
                if (run.Met(ai)) return StepState.Done; // nothing left to do there
                s.Handle = nextRun++;
                runs[s.Handle] = run;
                f.Stage = ForceStage.Fight;
                f.Since = ai.Now;
                f.HasStation = false;
                f.Text = $"attacking {s.At.x},{s.At.y}";
                run.Start(ai);
                if (ForceCommander.Commits(o)) o.Committed = true;
            }
            AttackRun.Outcome r = run.Tick(ai);
            if (r == AttackRun.Outcome.Running) return StepState.Running;
            runs.Remove(s.Handle);
            if (main == run) main = null;
            if (r == AttackRun.Outcome.Failed) return StepState.Failed;
            if (f.Stage == ForceStage.Fight) { f.Stage = ForceStage.Wait; f.Since = ai.Now; f.Text = $"done at {run.Target.x},{run.Target.y}"; }
            return StepState.Done;
        }

        /// <summary>The Move an Attack step follows in its plan (back along its steps, not past a FormForce), or null.</summary>
        private static Step MoveBefore(Objective o, Step s)
        {
            Plan plan = o?.Plan;
            if (plan == null || !plan.Steps.Contains(s)) return null;
            for (int i = s.After, guard = 0; i >= 0 && i < plan.Steps.Count && guard < plan.Steps.Count; guard++)
            {
                Step p = plan.Steps[i];
                if (p.Kind == StepKind.Move) return p;
                if (p.Kind == StepKind.FormForce) return null;
                i = p.After;
            }
            return null;
        }

        private void Stop(AiContext ai, Step s, AttackRun run, string why, bool learn = true)
        {
            if (run == null) return;
            run.End(ai, why, learn);
            runs.Remove(s.Handle);
            if (main == run) main = null;
        }

        /// <summary>Drops runs no step has driven for a while (their objective went without releasing them) or whose force is gone, and picks the main run.</summary>
        private void PruneRuns(AiContext ai)
        {
            runScratch.Clear();
            foreach (KeyValuePair<int, AttackRun> r in runs)
                if (ai.Now - r.Value.LastTick > 10.0 || !r.Value.Live) runScratch.Add(r.Key);
            foreach (int k in runScratch) { runs[k].End(ai, "no step drives it"); runs.Remove(k); }
            main = null;
            foreach (AttackRun r in runs.Values)
                if (r.Force.Kind == ForceKind.Main && (main == null || r.Units.Count > main.Units.Count)) main = r;
        }

        /// <summary>One Attack step's fight (part 3's attack execution on one force).</summary>
        private sealed class AttackRun
        {
            public enum Outcome : byte { Running, Done, Failed }

            private enum Aim : byte { Building, Breach, Base, Place, Area }

            private readonly ArmyManager army;
            private readonly ForceCommander forces;
            public readonly ForceGroup Force;
            private readonly Objective o;
            private readonly Aim aim;
            /// <summary>Only a Destroy base's Main force teaches it (caution, bad trades, memory); raids, probes, responses and strikes don't.</summary>
            private readonly bool learns;
            /// <summary>Only a Destroy base's attack breaks walls in its way.</summary>
            private readonly bool breaches;
            /// <summary>Only the Main force takes in reinforcements.</summary>
            private readonly bool reinforces;
            private readonly int keyId;

            public int TargetId, TargetOwner;
            public int2 Target;
            /// <summary>The area a Base or Area aim clears: its centre and radius (a Destroy base's HQ spot and <c>BaseRadius</c>; an Attack step's At and Radius).</summary>
            private readonly int2 areaAt;
            private readonly float areaRadius;
            public bool Engaged, Sieging;
            public double LastTick = double.NegativeInfinity;
            public HashSet<int> Units => Force.Units;
            public bool Live => forces.ById(Force.Id) == Force;

            private readonly March march = new March();
            private bool marching;
            private int2 stage;
            private double targetSince;
            /// <summary>The wall tiles between its force and a walled target, from its side; empty when the way is open.</summary>
            public readonly List<int2> Breach = new List<int2>(8);
            private readonly List<int2> breachScratch = new List<int2>(8);
            /// <summary>The floor tile on its side of the first breach wall: where the force goes to break it.</summary>
            private int2 breachApproach;
            /// <summary>When the force's front reached the breach (NaN until then).</summary>
            private double breachReached = double.NaN;
            /// <summary>True once the way to the target has been asked of the reach map (a breach aim is met once it is open).</summary>
            private bool breachPlanned;
            /// <summary>The target it last regrouped for: one regroup per target, then it fights.</summary>
            private int2 regroupedFor = new int2(int.MinValue, int.MinValue);
            private bool recording, recordTurrets;
            /// <summary>Its ledger: what its side saw of the enemy die before it; its force's worth at the start, taken in, let go.</summary>
            private float recordEnemyLost, startWorth, addedWorth, letGoWorth;
            private int2 recordTarget;
            private int recordRegion = -1, recordSector;
            private readonly List<int> spotters = new List<int>(4), dropped = new List<int>(16);
            private readonly Dictionary<int, double> orderedAt = new Dictionary<int, double>();

            /// <summary>Where its orders go: the breach while there is one, else the target.</summary>
            private int2 Goal => Breach.Count > 0 ? breachApproach : Target;

            public string BreachStatus => Breach.Count > 0 ? $"{Breach[0].x},{Breach[0].y} ({Breach.Count} tiles){(double.IsNaN(breachReached) ? "" : " at the wall")}" : "";

            public AttackRun(ArmyManager army, ForceCommander forces, ForceGroup force, Objective o, Step s)
            {
                this.army = army;
                this.forces = forces;
                Force = force;
                this.o = o;
                keyId = 6000 + force.Id;
                learns = o.Kind == ObjectiveKind.DestroyBase && force.Kind == ForceKind.Main;
                breaches = o.Kind == ObjectiveKind.DestroyBase;
                reinforces = force.Kind == ForceKind.Main;
                Target = s.At;
                TargetOwner = o.Owner;
                areaAt = o.At;
                areaRadius = 0f;
                if (s.Target != 0) { aim = Aim.Building; TargetId = s.Target; }
                else if (s.Count > 0 && breaches) { aim = Aim.Breach; Target = o.At; }
                else if (s.Radius > 0f && o.Owner != 0 && !o.Ally) { aim = Aim.Area; areaAt = s.At; areaRadius = s.Radius; }
                else if (o.Kind == ObjectiveKind.DestroyBase && o.Owner != 0 && !o.Ally) aim = Aim.Base;
                else aim = Aim.Place;
            }

            private int Key(int kind, int sub = 0) => AiKeys.Of(kind, keyId, sub);

            /// <summary>Its force's one key for whole-force orders (shared with the force commander's Moves, retreats and release).</summary>
            private int ForceKey => ForceCommander.OrderKey(Force);

            /// <summary>True when there is nothing to attack before it starts: the building is gone, the base is, the way is open.</summary>
            public bool Met(AiContext ai)
            {
                switch (aim)
                {
                    case Aim.Building:
                        if (!ai.Beliefs.Knows(TargetId)) return true;
                        if (ai.Beliefs.TryGetBuilding(TargetId, out AiBuilding b)) { TargetOwner = b.OwnerId; Target = b.Anchor; }
                        return false;
                    case Aim.Base:
                    case Aim.Area: return !NextInBase(ai, GroupCentre(ai, ai.View, false));
                    case Aim.Breach: return !DestroyBaseMethod.Walled(ai, o, null);
                    default: return false;
                }
            }

            public void Start(AiContext ai)
            {
                targetSince = ai.Now;
                army.Attacks++;
                if (learns) army.MainAttackStarted(ai);
                StartRecord(ai, Target);
                float2 from = GroupCentre(ai, ai.View, false);
                army.Note(ai, $"attack ({aim}, objective {o.Id}) from {from.x:F0},{from.y:F0} with {Units.Count}, target {Target.x},{Target.y} building {TargetId != 0}");
                BeginStage(ai);
            }

            /// <summary>
            /// True when the enemy it sees at its front beats it under <c>RetreatAdvantage</c>, as the retreat check reads it
            /// (engaged: the force within two fight radii of its front; else the whole force), with no mistake roll.
            /// </summary>
            public bool Outmatched(AiContext ai)
            {
                if (Units.Count == 0) return false;
                AiPlayConfig play = ai.Config.Play;
                float2 front = FrontCentre(ai.View, ai.State, play.ArmyRadius);
                Force theirs = AiForces.EnemyNear(ai, front, play.ArmyRadius);
                if (theirs.Empty) return false;
                Force ours = Engaged ? AiForces.Own(ai, Units, front, 2f * play.ArmyRadius) : AiForces.Own(ai, Units);
                float judged = ai.Beliefs.TheirFactor(Beliefs.Sight, theirs.Value);
                return FightModel.Advantage(ours, theirs, ai.Policy.RangeWeight) / judged < ai.Difficulty.RetreatAdvantage;
            }

            /// <summary>Ends the run without an outcome of its own (released, taken over, its force gone); <paramref name="learn"/> false: no lesson (a Recall took the force).</summary>
            public void End(AiContext ai, string why, bool learn = true)
            {
                if (recording) army.Note(ai, $"attack ({aim}) at {Target.x},{Target.y} ended: {why}");
                if (learn) EndRecord(ai, ai.State);
                else recording = false;
                Sieging = false;
                Breach.Clear();
                breachReached = double.NaN;
            }

            /// <summary>
            /// The next building of the owner it believes in within the area (a Base aim: <c>BaseRadius</c> of the base; an Area
            /// aim: the step's radius of its tile), nearest <paramref name="from"/>.
            /// </summary>
            private bool NextInBase(AiContext ai, float2 from)
            {
                float radius = aim == Aim.Area ? areaRadius : ai.Config.Play.BaseRadius;
                float r2 = radius * radius, best = float.MaxValue;
                bool found = false;
                foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
                {
                    if (b.OwnerId != o.Owner || math.distancesq((float2)b.Anchor, (float2)areaAt) > r2) continue;
                    float d = math.distancesq((float2)b.Anchor, from);
                    if (d < best) { best = d; TargetId = b.Id; Target = b.Anchor; TargetOwner = b.OwnerId; found = true; }
                }
                if (!found) TargetId = 0;
                return found;
            }

            public Outcome Tick(AiContext ai)
            {
                LastTick = ai.Now;
                TeamView view = ai.View;
                AiState state = ai.State;
                AiPlayConfig play = ai.Config.Play;
                if (Units.Count == 0) { army.Note(ai, "attack over: force gone"); EndRecord(ai, state); return Outcome.Failed; }
                float2 centre = GroupCentre(ai, view, false);
                float r2 = play.ArmyRadius * play.ArmyRadius;

                // Its aim met: the building down, the rest of the base gone, the way open, the place cleared.
                switch (aim)
                {
                    case Aim.Building:
                        if (!ai.Beliefs.Knows(TargetId)) { army.Note(ai, $"target down at {Target.x},{Target.y}"); EndRecord(ai, state); return Outcome.Done; }
                        break;
                    case Aim.Base:
                    case Aim.Area:
                        if (TargetId == 0 || !ai.Beliefs.Knows(TargetId))
                        {
                            if (!NextInBase(ai, FrontCentre(view, state, play.ArmyRadius))) { army.Note(ai, $"{(aim == Aim.Area ? "area" : "base")} at {areaAt.x},{areaAt.y} gone"); EndRecord(ai, state); return Outcome.Done; }
                            army.Note(ai, $"next target {Target.x},{Target.y}");
                            targetSince = ai.Now;
                            if (Engaged) OrderGroup(ai, view, state, true);
                            else BeginStage(ai);
                        }
                        break;
                    case Aim.Breach:
                        if (breachPlanned && Breach.Count == 0) { army.Note(ai, $"the way to {Target.x},{Target.y} is open"); EndRecord(ai, state); return Outcome.Done; }
                        break;
                    case Aim.Place:
                        if (Engaged && math.distancesq(FrontCentre(view, state, play.ArmyRadius), (float2)Target + 0.5f) <= r2 && EnemiesNear(view, (float2)Target + 0.5f, play.ArmyRadius) == 0)
                        {
                            army.Note(ai, $"{Target.x},{Target.y} cleared");
                            EndRecord(ai, state);
                            return Outcome.Done;
                        }
                        break;
                }

                // Not reached in MarchSeconds (walled off, across rock, a ghost it never sees again): it gives the place up (the
                // step fails; the plan repairs or switches). With a breach, reaching the wall counts (the breach's own clock runs from there).
                float limit = math.max(play.MarchSeconds, marching ? march.Limit : 0f);
                if (ai.Now - targetSince > limit && double.IsNaN(breachReached) && math.distancesq(FrontCentre(view, state, play.ArmyRadius), (float2)Goal + 0.5f) > r2)
                {
                    GiveUp(ai, centre, $"not reached in {limit:F0} s", AttackCause.Unreached);
                    return Outcome.Failed;
                }

                // The fight is at the front (the force strings out between home and the target): the units nearest the target.
                float2 front = FrontCentre(view, state, play.ArmyRadius);
                // Retreat and regroup checks are micro: on its attentive thinks only (AI overhaul §2.3).
                if (ai.Difficulty.Retreats && ai.Attentive)
                {
                    centre = front;
                    // Engaged: the force within two fight radii (what can join the fight). Marching to its staging point: the
                    // whole force (a strung-out march meeting a defence is not a lost fight; it gathers at the stage first).
                    Force local = Engaged ? AiForces.Own(ai, Units, centre, 2f * play.ArmyRadius) : AiForces.Own(ai, Units);
                    Force all = AiForces.Own(ai, Units);
                    Force theirs = AiForces.EnemyNear(ai, centre, play.ArmyRadius);
                    float judged = ai.Beliefs.TheirFactor(Beliefs.Sight, theirs.Value); // how strong it believes them (v0.21.3 §7)
                    float localAdvantage = FightModel.Advantage(local, theirs, ai.Policy.RangeWeight) / judged;
                    float allAdvantage = FightModel.Advantage(all, theirs, ai.Policy.RangeWeight) / judged;
                    float retreatAt = ai.Difficulty.RetreatAdvantage;
                    // Maxed out (no upkeep room, money piling up), a trade costs it nothing it can't rebuild: it fights on.
                    bool maxed = Maxed(ai, state);
                    if (!maxed && Engaged && !theirs.Empty && localAdvantage < retreatAt && local.Value < all.Value * play.RegroupShare && allAdvantage >= retreatAt
                        && !regroupedFor.Equals(Target))
                    {
                        regroupedFor = Target;
                        // Only its vanguard is in the fight (the force strung out): the front falls back to the main body and
                        // the force stages there again, rather than the whole force going home.
                        float2 body = GroupCentre(ai, view, false);
                        army.Note(ai, $"regroup at {body.x:F0},{body.y:F0}: front {Shown(localAdvantage)} of whole {Shown(allAdvantage)}");
                        stage = state.GroundNear(body, (int)play.StageDistance);
                        Engaged = false;
                        Sieging = false;
                        marching = true;
                        march.Begin(ai, Units, body, stage, OrderKind.Move, play.StageSeconds, AiPriority.High, ForceKey);
                        orderedAt[AiKeys.Army] = ai.Now;
                        return Outcome.Running;
                    }
                    // Already regrouped for this target and the whole force wins: it fights on (the rest are on their way).
                    bool wholeWins = regroupedFor.Equals(Target) && allAdvantage >= retreatAt;
                    // 2026-11-23: an attack bleeding at a bad trade (a share of its worth lost, killing less than BadTrade of
                    // that) pulls back before it is spent, whatever the fight model says.
                    float lostSoFar = OwnLost(ai), killedSoFar = ai.Board.EnemyLost - recordEnemyLost;
                    bool bleeding = recording && Engaged && lostSoFar >= play.RetreatLossShare * (startWorth + addedWorth) && killedSoFar < ai.Policy.BadTrade * lostSoFar;
                    // A retreat slip (AI overhaul §2.3): it misses this check and fights on.
                    if (!maxed && ((!wholeWins && !theirs.Empty && localAdvantage < retreatAt) || bleeding) && !ai.Mistake(AiMistake.Timing, "retreat check missed"))
                    {
                        if (bleeding) army.BleedRetreats++;
                        army.Note(ai, $"retreat force {Force.Id} ({Units.Count}) advantage {Shown(localAdvantage)}{(bleeding ? $", bleeding (lost {lostSoFar:F0}, killed {killedSoFar:F0})" : "")}");
                        EndRecord(ai, state);
                        Sieging = false;
                        army.Retreats++;
                        forces.Retreat(ai, Force, bleeding ? "bleeding at a bad trade" : "losing its fight");
                        return Outcome.Failed;
                    }
                }

                if (!Engaged)
                {
                    // v0.21 §4.1: the walls in the way fell (or another way opened) while it marched: it stages for the target instead.
                    if (Breach.Count > 0 && !PlanBreach(ai, GroupCentre(ai, view, false)))
                    {
                        if (aim == Aim.Breach) { army.Note(ai, "breach open before it got there"); EndRecord(ai, state); return Outcome.Done; }
                        army.Note(ai, $"breach open before it got there: on to {Target.x},{Target.y}");
                        BeginStage(ai);
                        return Outcome.Running;
                    }
                    March.Result m = marching ? march.Tick(ai, Units, dropped, AiPriority.Normal, ForceKey) : March.Result.Arrived;
                    if (dropped.Count > 0)
                    {
                        Force.SquadDirty = true;
                        letGoWorth += WorthOf(ai, dropped);
                        army.LetGo(ai, dropped, Key(AiKeys.Army, 2));
                    }
                    if (m == March.Result.Lost) { army.Note(ai, "attack over: its march lost everyone"); EndRecord(ai, state); return Outcome.Failed; }
                    if (m == March.Result.NotReached)
                    {
                        GiveUp(ai, centre, $"its stage {stage.x},{stage.y} not reached in {march.Limit:F0} s", AttackCause.Unreached);
                        return Outcome.Failed;
                    }
                    if (m == March.Result.Marching)
                    {
                        if (reinforces) Reinforce(ai, view, state);
                        if (ai.Attentive) Detonate(ai, view, state);
                        return Outcome.Running;
                    }
                    army.Note(ai, $"engage: {Units.Count} staged at {stage.x},{stage.y}, target {Target.x},{Target.y}");
                    Engaged = true;
                    marching = false;
                    OrderGroup(ai, view, state, true);
                }

                if (reinforces) Reinforce(ai, view, state);
                if (Breach.Count > 0)
                {
                    Outcome b = UpdateBreach(ai, view, state, front);
                    if (b != Outcome.Running) return b;
                }
                UpdateSiege(ai, view, state);
                if (!Sieging)
                {
                    // Units that arrived (or lost their order) go on to the target. Spotters that left the force (or died) rejoin the orders.
                    for (int k = spotters.Count - 1; k >= 0; k--) if (!Units.Contains(spotters[k])) spotters.RemoveAt(k);
                    if (!ai.Difficulty.KeepsBacklineBack || ai.Difficulty.Spotters <= 0) spotters.Clear();
                    List<int> ids = army.ids;
                    ids.Clear();
                    bool hasFront = HasFront(ai, view);
                    foreach (int i in state.Combat)
                    {
                        AiUnit u = view.OwnUnits[i];
                        if (Units.Contains(u.Id) && !u.HasOrder && !(hasFront && WAR2D.Ai.Backline.Is(ai, u.Type)) && !spotters.Contains(u.Id)) ids.Add(u.Id);
                    }
                    if (ids.Count > 0 && Due(ai, AiKeys.Army)) ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.AttackMove, Goal), ForceKey);
                }
                // Micro (AI overhaul §2.3): on its attentive thinks only.
                if (!ai.Attentive) return Outcome.Running;
                // v0.21 part 3 §9: matchup targeting, pull-backs and range-keeping (from their Insight); focus fire where it doesn't target by matchup.
                if (!UnitControl.Fight(ai, view, state, Units, front, AiKeys.Of(AiKeys.Focus, 500 + Force.Id)) && ai.Difficulty.FocusFire) FocusFire(ai, view, state, front);
                if (ai.Difficulty.KeepsBacklineBack && !Sieging) KeepBackline(ai, view, state, GroupCentre(ai, view, true));
                if (ai.Difficulty.DigsPastWalls) DigWalls(ai, view, state, Breach.Count > 0 ? (float2)Breach[0] + 0.5f : centre);
                Detonate(ai, view, state);
                return Outcome.Running;
            }

            /// <summary>
            /// Gives the place up: a Main force's attack memory records the side failed (the cause: unreached, or walls); the
            /// force walks home. (The plan's NotFailedBefore reads that memory; the blackboard's avoid and unreached lists are
            /// no longer written: no one reads them since the army stopped choosing targets.)
            /// </summary>
            private void GiveUp(AiContext ai, float2 centre, string why, AttackCause cause)
            {
                army.Note(ai, $"gave up on {Target.x},{Target.y}: {why}");
                army.GiveUps++;
                if (learns && ai.Difficulty.AttackMemory)
                    army.Memory.Record(ai.State.RegionAt((float2)Target + 0.5f), AttackMemory.Sector(centre, (float2)Target + 0.5f), true, cause, ai.Now);
                Breach.Clear();
                breachReached = double.NaN;
                EndRecord(ai, ai.State);
                forces.Retreat(ai, Force, $"gave up on {Target.x},{Target.y}");
            }

            /// <summary>
            /// Sends the force to a staging point <c>StageDistance</c> short of the target, on the side it comes from, so it
            /// arrives together instead of strung out along the route; a target that close engages at once.
            /// </summary>
            private void BeginStage(AiContext ai)
            {
                TeamView view = ai.View;
                AiState state = ai.State;
                AiPlayConfig play = ai.Config.Play;
                Sieging = false;
                float2 from = GroupCentre(ai, view, false);
                bool walled = PlanBreach(ai, from);
                float2 to = (float2)Goal + 0.5f;
                float d = math.distance(from, to);
                float stageDistance = walled ? ai.Config.Reach.BreachStage : play.StageDistance;
                if (stageDistance <= 0f || d <= stageDistance * 1.5f)
                {
                    Engaged = true;
                    marching = false;
                    OrderGroup(ai, view, state, true);
                    return;
                }
                float2 approach = (from - to) / d;
                // v0.21 part 3 §11: it failed here from this side: it stages on another side it hasn't failed from.
                if (learns && ai.Difficulty.AttackMemory)
                {
                    int region = state.RegionAt(to);
                    int other = region >= 0 ? army.Memory.PreferredSector(region, AttackMemory.Sector(from, to)) : -1;
                    if (other >= 0)
                    {
                        approach = AttackMemory.Direction(other);
                        int r = region, side = other;
                        int2 goal = Goal;
                        ai.Log.Add(ai.Now, AiLogKind.Lesson, "Army", region, goal, () => $"region {r}: stages from side {side} (failed from the other)");
                    }
                }
                stage = state.GroundNear(to + approach * stageDistance, (int)math.max(stageDistance, 2f));
                if (view.TileAt(stage) != TileType.Ground)
                {
                    // No open ground there (rock all round): no staging, it goes straight in.
                    Engaged = true;
                    marching = false;
                    OrderGroup(ai, view, state, true);
                    return;
                }
                Engaged = false;
                marching = true;
                march.Begin(ai, Units, from, stage, OrderKind.AttackMove, play.MarchSeconds, AiPriority.High, ForceKey);
                orderedAt[AiKeys.Army] = ai.Now;
            }

            // ---- breaches (v0.21 §4.1) ----

            /// <summary>
            /// Fills <see cref="Breach"/> with the walls between <paramref name="from"/> and the target (empty when the way is
            /// open) and the floor tile on its side of the first one; true when a breach is needed. Only a Destroy base's
            /// attack breaks walls. Cut (rock all the way, or from a point off the floor): the plan it has stands, and the
            /// march's give-up handles a real dead end.
            /// </summary>
            private bool PlanBreach(AiContext ai, float2 from)
            {
                bool had = Breach.Count > 0;
                if (!breaches || ai.Reach == null) { breachPlanned = true; return false; }
                int2 fromTile = (int2)math.floor(from);
                Reach reach = ai.Reach.Query(fromTile, Target, ai.View.Tiles, ai.WallCostFn, breachScratch, out _, snap: 8);
                // Cut from here (a strung-out force's centre on rock, a relabel under way): the plan it has stands.
                if (reach == Reach.Cut) return had;
                breachPlanned = true;
                Breach.Clear();
                if (reach == Reach.Open || breachScratch.Count == 0) { breachReached = double.NaN; return false; }
                Breach.AddRange(breachScratch);
                int home = ai.Reach.ComponentAt(ai.Reach.NearestFloor(fromTile, 8));
                breachApproach = Breach[0];
                for (int k = 0; k < 4; k++)
                {
                    int2 n = Breach[0] + (k == 0 ? new int2(1, 0) : k == 1 ? new int2(-1, 0) : k == 2 ? new int2(0, 1) : new int2(0, -1));
                    if (ai.Reach.ComponentAt(n) == home) { breachApproach = n; break; }
                }
                if (!had) { army.BreachesStarted++; breachReached = double.NaN; army.Note(ai, $"breach: {Breach.Count} wall tiles at {Breach[0].x},{Breach[0].y} before {Target.x},{Target.y}"); }
                return true;
            }

            /// <summary>
            /// v0.21 §4.1, each think of an engaged attack with a breach: open now (the walls fell) → on to the target (a
            /// breach aim is met); still walled → the breach follows the cheapest walls (they may change); not open
            /// <c>BreachSeconds</c> after its front reached the wall → it gives the place up.
            /// </summary>
            private Outcome UpdateBreach(AiContext ai, TeamView view, AiState state, float2 front)
            {
                float r = ai.Config.Play.ArmyRadius;
                if (double.IsNaN(breachReached) && math.distancesq(front, (float2)breachApproach + 0.5f) <= r * r) breachReached = ai.Now;
                if (!PlanBreach(ai, front))
                {
                    breachReached = double.NaN;
                    if (aim == Aim.Breach) { army.Note(ai, "breach open"); EndRecord(ai, state); return Outcome.Done; }
                    army.Note(ai, $"breach open: on to {Target.x},{Target.y}");
                    OrderGroup(ai, view, state, true);
                    return Outcome.Running;
                }
                if (double.IsNaN(breachReached) || ai.Now - breachReached <= ai.Config.Reach.BreachSeconds) return Outcome.Running;
                GiveUp(ai, front, $"the breach at {Breach[0].x},{Breach[0].y} didn't open in {ai.Config.Reach.BreachSeconds:F0} s", AttackCause.Walls);
                return Outcome.Failed;
            }

            // ---- sieges and focus fire (AI overhaul §3.4, §3.6) ----

            /// <summary>
            /// Starts or ends a siege: turrets it knows at the target and units of its force that out-range them (by more than
            /// a tile) start one; the turrets there all gone (or none of its units out-ranging them left) end it, and the
            /// whole force engages.
            /// </summary>
            private void UpdateSiege(AiContext ai, TeamView view, AiState state)
            {
                float radius = ai.Config.Play.ArmyRadius;
                float turretRange = 0f;
                float best = float.MaxValue;
                int2 nearest = Target;
                float2 centre = GroupCentre(ai, view, false);
                foreach (AiBuilding b in ai.Board.EnemyBuildings.Values)
                {
                    if (b.Progress < 100 || !ai.Game.Buildings.TryGetValue(b.Type, out BuildingConfig c) || !c.IsAttacker) continue;
                    if (math.distancesq((float2)b.Anchor, (float2)Target) > radius * radius) continue;
                    turretRange = math.max(turretRange, c.Range);
                    float d = math.distancesq((float2)b.Anchor, centre);
                    if (d < best) { best = d; nearest = b.Anchor; }
                }
                int outranging = 0;
                if (turretRange > 0f)
                    foreach (int i in state.Combat)
                    {
                        AiUnit u = view.OwnUnits[i];
                        UnitConfig c = state.UnitOf(u.Type);
                        if (Units.Contains(u.Id) && c != null && c.Range > turretRange + 1f) outranging++;
                    }
                bool siege = turretRange > 0f && outranging > 0;
                if (!siege)
                {
                    if (Sieging)
                    {
                        Sieging = false;
                        army.Note(ai, "siege over: the whole force engages");
                        OrderGroup(ai, view, state, true);
                    }
                    return;
                }
                if (!Sieging) army.Note(ai, $"siege: {outranging} out-range the turrets at {Target.x},{Target.y}");
                Sieging = true;
                if (!Due(ai, AiKeys.Siege)) return;
                // Out-ranging units shell the nearest turret; the rest hold at the staging point, out of its reach.
                List<int> ids = army.ids, back = army.back;
                ids.Clear();
                back.Clear();
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (!Units.Contains(u.Id)) continue;
                    UnitConfig c = state.UnitOf(u.Type);
                    if (c != null && c.Range > turretRange + 1f) ids.Add(u.Id);
                    else if (math.distancesq(u.Position, (float2)stage) > radius * radius * 0.25f) back.Add(u.Id);
                }
                if (ids.Count > 0) ai.Propose(AiPriority.High, AiAction.OrderUnits(ids, OrderKind.AttackMove, nearest), ForceKey);
                if (back.Count > 0) ai.Propose(AiPriority.High, AiAction.OrderUnits(back, OrderKind.Move, stage), Key(AiKeys.Siege));
            }

            /// <summary>
            /// Focus fire, as close as attack-moves get (AI overhaul §3.6): its force's units already in range of the weakest
            /// enemy it sees near the front (within their range plus a tile) attack-move onto that enemy's tile; at least two
            /// of them, so a lone unit doesn't leave the force. The rest keep the force's order.
            /// </summary>
            private void FocusFire(AiContext ai, TeamView view, AiState state, float2 front)
            {
                if (!FocusTarget(view, front, ai.Config.Play.ArmyRadius, out float2 weakest)) return;
                List<int> ids = army.ids;
                ids.Clear();
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (!Units.Contains(u.Id)) continue;
                    UnitConfig c = state.UnitOf(u.Type);
                    if (c == null || c.Range <= 0f) continue;
                    float reach = c.Range + 1f;
                    if (math.distancesq(u.Position, weakest) <= reach * reach) ids.Add(u.Id);
                }
                if (ids.Count >= 2 && Due(ai, AiKeys.Focus)) ai.Propose(AiPriority.Normal + 5f, AiAction.OrderUnits(ids, OrderKind.AttackMove, (int2)math.floor(weakest)), Key(AiKeys.Focus));
            }

            // ---- trades (AI overhaul §4.1) ----

            /// <summary>Starts the attack's ledger: the enemy losses seen so far, its force's worth, and whether turrets defend the target more than an army.</summary>
            private void StartRecord(AiContext ai, int2 target)
            {
                recording = true;
                recordEnemyLost = ai.Board.EnemyLost;
                startWorth = WorthOf(ai, Units);
                addedWorth = 0f;
                letGoWorth = 0f;
                recordTarget = target;
                // The lesson is about what really defends it: the true records, not its beliefs (v0.21.3 §7).
                float turrets = AiForces.KnownTurrets(ai, (float2)target + 0.5f, ai.Config.Play.ArmyRadius, TargetOwner, truth: true).Value;
                recordTurrets = turrets > 0f && turrets >= AiForces.EnemyArmy(ai, TargetOwner, truth: true).Value;
                recordRegion = ai.State.RegionAt((float2)target + 0.5f);
                recordSector = AttackMemory.Sector(Units.Count > 0 ? GroupCentre(ai, ai.View, false) : ai.State.Home, (float2)target + 0.5f);
                if (learns && ai.Difficulty.AttackMemory && recordRegion >= 0 && army.Memory.Need(recordRegion, recordSector, ai.Config.Commander) > 1f) army.RepeatFailures++;
            }

            /// <summary>
            /// Ends the attack's ledger: its trade (enemy worth lost over its force's own) moves its caution, and a bad one counts
            /// in its bad-trade streak (and, when turrets defended it, weighs its counters against turrets more); the attack
            /// memory records the place and side. An attack that never really fought (both losses under a tenth of its worth), or
            /// one that isn't a Destroy base's Main force, teaches nothing.
            /// </summary>
            private void EndRecord(AiContext ai, AiState state)
            {
                if (!recording) return;
                recording = false;
                if (!learns) return;
                AiPolicyConfig policy = ai.Policy;
                float enemy = ai.Board.EnemyLost - recordEnemyLost, own = OwnLost(ai);
                if (enemy + own < 0.1f * (startWorth + addedWorth)) return;
                float trade = enemy / math.max(1f, own);
                army.LastTrade = trade;
                string verdict = "even";
                if (trade < policy.BadTrade)
                {
                    army.Caution = math.min(policy.MaxCaution, army.Caution * policy.CautionUp);
                    army.BadTradeStreak++;
                    if (recordTurrets) state.TurretCounterBoost = policy.TurretCounterBoost;
                    verdict = "bad";
                }
                else if (trade > policy.GoodTrade)
                {
                    army.Caution = math.max(policy.MinCaution, army.Caution * policy.CautionDown);
                    army.BadTradeStreak = 0;
                    verdict = "good";
                }
                // v0.21 part 3 §11: the lesson for this place and side.
                if (ai.Difficulty.AttackMemory && recordRegion >= 0 && verdict != "even")
                {
                    bool failed = verdict == "bad";
                    AttackCause cause = !failed ? AttackCause.None : recordTurrets ? AttackCause.Turrets : Breach.Count > 0 ? AttackCause.Walls : AttackCause.Army;
                    army.Memory.Record(recordRegion, recordSector, failed, cause, ai.Now);
                    int region = recordRegion, sector = recordSector;
                    AttackMemory memory = army.Memory;
                    AiCommanderConfig commander = ai.Config.Commander;
                    ai.Log.Add(ai.Now, AiLogKind.Lesson, "Army", region, recordTarget, () => $"region {region} from side {sector}: {(failed ? $"failed ({cause})" : "good")}, needs ×{memory.Need(region, sector, commander):0.00} there now");
                }
                string line = $"{state.PlayingSeconds / 60.0:F1}m {verdict} trade {trade:F2} (killed {enemy:F0}, lost {own:F0}) at {recordTarget.x},{recordTarget.y}, caution {army.Caution:F2}";
                if (army.Trades.Count >= 20) army.Trades.RemoveAt(0);
                army.Trades.Add(line);
                army.Note(ai, line);
            }

            /// <summary>Orders the whole force at the target (with <c>KeepsBacklineBack</c>: its Artillery and Snipers to a point behind the front).</summary>
            private void OrderGroup(AiContext ai, TeamView view, AiState state, bool force)
            {
                PlanBreach(ai, GroupCentre(ai, view, false));
                List<int> ids = GroupIds(ai, view, state, ai.Difficulty.KeepsBacklineBack);
                if (ids.Count > 0) ai.Propose(AiPriority.High, AiAction.OrderUnits(ids, OrderKind.AttackMove, Goal), ForceKey);
                orderedAt[AiKeys.Army] = ai.Now;
                if (ai.Difficulty.KeepsBacklineBack) KeepBackline(ai, view, state, GroupCentre(ai, view, true), force);
            }

            /// <summary>v0.21.4 §4: the force's backline kept at its stand-off from the enemy (<see cref="WAR2D.Ai.Backline.Keep"/>); its Scouts spot ahead of the front.</summary>
            private void KeepBackline(AiContext ai, TeamView view, AiState state, float2 front, bool force = false)
            {
                bool any = false;
                if (!HasFront(ai, view)) { spotters.Clear(); return; }
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (Units.Contains(u.Id) && WAR2D.Ai.Backline.Is(ai, u.Type)) { any = true; break; }
                }
                if (!any) { spotters.Clear(); return; }
                WAR2D.Ai.Backline.Keep(ai, Units, front, (float2)Target + 0.5f, Force.Id);
                if (!force && !Due(ai, AiKeys.Backline)) return;
                Spot(ai, view, state, front, math.normalizesafe((float2)Target - front));
            }

            /// <summary>
            /// v0.20 (spec §10): its Scouts in the force, up to <c>Spotters</c>, go ahead of the front so its Artillery (which
            /// fires twice as far as it sees) and Snipers fire to their full range on what they see. They walk there (a Move),
            /// so they look rather than fight.
            /// </summary>
            private void Spot(AiContext ai, TeamView view, AiState state, float2 front, float2 toTarget)
            {
                int want = ai.Difficulty.Spotters;
                spotters.Clear();
                if (want <= 0) return;
                foreach (int i in state.Combat)
                {
                    if (spotters.Count >= want) break;
                    AiUnit u = view.OwnUnits[i];
                    if (u.Type == UnitType.Scout && Units.Contains(u.Id)) spotters.Add(u.Id);
                }
                if (spotters.Count == 0) return;
                float2 ahead = front + toTarget * ai.Config.Play.SpotterLead;
                int2 tile = math.clamp((int2)math.floor(ahead), 0, new int2(view.Width - 1, view.Height - 1));
                ai.Propose(AiPriority.Normal, AiAction.OrderUnits(spotters, OrderKind.Move, tile), Key(AiKeys.Backline, 1));
            }

            /// <summary>
            /// The home guard's units gathered at the gathering point join a Main force once there are <c>ReinforceSize</c>
            /// of them (not within <c>HomeGuardSeconds</c> of a threat at its base); they gather behind the front first.
            /// </summary>
            private void Reinforce(AiContext ai, TeamView view, AiState state)
            {
                List<int> ids = army.ids;
                ids.Clear();
                float2 g = (float2)state.GatherPoint + 0.5f;
                float r2 = ai.Config.Play.ArmyRadius * ai.Config.Play.ArmyRadius;
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (Units.Contains(u.Id) || Busy(state, u.Id) || forces.Of(u.Id) != null || math.distancesq(u.Position, g) > r2) continue;
                    ids.Add(u.Id);
                }
                if (ids.Count < ai.Config.Play.ReinforceSize) return;
                // A home guard after a threat at its base stays home (AI overhaul §3.5).
                if (ai.Policy.HomeGuardShare > 0f && ai.Now - ai.Board.LastBaseThreat <= ai.Policy.HomeGuardSeconds) return;
                addedWorth += WorthOf(ai, ids);
                forces.Add(Force, ids);
                foreach (int id in ids) state.Tasked.Add(id);
                // They gather behind the front first (2026-11-23: sent at the target, each batch walked into the fight alone);
                // once there and idle, the fight's own loop sends them on with the rest.
                int2 rally = stage;
                if (Engaged)
                {
                    float2 front = FrontCentre(view, state, ai.Config.Play.ArmyRadius);
                    float2 homeward = math.normalizesafe(state.Home - front, float2.zero);
                    rally = state.GroundNear(front + homeward * ai.Config.Play.StageDistance, (int)ai.Config.Play.StageDistance);
                }
                ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.AttackMove, rally), Key(AiKeys.Army, 1));
            }

            /// <summary><c>DigsPastWalls</c>: Diggers in the force dig out the enemy walls it knows near the force.</summary>
            private void DigWalls(AiContext ai, TeamView view, AiState state, float2 centre)
            {
                if (!Due(ai, AiKeys.Dig)) return;
                List<int> back = army.back;
                back.Clear();
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (Units.Contains(u.Id) && u.Type == UnitType.Digger && u.Work == 0) back.Add(u.Id);
                }
                if (back.Count == 0) return;
                float r = ai.Config.Play.ArmyRadius;
                float best = r * r;
                int wall = -1;
                foreach (KeyValuePair<int, AiWall> w in view.Walls)
                {
                    if (w.Value.OwnerId == ai.Owner || !view.IsEnemy(w.Value.OwnerId)) continue;
                    float2 at = new float2(w.Key % view.Width, w.Key / view.Width) + 0.5f;
                    float d = math.distancesq(at, centre);
                    if (d < best) { best = d; wall = w.Key; }
                }
                if (wall < 0) return;
                int2 t = new int2(wall % view.Width, wall / view.Width);
                int half = (int)math.max(1f, ai.Config.Play.DefenceSpread * 0.5f);
                ai.Propose(AiPriority.Normal, AiAction.DigArea(back, t - half, t + half), Key(AiKeys.Dig));
            }

            /// <summary>Bombers blow up beside a clump of enemies it sees, or beside an enemy wall.</summary>
            private void Detonate(AiContext ai, TeamView view, AiState state)
            {
                List<int> back = army.back;
                back.Clear();
                int checks = 0;
                UnitConfig bomber = state.UnitOf(UnitType.Bomber);
                if (bomber == null) return;
                float r2 = bomber.BlastRadius * bomber.BlastRadius;
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (u.Type != UnitType.Bomber || !Units.Contains(u.Id) || checks++ >= ai.Config.Play.BomberChecks) continue;
                    int near = 0;
                    foreach (AiUnit e in view.OtherUnits)
                        if (view.IsEnemy(e.OwnerId) && math.distancesq(e.Position, u.Position) <= r2 && ++near >= ai.Config.Play.BomberClump) break;
                    bool wall = false;
                    int2 at = (int2)math.floor(u.Position);
                    for (int y = -1; y <= 1 && !wall; y++)
                        for (int x = -1; x <= 1 && !wall; x++)
                        {
                            int2 t = at + new int2(x, y);
                            if (t.x < 0 || t.y < 0 || t.x >= view.Width || t.y >= view.Height) continue;
                            wall = view.Walls.TryGetValue(t.y * view.Width + t.x, out AiWall w) && w.OwnerId != ai.Owner && view.IsEnemy(w.OwnerId);
                        }
                    if (near >= ai.Config.Play.BomberClump || wall) back.Add(u.Id);
                }
                if (back.Count > 0) ai.Propose(AiPriority.High, AiAction.Detonate(back), Key(AiKeys.Detonate));
            }

            // ---- helpers ----

            /// <summary>
            /// Its force's losses since it started: its worth then and the reinforcements it took in, less the worth of its units
            /// alive now (dead ones have left the force) and of those let go as stragglers. Worth is a unit's full cost, as its
            /// side counts the enemy's losses.
            /// </summary>
            private float OwnLost(AiContext ai) => math.max(0f, startWorth + addedWorth - letGoWorth - WorthOf(ai, Units));

            /// <summary>The full cost of its own units among <paramref name="units"/>.</summary>
            private static float WorthOf(AiContext ai, ICollection<int> units)
            {
                float sum = 0f;
                foreach (AiUnit u in ai.View.OwnUnits) if (units.Contains(u.Id)) sum += StrengthEstimate.Value(ai.Game, u.Type);
                return sum;
            }

            /// <summary>The centre of the force's units within <paramref name="radius"/> of its unit nearest the target.</summary>
            public float2 FrontCentre(TeamView view, AiState state, float radius)
            {
                float best = float.MaxValue;
                float2 lead = Target;
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (!Units.Contains(u.Id)) continue;
                    float d = math.distancesq(u.Position, Target);
                    if (d < best) { best = d; lead = u.Position; }
                }
                float2 sum = 0;
                int n = 0;
                float r2 = radius * radius;
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (!Units.Contains(u.Id) || math.distancesq(u.Position, lead) > r2) continue;
                    sum += u.Position;
                    n++;
                }
                return n > 0 ? sum / n : lead;
            }

            /// <summary>True when the force has a unit that isn't backline (a force of only long-range units has no backline: they are its front).</summary>
            private bool HasFront(AiContext ai, TeamView view)
            {
                foreach (AiUnit u in view.OwnUnits)
                    if (Units.Contains(u.Id) && !WAR2D.Ai.Backline.Is(ai, u.Type)) return true;
                return false;
            }

            private float2 GroupCentre(AiContext ai, TeamView view, bool frontOnly)
            {
                float2 sum = 0;
                int n = 0;
                frontOnly = frontOnly && HasFront(ai, view);
                foreach (AiUnit u in view.OwnUnits)
                {
                    if (!Units.Contains(u.Id) || (frontOnly && WAR2D.Ai.Backline.Is(ai, u.Type))) continue;
                    sum += u.Position;
                    n++;
                }
                return n > 0 ? sum / n : (float2)Target;
            }

            /// <summary>The army's id scratch filled with the force (without its Artillery and Snipers when <paramref name="frontOnly"/>).</summary>
            private List<int> GroupIds(AiContext ai, TeamView view, AiState state, bool frontOnly)
            {
                List<int> ids = army.ids;
                ids.Clear();
                frontOnly = frontOnly && HasFront(ai, view);
                foreach (int i in state.Combat)
                {
                    AiUnit u = view.OwnUnits[i];
                    if (Units.Contains(u.Id) && !(frontOnly && WAR2D.Ai.Backline.Is(ai, u.Type))) ids.Add(u.Id);
                }
                return ids;
            }

            /// <summary>True when its orders keyed <paramref name="key"/> may be given now (at most every <c>OrderSeconds</c>).</summary>
            private bool Due(AiContext ai, int key)
            {
                if (orderedAt.TryGetValue(key, out double at) && ai.Now - at < ai.Config.Play.OrderSeconds) return false;
                orderedAt[key] = ai.Now;
                return true;
            }
        }

        /// <summary>Focus fire: the most damaged enemy unit it sees near its force.</summary>
        private static bool FocusTarget(TeamView view, float2 centre, float radius, out float2 at)
        {
            at = default;
            float r2 = radius * radius, lowest = float.MaxValue;
            foreach (AiUnit u in view.OtherUnits)
            {
                if (!view.IsEnemy(u.OwnerId) || math.distancesq(u.Position, centre) > r2) continue;
                if (u.Health < lowest) { lowest = u.Health; at = u.Position; }
            }
            return lowest < float.MaxValue;
        }

        private static int EnemiesNear(TeamView view, float2 at, float radius)
        {
            int n = 0;
            float r2 = radius * radius;
            foreach (AiUnit u in view.OtherUnits) if (view.IsEnemy(u.OwnerId) && math.distancesq(u.Position, at) <= r2) n++;
            return n;
        }
    }
}
