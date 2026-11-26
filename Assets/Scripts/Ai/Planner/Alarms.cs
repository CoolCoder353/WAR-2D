using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Alarms and responses (v0.21 part 2 §8.3). An enemy it sees within <c>AlarmRadius</c> of one of its buildings, or an
    /// Under-attack alert, opens an alarm there once its difficulty's reaction delay has passed; an alarm closes after
    /// <c>AlarmQuietSeconds</c> with no enemy seen near it. Alarms within its home base are the army's (it defends its base
    /// as before). Every other alarm gets a response each think, nearest its home first and several at once: the nearest
    /// free fighting units (not attacking, raiding, scouting or answering another alarm; posts included) until they beat
    /// what is there by <c>ResponseAdvantage</c>; an enemy over <c>MainResponseShare</c> of its army takes every free unit.
    /// Responders attack-move to the alarm and go back to the gathering point when it closes. Builders near an open alarm
    /// step back towards home (they repair once it closes). Readouts: seconds from an alarm to its response order and to
    /// the first responder within reach.
    /// v0.21.3 §6.4: an alarm that opens proposes a Defend for its base (Survive's value, Survive's key, so the two merge)
    /// and wakes the commander, so the Defend starts at once instead of at the next ambition round. The Late mistake
    /// (rolled once per alarm) holds the Defend back for <c>ReactionSeconds + Dice.Seconds(Late)</c> after it opened;
    /// the guard response below stays an immediate reflex (free fighting units: the home guard). The response readout is
    /// the time to the Defend's first running step, the arrival readout a force of the Defend (or a responder) at the base.
    /// </summary>
    public sealed class AlarmManager : IAiManager
    {
        /// <summary>One alarm: where, since when, the last enemy seen there, its responders.</summary>
        public sealed class Alarm
        {
            public int Id;
            public float2 At;
            public double Opened, LastSeen, RespondedAt = double.NaN, ArrivedAt = double.NaN, LastOrder = double.NegativeInfinity;
            /// <summary>When the commander is told (Opened, or later after a Late mistake), the Defend's first running step (NaN: not yet), and its objective's id (0 none).</summary>
            public double ActAt, DefendRunAt = double.NaN;
            public int DefendId;
            public bool Home, Late, Proposed;
            public readonly HashSet<int> Responders = new HashSet<int>();
        }

        private readonly List<Alarm> alarms = new List<Alarm>(4);
        private readonly List<AiAlert> alerts = new List<AiAlert>(8);
        private readonly List<(int Id, float Distance)> free = new List<(int, float)>(64);
        private readonly List<int> ids = new List<int>(32);
        private readonly HashSet<int> group = new HashSet<int>();
        private int nextId = 1;
        private double nextBuilderCheck;
        private double nextLook;

        /// <summary>Seconds between its looks for alarms (perf: Hard thinks four times a second).</summary>
        public const double LookSeconds = 1.0;

        /// <summary>Alarms open now (dev reads).</summary>
        public IReadOnlyList<Alarm> Open => alarms;

        /// <summary>Alarms opened so far, the summed seconds to a response order and to arrival, and how many of each (dev reads).</summary>
        public int Opened { get; private set; }
        public double ResponseSum { get; private set; }
        public int Responses { get; private set; }
        public double ArrivalSum { get; private set; }
        public int Arrivals { get; private set; }

        /// <summary>True when an alarm is open within <paramref name="radius"/> of a point (others read it, e.g. upkeep cancels).</summary>
        public static bool Near(AiContext ai, float2 at, float radius)
        {
            AlarmManager m = ai.Alarms;
            if (m == null) return false;
            foreach (Alarm a in m.alarms) if (math.distancesq(a.At, at) <= radius * radius) return true;
            return false;
        }

        /// <summary>
        /// For a threat by one of its buildings, alarms are the only path to a Defend: false until an open alarm covers
        /// <paramref name="at"/> (it opens within about a second and takes over) and while that alarm is acted on late (the
        /// Late mistake: its Defend waits for <c>ActAt</c>). Survive's own Defend for an attacked base asks, so the mistake
        /// isn't undone by it. True without an alarm manager (it has not thought yet).
        /// </summary>
        public static bool Acts(AiContext ai, float2 at)
        {
            AlarmManager m = ai.Alarms;
            if (m == null) return true;
            float merge = ai.Config.Defence.AlarmRadius * 1.5f;
            foreach (Alarm a in m.alarms) if (math.distancesq(a.At, at) <= merge * merge) return ai.Now >= a.ActAt;
            return false;
        }

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            ai.Alarms = this;
            if (view.State != GameState.Playing || !state.HasHq) { Clear(ai, state); return; }
            AiDefenceConfig cfg = ai.Config.Defence;
            // The Defends of the alarms open (every think: a proposal stands until the next ambition round's choose).
            ProposeDefends(ai, view, state);
            // Perf (the gate's AI part): it looks once a second, not every think; a new alarm is answered at once.
            if (ai.Now < nextLook) return;
            nextLook = ai.Now + LookSeconds;
            Observe(ai, view, state, cfg);
            ProposeDefends(ai, view, state);

            // Close quiet alarms; send their responders home.
            for (int k = alarms.Count - 1; k >= 0; k--)
            {
                Alarm a = alarms[k];
                if (ai.Now - a.LastSeen < cfg.AlarmQuietSeconds) continue;
                // Its Defend never ran: the guard's order is the response.
                if (double.IsNaN(a.DefendRunAt) && !double.IsNaN(a.RespondedAt)) { ResponseSum += a.RespondedAt - a.Opened; Responses++; }
                Release(ai, state, a, true);
                alarms.RemoveAt(k);
                ai.Log.Add(ai.Now, AiLogKind.Alarm, "Alarms", a.Id, (int2)math.floor(a.At), () => $"alarm {a.Id} closed");
            }

            // Responders that died or were taken leave; arrival is noted.
            foreach (Alarm a in alarms)
            {
                a.Responders.RemoveWhere(id => Index(view, id) < 0 || state.InAttack.Contains(id) || state.Raiders.Contains(id) || state.Scouts.Contains(id) || state.Tasked.Contains(id));
                if (double.IsNaN(a.ArrivedAt) && (ResponderArrived(view, a, cfg) || DefendForceArrived(ai, view, a, cfg)))
                {
                    a.ArrivedAt = ai.Now;
                    ArrivalSum += a.ArrivedAt - a.Opened;
                    Arrivals++;
                }
            }
            state.Responding.Clear();
            foreach (Alarm a in alarms) foreach (int id in a.Responders) state.Responding.Add(id);

            // Respond, nearest its home first (the home base's own alarms are the army's).
            alarms.Sort((x, y) => math.distancesq(x.At, state.Home).CompareTo(math.distancesq(y.At, state.Home)));
            foreach (Alarm a in alarms)
            {
                if (a.Home) continue;
                if (!double.IsNaN(a.RespondedAt) && ai.Now - a.LastOrder < ai.Config.Play.OrderSeconds) continue;
                a.LastOrder = ai.Now;
                Respond(ai, view, state, cfg, a);
            }

            if (ai.Now >= nextBuilderCheck) { nextBuilderCheck = ai.Now + ai.Config.Play.AssignSeconds; StepBuildersBack(ai, view, state, cfg); }
        }

        private void Observe(AiContext ai, TeamView view, AiState state, AiDefenceConfig cfg)
        {
            Blackboard board = ai.Board;
            float r2 = cfg.AlarmRadius * cfg.AlarmRadius;
            // Enemies it sees by its buildings, once actionable.
            foreach (Threat t in board.Threats.Values)
            {
                if (!board.IsActionable(t) || ai.Now - t.LastSeen > ai.Config.Play.OrderSeconds + board.ReactionSeconds) continue;
                // A threat is enemies seen by one of its buildings (Blackboard: BuildingId), so it is by an own building already.
                Raise(ai, state, t.Position, t.LastSeen, cfg);
            }
            alerts.Clear();
            board.Alerts.Ready(board.Now, alerts);
            foreach (AiAlert a in alerts)
            {
                if (a.Kind != AlertKind.UnderAttack || board.Now - a.Time > board.ReactionSeconds + ai.Config.Play.OrderSeconds) continue;
                Raise(ai, state, (float2)a.Tile + 0.5f, a.Time, cfg);
            }
            // An open alarm stays open while enemies are seen near it.
            foreach (Alarm al in alarms)
                foreach (AiUnit u in view.OtherUnits)
                    if (view.IsEnemy(u.OwnerId) && math.distancesq(u.Position, al.At) <= r2) { al.LastSeen = ai.Now; break; }
        }

        private void Raise(AiContext ai, AiState state, float2 at, double seen, AiDefenceConfig cfg)
        {
            float merge = cfg.AlarmRadius * 1.5f;
            foreach (Alarm a in alarms)
                if (math.distancesq(a.At, at) <= merge * merge) { a.LastSeen = math.max(a.LastSeen, math.max(seen, ai.Now - 0.01)); return; }
            var alarm = new Alarm
            {
                Id = nextId++, At = at, Opened = ai.Now, LastSeen = ai.Now,
                Home = math.distancesq(at, state.Home) <= ai.Config.Play.BaseRadius * ai.Config.Play.BaseRadius * 1.5f,
            };
            // Late (v0.21.3 §3.2): rolled once for this alarm; on a hit the commander hears of it after the reaction time and the lasting delay.
            alarm.ActAt = alarm.Opened;
            if (ai.Mistake(AiMistake.Late, "an alarm acted on late", windowed: false)) { alarm.Late = true; alarm.ActAt += ai.Board.ReactionSeconds + ai.Dice.Seconds(AiMistake.Late); }
            alarms.Add(alarm);
            Opened++;
            ai.Log.Add(ai.Now, AiLogKind.Alarm, "Alarms", alarm.Id, (int2)math.floor(at), () => $"alarm {alarm.Id} opened{(alarm.Home ? " at home (the army's)" : "")}");
        }

        private void Respond(AiContext ai, TeamView view, AiState state, AiDefenceConfig cfg, Alarm a)
        {
            Force theirs = AiForces.EnemyNear(ai, a.At, cfg.AlarmRadius + 4f);
            if (theirs.Empty) return;
            group.Clear();
            foreach (int id in a.Responders) group.Add(id);
            Force ours = AiForces.Own(ai, group);
            Force army = AiForces.Own(ai);
            bool big = !army.Empty && theirs.Value > cfg.MainResponseShare * army.Value;
            if (!big && !ours.Empty && AiForces.Advantage(ai, ours, theirs) >= cfg.ResponseAdvantage) { Reorder(ai, view, state, a); return; }

            // More responders: free fighting units nearest the alarm.
            free.Clear();
            foreach (int i in state.Combat)
            {
                AiUnit u = view.OwnUnits[i];
                if (u.Type == UnitType.Bomber || state.InAttack.Contains(u.Id) || state.Raiders.Contains(u.Id) || state.Scouts.Contains(u.Id) || state.Responding.Contains(u.Id) || state.Tasked.Contains(u.Id)) continue;
                free.Add((u.Id, math.distancesq(u.Position, a.At)));
            }
            free.Sort((x, y) => x.Distance.CompareTo(y.Distance));
            bool added = false;
            foreach (var f in free)
            {
                if (!big && !ours.Empty && AiForces.Advantage(ai, ours, theirs) >= cfg.ResponseAdvantage) break;
                a.Responders.Add(f.Id);
                state.Responding.Add(f.Id);
                state.Posted.Remove(f.Id);
                group.Clear();
                foreach (int id in a.Responders) group.Add(id);
                ours = AiForces.Own(ai, group);
                added = true;
            }
            if (!added && a.Responders.Count == 0) return;
            if (double.IsNaN(a.RespondedAt))
            {
                a.RespondedAt = ai.Now;
                ai.Log.Add(ai.Now, AiLogKind.Alarm, "Alarms", a.Id, (int2)math.floor(a.At), () => $"alarm {a.Id}: {a.Responders.Count} sent{(big ? " (the army: a big force)" : "")}");
            }
            Reorder(ai, view, state, a);
        }

        private void ProposeDefends(AiContext ai, TeamView view, AiState state)
        {
            if (alarms.Count == 0) return;
            CommanderManager commander = ai.Commander;
            float value = ai.Config.Commander.Ambitions.Survive.DefendValue;
            if (!(value > 0f) || !float.IsFinite(value)) return;
            foreach (Alarm a in alarms)
            {
                if (ai.Now < a.ActAt) continue;
                int region = state.RegionAt(a.At);
                int2 at = (int2)math.floor(a.At);
                commander.Propose(ObjectiveKind.Defend, AmbitionKind.Survive, value, at, region, detail: $"alarm {a.Id}{LaneText(ai, a)}");
                if (!a.Proposed)
                {
                    a.Proposed = true;
                    commander.Wake();
                    ai.Log.Add(ai.Now, AiLogKind.Alarm, "Alarms", a.Id, at, () => $"alarm {a.Id}: Defend proposed{(a.Late ? " (late)" : "")}");
                }
                Objective d = commander.Find(ObjectiveKind.Defend, region);
                if (d == null) continue;
                // Tagged by the alarm: a Defend that was already running (a forecast's, an ally's) isn't this alarm's response.
                if (d.Started < a.Opened - 1e-6) continue;
                a.DefendId = d.Id;
                if (double.IsNaN(a.DefendRunAt) && d.Plan != null)
                    foreach (Step s in d.Plan.Steps)
                        if (s.State == StepState.Running || s.Done)
                        {
                            a.DefendRunAt = ai.Now;
                            ResponseSum += ai.Now - a.Opened;
                            Responses++;
                            break;
                        }
            }
        }

        /// <summary>", lane N" for the threat axis nearest an alarm (the lane its enemies come in by), or empty.</summary>
        private static string LaneText(AiContext ai, Alarm a)
        {
            List<ThreatAxes.Axis> axes = ai.Board.Axes.Axes;
            int best = -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < axes.Count; i++)
            {
                float d = math.distancesq(axes[i].Spot, a.At);
                if (d < bestD) { bestD = d; best = i; }
            }
            return best < 0 ? "" : $", lane {axes[best].Lane}";
        }

        private static bool ResponderArrived(TeamView view, Alarm a, AiDefenceConfig cfg)
        {
            foreach (int id in a.Responders)
                if (math.distancesq(view.OwnUnits[Index(view, id)].Position, a.At) <= cfg.AlarmRadius * cfg.AlarmRadius) return true;
            return false;
        }

        /// <summary>True when a unit of the force the alarm's Defend formed is within the alarm radius of it.</summary>
        private static bool DefendForceArrived(AiContext ai, TeamView view, Alarm a, AiDefenceConfig cfg)
        {
            if (a.DefendId == 0) return false;
            ForceCommander forces = ai.Brain?.Manager<ForceCommander>();
            if (forces == null) return false;
            foreach (ForceGroup f in forces.Groups)
            {
                if (f.Objective != a.DefendId) continue;
                foreach (int id in f.Units)
                {
                    int i = Index(view, id);
                    if (i >= 0 && math.distancesq(view.OwnUnits[i].Position, a.At) <= cfg.AlarmRadius * cfg.AlarmRadius) return true;
                }
            }
            return false;
        }

        /// <summary>Attack-moves its responders that aren't already heading there.</summary>
        private void Reorder(AiContext ai, TeamView view, AiState state, Alarm a)
        {
            ids.Clear();
            int2 goal = state.GroundNear(a.At, 4);
            foreach (int id in a.Responders)
            {
                AiUnit u = view.OwnUnits[Index(view, id)];
                if (u.HasOrder && math.distancesq(u.OrderGoal, (float2)goal + 0.5f) < 16f) continue;
                ids.Add(id);
            }
            if (ids.Count > 0) ai.Propose(AiPriority.High + 2f, AiAction.OrderUnits(ids, OrderKind.AttackMove, goal), AiKeys.Of(AiKeys.Defend, 500 + a.Id % 1000));
        }

        private void Release(AiContext ai, AiState state, Alarm a, bool sendHome)
        {
            if (!sendHome || !state.HasGatherPoint || a.Responders.Count == 0) { a.Responders.Clear(); return; }
            ids.Clear();
            foreach (int id in a.Responders) if (Index(ai.View, id) >= 0) ids.Add(id);
            a.Responders.Clear();
            if (ids.Count > 0) ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.Move, state.GatherPoint), AiKeys.Of(AiKeys.Defend, 500 + a.Id % 1000));
        }

        private void Clear(AiContext ai, AiState state)
        {
            alarms.Clear();
            state.Responding.Clear();
        }

        /// <summary>Builders near an open alarm with enemies close step back towards home.</summary>
        private void StepBuildersBack(AiContext ai, TeamView view, AiState state, AiDefenceConfig cfg)
        {
            if (alarms.Count == 0) return;
            ids.Clear();
            float r2 = cfg.AlarmRadius * cfg.AlarmRadius;
            foreach (int i in state.Builders)
            {
                AiUnit u = view.OwnUnits[i];
                foreach (Alarm a in alarms)
                {
                    if (a.Home || math.distancesq(u.Position, a.At) > r2) continue;
                    if (AiForces.EnemyNear(ai, u.Position, 8f).Empty) continue;
                    ids.Add(u.Id);
                    break;
                }
            }
            if (ids.Count == 0) return;
            int2 to = state.GroundNear(state.Home, 6);
            ai.Propose(AiPriority.High, AiAction.OrderUnits(ids, OrderKind.Move, to), AiKeys.Of(AiKeys.Defend, 499));
            ai.Log.Add(ai.Now, AiLogKind.Alarm, "Alarms", 0, to, () => $"{ids.Count} Builder(s) step back from an alarm");
        }

        private static int Index(TeamView view, int id)
        {
            for (int i = 0; i < view.OwnUnits.Count; i++) if (view.OwnUnits[i].Id == id) return i;
            return -1;
        }
    }
}
