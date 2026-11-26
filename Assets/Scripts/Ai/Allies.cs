using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21 part 3 §12: what one AI tells its allied AIs: intentions only (its home, the regions it claims, its push, its
    /// defended lanes, the help it asks for, its attack lessons), never a sighting. Readers take a post only from an owner
    /// their own view counts as an ally.
    /// </summary>
    public sealed class TeamPost
    {
        public int Owner;
        public double Time;
        public float2 Home;
        public readonly List<int> Claims = new List<int>(4);
        public bool Pushing;
        public int2 PushTarget;
        public int PushOwner;
        public double PushArrival;
        public float PushStrength;
        public readonly List<float2> DefenceSpots = new List<float2>(4);
        /// <summary>Where it is attacked and how much more strength it needs there.</summary>
        public readonly List<(float2 at, float need)> Help = new List<(float2, float)>(2);
        public readonly List<AttackLesson> Lessons = new List<AttackLesson>(8);
    }

    /// <summary>The allied AIs' board (one per server process; posts expire after <see cref="Expiry"/> seconds of their poster's clock).</summary>
    public static class TeamBoard
    {
        public const double Expiry = 10.0;
        private static readonly Dictionary<int, TeamPost> posts = new Dictionary<int, TeamPost>();

        /// <summary>Its post (made on first use).</summary>
        public static TeamPost PostOf(int owner)
        {
            if (!posts.TryGetValue(owner, out TeamPost p)) posts[owner] = p = new TeamPost { Owner = owner };
            return p;
        }

        /// <summary>
        /// A live post of <paramref name="ally"/> as of <paramref name="now"/>, or null: none, stale (older than the expiry), or
        /// from another match (a time ahead of now: the clock started again).
        /// </summary>
        public static TeamPost Read(int ally, double now)
        {
            if (!posts.TryGetValue(ally, out TeamPost p)) return null;
            if (p.Time > now + 1.0 || now - p.Time > Expiry) return null;
            return p;
        }

        /// <summary>An allied AI's post, else the push of a human ally the AI sees heading for an enemy base (or null).</summary>
        public static TeamPost ReadOrSeen(AiState state, int ally, double now) => Read(ally, now) ?? state.SeenPush(ally, now);

        /// <summary>Forgets every post (tests).</summary>
        public static void Clear() => posts.Clear();
    }

    /// <summary>
    /// Allies (v0.21 part 3 §12; v0.21.3 §6.4): teammates, and players who share their vision with it while it doesn't attack
    /// them. It posts its intentions on the <see cref="TeamBoard"/> (its home, the regions it claims, its running Destroy
    /// base with the time it arrives, its defended lanes, the help it asks for, its attack lessons) and reads its allies':
    /// claims (a region both claim stays with the lower owner; none of its own into an ally's), the lanes an ally nearer
    /// them fortifies, and their attack lessons. It sends no force of its own: helping an ally and joining its push are
    /// the Support ambition's objectives (a Defend for the ally, a joint Destroy base), which read the board; the readouts
    /// count those objectives.
    /// </summary>
    public sealed class AllyManager : IAiManager, IAiSections
    {
        private readonly List<int> allies = new List<int>(8);
        private readonly HashSet<int> counted = new HashSet<int>(), present = new HashSet<int>();
        private readonly Dictionary<int, (double since, float2 from, int targetOwner)> heading = new Dictionary<int, (double, float2, int)>();

        /// <summary>Support's Defends for an ally started, its joint Destroy bases started (from a human ally's army it sees heading for a base: JoinedHuman), and claim conflicts seen (dev reads).</summary>
        public int HelpSent { get; private set; }
        public int JoinedAi { get; private set; }
        public int JoinedHuman { get; private set; }
        public int ClaimConflicts { get; private set; }
        private readonly HashSet<long> conflicts = new HashSet<long>();
        public IReadOnlyList<int> Allies => allies;

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) return;
            FindAllies(view, ai.Owner);
            Post(ai, view, state);
            state.AllyClaims.Clear();
            state.CoveredSpots.Clear();
            state.AllyTargetOwner = -1;
            if (allies.Count == 0) return;
            ReadClaims(ai, view, state);
            TrackHumans(ai, view, state);
            CountSupport(ai);
            if (ai.Difficulty.Allied)
            {
                SplitLanes(ai, state);
                foreach (int ally in allies)
                {
                    TeamPost p = TeamBoard.ReadOrSeen(state, ally, ai.Now);
                    if (p != null && p.Pushing) { state.AllyTargetOwner = p.PushOwner; break; }
                }
            }
        }

        /// <summary>
        /// A human ally (no post) with at least three units it sees, over <c>JoinStrength</c> of its own army, closing on the
        /// nearest enemy base it knows for <c>JoinSeconds</c> is a push seen: an unposted <see cref="TeamPost"/> in
        /// <see cref="AiState.SeenPushes"/> that Support and the joint Destroy base read like an allied AI's. Only the units
        /// its view shows (shared vision).
        /// </summary>
        private void TrackHumans(AiContext ai, TeamView view, AiState state)
        {
            float own = AiForces.Own(ai).Value;
            foreach (int ally in allies)
            {
                if (TeamBoard.Read(ally, ai.Now) != null) { state.SeenPushes.Remove(ally); heading.Remove(ally); continue; }
                float2 centre = 0f;
                int n = 0;
                var f = new Force();
                foreach (AiUnit u in view.OtherUnits)
                {
                    if (u.OwnerId != ally || u.Type == UnitType.Builder) continue;
                    centre += u.Position;
                    n++;
                    FightModel.AddUnit(ref f, ai.Game, u.Type, u.MaxHealth > 0f ? u.Health / u.MaxHealth : 1f, ai.Policy);
                }
                if (n < 3 || f.Value < own * ai.Config.Commander.JoinStrength) { heading.Remove(ally); state.SeenPushes.Remove(ally); continue; }
                centre /= n;
                EnemyBase target = default;
                float best = float.MaxValue;
                bool any = false;
                foreach (EnemyBase b in ai.Board.EnemyBases.Values)
                {
                    float d = math.distance((float2)b.Anchor, centre);
                    if (d < best) { best = d; target = b; any = true; }
                }
                if (!any) { state.SeenPushes.Remove(ally); continue; }
                if (!heading.TryGetValue(ally, out var h) || h.targetOwner != target.OwnerId) { heading[ally] = (ai.Now, centre, target.OwnerId); state.SeenPushes.Remove(ally); continue; }
                // Closer than when it started heading there, for long enough.
                bool closing = math.distance(centre, (float2)target.Anchor) < math.distance(h.from, (float2)target.Anchor) - 8f;
                if (!closing || ai.Now - h.since < ai.Config.Commander.JoinSeconds) { state.SeenPushes.Remove(ally); continue; }
                if (!state.SeenPushes.TryGetValue(ally, out TeamPost post)) state.SeenPushes[ally] = post = new TeamPost { Owner = ally };
                post.Time = ai.Now;
                post.Home = centre;
                post.Pushing = true;
                post.PushOwner = target.OwnerId;
                post.PushTarget = target.Anchor;
                post.PushStrength = f.Value;
                post.PushArrival = ai.Now + math.distance(centre, (float2)target.Anchor + 0.5f) / math.max(0.5f, MethodBase.ArmySpeed(ai));
            }
        }

        /// <summary>Counts the Support objectives that started (an ally's Defend, a joint Destroy base), once each; ids no longer listed are forgotten.</summary>
        private void CountSupport(AiContext ai)
        {
            present.Clear();
            foreach (Objective o in ai.Commander.All)
            {
                present.Add(o.Id);
                if (double.IsNaN(o.Started) || counted.Contains(o.Id)) continue;
                if (o.Kind == ObjectiveKind.Defend && o.Ally) HelpSent++;
                else if (o.Kind == ObjectiveKind.DestroyBase && o.Joint)
                {
                    bool human = false;
                    foreach (int ally in allies)
                        if (TeamBoard.Read(ally, ai.Now) == null && ai.State.SeenPush(ally, ai.Now) is TeamPost sp && sp.PushOwner == o.Owner) human = true;
                    if (human) JoinedHuman++; else JoinedAi++;
                }
                else continue;
                counted.Add(o.Id);
            }
            counted.RemoveWhere(id => !present.Contains(id));
        }

        /// <summary>Its allies now: not itself, not attacked by it, and a teammate or sharing its vision with it.</summary>
        private void FindAllies(TeamView view, int self)
        {
            allies.Clear();
            foreach (AiPlayer p in view.Players)
            {
                if (p.OwnerId == self || view.IsEnemy(p.OwnerId)) continue;
                if ((p.Team == view.Team && view.Team != int.MinValue) || view.SharedWithMe.Contains(p.OwnerId)) allies.Add(p.OwnerId);
            }
        }

        private void Post(AiContext ai, TeamView view, AiState state)
        {
            TeamPost post = TeamBoard.PostOf(ai.Owner);
            post.Time = ai.Now;
            post.Home = state.Home;
            post.Claims.Clear();
            post.Claims.AddRange(state.Claimed);
            PublishPush(ai, post);
            // Its claims also hold the regions its running Take region objectives are after.
            foreach (Objective o in ai.Commander.All)
                if (o.Running && o.Kind == ObjectiveKind.TakeRegion && o.Region >= 0 && !post.Claims.Contains(o.Region)) post.Claims.Add(o.Region);
            post.DefenceSpots.Clear();
            post.DefenceSpots.AddRange(state.DefenceSpots);
            post.Help.Clear();
            if (ai.Alarms != null)
                foreach (AlarmManager.Alarm a in ai.Alarms.Open)
                {
                    Force theirs = AiForces.EnemyNear(ai, a.At, ai.Config.Defence.AlarmRadius);
                    Force ours = AiForces.Own(ai, null, a.At, ai.Config.Defence.AlarmRadius * 2f);
                    if (!theirs.Empty && AiForces.Advantage(ai, ours, theirs) < 1f) post.Help.Add((a.At, theirs.Value * ai.Config.Defence.ResponseAdvantage - ours.Value));
                }
            post.Lessons.Clear();
            ArmyManager armyMgr = ai.Brain?.Manager<ArmyManager>();
            if (armyMgr != null) armyMgr.Memory.Export(post.Lessons);
        }

        /// <summary>
        /// Its running Destroy base (not a joint one: allies join the original push) once its force goes: the target's owner
        /// and tile, the strength of its force, and when it arrives (the gathering Move's start plus the walk to the first
        /// Attack on the target, from the steps' own times).
        /// </summary>
        private static void PublishPush(AiContext ai, TeamPost post)
        {
            post.Pushing = false;
            foreach (Objective o in ai.Commander.All)
            {
                if (!o.Running || o.Kind != ObjectiveKind.DestroyBase || o.Joint || o.Plan == null) continue;
                var steps = o.Plan.Steps;
                int move = -1, attack = -1;
                for (int i = 0; i < steps.Count && attack < 0; i++)
                {
                    if (steps[i].Kind == StepKind.Move && move < 0) move = i;
                    else if (steps[i].Kind == StepKind.Attack && move >= 0 && steps[i].At.Equals(o.At)) attack = i;
                }
                if (move < 0 || attack < 0) continue;
                Step first = steps[move];
                if (first.State != StepState.Running && !first.Done) continue;
                double arrival;
                if (steps[attack].State == StepState.Running || steps[attack].Done) arrival = steps[attack].Start + steps[attack].Needs.Seconds;
                else
                {
                    arrival = first.Start;
                    for (int i = move; i <= attack; i++) arrival += steps[i].Needs.Seconds;
                }
                if (double.IsNaN(arrival) || double.IsInfinity(arrival)) continue;
                float strength = o.Strength;
                ForceCommander forces = ai.Brain?.Manager<ForceCommander>();
                if (forces != null)
                    foreach (ForceGroup f in forces.Groups)
                        if (f.Objective == o.Id) { strength = AiForces.Own(ai, f.Units).Value; break; }
                post.Pushing = true;
                post.PushTarget = o.At;
                post.PushOwner = o.Owner;
                post.PushStrength = strength;
                post.PushArrival = arrival;
                return;
            }
        }

        /// <summary>Regions allied AIs claimed, and regions a human ally mines (seen through shared vision).</summary>
        private void ReadClaims(AiContext ai, TeamView view, AiState state)
        {
            foreach (int ally in allies)
            {
                TeamPost p = TeamBoard.Read(ally, ai.Now);
                if (p == null) continue;
                foreach (int r in p.Claims)
                {
                    // Both claim it: the lower owner keeps it, and this one lets an unbuilt claim go. Counted once per pair.
                    // (A Take region objective there breaks on its "region free" assumption.)
                    if (state.Claimed.Contains(r) && ally < ai.Owner && conflicts.Add(((long)ally << 32) | (uint)r)) ClaimConflicts++;
                    if (ai.Difficulty.Allied) state.AllyClaims.Add(r);
                }
            }
            // Allied AIs' attack lessons count as its own (part 3 §11).
            ArmyManager army = ai.Brain?.Manager<ArmyManager>();
            if (army != null && ai.Difficulty.AttackMemory)
                foreach (int ally in allies) { TeamPost p = TeamBoard.Read(ally, ai.Now); if (p != null) army.Memory.Import(p.Lessons); }
            if (!ai.Difficulty.Allied) return;
            foreach (AiBuilding b in view.Buildings)
            {
                if (b.Ghost || !allies.Contains(b.OwnerId) || b.Type != BuildingType.Miner) continue;
                int r = state.RegionAt(state.CentreOf(b));
                if (r >= 0) state.AllyClaims.Add(r);
            }
        }

        /// <summary>A defended spot of its own that an allied AI also defends, nearer to the ally's home than to its own: the ally fortifies it.</summary>
        private void SplitLanes(AiContext ai, AiState state)
        {
            for (int s = 0; s < state.DefenceSpots.Count; s++)
            {
                float2 spot = state.DefenceSpots[s];
                float mine = math.distance(spot, state.Home);
                foreach (int ally in allies)
                {
                    TeamPost p = TeamBoard.Read(ally, ai.Now);
                    if (p == null) continue;
                    bool shared = false;
                    foreach (float2 o in p.DefenceSpots) if (math.distance(o, spot) <= 12f) shared = true;
                    if (shared && (math.distance(p.Home, spot) < mine || (math.distance(p.Home, spot) == mine && ally < ai.Owner))) { state.CoveredSpots.Add(s); break; }
                }
            }
        }

        /// <summary>v0.21 part 3 §14: the panel's Allies section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            if (allies.Count == 0) { into.Add("none"); return "Allies"; }
            into.Add($"allies {string.Join(", ", allies)}{(ai.Difficulty.Allied ? "" : " (defends them only)")}");
            into.Add($"regions they claim: {string.Join(", ", ai.State.AllyClaims)}; lanes they cover: {ai.State.CoveredSpots.Count}");
            into.Add($"help for allies {HelpSent}, joint pushes {JoinedAi}, claim conflicts {ClaimConflicts}");
            return "Allies";
        }
    }
}
