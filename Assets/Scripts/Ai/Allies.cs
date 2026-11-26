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

        /// <summary>Forgets every post (tests).</summary>
        public static void Clear() => posts.Clear();
    }

    /// <summary>
    /// Allies (v0.21 part 3 §12): teammates, and players who share their vision with it while it doesn't attack them. It
    /// posts its intentions on the <see cref="TeamBoard"/> and acts on its allies':
    /// <list type="bullet">
    /// <item><b>Defending allies</b> (every difficulty): an ally's base it sees attacked (or an allied AI's call for help),
    /// which the ally would lose alone, gets a Help force when its own bases aren't threatened; the allied AI nearest it
    /// answers first; its guard stays home.</item>
    /// <item><b>Dividing the map</b> (<c>Allied</c>): it doesn't expand into a region an ally claimed or mines; a lane into
    /// both bases is fortified by the ally nearer it.</item>
    /// <item><b>Joint attacks</b> (<c>Allied</c>): it joins an allied AI's push with a Join force timed to arrive with it,
    /// prefers the enemy its allies fight, and joins a human ally's army it sees heading for a known enemy base.</item>
    /// </list>
    /// </summary>
    public sealed class AllyManager : IAiManager, IAiSections
    {
        private readonly List<int> allies = new List<int>(8);
        private readonly Dictionary<int, (double since, float2 from, int targetOwner)> heading = new Dictionary<int, (double, float2, int)>();
        private readonly Dictionary<int2, double> helped = new Dictionary<int2, double>();
        private readonly List<int> ids = new List<int>(32);

        /// <summary>Help forces asked, joint pushes joined (allied AI / human), and claim conflicts seen (dev reads).</summary>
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
            state.AllyLive ??= f => Live(ai, f);
            state.AllyReady ??= f => Ready(ai, f);
            if (view.State != GameState.Playing || !state.HasHq) return;
            FindAllies(view, ai.Owner);
            Post(ai, view, state);
            state.AllyClaims.Clear();
            state.CoveredSpots.Clear();
            state.AllyTargetOwner = -1;
            if (allies.Count == 0) return;
            ReadClaims(ai, view, state);
            DefendAllies(ai, view, state);
            if (ai.Difficulty.Allied)
            {
                SplitLanes(ai, state);
                JoinPushes(ai, view, state);
            }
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
            ArmyManager army = ai.Brain?.Manager<ArmyManager>();
            post.Pushing = army != null && army.Mode == ArmyMode.Attack;
            if (post.Pushing)
            {
                post.PushTarget = army.Target;
                post.PushOwner = army.TargetOwner;
                post.PushStrength = AiForces.Own(ai, army.Group as ICollection<int>).Value;
                float speed = 5f;
                post.PushArrival = ai.Now + math.distance(army.FrontCentre(ai), (float2)army.Target + 0.5f) / speed;
            }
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
                    if (state.Claimed.Contains(r) && ally < ai.Owner)
                    {
                        if (conflicts.Add(((long)ally << 32) | (uint)r)) ClaimConflicts++;
                        Goal g = ai.Goals.Find(GoalKind.Expand, r);
                        if (g != null && g.Running && g.Step == 0) ai.Goals.Drop(g, GoalDrop.Assumption, "an allied AI claims its region", ai.Policy.AvoidSeconds);
                    }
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

        /// <summary>
        /// Every difficulty: an ally's base it sees under attack (enemies within the alarm radius of an ally's building, or a
        /// call for help on the board), which the ally loses alone, gets a Help force, if its own bases are safe and it is the
        /// allied AI nearest that base.
        /// </summary>
        private void DefendAllies(AiContext ai, TeamView view, AiState state)
        {
            // Its own home attacked now (an open home alarm): it stays (its guard and army are needed there).
            if (ai.Alarms != null) foreach (AlarmManager.Alarm a in ai.Alarms.Open) if (a.Home) return;
            float r = ai.Config.Defence.AlarmRadius;
            foreach (int ally in allies)
            {
                // Where the ally is hit: its call on the board, else what shared vision shows.
                spots.Clear();
                TeamPost p = TeamBoard.Read(ally, ai.Now);
                if (p != null) foreach (var (at, need) in p.Help) spots.Add((at, need));
                foreach (AiBuilding b in view.Buildings)
                {
                    if (b.Ghost || b.OwnerId != ally) continue;
                    float2 at = state.CentreOf(b);
                    Force theirs = AiForces.EnemyNear(ai, at, r);
                    if (theirs.Empty) continue;
                    Force mine = AllyForce(ai, view, ally, at, r * 2f);
                    if (AiForces.Advantage(ai, mine, theirs) >= 1f) continue;
                    spots.Add((at, theirs.Value * ai.Config.Defence.ResponseAdvantage - mine.Value));
                    break;
                }
                foreach (var (at, need) in spots)
                {
                    int2 tile = (int2)math.floor(at);
                    if (NearHelp(tile)) continue;
                    if (!NearestAlly(ai, ally, at)) continue;
                    helped[tile] = ai.Now;
                    state.ForceAsks.Add(new ForceAsk { Kind = ForceKind.Help, Target = tile, TargetOwner = ally, Strength = math.max(1f, need), Stage = at });
                    ai.Goals.Propose(GoalKind.Defend, tile, 2f, 0f, state.RegionAt(at), owner: ally, detail: $"ally {ally} attacked", ally: true);
                    HelpSent++;
                    float shown = need;
                    ai.Log.Add(ai.Now, AiLogKind.Ally, "Allies", ally, tile, () => $"help for ally {ally} at {tile.x},{tile.y} ({shown:0} more needed)");
                    break;
                }
            }
        }

        private readonly List<(float2 at, float need)> spots = new List<(float2, float)>(4);

        private bool NearHelp(int2 tile)
        {
            foreach (KeyValuePair<int2, double> h in helped) if (math.distancesq((float2)h.Key, (float2)tile) < 400f) return true;
            return false;
        }

        /// <summary>True when no other allied AI that posts its home is nearer the spot (the nearest answers first).</summary>
        private bool NearestAlly(AiContext ai, int helpedAlly, float2 at)
        {
            float mine = math.distance(ai.State.Home, at);
            foreach (int other in allies)
            {
                if (other == helpedAlly) continue;
                TeamPost p = TeamBoard.Read(other, ai.Now);
                if (p != null && math.distance(p.Home, at) < mine) return false;
            }
            return true;
        }

        /// <summary>An ally's units it sees near a point (shared vision), as a force.</summary>
        private static Force AllyForce(AiContext ai, TeamView view, int ally, float2 at, float radius)
        {
            var f = new Force();
            foreach (AiUnit u in view.OtherUnits)
                if (u.OwnerId == ally && u.Type != UnitType.Builder && math.distancesq(u.Position, at) <= radius * radius)
                    FightModel.AddUnit(ref f, ai.Game, u.Type, u.MaxHealth > 0f ? u.Health / u.MaxHealth : 1f, ai.Policy);
            return f;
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

        /// <summary>
        /// Joint attacks: an allied AI's push it can add to (it isn't attacking itself, its bases are safe) gets a Join force
        /// timed to arrive with it; its own next attack prefers the enemy its allies fight; a human ally's army it sees
        /// heading for a known enemy base for <c>JoinSeconds</c>, strong enough, is joined.
        /// </summary>
        private void JoinPushes(AiContext ai, TeamView view, AiState state)
        {
            ArmyManager army = ai.Brain?.Manager<ArmyManager>();
            bool free = army == null || army.Mode != ArmyMode.Attack;
            float own = AiForces.Own(ai).Value;
            foreach (int ally in allies)
            {
                TeamPost p = TeamBoard.Read(ally, ai.Now);
                if (p != null && p.Pushing)
                {
                    if (state.AllyTargetOwner < 0) state.AllyTargetOwner = p.PushOwner;
                    if (free && !state.Holding && !Joining(ai, p.PushTarget))
                    {
                        state.ForceAsks.Add(new ForceAsk { Kind = ForceKind.Join, Target = p.PushTarget, TargetOwner = p.PushOwner, Strength = math.max(1f, p.PushStrength * 0.5f), Stage = state.Home });
                        JoinedAi++;
                        TeamPost shown = p;
                        ai.Log.Add(ai.Now, AiLogKind.Ally, "Allies", ally, p.PushTarget, () => $"joins ally {ally}'s push at {shown.PushTarget.x},{shown.PushTarget.y}");
                    }
                    continue;
                }
                // A human ally (no post): its army heading for a known enemy base.
                if (p != null) continue;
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
                if (n < 3 || f.Value < own * ai.Config.Commander.JoinStrength) { heading.Remove(ally); continue; }
                centre /= n;
                EnemyBase target = default;
                float best = float.MaxValue;
                bool any = false;
                foreach (EnemyBase b in ai.Board.EnemyBases.Values)
                {
                    float d = math.distance((float2)b.Anchor, centre);
                    if (d < best) { best = d; target = b; any = true; }
                }
                if (!any) continue;
                if (!heading.TryGetValue(ally, out var h) || h.targetOwner != target.OwnerId) { heading[ally] = (ai.Now, centre, target.OwnerId); continue; }
                // Closer than when it started heading there, for long enough.
                bool closing = math.distance(centre, (float2)target.Anchor) < math.distance(h.from, (float2)target.Anchor) - 8f;
                if (!closing || ai.Now - h.since < ai.Config.Commander.JoinSeconds) continue;
                if (free && !state.Holding && !Joining(ai, target.Anchor))
                {
                    state.ForceAsks.Add(new ForceAsk { Kind = ForceKind.Join, Target = target.Anchor, TargetOwner = target.OwnerId, Strength = math.max(1f, f.Value * 0.5f), Stage = state.Home });
                    JoinedHuman++;
                    EnemyBase shown = target;
                    ai.Log.Add(ai.Now, AiLogKind.Ally, "Allies", ally, target.Anchor, () => $"joins ally {ally}'s army heading for {shown.Anchor.x},{shown.Anchor.y}");
                }
                if (state.AllyTargetOwner < 0) state.AllyTargetOwner = target.OwnerId;
            }
        }

        private static bool Joining(AiContext ai, int2 target)
        {
            ForceCommander forces = ai.Brain?.Manager<ForceCommander>();
            if (forces == null) return false;
            foreach (ForceGroup f in forces.Groups) if (f.Kind == ForceKind.Join && math.distancesq((float2)f.Target, (float2)target) < 400f) return true;
            return false;
        }

        /// <summary>Whether a Help or Join force's task still stands.</summary>
        private bool Live(AiContext ai, ForceGroup f)
        {
            if (f.Kind == ForceKind.Help)
            {
                if (!helped.TryGetValue(f.Target, out double at)) return false;
                Force theirs = AiForces.EnemyNear(ai, (float2)f.Target + 0.5f, ai.Config.Defence.AlarmRadius * 1.5f);
                if (!theirs.Empty) { helped[f.Target] = ai.Now; return true; }
                return ai.Now - at < 20.0;
            }
            // Join: an allied AI still pushes there, or a human ally's army still heads there.
            foreach (int ally in allies)
            {
                TeamPost p = TeamBoard.Read(ally, ai.Now);
                if (p != null && p.Pushing && math.distancesq((float2)p.PushTarget, (float2)f.Target) < 900f) return true;
                if (p == null && heading.ContainsKey(ally)) return true;
            }
            return false;
        }

        /// <summary>A Join force goes when its walk is no longer than the allied push's arrival plus the slack.</summary>
        private bool Ready(AiContext ai, ForceGroup f)
        {
            if (f.Kind != ForceKind.Join) return true;
            foreach (int ally in allies)
            {
                TeamPost p = TeamBoard.Read(ally, ai.Now);
                if (p == null || !p.Pushing) continue;
                float walk = 0f;
                int n = 0;
                float2 c = 0f;
                foreach (AiUnit u in ai.View.OwnUnits) if (f.Units.Contains(u.Id)) { c += u.Position; n++; }
                if (n > 0) walk = math.distance(c / n, (float2)f.Target + 0.5f) / 5f;
                return ai.Now + walk >= p.PushArrival - ai.Config.Commander.PincerSlack;
            }
            return true;
        }

        /// <summary>v0.21 part 3 §14: the panel's Allies section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            if (allies.Count == 0) { into.Add("none"); return "Allies"; }
            into.Add($"allies {string.Join(", ", allies)}{(ai.Difficulty.Allied ? "" : " (defends them only)")}");
            into.Add($"regions they claim: {string.Join(", ", ai.State.AllyClaims)}; lanes they cover: {ai.State.CoveredSpots.Count}");
            into.Add($"help sent {HelpSent}, joined {JoinedAi} allied pushes and {JoinedHuman} human armies, claim conflicts {ClaimConflicts}");
            return "Allies";
        }
    }
}
