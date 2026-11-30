using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.1: the AI's lasting purposes. Every ambition round (<c>AmbitionSeconds</c>) each of the four is valued from
    /// the situation, times its style's leaning (<c>&lt;Lean&gt;&lt;Ambitions&gt;</c>) and, in the first <c>OpeningSeconds</c>
    /// of play, its style's opening factor (§4.3), and proposes objectives to the commander
    /// (<see cref="CommanderManager.Propose"/>) worth its value times their own worth (at most 1):
    /// <list type="bullet">
    /// <item><b>Eliminate</b>: per enemy on its attack mask, still in, that its units can reach, with r = its strength now /
    /// max(1, their believed army + DefenceWeight × their believed defence): <c>Base × 2r / (1 + r)</c> (1 at parity, under 2,
    /// 0 with no army), plus <c>AllyPushBonus</c> when an ally pushes them. It picks the best (a Choice mistake: one of the
    /// top three) and proposes Destroy base on their HQ, an Army to beat them, a Breach capability when walls are in the
    /// way, Know when their base is unknown or its record old, Strike on their least-defended expansion when its
    /// raiders beat that by the attack advantage, and (v0.21.4) Develop region Producers at the held region nearest them, each at its worth (<c>ArmyWorth</c>, <c>BreachWorth</c>, ...). Knowing
    /// them and the opening's first Army (its first producer's units) are wanted before it has an army: they count the
    /// ambition at least at parity.</item>
    /// <item><b>Survive</b>: <c>Base + ThreatWeight × the top lane threat + ForecastWeight × the trusted forecast's strength /
    /// its own + LossWeight × the worth it lost in RecoverSeconds / its worth</c>. A lane's threat is the enemy forces it
    /// believes in, seen within <c>EventMemorySeconds</c>, weighed by nearness on the scale of <c>DefendRadius</c>, over
    /// its own strength, once they exceed <c>ThreatMin</c>. It proposes Hold lane on each lane over <c>HoldThreat</c>
    /// lacking its turrets or its wall line, Defend (worth <c>DefendValue</c>; one per base) for each base attacked (until
    /// <c>AlarmQuietSeconds</c> after the last sighting) or forecast, an Army of the threat × <c>DefendMargin</c> when
    /// its own is short of that, and (v0.21.4) Develop region Defences on held regions (<see cref="RegionDevelopment"/>).</item>
    /// <item><b>Prosper</b>: <c>Base × the share its income is short of IncomeWant + BankWeight × bank / (bank + BankRef)</c>
    /// (the bank term saturates: half its weight at BankRef, under BankWeight however large the bank, so Prosper stays under
    /// Base + BankWeight). It proposes Take region on the best <c>ExpandCandidates</c> regions by <see cref="RegionScore"/>
    /// no ally claims (not on a held region it isn't taking), and (v0.21.4) Develop region Intel and Restore on held regions.</item>
    /// <item><b>Support</b>: per ally, <c>AllyAttacked × the share of its worth threatened + AllyPush × (a push it could
    /// join)</c>. For the best ally it proposes Defend (the ally's) and a joint Destroy base on the ally's target's HQ
    /// (under the same key as Eliminate's, <see cref="Objective.Joint"/> set), or Know that owner when no HQ of theirs is
    /// believed.</item>
    /// </list>
    /// Every enemy reading goes through <see cref="AiContext.Beliefs"/>, so its hallucinations act here. Values are finite
    /// and at least 0, and bounded by the config's numbers wherever they would grow with the bank, income, match time or
    /// army size (ambitions stay comparable for choosing and fit order): Eliminate under 2 × Base + AllyPushBonus, Prosper
    /// under Base + BankWeight, Support under AllyAttacked + AllyPush, each times its leaning. Survive's forecast and loss
    /// ratios (against its own strength and worth) are left unbounded: they grow only as it is outmatched, a real danger.
    /// Subclass it (tests) to propose other objectives.
    /// </summary>
    public class Ambitions
    {
        private const int Kinds = 4;
        /// <summary>A Choice slip picks among this many of the best enemies.</summary>
        private const int ChoiceTop = 3;

        private static readonly System.Comparison<(int Owner, float Value)> ByValue = (a, b) =>
        {
            int c = b.Value.CompareTo(a.Value);
            return c != 0 ? c : a.Owner.CompareTo(b.Owner);
        };
        private static readonly System.Comparison<(int Region, float Score)> ByScore = (a, b) =>
        {
            int c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : a.Region.CompareTo(b.Region);
        };

        private readonly float[] values = new float[Kinds];
        private readonly List<int> owners = new List<int>(8), allies = new List<int>(4);
        private readonly List<(int Owner, float Value)> enemies = new List<(int, float)>(8);
        private readonly List<(int Region, float Score)> regions = new List<(int, float)>(16);
        private readonly List<(int Region, int2 At, int Count)> attacked = new List<(int, int2, int)>(4);
        private readonly Queue<(double Time, float Lost)> losses = new Queue<(double, float)>(64);
        private int lastEnemy = -1;
        private BuildingType openingProducer = BuildingType.None;
        private string openingDetail = "";
        /// <summary>This round's beliefs, read once (the lists Beliefs rebuilds on each read).</summary>
        private IReadOnlyList<BelievedForce> forces;
        private IReadOnlyList<BelievedBuilding> believed;

        /// <summary>The enemy Eliminate chose last round (-1 none; dev reads).</summary>
        public int Enemy { get; private set; } = -1;

        /// <summary>
        /// Stall fix 3 (F1): true while the enemy Eliminate chose has no HQ it believes in: its Know of their base (a guessed
        /// start site) is then not held by the commander's Done-block (<see cref="CommanderManager"/>), so it keeps looking.
        /// </summary>
        public bool SeekingHq { get; private set; }

        /// <summary>Stall fix 3 (F7): the seconds of play when it first believed an enemy HQ (-1: not yet; the bench's <c>hqBelievedAt</c>).</summary>
        public double HqBelievedAt { get; private set; } = -1.0;

        private readonly List<float2> evidence = new List<float2>(16);

        /// <summary>The ally Support chose last round (-1 none; dev reads).</summary>
        public int Ally { get; private set; } = -1;

        /// <summary>Re-weighs the ambitions and proposes this round's objectives.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="c">The commander to propose to.</param>
        public virtual void Think(AiContext ai, CommanderManager c)
        {
            TeamView view = ai.View;
            if (view == null || c == null) return;
            AiAmbitionsConfig cfg = ai.Config.Commander.Ambitions;
            bool opening = ai.State.PlayingSeconds < cfg.OpeningSeconds;
            float own = StrengthEstimate.Own(ai.Game, view, float2.zero, 0f);
            forces = ai.Beliefs.Forces;
            believed = ai.Beliefs.Buildings;
            if (HqBelievedAt < 0.0)
                for (int i = 0; i < believed.Count; i++)
                    if (believed[i].Type == BuildingType.Base && view.IsEnemy(believed[i].Owner)) { HqBelievedAt = ai.State.PlayingSeconds; break; }
            values[(int)AmbitionKind.Survive] = Survive(ai, c, cfg, own, Factor(ai, AmbitionKind.Survive, opening));
            values[(int)AmbitionKind.Prosper] = Prosper(ai, c, cfg, Factor(ai, AmbitionKind.Prosper, opening));
            values[(int)AmbitionKind.Support] = Support(ai, c, cfg, Factor(ai, AmbitionKind.Support, opening));
            values[(int)AmbitionKind.Eliminate] = Eliminate(ai, c, cfg, own, Factor(ai, AmbitionKind.Eliminate, opening), opening);
        }

        /// <summary>An ambition's weight as of the last round (0 before the first).</summary>
        /// <param name="k">The ambition.</param>
        public float Value(AmbitionKind k) => (int)k >= 0 && (int)k < Kinds ? values[(int)k] : 0f;

        /// <summary>The style's leaning on an ambition, times its opening factor while the opening lasts.</summary>
        private static float Factor(AiContext ai, AmbitionKind k, bool opening) =>
            ai.Style.AmbitionLeanOf((int)k) * (opening ? ai.Style.OpeningOf((int)k) : 1f);

        /// <summary>A value made safe: finite and at least 0.</summary>
        private static float Clean(float v) => math.isfinite(v) ? math.max(0f, v) : 0f;

        // ---- Survive ----

        private float Survive(AiContext ai, CommanderManager c, AiAmbitionsConfig cfg, float own, float factor)
        {
            AiSurviveConfig s = cfg.Survive;
            TeamView view = ai.View;
            AiState state = ai.State;
            double now = ai.Now;
            float scale = math.max(1f, ai.Config.Play.DefendRadius);

            // Lane threats: the enemy forces it believes in (seen lately), by nearness to where each lane leaves its base,
            // over its own strength once over ThreatMin; half again on the lanes it expects attacks by (the axes' scores).
            List<ThreatAxes.Axis> axes = ai.Board.Axes.Axes;
            float top = 0f, topStrength = 0f;
            for (int i = 0; i < axes.Count; i++)
            {
                float e = Near(ai, axes[i].Spot, scale);
                float t = LaneThreat(e, own, axes[i].Score, s.ThreatMin);
                if (t > top) { top = t; topStrength = e; }
            }
            if (axes.Count == 0)
            {
                float e = Near(ai, state.Home, scale);
                top = LaneThreat(e, own, 1f, s.ThreatMin);
                topStrength = top > 0f ? e : 0f;
            }

            // Trusted forecasts of attacks on its own bases.
            ForecastManager forecasts = ai.Brain?.Manager<ForecastManager>();
            bool trusted = forecasts != null && forecasts.Trusted(ai);
            float forecastMax = 0f;
            double forecastWhen = double.PositiveInfinity;
            if (trusted)
                for (int i = 0; i < forecasts.Forecasts.Count; i++)
                {
                    AttackForecast f = forecasts.Forecasts[i];
                    if (!Counts(ai, f)) continue;
                    if (f.Strength > forecastMax) forecastMax = f.Strength;
                    if (f.When < forecastWhen) forecastWhen = f.When;
                }

            // Worth lost in the last RecoverSeconds, over its worth now.
            float lostNow = ai.Board.OwnLost;
            losses.Enqueue((now, lostNow));
            while (losses.Count > 1 && now - losses.Peek().Time > ai.Config.Commander.Ambitions.Survive.RecoverSeconds) losses.Dequeue();
            float lost = math.max(0f, lostNow - losses.Peek().Lost);
            float worth = own;
            foreach (AiBuilding b in view.Buildings)
                if (b.OwnerId == ai.Owner && !b.Ghost && b.Progress >= 100) worth += state.CostOf(b.Type);

            float value = Clean(factor * (s.Base + s.ThreatWeight * top + s.ForecastWeight * forecastMax / math.max(1f, own) + s.LossWeight * lost / math.max(1f, worth)));

            // Defend: each base attacked (threats it has reacted to, until AlarmQuietSeconds after the last sighting) ...
            int home = state.RegionAt(state.Home);
            attacked.Clear();
            foreach (KeyValuePair<int, Threat> e in ai.Board.Threats)
            {
                Threat th = e.Value;
                if (!ai.Board.IsActionable(th) || now - th.LastSeen > ai.Config.Defence.AlarmQuietSeconds) continue;
                // An alarm acted on late (the Late mistake) isn't answered by Survive's own proposal either.
                if (!AlarmManager.Acts(ai, (float2)th.Near + 0.5f)) continue;
                int region = state.RegionAt(th.Near);
                if (region != home && !state.BaseRegions.Contains(region)) continue;
                int k = -1;
                for (int i = 0; i < attacked.Count && k < 0; i++) if (attacked[i].Region == region) k = i;
                if (k < 0) attacked.Add((region, th.Near, th.Count));
                else if (th.Count > attacked[k].Count) attacked[k] = (region, th.Near, th.Count);
            }
            foreach ((int region, int2 at, int _) in attacked)
                c.Propose(ObjectiveKind.Defend, AmbitionKind.Survive, Clean(s.DefendValue), at, region, detail: "attacked");
            // ... and each trusted forecast of an attack on it: one Defend per base (lane -1), the lane in its detail.
            if (trusted)
                for (int i = 0; i < forecasts.Forecasts.Count; i++)
                {
                    AttackForecast f = forecasts.Forecasts[i];
                    if (Counts(ai, f))
                        c.Propose(ObjectiveKind.Defend, AmbitionKind.Survive, Clean(s.DefendValue), (int2)math.floor(f.Spot), f.Region, detail: $"forecast, lane {f.Lane}");
                }

            // Hold lane: each lane over HoldThreat lacking its turrets or its wall line (one already held stays proposed while threatened).
            if (top > 0f)
            {
                int turrets = math.max(1, ai.Style.Turrets);
                float spread = ai.Config.Play.DefenceSpread;
                for (int i = 0; i < axes.Count; i++)
                {
                    ThreatAxes.Axis a = axes[i];
                    float e = Near(ai, a.Spot, scale);
                    float t = LaneThreat(e, own, a.Score, s.ThreatMin);
                    if (t <= s.HoldThreat) continue;
                    if (state.FinishedNear(BuildingType.GunTurret, a.Spot, spread) >= turrets && !WallUnfinished(ai, a) && !c.Running(ObjectiveKind.HoldLane, a.Region, a.Lane)) continue;
                    c.Propose(ObjectiveKind.HoldLane, AmbitionKind.Survive, Clean(value * t / top), (int2)math.floor(a.Spot), a.Region, a.Lane, detail: "threatened");
                }
            }

            // Army: what the threat needs when its own is short of it: urgent while a base is attacked (ten reaction times),
            // else by the forecast's time.
            float need = math.max(topStrength, forecastMax) * s.DefendMargin;
            bool threatened = top > s.HoldThreat || attacked.Count > 0 || forecastMax > 0f;
            double by = attacked.Count > 0 ? now + ai.Difficulty.ReactionSeconds * 10.0 : math.max(forecastWhen, now);
            if (threatened && need > own)
                c.Propose(ObjectiveKind.Army, AmbitionKind.Survive, value, (int2)math.floor(state.Home), strength: Clean(need), by: by, detail: "defence");
            RegionDevelopment.Propose(ai, c, UpgradeKind.Defences, AmbitionKind.Survive, value);
            return value;
        }

        /// <summary>A forecast that counts: of an attack on its own bases, sure enough, within reach and not long past.</summary>
        internal static bool Counts(AiContext ai, in AttackForecast f) =>
            f.ForOwner == ai.Owner && f.Confidence >= ai.Config.Commander.ForecastConfidence
            && f.When >= ai.Now - ai.Config.Commander.PincerSlack * 3f && f.When - ai.Now <= ai.Difficulty.ForecastSeconds;

        /// <summary>
        /// A lane's threat (0..1): its believed enemy strength <paramref name="e"/> over itself and <paramref name="own"/>,
        /// 0 until <paramref name="e"/> exceeds <paramref name="min"/>; half again on a lane the axes expect attacks by.
        /// </summary>
        private static float LaneThreat(float e, float own, float score, float min) =>
            e <= min ? 0f : e / math.max(1f, e + own) * (1f + math.saturate(score)) * 0.5f;

        /// <summary>
        /// The enemy forces it believes in, seen within <c>EventMemorySeconds</c>, each weighed by e^(-distance /
        /// <paramref name="scale"/>) from a point.
        /// </summary>
        private float Near(AiContext ai, float2 at, float scale) => ForcesNear(ai, forces, at, scale);

        /// <summary>
        /// The enemy forces in <paramref name="forces"/> (a read of <see cref="Beliefs.Forces"/>), seen within
        /// <c>EventMemorySeconds</c>, each weighed by e^(-distance / <paramref name="scale"/>) from a point (the ambitions'
        /// lane threat, and the methods' threat at a place).
        /// </summary>
        public static float ForcesNear(AiContext ai, IReadOnlyList<BelievedForce> forces, float2 at, float scale)
        {
            float sum = 0f;
            double memory = ai.Board.EventMemorySeconds;
            scale = math.max(1f, scale);
            for (int i = 0; i < forces.Count; i++)
            {
                BelievedForce f = forces[i];
                if (!ai.View.IsEnemy(f.Owner) || ai.Now - f.LastSeen > memory) continue;
                sum += f.Strength * math.exp(-math.distance(f.Centre, at) / scale);
            }
            return sum;
        }

        /// <summary>
        /// True when a walling style's layout has a wall line for this lane (one of its top <c>WallLanes</c>) and a tile of
        /// it isn't a finished wall. The layout's lanes are its own (by direction): the one nearest the axis's direction.
        /// </summary>
        private static bool WallUnfinished(AiContext ai, in ThreatAxes.Axis a)
        {
            if (!ai.Style.Walls || ai.Style.WallLanes <= 0) return false;
            BaseLayout layout = a.Region == ai.State.RegionAt(ai.State.Home) ? ai.Layouts.Home : ai.Layouts.Of(a.Region);
            if (layout == null) return false;
            int best = -1;
            float bestDot = 0f;
            for (int i = 0; i < layout.LaneDirs.Count; i++)
            {
                float d = math.dot(layout.LaneDirs[i], a.Dir);
                if (d > bestDot) { bestDot = d; best = i; }
            }
            if (best < 0 || best >= ai.Style.WallLanes || best >= layout.Walls.Count) return false;
            WallLine line = layout.Walls[best];
            if (line == null) return false;
            foreach (int2 t in line.Tiles) if (ai.View.TileAt(t) != TileType.PlayerWall) return true;
            return false;
        }

        // ---- Prosper ----

        private float Prosper(AiContext ai, CommanderManager c, AiAmbitionsConfig cfg, float factor)
        {
            AiProsperConfig p = cfg.Prosper;
            TeamView view = ai.View;
            AiState state = ai.State;
            float want = math.max(1f, p.IncomeWantAt0 + p.IncomeWantPerMinute * (float)(state.PlayingSeconds / 60.0));
            // The bank term saturates (ambition values): bank / (bank + BankRef), half its weight at BankRef, under BankWeight
            // however large the bank. Unbounded (bank / BankRef) a 2M bank made Prosper about 200 against Eliminate's 1 or so,
            // and its Take regions held every objective slot.
            float bank = math.max(0f, view.Resources);
            float value = Clean(factor * (p.Base * math.max(0f, want - state.Income) / want + p.BankWeight * bank / (bank + math.max(1f, p.BankRef))));

            // v0.21.4 §3: held regions keep growing: a Radar where none sees them, and what of their package was lost.
            RegionDevelopment.Propose(ai, c, UpgradeKind.Intel, AmbitionKind.Prosper, value);
            RegionDevelopment.Propose(ai, c, UpgradeKind.Restore, AmbitionKind.Prosper, value);

            // Take region: the best regions to take that are not its bases, not packaged yet, and no ally's; a region it is
            // taking stays proposed (while an enemy hasn't taken it: its score falls to 0).
            FindAllies(ai);
            regions.Clear();
            for (int i = 0; i < view.Regions.Length; i++)
            {
                if (state.BaseRegions.Contains(i) || state.PackagedExpansions.Contains(i) || (state.HeldExpansions.Contains(i) && !c.Running(ObjectiveKind.TakeRegion, i))) continue;
                // v0.21.4 §3.5: a region a Develop region is growing is not taken as well (two claims, two Miners on it).
                if (c.Running(ObjectiveKind.DevelopRegion, i)) continue;
                bool taking = c.Running(ObjectiveKind.TakeRegion, i);
                if (AllyClaims(ai, i, taking)) continue;
                float score = RegionScore.Of(ai, i);
                if (score > 0f) regions.Add((i, score));
            }
            if (regions.Count == 0) return value;
            // The best ExpandCandidates by score (none at value 0), and any it is taking whatever its rank or value.
            regions.Sort(ByScore);
            float best = math.max(1e-6f, regions[0].Score);
            for (int i = 0; i < regions.Count; i++)
            {
                (int r, float score) = regions[i];
                if ((i >= p.ExpandCandidates || value <= 0f) && !c.Running(ObjectiveKind.TakeRegion, r)) continue;
                AiRegion region = view.Regions[r];
                c.Propose(ObjectiveKind.TakeRegion, AmbitionKind.Prosper, Clean(value * math.min(1f, score / best)), region.Centre, r, detail: "gems");
            }
            return value;
        }

        /// <summary>
        /// True when an ally claims region <paramref name="r"/> (its post on the <see cref="TeamBoard"/>, or a human ally's
        /// Miners there): a region both claim stays with the lower owner while it is taking it.
        /// </summary>
        private bool AllyClaims(AiContext ai, int r, bool taking)
        {
            if (ai.State.AllyClaims.Contains(r) && !taking) return true;
            foreach (int ally in allies)
            {
                TeamPost post = TeamBoard.Read(ally, ai.Now);
                if (post == null || !post.Claims.Contains(r)) continue;
                if (!taking || ally < ai.Owner) return true;
            }
            return false;
        }

        // ---- Support ----

        private float Support(AiContext ai, CommanderManager c, AiAmbitionsConfig cfg, float factor)
        {
            AiSupportConfig s = cfg.Support;
            TeamView view = ai.View;
            AiState state = ai.State;
            FindAllies(ai);
            float r = ai.Config.Defence.AlarmRadius;
            double memory = ai.Board.EventMemorySeconds;
            float bestValue = 0f, bestShare = 0f;
            int best = -1;
            float2 bestSpot = default;
            TeamPost bestPost = null;
            bool bestJoin = false;
            bool homeAttacked = false;
            if (ai.Alarms != null) foreach (AlarmManager.Alarm a in ai.Alarms.Open) if (a.Home) homeAttacked = true;
            foreach (int ally in allies)
            {
                TeamPost post = TeamBoard.ReadOrSeen(state, ally, ai.Now);
                // Its worth threatened: its buildings it sees with an enemy force it believes in (seen lately) near them that
                // beats the ally's own force there (it would lose alone), or near where its allied AI asks for help.
                float total = 0f, threatened = 0f;
                float2 spot = default;
                bool any = false;
                foreach (AiBuilding b in view.Buildings)
                {
                    if (b.OwnerId != ally || b.Ghost) continue;
                    float cost = state.CostOf(b.Type);
                    total += cost;
                    float2 at = state.CentreOf(b);
                    if (!HelpNear(post, at, r) && !(EnemyNear(ai, at, r, memory) && DefendMethod.EnemyIn(ai, at, r) > AllyStrength(ai, ally, at, r * 2f))) continue;
                    threatened += cost;
                    if (!any) { spot = at; any = true; }
                }
                float share = total > 0f ? threatened / total : 0f;
                if (total <= 0f && post != null && post.Help.Count > 0) { share = 1f; spot = post.Help[0].at; any = true; }
                // Its own home under attack comes first: no help for an ally meanwhile.
                if (homeAttacked) { share = 0f; any = false; }
                bool join = post != null && post.Pushing && view.IsEnemy(post.PushOwner);
                float v = s.AllyAttacked * share + (join ? s.AllyPush : 0f);
                if (v > bestValue)
                {
                    bestValue = v; best = ally; bestShare = any ? share : 0f; bestSpot = spot; bestPost = post; bestJoin = join;
                }
            }
            Ally = best;
            float value = Clean(factor * bestValue);
            if (best < 0 || value <= 0f) return value;
            if (bestShare > 0f)
                c.Propose(ObjectiveKind.Defend, AmbitionKind.Support, value, (int2)math.floor(bestSpot), state.RegionAt(bestSpot), owner: best, ally: true, detail: "ally attacked");
            if (bestJoin)
            {
                // The ally's target's HQ, under Eliminate's key for it (joint); with no HQ of theirs believed, find it first.
                int enemy = bestPost.PushOwner;
                Read(enemy, out BelievedBuilding hq, out bool hasHq, out int2 _, out bool _);
                if (hasHq)
                    c.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Support, value, hq.Anchor, state.RegionAt((float2)hq.Anchor + 0.5f, 8f), owner: enemy, target: hq.Id, joint: true, detail: "joint");
                else
                {
                    int2 target = bestPost.PushTarget;
                    c.Propose(ObjectiveKind.Know, AmbitionKind.Support, Clean(value * cfg.Eliminate.KnowWorth), target, state.RegionAt((float2)target + 0.5f, 8f), owner: enemy, detail: "the ally's target");
                }
            }
            return value;
        }

        /// <summary>An ally's force it sees near a point (shared vision; Builders don't count), as strength.</summary>
        private static float AllyStrength(AiContext ai, int ally, float2 at, float radius)
        {
            float r2 = radius * radius, sum = 0f;
            foreach (AiUnit u in ai.View.OtherUnits)
                if (u.OwnerId == ally && u.Type != UnitType.Builder && math.distancesq(u.Position, at) <= r2) sum += StrengthEstimate.Of(ai.Game, u);
            return sum;
        }

        /// <summary>An enemy force it believes in, seen within <paramref name="memory"/> seconds, within <paramref name="radius"/> of a point.</summary>
        private bool EnemyNear(AiContext ai, float2 at, float radius, double memory)
        {
            for (int i = 0; i < forces.Count; i++)
            {
                BelievedForce f = forces[i];
                if (ai.View.IsEnemy(f.Owner) && ai.Now - f.LastSeen <= memory && math.distancesq(f.Centre, at) <= radius * radius) return true;
            }
            return false;
        }

        private static bool HelpNear(TeamPost post, float2 at, float radius)
        {
            if (post == null) return false;
            foreach ((float2 spot, float _) in post.Help) if (math.distancesq(spot, at) <= radius * radius) return true;
            return false;
        }

        /// <summary>Its allies now (as the Allies manager finds them): not itself, not attacked by it, a teammate or sharing its vision with it.</summary>
        private void FindAllies(AiContext ai)
        {
            TeamView view = ai.View;
            allies.Clear();
            foreach (AiPlayer p in view.Players)
            {
                if (p.OwnerId == ai.Owner || p.Eliminated || view.IsEnemy(p.OwnerId)) continue;
                if ((p.Team == view.Team && view.Team != int.MinValue) || view.SharedWithMe.Contains(p.OwnerId)) allies.Add(p.OwnerId);
            }
        }

        // ---- Eliminate ----

        private float Eliminate(AiContext ai, CommanderManager c, AiAmbitionsConfig cfg, float own, float factor, bool opening)
        {
            AiEliminateConfig e = cfg.Eliminate;
            TeamView view = ai.View;
            AiState state = ai.State;
            double now = ai.Now;
            FindAllies(ai);

            // The enemies: players on its attack mask still in, and any owner it believes it saw that it attacks (never one
            // out of the match).
            owners.Clear();
            foreach (AiPlayer p in view.Players)
                if (p.OwnerId != ai.Owner && !p.Eliminated && view.IsEnemy(p.OwnerId) && !owners.Contains(p.OwnerId)) owners.Add(p.OwnerId);
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
                if (view.IsEnemy(b.OwnerId) && !owners.Contains(b.OwnerId) && !Out(view, b.OwnerId)) owners.Add(b.OwnerId);
            foreach (ArmySighting s in ai.Beliefs.Armies)
                if (view.IsEnemy(s.OwnerId) && !owners.Contains(s.OwnerId) && !Out(view, s.OwnerId)) owners.Add(s.OwnerId);

            enemies.Clear();
            int2 homeTile = (int2)math.floor(state.Home);
            foreach (int owner in owners)
            {
                Read(owner, out BelievedBuilding _, out bool _, out int2 where, out bool located);
                if (located && ai.Reach != null && ai.Reach.Query(homeTile, where, view.Tiles, ai.WallCostFn, null, out _, snap: 8) == Reach.Cut) continue;
                float theirs = Theirs(ai, owner, e, out bool known);
                // Like with like: its strength now over theirs as believed now (an enemy it knows nothing of yet is taken as
                // its equal), squashed to 2r / (1 + r): 1 at parity, under 2, 0 with no army.
                if (!known) theirs = own;
                float r = own / math.max(1f, theirs);
                float v = e.Base * 2f * r / (1f + r);
                if (AllyPushes(ai, owner)) v += e.AllyPushBonus;
                enemies.Add((owner, Clean(v)));
            }
            Enemy = -1;
            SeekingHq = false;
            float value = 0f;
            int chosen = -1;
            if (enemies.Count > 0)
            {
                enemies.Sort(ByValue);
                int pick = 0;
                if (enemies.Count > 1 && ai.Dice.Chance(AiMistake.Choice) > 0f && ai.Mistake(AiMistake.Choice, "the enemy to eliminate")) pick = PickTop(ai);
                chosen = enemies[pick].Owner;
                value = Clean(factor * enemies[pick].Value);
                Enemy = chosen;
            }
            if (chosen != lastEnemy && chosen >= 0 && ai.Log.Enabled)
            {
                int who = chosen;
                float shown = value;
                ai.Log.Add(now, AiLogKind.Goal, "Ambitions", who, homeTile, () => $"Eliminate: enemy {who} ({shown:0.00})");
            }
            lastEnemy = chosen;

            // Knowing its enemy and the opening's first Army are wanted before it has an army: at least at parity.
            float parity = Clean(math.max(value, e.Base * factor));
            if (opening || OpeningArmyRunning(c, state)) ProposeOpeningArmy(ai, c, state, Clean(parity * e.ArmyWorth));
            if (chosen < 0) return value;
            ProposeAgainst(ai, c, e, chosen, value, parity, own);
            // v0.21.4 §3: producers at the held region nearest the enemy it is going after (its HQ, else where it believes their base is).
            Read(chosen, out BelievedBuilding chosenHq, out bool hasChosenHq, out int2 chosenWhere, out bool chosenLocated);
            if (hasChosenHq || chosenLocated) RegionDevelopment.Propose(ai, c, UpgradeKind.Producers, AmbitionKind.Eliminate, value, (float2)(hasChosenHq ? chosenHq.Anchor : chosenWhere) + 0.5f, true);
            return value;
        }

        /// <summary>
        /// The objectives against the chosen enemy: Destroy base on its HQ with an Army to beat it (and a Breach capability
        /// when walls are in the way), Know when its base is unknown or old news, Strike on its least-defended expansion. Each
        /// is worth the ambition's value × its kind's worth (Know at least at parity); with value 0 only Know is proposed.
        /// </summary>
        private void ProposeAgainst(AiContext ai, CommanderManager c, AiEliminateConfig e, int enemy, float value, float parity, float own)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            double now = ai.Now;
            int2 homeTile = (int2)math.floor(state.Home);
            Read(enemy, out BelievedBuilding hq, out bool hasHq, out int2 _, out bool _);
            SeekingHq = !hasHq;

            // Stall 2 (G4): the first push waits for the style's FirstAttackSeconds of play (part 3's first attack time).
            bool mayPush = state.PlayingSeconds >= ai.Style.FirstAttackSeconds;
            if (hasHq && value > 0f)
            {
                int region = state.RegionAt((float2)hq.Anchor + 0.5f, 8f);
                if (mayPush) c.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, value, hq.Anchor, region, owner: enemy, target: hq.Id);
                Objective parent = null;
                IReadOnlyList<Objective> all = c.All;
                for (int i = 0; i < all.Count && parent == null; i++)
                {
                    Objective o = all[i];
                    if (o.Running && o.Kind == ObjectiveKind.DestroyBase && o.Owner == enemy) parent = o;
                }
                // The Army that beats them, wanted ArmyLeadSeconds after the Destroy base started; its projected strength
                // sizes the time: when its spare income can't raise it by then, it is wanted when it can.
                // Sized as the Destroy base sizes its army (stall 2, G1 and G4; review I2: part 3's fight-model advantage), but
                // against an army it hasn't seen (taken as its own) no more than it holds (review M5: it doesn't chase its own
                // army's growth before the first sighting).
                float need = DestroyBaseMethod.WorthFor(ai, enemy, Theirs(ai, enemy, e, out bool _, own), DestroyBaseMethod.AttackFactor(ai));
                if (!ArmySeen(ai, enemy)) need = math.min(need, own);
                need = Clean(math.max(1f, need));
                double by = parent != null ? parent.Started + e.ArmyLeadSeconds : now + e.ArmyLeadSeconds;
                float spare = state.Income - state.Upkeep;
                float projected = own + math.max(0f, spare) * (float)math.max(0.0, by - now);
                if (need > projected && spare > 0f) by = now + (need - own) / spare;
                c.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, Clean(value * e.ArmyWorth), hq.Anchor, owner: enemy, strength: need, by: by, parent: parent?.Id ?? 0);
                if (ai.Reach != null && ai.Reach.Query(homeTile, hq.Anchor, view.Tiles, ai.WallCostFn, null, out _, snap: 8) == Reach.Walled)
                    c.Propose(ObjectiveKind.Capability, AmbitionKind.Eliminate, Clean(value * e.BreachWorth), hq.Anchor, capability: CapabilityKind.Breach, detail: "walls in the way");
            }
            // A Destroy base past their HQ (it fell, or another stands now) goes on against the rest of that base: it stays
            // proposed under its own key until its plan ends it (Done once nothing of theirs is left there).
            if (value > 0f)
            {
                IReadOnlyList<Objective> running = c.All;
                for (int i = 0; i < running.Count; i++)
                {
                    Objective d = running[i];
                    if (!d.Running || d.Kind != ObjectiveKind.DestroyBase || d.Owner != enemy || (hasHq && d.Target == hq.Id)) continue;
                    c.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, value, d.At, d.Region, owner: enemy, target: d.Target, detail: "the rest of their base");
                }
            }

            if (!hasHq || now - hq.LastSeen > e.KnowFreshSeconds)
            {
                float know = Clean(parity * e.KnowWorth);
                if (hasHq) c.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, know, hq.Anchor, state.RegionAt((float2)hq.Anchor + 0.5f, 8f), owner: enemy, target: hq.Id, detail: "their base, old news");
                // Stall fix 3 (F1): each start site is its own Know (its index as the key's lane), so a site seen empty is
                // not the key the next guess is proposed under.
                else if (GuessBase(ai, enemy, out int2 site, out int index)) c.Propose(ObjectiveKind.Know, AmbitionKind.Eliminate, know, site, state.RegionAt(site, 8f), lane: index, owner: enemy, detail: "their base");
            }

            if (hasHq && value > 0f) ProposeStrike(ai, c, enemy, hq, Clean(value * e.StrikeWorth));
        }

        /// <summary>Strike on the enemy's least-defended expansion (a Miner away from its HQ) when its raiders beat what a strike there wants (<see cref="StrikeMethod.Strength"/>: that defence, at least a threat's worth, by the attack advantage).</summary>
        private static void ProposeStrike(AiContext ai, CommanderManager c, int enemy, in BelievedBuilding hq, float value)
        {
            float raid = RaidStrength(ai);
            if (raid <= 0f) return;
            AiPlayConfig play = ai.Config.Play;
            float baseR2 = play.BaseRadius * play.BaseRadius;
            int target = 0;
            int2 at = default;
            float least = float.MaxValue;
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
            {
                if (b.OwnerId != enemy || b.Type != BuildingType.Miner) continue;
                if (math.distancesq((float2)b.Anchor, (float2)hq.Anchor) <= baseR2) continue;
                float defence = 0f;
                foreach (AiBuilding t in ai.Beliefs.EnemyBuildings)
                    if (t.OwnerId == enemy && math.distancesq((float2)t.Anchor, (float2)b.Anchor) <= baseR2)
                        defence += StrengthEstimate.Of(ai.Game, t, play.TurretStrength);
                defence *= ai.Beliefs.TheirFactor(enemy, defence);
                if (defence < least) { least = defence; target = b.Id; at = b.Anchor; }
            }
            if (target == 0 || !(raid > StrikeMethod.Strength(ai, least))) return;
            c.Propose(ObjectiveKind.Strike, AmbitionKind.Eliminate, value, at, ai.State.RegionAt((float2)at + 0.5f, 8f), owner: enemy, target: target, detail: "expansion");
        }

        /// <summary>Its raiders' strength: up to <c>RaidSize</c> of its fighting units at least <c>RaidMinSpeed</c> fast, at their average worth.</summary>
        private static float RaidStrength(AiContext ai)
        {
            AiPolicyConfig policy = ai.Policy;
            if (policy.RaidSize <= 0) return 0f;
            float sum = 0f;
            int n = 0;
            foreach (AiUnit u in ai.View.OwnUnits)
            {
                if (u.Type == UnitType.Builder || !ai.Game.Units.TryGetValue(u.Type, out UnitConfig uc) || uc.MoveSpeed < policy.RaidMinSpeed) continue;
                sum += StrengthEstimate.Of(ai.Game, u);
                n++;
            }
            return n > 0 ? sum / n * math.min(n, policy.RaidSize) : 0f;
        }

        /// <summary>
        /// What it believes of an enemy: its HQ (a Base building it believes in), and where it is (the HQ, else any building
        /// of theirs it believes in).
        /// </summary>
        private void Read(int owner, out BelievedBuilding hq, out bool hasHq, out int2 where, out bool located)
        {
            hq = default;
            hasHq = located = false;
            where = default;
            for (int i = 0; i < believed.Count; i++)
            {
                BelievedBuilding b = believed[i];
                if (b.Owner != owner) continue;
                if (b.Type == BuildingType.Base && (!hasHq || b.LastSeen > hq.LastSeen)) { hq = b; hasHq = true; }
                if (!located) { where = b.Anchor; located = true; }
            }
            if (hasHq) where = hq.Anchor;
        }

        /// <summary>
        /// An enemy's believed strength at home: its army (the larger of its last sighting and its model's remembered
        /// makeup) plus <c>DefenceWeight</c> × its turrets it believes in, each as misjudged. <paramref name="known"/> is false
        /// when it believes nothing of them at all. An army it has never seen (no fighting unit in its sighting or its model:
        /// <see cref="ArmySeen"/>, review I3) counts as at least
        /// <paramref name="unseenArmy"/> (stall 2, G4: sizing an attack passes its own army, an unseen enemy taken as its
        /// equal, as the Eliminate value takes one it knows nothing of; the value itself passes 0).
        /// </summary>
        internal static float Theirs(AiContext ai, int owner, AiEliminateConfig e, out bool known, float unseenArmy = 0f)
        {
            known = false;
            float army = 0f;
            if (ai.Beliefs.TryGetArmy(owner, out ArmySighting s)) { army = StrengthEstimate.Of(ai.Game, s); known = true; }
            float makeup = 0f;
            foreach (KeyValuePair<UnitType, float> m in ai.Beliefs.MakeupOf(owner)) makeup += m.Value * StrengthEstimate.Value(ai.Game, m.Key);
            if (ai.Board.Models.ContainsKey(owner)) known = true;
            army = math.max(army, makeup);
            if (!ArmySeen(ai, owner)) army = math.max(army, unseenArmy);
            float defence = 0f;
            foreach (AiBuilding b in ai.Beliefs.EnemyBuildings)
            {
                if (b.OwnerId != owner) continue;
                known = true;
                defence += StrengthEstimate.Of(ai.Game, b, ai.Config.Play.TurretStrength);
            }
            army *= ai.Beliefs.TheirFactor(owner, army);
            defence *= ai.Beliefs.TheirFactor(owner, defence);
            return Clean(army + e.DefenceWeight * defence);
        }

        /// <summary>
        /// Review I3: true when it has seen fighting units of <paramref name="owner"/>'s army (its last sighting, or a unit of
        /// its model's makeup, of a type other than Builder and Scout). A sighting of only Builders or Scouts is no army seen:
        /// an attack takes their army as its equal then.
        /// </summary>
        internal static bool ArmySeen(AiContext ai, int owner)
        {
            if (ai.Beliefs.TryGetArmy(owner, out ArmySighting s) && s.ByType != null)
                for (int t = 0; t < s.ByType.Length; t++)
                    if (s.ByType[t] > 0 && Fights((UnitType)t)) return true;
            foreach (KeyValuePair<UnitType, float> m in ai.Beliefs.MakeupOf(owner))
                if (Fights(m.Key) && math.round(m.Value) >= 1f) return true; // a unit, as AiForces.EnemyArmy rounds the makeup
            return false;
        }

        private static bool Fights(UnitType t) => t != UnitType.None && t != UnitType.Builder && t != UnitType.Scout;

        /// <summary>True when <paramref name="owner"/> is a player out of the match.</summary>
        private static bool Out(TeamView view, int owner)
        {
            foreach (AiPlayer p in view.Players) if (p.OwnerId == owner) return p.Eliminated;
            return false;
        }

        /// <summary>True when an allied AI pushes <paramref name="enemy"/> now (its post on the board).</summary>
        private bool AllyPushes(AiContext ai, int enemy)
        {
            foreach (int ally in allies)
            {
                TeamPost post = TeamBoard.ReadOrSeen(ai.State, ally, ai.Now);
                if (post != null && post.Pushing && post.PushOwner == enemy) return true;
            }
            return false;
        }

        /// <summary>
        /// Where an enemy whose base it doesn't know may be (stall fix 3, F1): a start site that isn't its own, nor where it
        /// believes another owner's HQ, nor an ally's home, and whose whole clearing it hasn't seen
        /// (<see cref="Blackboard.SiteSeenAt(int)"/>: seen without their HQ, so empty); of those, the nearest what it knows of
        /// them (the buildings of theirs it believes in, its last sighting of their army), else the nearest home. When it has
        /// seen every site, the one it saw longest ago (it looks again). <paramref name="index"/> is the site's index.
        /// </summary>
        private bool GuessBase(AiContext ai, int enemy, out int2 site, out int index)
        {
            site = default;
            index = -1;
            TeamView view = ai.View;
            AiState state = ai.State;
            float r2 = ai.Config.Play.BaseRadius * ai.Config.Play.BaseRadius;
            evidence.Clear();
            for (int i = 0; i < believed.Count; i++)
                if (believed[i].Owner == enemy) evidence.Add((float2)believed[i].Anchor + 0.5f);
            if (ai.Beliefs.TryGetArmy(enemy, out ArmySighting army)) evidence.Add(army.Centre);
            float bestD = float.MaxValue, oldD = float.MaxValue;
            double oldest = double.PositiveInfinity;
            int unseen = -1, old = -1;
            int2[] sites = view.HqSites;
            for (int k = 0; sites != null && k < sites.Length; k++)
            {
                float2 at = (float2)sites[k];
                if (math.distancesq(at, state.Home) <= r2) continue;
                bool taken = false;
                for (int i = 0; i < believed.Count && !taken; i++)
                    if (believed[i].Type == BuildingType.Base && believed[i].Owner != enemy && math.distancesq((float2)believed[i].Anchor, at) <= r2) taken = true;
                foreach (int ally in allies)
                {
                    TeamPost post = TeamBoard.Read(ally, ai.Now);
                    if (post != null && math.distancesq(post.Home, at) <= r2) taken = true;
                }
                if (taken) continue;
                float d = float.MaxValue;
                if (evidence.Count == 0) d = math.distancesq(at, state.Home);
                else foreach (float2 e in evidence) d = math.min(d, math.distancesq(at, e));
                double seen = ai.Board.SiteSeenAt(k);
                if (!(seen > double.NegativeInfinity))
                {
                    if (d < bestD) { bestD = d; unseen = k; }
                }
                else if (seen < oldest || (seen == oldest && d < oldD)) { oldest = seen; oldD = d; old = k; }
            }
            index = unseen >= 0 ? unseen : old;
            if (index < 0) return false;
            site = sites[index];
            return true;
        }

        /// <summary>A Choice slip: one of the top three enemies (sorted best first) by weighted chance on their values.</summary>
        private int PickTop(AiContext ai)
        {
            int n = System.Math.Min(ChoiceTop, enemies.Count);
            float sum = 0f;
            for (int i = 0; i < n; i++) sum += math.max(0f, enemies[i].Value);
            if (sum <= 0f) return ai.Dice.Index(n);
            float r = ai.Dice.Next() * sum;
            for (int i = 0; i < n; i++)
            {
                r -= math.max(0f, enemies[i].Value);
                if (r < 0f) return i;
            }
            return n - 1;
        }

        // ---- the opening (§4.3) ----

        /// <summary>True while the opening's Army (at home, of no owner) still runs: it stays proposed until it ends.</summary>
        private static bool OpeningArmyRunning(CommanderManager c, AiState state)
        {
            int home = state.RegionAt(state.Home);
            IReadOnlyList<Objective> all = c.All;
            for (int i = 0; i < all.Count; i++)
            {
                Objective o = all[i];
                if (o.Running && o.Kind == ObjectiveKind.Army && o.Owner == 0 && o.Region == home && o.Region >= 0) return true;
            }
            return false;
        }

        /// <summary>
        /// The opening's Army (§4.3): the style's first producer's units (<see cref="Objective.Producer"/>), <c>AttackArmySize</c>
        /// of them, by its <c>FirstAttackSeconds</c>; its methods (Expand production first, by the style's method leaning) build
        /// the producer. Its strength is the largest whose makeup comes to <c>AttackArmySize</c> units of the producer's
        /// (<see cref="ArmyMakeup.StrengthFor"/>; stall 1: the first unit the producer lists, a Barracks' Scout, made a Rusher's
        /// 8 into 6, and review M1: 8 × the mix's mean worth made it 10, each type's count rounding up).
        /// </summary>
        private void ProposeOpeningArmy(AiContext ai, CommanderManager c, AiState state, float value)
        {
            if (value <= 0f) return;
            int home = state.RegionAt(state.Home);
            if (home < 0) return;
            BuildingType first = ai.Style.FirstProducer;
            if (first != openingProducer)
            {
                openingProducer = first;
                openingDetail = $"opening: {first} first";
            }
            float strength = ArmyMakeup.StrengthFor(ai, 0, math.max(1, ai.Style.AttackArmySize), first);
            if (!(strength > 0f)) return;
            double by = (double.IsNaN(state.PlayingSince) ? ai.Now : state.PlayingSince) + ai.Style.FirstAttackSeconds;
            c.Propose(ObjectiveKind.Army, AmbitionKind.Eliminate, value, (int2)math.floor(state.Home), home,
                      strength: strength, by: by, detail: openingDetail, producer: first);
        }
    }
}
