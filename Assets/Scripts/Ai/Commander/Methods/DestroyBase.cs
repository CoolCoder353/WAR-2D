using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.3: what the Destroy base methods share. A Destroy base objective is about an enemy's base: <c>o.Owner</c>,
    /// its HQ <c>o.Target</c> at <c>o.At</c>. The army it needs is the enemy's believed strength at home (as the Eliminate
    /// ambition reads it: army + <c>DefenceWeight</c> × defence) × <c>AttackAdvantage</c>; building a plan proposes the child
    /// <c>Army</c> of that strength (parent <c>o.Id</c>; proposing again only refreshes it, and the army wait refreshes it each
    /// time it is checked, so the Army runs while its parent waits for it). Timing's steps: <c>WaitUntil</c> its army has the
    /// strength → <c>FormForce</c> (share key <c>Force(o.Id)</c>) → <c>Move</c> to the gathering point (the staging point
    /// <c>StageDistance</c> short of the HQ on its side, another side when the attack memory says it failed from this one;
    /// the attack execution keeps the staging rules: <c>StageMinShare</c>, <c>MarchSlack</c>, stragglers) → <c>Attack</c>
    /// the HQ → <c>Attack</c> the rest of the base → <c>WaitUntil</c> no building of theirs it believes in is left within
    /// <c>BaseRadius</c> of <c>o.At</c> (the objective is Done then). The force holds its strength while it marches and
    /// attacks. Its plans depend on the base being believed (<see cref="Assumptions.BaseBelieved"/>: the HQ, or the rest
    /// once the HQ attack is under way), the way not having failed before, and its force beating what is believed there
    /// (projected, then the retreat line once formed). A way that doesn't breach doesn't apply while walls block the way
    /// and no breach is ready (only Siege gets through them).
    /// </summary>
    public abstract class DestroyBaseMethod : MethodBase
    {
        private static readonly IAssumption[] Holds =
        {
            WAR2D.Ai.Assumptions.BaseBelieved, WAR2D.Ai.Assumptions.NotFailedBefore, WAR2D.Ai.Assumptions.StrongerProjected,
        };

        /// <summary>Breach tile scratch (a method object belongs to one brain's library).</summary>
        protected readonly List<int2> Breach = new List<int2>(8);

        /// <inheritdoc/>
        public override ObjectiveKind For => ObjectiveKind.DestroyBase;

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => Holds;

        /// <summary>True unless walls block the way and no breach is ready (only Siege gets through them then).</summary>
        public override bool Applies(AiContext ai, Objective o) => !Walled(ai, o, null) || BreachReady(ai);

        // ---- the army ----

        /// <summary>
        /// The strength (worth) its army needs for the attack: the worth at which part 3's fight model
        /// (<see cref="WorthFor"/>: Lanchester's square law) gives its army the advantage the attack wants now
        /// (<see cref="AttackFactor"/>) × what its attack memory asks there (<see cref="AttackMemory.Need"/>: <c>FailedRaise</c> per
        /// failure from the side it attacks from, the side <see cref="GatherPoint"/> picks) over the enemy's believed strength
        /// at home (Eliminate's reading, an army it has never seen taken as its own army's equal: stall 2, G4 and review I3),
        /// and at least the enemy forces believed at the target (<see cref="WAR2D.Ai.Assumptions.BelievedThere"/>), at least 1
        /// (and at least <c>o.Strength</c> when the objective names one). It is the go/no-go bar of the army wait and the
        /// size its child Army is asked for; the force that goes is its whole free army (review I1).
        /// </summary>
        public static float Needed(AiContext ai, Objective o)
        {
            float own = StrengthEstimate.Own(ai.Game, ai.View, float2.zero, 0f);
            float theirs = Ambitions.Theirs(ai, o.Owner, ai.Config.Commander.Ambitions.Eliminate, out bool _, own);
            theirs = math.max(theirs, WAR2D.Ai.Assumptions.BelievedThere(ai, o));
            float want = AttackFactor(ai);
            AttackMemory memory = MemoryOf(ai);
            if (memory != null)
            {
                float2 from = ai.State.Home, to = (float2)o.At + 0.5f;
                int region = ai.State.RegionAt(to);
                if (region >= 0)
                {
                    int side = AttackMemory.Sector(from, to);
                    int other = memory.PreferredSector(region, side);
                    want *= memory.Need(region, other >= 0 ? other : side, ai.Config.Commander);
                }
            }
            float need = math.max(WorthFor(ai, o.Owner, theirs, want), o.Strength);
            return math.isfinite(need) ? math.max(1f, need) : 1f;
        }

        /// <summary>
        /// Review I2: the worth its army needs for part 3's fight-model advantage (<see cref="FightModel.Advantage"/>,
        /// Lanchester's square law, as part 3's <c>TryStartAttack</c> compared its need to) to reach <paramref name="want"/>
        /// over <paramref name="owner"/>'s army believed worth <paramref name="theirs"/>. The model weighs its army's mix against
        /// theirs (its makeup as believed; its own army's when it has seen none of their fighting units), that army scaled to
        /// <paramref name="theirs"/> (their defence and the forces believed at the target count as more of it); the advantage
        /// grows as the square of a side's size, so the need is its own worth × √(want / advantage now): about
        /// theirs × √want for like armies. With no army of its own, or nothing of theirs that fights, theirs × √want.
        /// </summary>
        public static float WorthFor(AiContext ai, int owner, float theirs, float want)
        {
            if (!(theirs > 0f) || !(want > 0f)) return 0f;
            float root = math.sqrt(want);
            Force ours = AiForces.Own(ai);
            Force army = Ambitions.ArmySeen(ai, owner) ? AiForces.EnemyArmy(ai, owner) : ours;
            if (ours.Empty || army.Empty || !(army.Value > 0f)) return theirs * root;
            float advantage = FightModel.Advantage(ours, army, ai.Policy.RangeWeight);
            if (!(advantage > 0f) || !math.isfinite(advantage)) return theirs * root;
            return ours.Value * (theirs / army.Value) * math.sqrt(want / advantage);
        }

        /// <summary>
        /// The advantage an attack wants now (stall 2, G1: part 3's <c>ArmyManager.Need</c>): <c>AttackAdvantage</c> × the
        /// style's <c>AttackRatioScale</c> × its <c>Caution</c> (raised by bad trades, lowered by good ones) × its idle factor
        /// (<see cref="ArmyManager.IdleFactor"/>: down to <c>IdleFloor</c> of itself the longer its army waits for a push).
        /// No floor at parity: a style and an idle army may attack an equal. A fight-model advantage (the square law), as part
        /// 3 compared it (review I2; <see cref="WorthFor"/>).
        /// </summary>
        public static float AttackFactor(AiContext ai)
        {
            ArmyManager army = ai.Brain?.Manager<ArmyManager>();
            float f = ai.Policy.AttackAdvantage * ai.Style.AttackRatioScale * (army?.Caution ?? 1f) * (army?.IdleFactor(ai) ?? 1f);
            return math.isfinite(f) && f > 0f ? f : math.max(0.1f, ai.Policy.AttackAdvantage);
        }

        /// <summary>
        /// Its free army for an attack (part 3's <c>CountArmy</c>): its fighting units not scouting, not answering an alarm and
        /// in no force or attack but this objective's own main force and its forces whose work is done (a Starve strike's:
        /// <see cref="ForceCommander.DoneWith"/>; the main force takes them). Returns their worth; <paramref name="count"/> is
        /// how many.
        /// </summary>
        public static float Free(AiContext ai, Objective o, out int count)
        {
            count = 0;
            float worth = 0f;
            AiState state = ai.State;
            ForceCommander forces = ai.Brain?.Manager<ForceCommander>();
            foreach (int i in state.Combat)
            {
                AiUnit u = ai.View.OwnUnits[i];
                if (state.Scouts.Contains(u.Id) || state.Responding.Contains(u.Id)) continue;
                ForceGroup f = forces?.Of(u.Id);
                if (f != null ? f.Objective != o.Id || (f.Kind != ForceKind.Main && !ForceCommander.DoneWith(o, f)) : state.Tasked.Contains(u.Id)) continue;
                count++;
                worth += StrengthEstimate.Of(ai.Game, u);
            }
            return worth;
        }

        /// <summary>
        /// True while a Destroy base runs whose plan has reached its army wait (the WaitUntil its main FormForce follows): its
        /// army is waiting for the push, so the idle clock runs. Not while a Starve plan's expansion strikes run first (review
        /// M1), nor once the wait has passed.
        /// </summary>
        public static bool Waiting(AiContext ai) => WaitingOne(ai) != null;

        /// <summary>The first Destroy base that is <see cref="Waiting"/> at its army wait, or null.</summary>
        public static Objective WaitingOne(AiContext ai)
        {
            IReadOnlyList<Objective> all = ai.Commander?.All;
            if (all == null) return null;
            for (int i = 0; i < all.Count; i++)
            {
                Objective o = all[i];
                if (!o.Running || o.Kind != ObjectiveKind.DestroyBase || o.Plan == null) continue;
                Step wait = ArmyWaitOf(o);
                if (wait != null && (wait.State == StepState.Due || wait.State == StepState.Running)) return o;
            }
            return null;
        }

        /// <summary>The army wait of a Destroy base's plan (the WaitUntil its main FormForce follows), or null.</summary>
        public static Step ArmyWaitOf(Objective o)
        {
            Step form = WAR2D.Ai.Assumptions.FormStep(o);
            if (form == null || form.After < 0 || form.After >= o.Plan.Steps.Count) return null;
            Step wait = o.Plan.Steps[form.After];
            return wait.Kind == StepKind.WaitUntil ? wait : null;
        }

        /// <summary>
        /// Review M2: a technical tolerance, not a balance number: a size within this share of the plan's is no new size (the
        /// idle clock and its own army move what the attack needs a little every think, and each resize refits the projection).
        /// </summary>
        public const float ResizeShare = 0.02f;

        /// <summary>
        /// Stall 2 (G3): before its main force forms, a plan follows what the attack needs now (<see cref="Needed"/>: the enemy
        /// it believes in grows, the idle clock lowers the advantage it wants): its FormForce and the steps after it that hold
        /// the force's strength take the new strength, and its child Army follows. Once its army wait has passed
        /// (<paramref name="passed"/>: it passes now) the FormForce is its whole free army (<see cref="Free"/>), not the
        /// need (review I1: the idle clock and caution lower only the go/no-go bar, as in part 3), while the steps after it
        /// keep holding what the attack needs, at most that army (review R2-1: their strength is read only by the
        /// projection, which must keep the slack between the army and the need, or an under-filled Defend fitted first
        /// pushes the formed force's Move a bucket later every think). Returns true when either size changed by more than <see cref="ResizeShare"/>. A plan whose
        /// force formed keeps its size (the retreat line judges it then).
        /// <para>
        /// Once the wait has passed no step holds more than the free army, whatever <see cref="ResizeShare"/> allows: the
        /// projection has only the army it holds now, so a FormForce or a Move asking for more was fitted a bucket later at
        /// every think (on units still to come) and never started, and the objective was dropped at its deadline. A need a
        /// misjudged enemy put just above the army at the check before the wait passed stayed on the FormForce, within
        /// <see cref="ResizeShare"/> of the free army; with its army at its cap, a Rusher of 425 units never attacked. Its
        /// child Army is still asked for the whole need.
        /// </para>
        /// </summary>
        public static bool Resize(AiContext ai, Objective o, bool passed = false)
        {
            if (o.Kind != ObjectiveKind.DestroyBase || o.Plan == null) return false;
            Step form = WAR2D.Ai.Assumptions.FormStep(o);
            if (form == null || form.Done) return false;
            int index = o.Plan.Steps.IndexOf(form);
            float need = Needed(ai, o), now = need, was = form.Needs.Strength, hold = need;
            float free = passed || (ArmyWaitOf(o)?.Done ?? false) ? Free(ai, o, out _) : 0f;
            bool capped = free > 0f; // the wait passed and it has a free army: it is the force, and no step holds more
            if (capped)
            {
                now = free;
                hold = math.min(need, free);
            }
            // What the steps after it hold now (the first of them that holds a strength): the FormForce's own size until the
            // wait passed, the need after.
            float held = was;
            for (int i = index + 1; i < o.Plan.Steps.Count; i++)
                if (o.Plan.Steps[i].Needs.Strength > 0f) { held = o.Plan.Steps[i].Needs.Strength; break; }
            bool formMoved = math.abs(now - was) > ResizeShare * math.max(1f, was) || (capped && was > free);
            bool heldMoved = math.abs(hold - held) > ResizeShare * math.max(1f, held) || (capped && held > free);
            if (!formMoved && !heldMoved) return false;
            if (formMoved) form.Needs.Strength = now;
            if (heldMoved)
                for (int i = index + 1; i < o.Plan.Steps.Count; i++)
                {
                    Step s = o.Plan.Steps[i];
                    if (s.Needs.Strength == held) s.Needs.Strength = hold;
                }
            form.Text = $"main force of {form.Needs.Strength:0}";
            ProposeArmy(ai, o, need, ArmyBy(ai, o, need));
            return true;
        }

        /// <summary>Its attack memory (the Army manager's), or null when its difficulty keeps none.</summary>
        public static AttackMemory MemoryOf(AiContext ai) => ai.Difficulty.AttackMemory ? ai.Brain?.Manager<ArmyManager>()?.Memory : null;

        /// <summary>
        /// When the army is wanted: <c>o.By</c> when the objective has one, else <c>ArmyLeadSeconds</c> after it started (as the
        /// Eliminate ambition asks); when its spare income can't raise <paramref name="needed"/> by then, when it can.
        /// </summary>
        public static double ArmyBy(AiContext ai, Objective o, float needed)
        {
            double now = ai.Now;
            if (!double.IsInfinity(o.By) && !double.IsNaN(o.By)) return o.By;
            double by = (double.IsNaN(o.Started) ? now : o.Started) + ai.Config.Commander.Ambitions.Eliminate.ArmyLeadSeconds;
            float own = StrengthEstimate.Own(ai.Game, ai.View, float2.zero, 0f);
            float spare = ai.State.Income - ai.State.Upkeep;
            float projected = own + math.max(0f, spare) * (float)math.max(0.0, by - now);
            if (needed > projected && spare > 0f) by = now + (needed - own) / spare;
            return by;
        }

        /// <summary>Proposes (or refreshes) the child Army of the objective: <paramref name="needed"/> by <paramref name="by"/>, parent <c>o.Id</c>.</summary>
        public static void ProposeArmy(AiContext ai, Objective o, float needed, double by) =>
            ai.Commander?.Propose(ObjectiveKind.Army, o.Ambition, o.Value, o.At, owner: o.Owner, strength: needed, by: by, parent: o.Id, detail: "for destroy base");

        private static int FreeCount(AiContext ai, Objective o)
        {
            Free(ai, o, out int n);
            return n;
        }

        /// <summary>
        /// The army wait: done once its own army's strength is at least what the attack needs now (<see cref="Needed"/>,
        /// recomputed at each check, so it follows what it learns of them) and it has the style's <c>AttackArmySize</c> free
        /// fighting units (<see cref="Free"/>; part 3's <c>TryStartAttack</c>, review I3); while not, it refreshes the child
        /// Army's proposal at that size. As it passes, the FormForce is resized to the whole free army (review I1) and the
        /// objective's deadline is estimated again by the first fit that fits (stall fix 3, F4; the one it had stands until then,
        /// review I1). It takes no time of its own: the
        /// FormForce after it is fitted where the projection has the strength (the child Army's production is fitted first).
        /// </summary>
        protected static Step ArmyWait(AiContext ai, Objective o, float needed) => new Step
        {
            Kind = StepKind.WaitUntil, At = (int2)math.floor(ai.State.Home),
            Until = ctx =>
            {
                float now = Needed(ctx, o);
                if (StrengthEstimate.Own(ctx.Game, ctx.View, float2.zero, 0f) >= now && FreeCount(ctx, o) >= math.max(1, ctx.Style.AttackArmySize))
                {
                    Resize(ctx, o, passed: true); // the force is its whole free army (review I1)
                    // Stall fix 3 (F4): the deadline the first fit set assumed the army would come in time; it is estimated
                    // again from the steps still ahead (the march), once. Review I1: it stands until a refit fits.
                    ctx.Commander?.Reestimate(o);
                    return true;
                }
                ProposeArmy(ctx, o, now, ArmyBy(ctx, o, now));
                return false;
            },
            Text = $"army of {needed:0}",
        };

        /// <summary>True when no building of <c>o.Owner</c> it believes in (Stale ones count) stands within <c>BaseRadius</c> of <c>o.At</c>.</summary>
        public static bool BaseGone(AiContext ai, Objective o)
        {
            float r2 = ai.Config.Play.BaseRadius * ai.Config.Play.BaseRadius;
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
                if (b.OwnerId == o.Owner && math.distancesq((float2)b.Anchor, (float2)o.At) <= r2) return false;
            return true;
        }

        // ---- breach ----

        /// <summary>True when walls block the way from home to <c>o.At</c> (the reach map); fills <paramref name="breach"/> (when given) with the wall tiles, home side first.</summary>
        public static bool Walled(AiContext ai, Objective o, List<int2> breach)
        {
            breach?.Clear();
            if (ai.Reach == null || ai.View == null) return false;
            return ai.Reach.Query((int2)math.floor(ai.State.Home), o.At, ai.View.Tiles, ai.WallCostFn, breach, out _, snap: 8) == Reach.Walled;
        }

        /// <summary>
        /// True once a Breach capability is done: a Breach objective ended Done lately, or the breaching unit's producer stands
        /// and one of its units is out.
        /// </summary>
        public static bool BreachReady(AiContext ai)
        {
            IReadOnlyList<Objective> all = ai.Commander?.All;
            if (all != null)
                for (int i = 0; i < all.Count; i++)
                    if (all[i].Kind == ObjectiveKind.Capability && all[i].Capability == CapabilityKind.Breach && all[i].State == ObjectiveState.Done) return true;
            UnitType unit = CapabilityTech.Breacher(ai);
            if (unit == UnitType.None) return false;
            BuildingType producer = ArmyMakeup.ProducerOf(unit);
            if (producer == BuildingType.None || ai.State.CompleteCount[(int)producer] <= 0) return false;
            foreach (AiUnit u in ai.View.OwnUnits) if (u.Type == unit) return true;
            return false;
        }

        // ---- where ----

        /// <summary>
        /// A point <paramref name="distance"/> short of <paramref name="target"/> on the side of <paramref name="from"/> (ground near
        /// it), or on <paramref name="side"/> (an attack-memory sector, -1: the side of <paramref name="from"/>); the target
        /// itself when it is within one and a half of that.
        /// </summary>
        public static int2 StageShort(AiContext ai, float2 from, int2 target, float distance, int side = -1)
        {
            float2 to = (float2)target + 0.5f;
            float d = math.distance(from, to);
            if (distance <= 0f || d <= distance * 1.5f) return target;
            float2 approach = side >= 0 ? AttackMemory.Direction(side) : (from - to) / d;
            return ai.State.GroundNear(to + approach * distance, (int)math.max(distance, 2f));
        }

        /// <summary>
        /// Review R2-5: a siege's gathering point before the wall tile <paramref name="wall"/>: <paramref name="distance"/> short
        /// of the floor tile on its side of it (the reach map's component of home, where its units walk from home without
        /// crossing a wall: the tile the attack execution goes to to break it), towards home; never on the far side of the ring
        /// (a point straight towards home from a wall tile on the side or far side of a ring is inside it). Along that line, the
        /// farthest open ground of its side within <paramref name="distance"/>; that floor tile itself when there is none.
        /// Without a reach map, or with no floor of its side beside the wall, <see cref="StageShort"/> from home.
        /// </summary>
        public static int2 BreachGather(AiContext ai, int2 wall, float distance)
        {
            float2 home = ai.State.Home;
            ReachMap reach = ai.Reach;
            if (reach == null || ai.View == null) return StageShort(ai, home, wall, distance);
            int side = reach.ComponentAt(reach.NearestFloor((int2)math.floor(home), 8));
            int2 face = wall;
            bool found = false;
            for (int k = 0; k < 4 && !found && side >= 0; k++)
            {
                int2 n = wall + (k == 0 ? new int2(1, 0) : k == 1 ? new int2(-1, 0) : k == 2 ? new int2(0, 1) : new int2(0, -1));
                if (reach.ComponentAt(n) == side) { face = n; found = true; }
            }
            if (!found) return StageShort(ai, home, wall, distance);
            float2 to = (float2)face + 0.5f;
            float d = math.distance(home, to);
            if (distance <= 0f || d <= distance * 1.5f) return face;
            float2 back = (home - to) / d;
            for (int step = (int)math.floor(distance); step >= 1; step--)
            {
                int2 c = (int2)math.floor(to + back * step);
                for (int r = 0; r <= 2; r++)
                    for (int i = 0, n = r == 0 ? 1 : 8 * r; i < n; i++)
                    {
                        int2 t = c + Placement.RingOffset(r, i);
                        if (reach.ComponentAt(t) == side && ai.View.TileAt(t) == TileType.Ground && !ai.State.Placement.IsUsed(t)) return t;
                    }
            }
            return face;
        }

        /// <summary>
        /// The gathering point of an attack on <c>o.At</c> from home: <c>StageDistance</c> short of it, on another side when its
        /// attack memory failed from this one (as the attack execution stages).
        /// </summary>
        public static int2 GatherPoint(AiContext ai, Objective o)
        {
            float2 from = ai.State.Home, to = (float2)o.At + 0.5f;
            int side = -1;
            AttackMemory memory = MemoryOf(ai);
            if (memory != null)
            {
                int region = ai.State.RegionAt(to);
                if (region >= 0) side = memory.PreferredSector(region, AttackMemory.Sector(from, to));
            }
            return StageShort(ai, from, o.At, ai.Config.Play.StageDistance, side);
        }

        // ---- steps ----

        /// <summary>The FormForce of the attack at home: <paramref name="needed"/> strength, share key <c>Force(o.Id)</c>.</summary>
        protected static Step Form(AiContext ai, Objective o, float needed) => new Step
        {
            Kind = StepKind.FormForce, At = (int2)math.floor(ai.State.Home), Needs = new Needs { Strength = needed },
            ShareKey = ShareKeys.Force(o.Id), Text = $"main force of {needed:0}",
        };

        /// <summary>Seconds the army takes between two points at its mean speed, with <c>MarchSlack</c> for its slowest.</summary>
        protected static float March(AiContext ai, float2 from, float2 to) =>
            math.distance(from, to) / ArmySpeed(ai) * math.max(1f, ai.Config.Play.MarchSlack);

        /// <summary>
        /// Appends Timing's steps after <paramref name="after"/>: the army wait, the FormForce, the Move to
        /// <paramref name="gather"/>, an Attack on the wall tiles in the way when <paramref name="wallTiles"/> &gt; 0 (At
        /// <paramref name="wallAt"/>, the first of them), the Attack on the HQ, the Attack on the rest of the base and the
        /// closing wait for the base to be gone. Returns the last step's index.
        /// </summary>
        protected static int AppendTiming(AiContext ai, Objective o, Plan p, int after, float needed, int2 gather, int2 wallAt = default, int wallTiles = 0)
        {
            float2 home = ai.State.Home;
            after = Then(p, ArmyWait(ai, o, needed), after);
            after = Then(p, Form(ai, o, needed), after);
            after = Then(p, new Step
            {
                Kind = StepKind.Move, At = gather, Needs = new Needs { Strength = needed, Seconds = March(ai, home, (float2)gather + 0.5f) },
                Text = $"gather at {gather.x},{gather.y}",
            }, after);
            float2 from = (float2)gather + 0.5f;
            if (wallTiles > 0)
            {
                after = Then(p, new Step
                {
                    Kind = StepKind.Attack, At = wallAt, Count = wallTiles,
                    Needs = new Needs { Strength = needed, Seconds = math.distance(from, (float2)wallAt + 0.5f) / ArmySpeed(ai) + ai.Config.Reach.BreachSeconds },
                    Text = $"breach {wallTiles} wall tiles at {wallAt.x},{wallAt.y}",
                }, after);
                from = (float2)wallAt + 0.5f;
            }
            after = Then(p, new Step
            {
                Kind = StepKind.Attack, At = o.At, Target = o.Target,
                Needs = new Needs { Strength = needed, Seconds = math.distance(from, (float2)o.At + 0.5f) / ArmySpeed(ai) },
                Text = $"attack the HQ at {o.At.x},{o.At.y}",
            }, after);
            after = Then(p, new Step
            {
                Kind = StepKind.Attack, At = o.At, Needs = new Needs { Strength = needed, Seconds = ai.Config.Play.BaseRadius / ArmySpeed(ai) },
                Text = "attack the rest of the base",
            }, after);
            after = Then(p, new Step
            {
                Kind = StepKind.WaitUntil, At = o.At, Until = ctx => BaseGone(ctx, o), Text = "their base gone",
            }, after);
            return after;
        }
    }

    /// <summary>Destroy base, Timing: the army to strength, form, gather, attack the HQ, then the rest of the base.</summary>
    public sealed class DestroyBaseTiming : DestroyBaseMethod
    {
        /// <inheritdoc/>
        public override string Name => "DestroyBase.Timing";

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            float needed = Needed(ai, o);
            double by = ArmyBy(ai, o, needed);
            ProposeArmy(ai, o, needed, by);
            AppendTiming(ai, o, p, -1, needed, GatherPoint(ai, o));
            return p;
        }
    }

    /// <summary>
    /// Destroy base, Siege: <c>WaitUntil</c> a Breach capability is done (building the plan proposes the Breach objective,
    /// parent <c>o.Id</c>, and the wait refreshes it while not done) → Timing's steps, the gathering point
    /// <c>BreachStage</c> short of the first wall in the way, on its side of it (<see cref="DestroyBaseMethod.BreachGather"/>),
    /// and an <c>Attack</c> on the wall tiles (At the first, Count their number, from the reach map: the cheapest breach,
    /// the one facing home among those that cost the same) before the HQ. Applies only while walls block the way; there it is the only way
    /// through (the others don't apply there until a breach is ready).
    /// </summary>
    public sealed class DestroyBaseSiege : DestroyBaseMethod, IBreaches
    {
        /// <inheritdoc/>
        public override string Name => "DestroyBase.Siege";

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => Walled(ai, o, null);

        /// <summary>Proposes (or refreshes) the Breach capability the siege waits for (parent <c>o.Id</c>).</summary>
        public static void ProposeBreach(AiContext ai, Objective o) =>
            ai.Commander?.Propose(ObjectiveKind.Capability, o.Ambition, o.Value, o.At, capability: CapabilityKind.Breach, parent: o.Id, detail: "for a siege");

        /// <summary>
        /// Seconds a Breach capability takes from now: its producer's build (none when one stands) and walk, then its first
        /// units' build seconds (0 once one is ready).
        /// </summary>
        public static float BreachSeconds(AiContext ai)
        {
            if (BreachReady(ai)) return 0f;
            UnitType unit = CapabilityTech.Breacher(ai);
            if (unit == UnitType.None) return 0f;
            BuildingType producer = ArmyMakeup.ProducerOf(unit);
            float seconds = 0f;
            if (producer != BuildingType.None && ai.State.CompleteCount[(int)producer] <= 0)
            {
                int2 home = (int2)math.floor(ai.State.Home);
                seconds += BuildSeconds(ai, producer) + TravelSeconds(ai, FreePlot(ai, ai.Layouts.Home, PlotKind.Production, home));
            }
            UnitConfig c = ai.State.UnitOf(unit);
            return seconds + (c != null ? c.BuildSeconds : 0f) * math.max(1, ai.Config.Commander.CapabilityFirstUnits);
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            float needed = Needed(ai, o);
            double by = ArmyBy(ai, o, needed);
            ProposeArmy(ai, o, needed, by);
            if (!BreachReady(ai)) ProposeBreach(ai, o);
            int2 wallAt = o.At;
            int tiles = 0;
            if (Walled(ai, o, Breach) && Breach.Count > 0) { wallAt = Breach[0]; tiles = Breach.Count; }
            var wait = new Step
            {
                Kind = StepKind.WaitUntil, At = (int2)math.floor(ai.State.Home), Needs = new Needs { Seconds = BreachSeconds(ai) },
                Until = ctx =>
                {
                    if (BreachReady(ctx)) return true;
                    ProposeBreach(ctx, o);
                    return false;
                },
                Text = "a breach capability",
            };
            int after = Then(p, wait, -1);
            int2 gather = tiles > 0 ? BreachGather(ai, wallAt, ai.Config.Reach.BreachStage) : StageShort(ai, ai.State.Home, wallAt, ai.Config.Reach.BreachStage);
            AppendTiming(ai, o, p, after, needed, gather, wallAt, tiles);
            return p;
        }
    }

    /// <summary>
    /// Destroy base, Starve: each known expansion of the enemy (its Miners it believes in further than <c>BaseRadius</c> from
    /// the HQ, grouped by region: stall 2, G2, one strike an expansion, not one a Miner), nearest home first, gets a
    /// <c>FormForce</c> (the defence in the area it attacks, at least a threat's worth (<c>Survive ThreatMin</c>), ×
    /// <c>AttackAdvantage</c>: share key <c>ForceForExpansion(region, its lowest Miner id)</c>) and an <c>Attack</c> on the
    /// whole expansion (every building of theirs within the region's radius + 4: share key <c>HitExpansion</c> of the same),
    /// then Timing. A Miner in no region is struck alone. An expansion whose army seen there lately is bigger than its free
    /// army is left out (stall fix 3, F5).
    /// Applies while it knows an expansion; it weighs 2 × the share of their Miners it believes in that stand at the
    /// expansions it strikes (1 at half), and 0 when its marches outlast <c>CommitMaxSeconds</c>.
    /// </summary>
    public sealed class DestroyBaseStarve : DestroyBaseMethod
    {
        /// <summary>An expansion to strike: its region (-1: a lone Miner, <c>id</c>; else <c>id</c> is its lowest Miner id), where, the area's radius, its distance from home, its Miners.</summary>
        private readonly List<(int region, int id, int2 at, float radius, float d, int miners)> targets = new List<(int, int, int2, float, float, int)>(4);
        private static readonly System.Comparison<(int region, int id, int2 at, float radius, float d, int miners)> Nearest = (a, b) =>
        {
            int c = a.d.CompareTo(b.d);
            return c != 0 ? c : a.region != b.region ? a.region.CompareTo(b.region) : a.id.CompareTo(b.id);
        };

        /// <inheritdoc/>
        public override string Name => "DestroyBase.Starve";

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => base.Applies(ai, o) && Expansions(ai, o, out _) > 0;

        /// <summary>
        /// 2 × the share of their Miners at the expansions it would strike (review minor 5: not those it leaves out, defended
        /// beyond its free army); 0 (Timing is tried first) when its strikes' marches from home and the push's march outlast
        /// <c>CommitMaxSeconds</c> (stall fix 3, F5: on a big map the strikes spent the push's time).
        /// </summary>
        protected override float Situation(AiContext ai, Objective o)
        {
            Expansions(ai, o, out int miners, out int outside);
            if (miners <= 0 || targets.Count == 0) return 0f;
            float2 home = ai.State.Home;
            float march = March(ai, home, (float2)GatherPoint(ai, o) + 0.5f);
            foreach ((int _, int _, int2 at, float _, float _, int _) in targets) march += March(ai, home, (float2)at + 0.5f);
            if (march > ai.Config.Commander.CommitMaxSeconds) return 0f;
            return 2f * outside / miners;
        }

        private int Expansions(AiContext ai, Objective o, out int miners) => Expansions(ai, o, out miners, out _);

        /// <summary>
        /// Fills the targets with their expansions (nearest home first) and returns how many; <paramref name="miners"/> counts
        /// all their Miners it believes in, <paramref name="outside"/> those at the expansions it strikes (outside their base,
        /// and not left out for the army seen there).
        /// </summary>
        private int Expansions(AiContext ai, Objective o, out int miners, out int outside)
        {
            targets.Clear();
            miners = outside = 0;
            float r2 = ai.Config.Play.BaseRadius * ai.Config.Play.BaseRadius;
            AiRegion[] regions = ai.View.Regions;
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
            {
                if (b.OwnerId != o.Owner || b.Type != BuildingType.Miner) continue;
                miners++;
                if (math.distancesq((float2)b.Anchor, (float2)o.At) <= r2) continue;
                outside++;
                float d = math.distance((float2)b.Anchor + 0.5f, ai.State.Home);
                int region = ai.State.RegionAt((float2)b.Anchor + 0.5f, 8f);
                if (region < 0 || region >= regions.Length)
                {
                    targets.Add((-1, b.Id, b.Anchor, 0f, d, 1));
                    continue;
                }
                int k = -1;
                for (int i = 0; i < targets.Count && k < 0; i++) if (targets[i].region == region) k = i;
                if (k < 0) targets.Add((region, b.Id, (int2)regions[region].Centre, regions[region].Radius + 4f, d, 1));
                else targets[k] = (region, math.min(targets[k].id, b.Id), targets[k].at, targets[k].radius, math.min(d, targets[k].d), targets[k].miners + 1);
            }
            targets.Sort(Nearest);
            // Stall fix 3 (F5): an expansion whose army seen there lately is bigger than its free army is left out for now.
            float free = -1f;
            for (int i = targets.Count - 1; i >= 0; i--)
            {
                float near = StrikeMethod.ArmyNear(ai, targets[i].at, o.Owner);
                if (near <= 0f) continue;
                if (free < 0f) free = Free(ai, o, out _);
                if (near > free) { outside -= targets[i].miners; targets.RemoveAt(i); }
            }
            return targets.Count;
        }

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            float needed = Needed(ai, o);
            double by = ArmyBy(ai, o, needed);
            ProposeArmy(ai, o, needed, by);
            Expansions(ai, o, out _);
            float2 home = ai.State.Home;
            int after = -1;
            foreach ((int region, int id, int2 at, float radius, float _, int _) in targets)
            {
                bool area = region >= 0;
                float strength = StrikeMethod.Strength(ai, StrikeMethod.DefenceOf(ai, at, o.Owner, area ? 0 : id, area ? radius : 0f));
                after = Then(p, new Step
                {
                    Kind = StepKind.FormForce, At = (int2)math.floor(home), Needs = new Needs { Strength = strength },
                    ShareKey = area ? ShareKeys.ForceForExpansion(region, id) : ShareKeys.ForceFor(id),
                    Text = $"force of {strength:0} for the expansion at {at.x},{at.y}",
                }, after);
                after = Then(p, new Step
                {
                    Kind = StepKind.Attack, At = at, Target = area ? 0 : id, Radius = radius,
                    Needs = new Needs { Strength = strength, Seconds = March(ai, home, (float2)at + 0.5f) },
                    ShareKey = area ? ShareKeys.HitExpansion(region, id) : ShareKeys.Hit(id), Text = $"strike the expansion at {at.x},{at.y}",
                }, after);
            }
            AppendTiming(ai, o, p, after, needed, GatherPoint(ai, o));
            return p;
        }
    }

    /// <summary>
    /// Destroy base, Joint (an objective with <see cref="Objective.Joint"/> set, while an allied AI's post says it pushes
    /// <c>o.Owner</c> and when it arrives): <c>WaitUntil</c> it is time to leave to arrive with the ally (its arrival less
    /// the march to the gathering point less <c>PincerSlack</c>; the post is read again each check) → Timing with the
    /// shared gathering point: <c>StageDistance</c> short of the ally's push target on the ally's side. It also depends on
    /// the ally still pushing, and weighs 1 + <c>AllyPushBonus</c>.
    /// </summary>
    public sealed class DestroyBaseJoint : DestroyBaseMethod
    {
        private static readonly IAssumption[] JointHolds =
        {
            WAR2D.Ai.Assumptions.BaseBelieved, WAR2D.Ai.Assumptions.NotFailedBefore, WAR2D.Ai.Assumptions.StrongerProjected,
            WAR2D.Ai.Assumptions.AllyStillPushing,
        };

        /// <inheritdoc/>
        public override string Name => "DestroyBase.Joint";

        /// <inheritdoc/>
        public override IReadOnlyList<IAssumption> Assumptions => JointHolds;

        /// <inheritdoc/>
        public override bool Applies(AiContext ai, Objective o) => o.Joint && AllyPush(ai, o.Owner) != null && base.Applies(ai, o);

        /// <inheritdoc/>
        protected override float Situation(AiContext ai, Objective o) => 1f + ai.Config.Commander.Ambitions.Eliminate.AllyPushBonus;

        /// <summary>A live post of an allied AI pushing <paramref name="owner"/> with an arrival time, or null.</summary>
        public static TeamPost AllyPush(AiContext ai, int owner)
        {
            TeamView view = ai.View;
            if (view == null || owner == 0) return null;
            foreach (AiPlayer pl in view.Players)
            {
                if (pl.OwnerId == ai.Owner || pl.Eliminated || view.IsEnemy(pl.OwnerId)) continue;
                TeamPost post = TeamBoard.ReadOrSeen(ai.State, pl.OwnerId, ai.Now);
                if (post != null && post.Pushing && post.PushOwner == owner && !double.IsNaN(post.PushArrival) && !double.IsInfinity(post.PushArrival) && post.PushArrival > 0) return post;
            }
            return null;
        }

        /// <summary>The shared gathering point: <c>StageDistance</c> short of the ally's push target on the ally's side.</summary>
        public static int2 SharedGather(AiContext ai, TeamPost post) =>
            StageShort(ai, post.Home, post.PushTarget, ai.Config.Play.StageDistance);

        /// <inheritdoc/>
        public override Plan Build(AiContext ai, Objective o)
        {
            var p = new Plan(this);
            TeamPost post = AllyPush(ai, o.Owner);
            if (post == null) return p;
            float needed = Needed(ai, o);
            double by = ArmyBy(ai, o, needed);
            ProposeArmy(ai, o, needed, by);
            int2 gather = SharedGather(ai, post);
            int owner = o.Owner;
            float march = March(ai, ai.State.Home, (float2)gather + 0.5f);
            float slack = ai.Config.Commander.PincerSlack;
            var wait = new Step
            {
                Kind = StepKind.WaitUntil, At = gather,
                Needs = new Needs { Seconds = (float)math.max(0.0, post.PushArrival - march - slack - ai.Now) },
                Until = ctx =>
                {
                    TeamPost q = AllyPush(ctx, owner);
                    return q != null && ctx.Now >= q.PushArrival - march - slack;
                },
                Text = $"the ally's push (arrives {post.PushArrival:0}s)",
            };
            int after = Then(p, wait, -1);
            AppendTiming(ai, o, p, after, needed, gather);
            return p;
        }
    }
}
