using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Scouting (v0.21.3 §6.4): the executor of the commander's Scout steps, and the opening sweep reflex. A Scout step sends
    /// one of its own Scouts (an idle one, the nearest, in no force or attack; with none it asks Production for one) to the step's area, and is Done
    /// once the area is seen (a sighting of it newer than the step's first run, or its fog cell in sight now; for a Know of a
    /// guessed start site, its whole clearing: stall fix 3); Failed when the
    /// Scout can't get there in <c>ScoutStopSeconds</c> on top of the walk. The commander's Know objectives pick what to look
    /// at, nothing here does. The reflex: for the first <c>OpeningScoutSeconds</c> of Playing its Scouts (or, after
    /// <c>ScoutAfterSeconds</c>, its fastest fighter) share one sweep over the start sites whose whole clearing it hasn't seen, nearest next,
    /// to find the first enemy bases. Its Radar is the Builder manager's.
    /// </summary>
    public sealed class ScoutingManager : IAiManager, IStepExecutor
    {
        private readonly List<int2> route = new List<int2>(32);
        private readonly List<int> ids = new List<int>(1);
        private int next;
        private bool firstRunDone, routeBuilt;

        /// <summary>One sweep scout: its unit, the route stop it runs to (-1: none yet), and when and where it was last ordered.</summary>
        private struct ScoutRun
        {
            public int Id, Stop;
            public double OrderedAt, StopSince;
            public int2 Ordered;
        }

        private readonly List<ScoutRun> scouts = new List<ScoutRun>(4);
        private readonly HashSet<int> alive = new HashSet<int>();

        /// <summary>One Scout step's account: the Scout it sent, since when the step runs, and its last order.</summary>
        private sealed class StepRun
        {
            public int Scout;
            public double Started, OrderedAt = double.NegativeInfinity;
            public int2 Ordered = new int2(-1, -1);
        }

        private readonly Dictionary<int, StepRun> runs = new Dictionary<int, StepRun>(4);
        private readonly HashSet<int> taken = new HashSet<int>();

        /// <summary>The sweep's route (tests read it).</summary>
        public IReadOnlyList<int2> Route => route;

        /// <summary>Its sweep's progress (dev reads): the next stop of the stops, and how many scouts run it; then the Scout steps it runs.</summary>
        public string Stops => $"{next}/{route.Count} x{scouts.Count}{(firstRunDone ? " done" : "")} steps {runs.Count}";

        /// <summary>Scout steps that failed: their Scout couldn't get there in time (dev reads).</summary>
        public int ScoutStepsFailed { get; private set; }

        /// <summary>v0.21.3 §6.4: it carries out Scout steps.</summary>
        public bool Handles(StepKind kind) => kind == StepKind.Scout;

        /// <summary>
        /// Carries a Scout step one think further: Done once its area is seen (a sighting newer than the step's first run, or
        /// its fog cell visible now); else keeps one Scout (an idle one of its own, the nearest; Production is asked for one
        /// when it has none) ordered to the area. Failed after <c>ScoutStopSeconds</c> past the walk there.
        /// </summary>
        public StepState Run(AiContext ai, Objective o, Step s)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (view == null || state == null || view.State != GameState.Playing || !state.HasHq) return StepState.Running;
            if (s.Handle == 0) s.Handle = AiKeys.Of(AiKeys.Scout, o.Id, 0x100000 | ((o.Plan != null ? o.Plan.Steps.IndexOf(s) : 0) & 0xFFFFF));
            if (!runs.TryGetValue(s.Handle, out StepRun r))
            {
                r = new StepRun { Started = ai.Now };
                runs[s.Handle] = r;
                if (double.IsNaN(s.Start)) s.Start = ai.Now;
            }
            float2 at = (float2)s.At + 0.5f;
            if (Sighted(ai, o, s))
            {
                runs.Remove(s.Handle);
                s.Finish = ai.Now;
                return StepState.Done;
            }
            UnitConfig config = state.UnitOf(UnitType.Scout);
            float speed = config != null && config.MoveSpeed > 0f ? config.MoveSpeed : 4f;
            float budget = ai.Config.Play.ScoutStopSeconds + math.distance(state.Home, at) / speed;
            int index = r.Scout != 0 ? IndexOf(view, r.Scout) : -1;
            if (index < 0)
            {
                // No Scout has come (none to be had, or it keeps dying): the same budget from home.
                if (ai.Now - r.Started > budget) return Fail(ai, s, r);
                r.Scout = 0;
                index = PickScout(ai, at, s.Handle);
                if (index < 0)
                {
                    // None idle: Production makes one (once a Barracks stands, and while none is queued).
                    if (state.CompleteCount[(int)BuildingType.Barracks] > 0 && state.QueuedCount[(int)UnitType.Scout] == 0)
                        state.RequestUnit(UnitType.Scout, AiPriority.Normal + 1f);
                    return StepState.Running;
                }
                r.Scout = view.OwnUnits[index].Id;
                r.OrderedAt = double.NegativeInfinity;
            }
            AiUnit u = view.OwnUnits[index];
            state.Scouts.Add(u.Id);
            if (ai.Now - r.Started > math.distance(u.Position, at) / speed + budget) return Fail(ai, s, r);
            bool same = r.Ordered.Equals(s.At);
            if (!(same && (u.HasOrder || ai.Now - r.OrderedAt < ai.Config.Play.AssignSeconds)))
            {
                ids.Clear();
                ids.Add(u.Id);
                ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.Move, s.At), AiKeys.Of(AiKeys.Scout, u.Id));
                r.Ordered = s.At;
                r.OrderedAt = ai.Now;
            }
            return StepState.Running;
        }

        /// <summary>
        /// Whether a Scout step's area is seen: for a Know of a start site the base guess picked (<see cref="KnowMethod.GuessedSite"/>), its whole clearing in sight
        /// since the objective started (stall fix 3, F2: an HQ may stand 12 tiles beyond the centre); else a sighting around
        /// the tile since then, or its fog cell in sight now.
        /// </summary>
        internal static bool Sighted(AiContext ai, Objective o, Step s)
        {
            if (KnowMethod.GuessedSite(o)) return ai.Board.ClearSeenAt(s.At) > o.Started || Blackboard.ClearingSeen(ai.View, s.At);
            return ai.Board.LastSeenAt(s.At) > o.Started || ai.View.FogAt((float2)s.At + 0.5f) == 2;
        }

        private StepState Fail(AiContext ai, Step s, StepRun r)
        {
            runs.Remove(s.Handle);
            ScoutStepsFailed++;
            int handle = s.Handle;
            int2 at = s.At;
            ai.Log.Add(ai.Now, AiLogKind.Order, "Scouting", handle, at, () => $"scout {at.x},{at.y}: not reached in time, step failed");
            return StepState.Failed;
        }

        /// <summary>Lets go of a step: its Scout is free again (it stands where it is).</summary>
        public void Release(AiContext ai, Objective o, Step s)
        {
            if (s.Handle != 0) runs.Remove(s.Handle);
        }

        /// <summary>The nearest own Scout, not another step's and not on the opening sweep; -1: none.</summary>
        private int PickScout(AiContext ai, float2 at, int handle)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            ForceCommander forces = ai.Brain?.Manager<ForceCommander>();
            taken.Clear();
            foreach (KeyValuePair<int, StepRun> e in runs) if (e.Key != handle && e.Value.Scout != 0) taken.Add(e.Value.Scout);
            foreach (ScoutRun sweep in scouts) taken.Add(sweep.Id);
            int best = -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < view.OwnUnits.Count; i++)
            {
                AiUnit u = view.OwnUnits[i];
                // Stall 2 (G7): not a Scout in a force or an attack (its force's orders would keep it from the step's area);
                // review M9: a force that took it this think is asked too (Tasked is refilled once a think).
                if (u.Type != UnitType.Scout || taken.Contains(u.Id) || state.Responding.Contains(u.Id) || state.Tasked.Contains(u.Id) || state.InAttack.Contains(u.Id)) continue;
                if (forces?.Of(u.Id) != null) continue;
                float d = math.distancesq(u.Position, at);
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        /// <summary>
        /// Stall 2 (G7): where the Scout a new Scout step would take stands (the nearest to <paramref name="at"/> that no run,
        /// sweep, alarm, force or attack has), or false when it has none (the step asks Production for one).
        /// </summary>
        public bool FreeScout(AiContext ai, float2 at, out float2 from)
        {
            from = default;
            if (ai.View == null || ai.State == null) return false;
            int index = PickScout(ai, at, 0);
            if (index < 0) return false;
            from = ai.View.OwnUnits[index].Position;
            return true;
        }

        public void Think(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            state.Scouts.Clear();
            if (view.State != GameState.Playing || !state.HasHq) return;
            foreach (StepRun r in runs.Values) if (r.Scout != 0) state.Scouts.Add(r.Scout);
            AiPlayConfig play = ai.Config.Play;
            // The opening sweep only: later scouting is the commander's Scout steps.
            if (firstRunDone || state.PlayingSeconds >= ai.Config.Commander.OpeningScoutSeconds) { scouts.Clear(); return; }

            if (!routeBuilt || (next >= route.Count && !AnyRunning()))
            {
                if (routeBuilt) { firstRunDone = true; routeBuilt = false; route.Clear(); ClearStops(); return; }
                BuildRoute(ai, view, state);
                if (route.Count == 0) { firstRunDone = true; return; }
            }

            FindScouts(ai, view, state);
            for (int k = 0; k < scouts.Count; k++)
            {
                ScoutRun run = scouts[k];
                int index = IndexOf(view, run.Id);
                if (index < 0) continue;
                AiUnit u = view.OwnUnits[index];
                state.Scouts.Add(u.Id);
                // Its stop seen (its whole clearing in sight, stall fix 3, F2): the next stop nobody has taken that isn't seen.
                // A stop it can't get to (walled off, or it keeps getting turned back) is given up after StopSeconds.
                if (run.Stop < 0 || Seen(ai, run.Stop) || ai.Now - run.StopSince > play.ScoutStopSeconds)
                {
                    while (next < route.Count && Seen(ai, next)) next++;
                    run.Stop = next < route.Count ? next++ : -1;
                    run.StopSince = ai.Now;
                }
                if (run.Stop >= 0)
                {
                    int2 target = route[run.Stop];
                    bool same = run.Ordered.Equals(target);
                    if (!(same && (u.HasOrder || ai.Now - run.OrderedAt < play.AssignSeconds)))
                    {
                        ids.Clear();
                        ids.Add(u.Id);
                        ai.Propose(AiPriority.Normal, AiAction.OrderUnits(ids, OrderKind.Move, target), AiKeys.Of(AiKeys.Scout, u.Id));
                        run.Ordered = target;
                        run.OrderedAt = ai.Now;
                    }
                }
                scouts[k] = run;
            }
        }

        /// <summary>Stall fix 3 (F2): a stop is seen once its whole start clearing has been in sight (<see cref="Blackboard.ClearingSeen"/>).</summary>
        private bool Seen(AiContext ai, int stop) => ai.Board.SiteSeenAt(route[stop]) > double.NegativeInfinity;

        private bool AnyRunning()
        {
            foreach (ScoutRun r in scouts) if (r.Stop >= 0) return true;
            return false;
        }

        private void ClearStops()
        {
            for (int k = 0; k < scouts.Count; k++) { ScoutRun r = scouts[k]; r.Stop = -1; scouts[k] = r; }
        }

        private static int IndexOf(TeamView view, int id)
        {
            for (int i = 0; i < view.OwnUnits.Count; i++) if (view.OwnUnits[i].Id == id) return i;
            return -1;
        }

        /// <summary>The opening sweep: the start sites it hasn't explored, nearest next from home.</summary>
        private void BuildRoute(AiContext ai, TeamView view, AiState state)
        {
            route.Clear();
            next = 0;
            routeBuilt = true;
            float own = view.HqClearRadius * 2f;
            foreach (int2 site in view.HqSites)
            {
                if (math.distance(site, state.Home) < own || TeammatePick(view, site)) continue;
                // Stall fix 3 (F2): a site is explored when its whole clearing has been in sight, not its centre's cell (seen
                // from 21 tiles away, with an HQ that may stand 12 tiles beyond it).
                if (!(ai.Board.SiteSeenAt(site) > double.NegativeInfinity)) Add(site, view.HqClearRadius);
            }
            float2 from = state.Home;
            SortNearestNext(0, route.Count, ref from);
        }

        /// <summary>Orders <see cref="route"/>[start, end) nearest next, starting from <paramref name="from"/>.</summary>
        private void SortNearestNext(int start, int end, ref float2 from)
        {
            for (int i = start; i < end; i++)
            {
                int best = i;
                float bestD = float.MaxValue;
                for (int k = i; k < end; k++)
                {
                    float d = math.distancesq((float2)route[k], from);
                    if (d < bestD) { bestD = d; best = k; }
                }
                (route[i], route[best]) = (route[best], route[i]);
                from = route[i];
            }
        }

        /// <summary>Adds a stop unless one is already within a start clearing of it.</summary>
        private void Add(int2 t, float apart)
        {
            foreach (int2 r in route) if (math.distancesq((float2)r, (float2)t) < apart * apart) return;
            route.Add(t);
        }

        private static bool TeammatePick(TeamView view, int2 site)
        {
            foreach (AiStartOption o in view.StartOptions)
                if (o.OwnerId != view.Owner && o.Picked && o.Centre.Equals(site)) return true;
            return false;
        }

        /// <summary>
        /// Keeps its difficulty's scouts (<c>Scouts</c>): the ones it had while they live, then its Scouts, else (after
        /// <c>ScoutAfterSeconds</c>, when it has none) its fastest fighter; asks for a Scout when it has too few.
        /// </summary>
        private void FindScouts(AiContext ai, TeamView view, AiState state)
        {
            // Its difficulty's scouts on the biggest map, fewer on smaller ones (a short route needs one).
            int wanted = math.clamp(ai.Difficulty.Scouts * view.Width / ai.Config.Play.ScoutsFullMapSize, 1, math.max(1, ai.Difficulty.Scouts));
            alive.Clear();
            foreach (AiUnit u in view.OwnUnits) alive.Add(u.Id);
            for (int k = scouts.Count - 1; k >= 0; k--) if (!alive.Contains(scouts[k].Id)) scouts.RemoveAt(k);
            int fastest = -1;
            float speed = 0f;
            for (int i = 0; i < view.OwnUnits.Count && scouts.Count < wanted; i++)
            {
                AiUnit u = view.OwnUnits[i];
                if (Has(u.Id) || HeldByStep(u.Id)) continue;
                if (u.Type == UnitType.Scout) { scouts.Add(new ScoutRun { Id = u.Id, Stop = -1 }); continue; }
                if (u.Type == UnitType.Builder || u.Type == UnitType.Bomber) continue;
                UnitConfig c = state.UnitOf(u.Type);
                if (c != null && c.MoveSpeed > speed) { speed = c.MoveSpeed; fastest = i; }
            }
            int scoutUnits = 0;
            foreach (ScoutRun r in scouts) if (IndexOf(view, r.Id) is int i && i >= 0 && view.OwnUnits[i].Type == UnitType.Scout) scoutUnits++;
            if (state.CompleteCount[(int)BuildingType.Barracks] > 0 && scoutUnits < wanted && state.QueuedCount[(int)UnitType.Scout] == 0 && runs.Count == 0)
                state.RequestUnit(UnitType.Scout, AiPriority.Normal + 1f);
            if (scouts.Count == 0 && fastest >= 0 && state.PlayingSeconds >= ai.Config.Play.ScoutAfterSeconds)
                scouts.Add(new ScoutRun { Id = view.OwnUnits[fastest].Id, Stop = -1 });
        }

        private bool HeldByStep(int id)
        {
            foreach (StepRun r in runs.Values) if (r.Scout == id) return true;
            return false;
        }

        private bool Has(int id)
        {
            foreach (ScoutRun r in scouts) if (r.Id == id) return true;
            return false;
        }
    }
}
