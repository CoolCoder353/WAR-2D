using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>v0.21 part 3 §10: when an enemy will next attack, by which lane into which base, how strong, how sure.</summary>
    public struct AttackForecast
    {
        public int Owner;
        /// <summary>AI clock time it expects the attack at.</summary>
        public double When;
        /// <summary>The base's region and lane (threat axis) it expects it by, where the lane leaves the base, and the base's owner (its own or an ally's).</summary>
        public int Region, Lane, ForOwner;
        public float2 Spot;
        /// <summary>Its estimated army then (fight-model value) and how sure it is (0..1, falling with time unseen).</summary>
        public float Strength, Confidence;
    }

    /// <summary>
    /// Attack forecasts (v0.21 part 3 §10), from what it has seen only. Per enemy it samples the army it sees (its value),
    /// works out its growth from those samples and from the producers it knows (each producer's units' value over their build
    /// time), and remembers each attack it saw on its bases (when, how strong). The next attack is due when the enemy's
    /// estimated army reaches the size of its last attack (before any, the size that would beat its own army by its attack
    /// advantage), plus the walk; by the lane its threat axes rank highest. A forecast within <c>ForecastSeconds</c> and
    /// sure enough (<c>ForecastConfidence</c>) is a Defend goal on that lane (its guard moves there, the lane's defences go up
    /// the timeline); an unsure one sends its scouts out again. One whose window passes quietly is logged and pushed back.
    /// </summary>
    public sealed class ForecastManager : IAiManager, IAiSections
    {
        private sealed class Track
        {
            public readonly List<(double t, float v)> Samples = new List<(double, float)>(32);
            public double LastSeen = double.NaN;
            public float LastValue;
            public float2 LastSeenAt;
            public readonly List<(double t, float v)> Attacks = new List<(double, float)>(8);
            /// <summary>Where its last attack on its bases was seen (NaN before any): the next one is expected the same way.</summary>
            public float2 LastAttackAt = new float2(float.NaN, float.NaN);
        }

        private readonly Dictionary<int, Track> tracks = new Dictionary<int, Track>();
        private readonly List<AttackForecast> forecasts = new List<AttackForecast>(4);
        private readonly Dictionary<int, double> windowEnds = new Dictionary<int, double>();
        private double lastThreat = double.NegativeInfinity, nextCheck;

        /// <summary>The forecasts as of its last check (dev reads, the overlay).</summary>
        public IReadOnlyList<AttackForecast> Forecasts => forecasts;
        /// <summary>Forecasts made, attacks that came on the forecast lane within the window (hits), and the summed lead time of hits (dev reads).</summary>
        public int Made { get; private set; }
        /// <summary>Attacks on its bases by an enemy it was tracking: hits over these is the share of attacks seen coming.</summary>
        public int Attacks { get; private set; }
        public int Hits { get; private set; }
        public int Passed { get; private set; }
        public double LeadSum { get; private set; }

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view.State != GameState.Playing || !state.HasHq) return;
            Sample(ai, view, state);
            if (!ai.Difficulty.Forecasts || ai.Now < nextCheck) { ProposeDefends(ai, state); return; }
            nextCheck = ai.Now + ai.Config.Commander.GoalSeconds;
            Forecast(ai, view, state);
            ProposeDefends(ai, state);
        }

        /// <summary>Samples each enemy's army it sees, and records an attack on its bases when a new one starts.</summary>
        private void Sample(AiContext ai, TeamView view, AiState state)
        {
            foreach (ArmySighting s in ai.Board.Armies.Values)
            {
                if (!view.IsEnemy(s.OwnerId) || ai.Now - s.Time > 1.0) continue;
                if (!tracks.TryGetValue(s.OwnerId, out Track tr)) tracks[s.OwnerId] = tr = new Track();
                float v = StrengthEstimate.Of(ai.Game, s);
                tr.LastSeen = s.Time;
                tr.LastValue = v;
                tr.LastSeenAt = s.Centre;
                if (tr.Samples.Count == 0 || s.Time - tr.Samples[tr.Samples.Count - 1].t >= 5.0) tr.Samples.Add((s.Time, v));
                while (tr.Samples.Count > 0 && ai.Now - tr.Samples[0].t > 300) tr.Samples.RemoveAt(0);
            }
            // A new attack on its bases (the last threat more than 30 s after the one before): who and how strong.
            double threat = ai.Board.LastBaseThreat;
            if (threat > lastThreat + 30.0)
            {
                ArmySighting near = default;
                float best = float.MaxValue;
                bool found = false;
                foreach (ArmySighting s in ai.Board.Armies.Values)
                {
                    if (!view.IsEnemy(s.OwnerId)) continue;
                    float d = math.distancesq(s.Centre, state.Home);
                    if (d < best) { best = d; near = s; found = true; }
                }
                if (found)
                {
                    if (!tracks.TryGetValue(near.OwnerId, out Track tr)) tracks[near.OwnerId] = tr = new Track();
                    tr.Attacks.Add((threat, StrengthEstimate.Of(ai.Game, near)));
                    tr.LastAttackAt = near.Centre;
                    Attacks++;
                    // A hit: this enemy's forecast was due within its window, by the lane it came by.
                    foreach (AttackForecast f in forecasts)
                    {
                        if (f.Owner != near.OwnerId || f.ForOwner != ai.Owner) continue;
                        if (math.abs(threat - f.When) > ai.Difficulty.ForecastSeconds) continue;
                        if (math.distance(near.Centre, f.Spot) > ai.Config.Play.BaseRadius * 2f) continue;
                        Hits++;
                        LeadSum += math.max(0.0, threat - madeAt.GetValueOrDefault(f.Owner, threat));
                        AttackForecast hit = f;
                        ai.Log.Add(ai.Now, AiLogKind.Forecast, "Forecast", f.Owner, (int2)math.floor(f.Spot), () => $"forecast hit: {hit.Owner} came by lane {hit.Lane}");
                        break;
                    }
                }
            }
            lastThreat = math.max(lastThreat, threat);
        }

        private readonly Dictionary<int, double> madeAt = new Dictionary<int, double>();

        private void Forecast(AiContext ai, TeamView view, AiState state)
        {
            AiCommanderConfig cfg = ai.Config.Commander;
            forecasts.Clear();
            Force own = AiForces.Own(ai);
            float memory = ai.Config.Brain.ArmyMemorySeconds * ai.Difficulty.ArmyMemoryScale;
            foreach (EnemyModel model in ai.Board.Models.Values)
            {
                if (!view.IsEnemy(model.Owner)) continue;
                tracks.TryGetValue(model.Owner, out Track tr);
                if (tr == null || double.IsNaN(tr.LastSeen)) continue;
                float rate = math.max(Growth(tr), ProductionRate(ai, model) * 0.5f);
                double unseen = ai.Now - tr.LastSeen;
                float now = tr.LastValue + rate * (float)unseen;
                float threshold = tr.Attacks.Count > 0 ? tr.Attacks[tr.Attacks.Count - 1].v : own.Value * ai.Difficulty.AttackAdvantage;
                threshold = math.max(threshold, 1f);
                float ready = now >= threshold ? 0f : rate > 1e-3f ? (threshold - now) / rate : float.PositiveInfinity;
                float walk = 0f;
                foreach (EnemyBase b in ai.Board.EnemyBases.Values)
                    if (b.OwnerId == model.Owner) { walk = math.distance((float2)b.Anchor, state.Home) / 5f; break; }
                double when = ai.Now + ready + walk;
                if (float.IsInfinity(ready) || when - ai.Now > ai.Difficulty.ForecastSeconds) continue;
                // By its top threat axis; with none yet, straight from its base (or its army) towards home.
                int region = state.RegionAt(state.Home), lane = -1;
                float2 spot = state.Home;
                // 2026-11-23: where this enemy last came from first (an enemy tends to come the same way; the top axis
                // forecast 1 attack in 15), then the top threat axis.
                if (!math.any(math.isnan(tr.LastAttackAt))) { spot = tr.LastAttackAt; region = state.RegionAt(spot); }
                else if (ai.Board.Axes.TryTop(out ThreatAxes.Axis axis)) { region = axis.Region; lane = axis.Lane; spot = axis.Spot; }
                else
                {
                    float2 from = tr.LastSeenAt;
                    foreach (EnemyBase b in ai.Board.EnemyBases.Values) if (b.OwnerId == model.Owner) { from = (float2)b.Anchor; break; }
                    float2 d = from - state.Home;
                    if (math.lengthsq(d) > 1f) spot = state.Home + math.normalize(d) * ai.Config.Play.BaseRadius;
                }
                float strength = math.max(now, threshold);
                var f = new AttackForecast
                {
                    Owner = model.Owner, When = when, Region = region, Lane = lane, Spot = spot, ForOwner = ai.Owner,
                    // v0.21.3 §7: how strong it believes the attack (a Misjudge bends it, floored; it never makes a forecast on its own).
                    Strength = strength * ai.Beliefs.TheirFactor(model.Owner, strength), Confidence = math.exp(-(float)unseen / math.max(1f, memory)),
                };
                forecasts.Add(f);
                if (!madeAt.ContainsKey(model.Owner) || ai.Now - madeAt[model.Owner] > ai.Difficulty.ForecastSeconds)
                {
                    madeAt[model.Owner] = ai.Now;
                    Made++;
                    AttackForecast shown = f;
                    ai.Log.Add(ai.Now, AiLogKind.Forecast, "Forecast", f.Owner, (int2)math.floor(f.Spot),
                        () => $"{shown.Owner} expected in {shown.When - ai.Now:0} s by lane {shown.Lane}, {shown.Strength:0} strong, {shown.Confidence:0.00} sure");
                }
                if (f.Confidence < cfg.ForecastConfidence) state.RescoutWanted = true;
            }
            // Forecasts whose window passed with no attack: logged, the next estimate goes on.
            foreach (KeyValuePair<int, double> w in new List<KeyValuePair<int, double>>(windowEnds))
                if (ai.Now > w.Value && ai.Board.LastBaseThreat < w.Value - ai.Difficulty.ForecastSeconds)
                {
                    windowEnds.Remove(w.Key);
                    Passed++;
                    ai.Log.Add(ai.Now, AiLogKind.Forecast, "Forecast", w.Key, (int2)math.floor(state.Home), () => $"forecast for {w.Key} passed quietly");
                }
            foreach (AttackForecast f in forecasts) windowEnds[f.Owner] = f.When + ai.Config.Commander.PincerSlack * 3f;
        }

        /// <summary>A sure forecast within reach is a Defend goal on its lane (proposed every think while it stands).</summary>
        private void ProposeDefends(AiContext ai, AiState state)
        {
            if (!Trusted(ai)) return;
            foreach (AttackForecast f in forecasts)
            {
                if (f.Confidence < ai.Config.Commander.ForecastConfidence || f.ForOwner != ai.Owner) continue;
                if (f.When < ai.Now - ai.Config.Commander.PincerSlack * 3f) continue;
                ai.Goals.Propose(GoalKind.Defend, (int2)math.floor(f.Spot), 2.2f, 0f, f.Region, f.Lane, owner: f.Owner,
                    detail: $"forecast: {f.Owner} in {f.When - ai.Now:0} s, {f.Strength:0} strong");
                state.ForecastLane = f.Lane;
                state.ForecastSpot = f.Spot;
                state.ForecastUntil = f.When + ai.Config.Commander.PincerSlack * 3f;
                state.ForecastStrength = f.Strength;
            }
        }

        /// <summary>
        /// 2026-11-23: its forecasts act only once they have earned it: at least 3 attacks seen and <c>ForecastTrust</c> of
        /// them forecast. Untrusted, a forecast is still made and scored (the readouts), but moves nothing.
        /// </summary>
        public bool Trusted(AiContext ai) => Attacks >= 3 && Hits >= ai.Config.Commander.ForecastTrust * Attacks;

        /// <summary>Its army's growth per second from the samples (least squares over the last five minutes), at least 0.</summary>
        private static float Growth(Track tr)
        {
            int n = tr.Samples.Count;
            if (n < 2) return 0f;
            double mt = 0, mv = 0;
            foreach (var (t, v) in tr.Samples) { mt += t; mv += v; }
            mt /= n; mv /= n;
            double num = 0, den = 0;
            foreach (var (t, v) in tr.Samples) { num += (t - mt) * (v - mv); den += (t - mt) * (t - mt); }
            return den > 1e-6 ? (float)math.max(0.0, num / den) : 0f;
        }

        /// <summary>What its known producers make per second, by value (each producer's units' value over their build time, averaged).</summary>
        private static float ProductionRate(AiContext ai, EnemyModel model)
        {
            float rate = 0f;
            foreach (BuildingType p in new[] { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop })
            {
                int n = model.Buildings[(int)p];
                if (n <= 0) continue;
                float sum = 0f;
                int k = 0;
                foreach (UnitType t in SpawnerRules.Produces(p))
                {
                    if (!ai.Game.Units.TryGetValue(t, out UnitConfig c) || c.BuildSeconds <= 0f) continue;
                    sum += StrengthEstimate.Value(ai.Game, t) / c.BuildSeconds;
                    k++;
                }
                if (k > 0) rate += n * sum / k;
            }
            return rate;
        }

        /// <summary>v0.21 part 3 §14: the panel's Forecasts section.</summary>
        public string Describe(AiContext ai, List<string> into)
        {
            if (!ai.Difficulty.Forecasts) into.Add("off (its foresight is below ForecastFrom)");
            foreach (AttackForecast f in forecasts)
                into.Add($"{f.Owner} in {f.When - ai.Now:0} s by lane {f.Lane}, {f.Strength:0} strong, {f.Confidence:0.00} sure");
            into.Add($"made {Made}, hit {Hits}, passed {Passed}");
            return "Forecasts";
        }
    }
}
