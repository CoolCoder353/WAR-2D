using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// The build timeline (v0.21 part 2 §6): every think it scores the managers' wants
    /// (need × the weight of the goal it serves, or its category's base weight × the style's <c>Lean</c> × (1 + urgency)), keeps the best
    /// <c>TimelineLength</c>, and walks them in order with money and Builders budgeted ahead:
    /// <list type="bullet">
    /// <item>Money: an item it can pay now may go; one it can pay within <c>ProjectSeconds</c> of net income keeps its money
    /// back (nothing after it takes it); one it can't pay in that time stops the walk for its own category.</item>
    /// <item>Builders: an item is placed only when a free Builder can reach it within <c>StartWithinSeconds</c>, and never more
    /// unstarted blueprints than Builders free to start them, so blueprints don't pile up waiting.</item>
    /// </list>
    /// What passes becomes a <see cref="BuildRequest"/> (the Builder manager pays, finds its plot or spot and places it).
    /// Items that waited on Builders, not money, for <c>BuilderWaitSeconds</c> count towards the Staff goal's backlog.
    /// </summary>
    public sealed class Timeline
    {
        /// <summary>One line of the timeline (dev reads).</summary>
        public struct Item
        {
            public Want Want;
            public float Cost;
            /// <summary>Seconds until it may start (money or a Builder), 0 when it was requested this think.</summary>
            public float Eta;
            /// <summary>What it waits on: "" (requested), "money", "Builder", "category".</summary>
            public string Waiting;
        }

        private readonly List<Want> sorted = new List<Want>(32);
        public readonly List<Item> Items = new List<Item>(16);
        private readonly Dictionary<int, double> sentFor = new Dictionary<int, double>();
        private readonly List<int> ids = new List<int>(1);
        private readonly HashSet<WantCategory> stopped = new HashSet<WantCategory>();
        private double builderWaitSince = double.NaN;

        /// <summary>Items requested so far, and items that waited on Builders this think (dev reads).</summary>
        public int Requested { get; private set; }
        public int WaitingOnBuilders { get; private set; }

        // Miners first (they always were: income before anything that costs upkeep), then by score.
        private static readonly System.Comparison<Want> Best = (a, b) =>
        {
            bool ma = a.Type == BuildingType.Miner, mb = b.Type == BuildingType.Miner;
            if (ma != mb) return ma ? -1 : 1;
            return b.Score.CompareTo(a.Score);
        };

        /// <summary>
        /// The score of a want (§6.2; part 3 §4): need × the weight of the goal it serves (its score, at least its
        /// category's base weight), or its category's base weight when no goal claims it × the style's lean × (1 + urgency).
        /// </summary>
        public static float Score(AiContext ai, in Want w)
        {
            float weight = ai.Config.Planner.Weight(w.Category);
            Goal g = ai.Goals.For(w);
            if (g != null) weight = math.max(weight, g.Score);
            return math.saturate(w.Need) * weight * Lean(ai, w.Category) * (1f + math.max(0f, w.Urgency));
        }

        private static float Lean(AiContext ai, WantCategory c) => ai.Style.Lean != null && (int)c < ai.Style.Lean.Length ? ai.Style.Lean[(int)c] : 1f;

        /// <summary>A score turned into a request priority (Low at 0, High at 2, capped below Critical).</summary>
        public static float PriorityOf(float score) => math.min(AiPriority.Critical - 2f, AiPriority.Low + score * 12.5f);

        /// <summary>Plans this think: call after every manager has stated its wants, before the Builder manager serves requests.</summary>
        public void Plan(AiContext ai)
        {
            AiState state = ai.State;
            TeamView view = ai.View;
            AiPlannerConfig cfg = ai.Config.Planner;
            Items.Clear();
            WaitingOnBuilders = 0;
            if (state.Wants.Count == 0) { builderWaitSince = double.NaN; BacklogWaiting = false; Staff(ai, state); return; }

            sorted.Clear();
            for (int i = 0; i < state.Wants.Count; i++)
            {
                Want w = state.Wants[i];
                w.Score = Score(ai, w);
                if (w.Score > 0f) sorted.Add(w);
            }
            sorted.Sort(Best);

            int unstarted = 0;
            bool sent = false;
            foreach (int index in state.Blueprints) if (view.Buildings[index].Progress == 0 && view.Buildings[index].Type != BuildingType.Miner) unstarted++;
            foreach (PendingBuilding p in state.Pending) if (p.Type != BuildingType.Miner) unstarted++;
            int freeToStart = math.max(0, state.Builders.Count - unstarted);

            float money = state.Free;
            float net = math.max(0f, state.Income - state.Upkeep);
            stopped.Clear();
            float builderSpeed = ai.Game.Units.TryGetValue(UnitType.Builder, out UnitConfig bc) ? math.max(0.5f, bc.MoveSpeed) : 4f;
            bool waitedOnBuilders = false;

            for (int k = 0; k < sorted.Count && Items.Count < cfg.TimelineLength; k++)
            {
                Want w = sorted[k];
                var item = new Item { Want = w, Cost = state.CostOf(w.Type) };
                if (stopped.Contains(w.Category)) { item.Waiting = "category"; item.Eta = -1f; Items.Add(item); continue; }

                // Money ahead.
                if (money < item.Cost)
                {
                    float eta = net > 0f ? (item.Cost - money) / net : float.PositiveInfinity;
                    if (eta > cfg.ProjectSeconds) { stopped.Add(w.Category); item.Waiting = "money"; item.Eta = -1f; Items.Add(item); continue; }
                    // Kept back: nothing after it spends this money.
                    money -= item.Cost;
                    state.Reserve(math.min(item.Cost, math.max(0f, state.Free)));
                    item.Waiting = "money";
                    item.Eta = eta;
                    Items.Add(item);
                    continue;
                }

                // A Builder free to start it soon (Miners also count on the Economy's own Builder; the HQ needs none).
                float travel = NearestFree(view, state, w.Near) / builderSpeed;
                // Miners keep their own pace (the Economy staffs as many at once as its Builders can): they pay for
                // themselves in seconds, and holding them to the Builder budget halved its income in the bench.
                bool earner = w.Type == BuildingType.Miner;
                bool builder = earner ? state.Builders.Count > 0 : freeToStart > 0 && travel <= cfg.StartWithinSeconds;
                if (!builder)
                {
                    // Too far for any free Builder: the nearest idle one is sent towards it (one a think), so it can start soon.
                    if (!sent && freeToStart > 0 && state.IdleBuilders.Count > 0 && !float.IsInfinity(travel)
                        && (!sentFor.TryGetValue(w.Key, out double at) || ai.Now - at > ai.Config.Play.AssignSeconds * 4f))
                    {
                        SendNearest(ai, view, state, w.Near, w.Key);
                        sent = true;
                        freeToStart--;
                    }
                    item.Waiting = "Builder";
                    item.Eta = float.IsInfinity(travel) ? -1f : travel;
                    Items.Add(item);
                    waitedOnBuilders = true;
                    WaitingOnBuilders++;
                    continue;
                }
                money -= item.Cost;
                if (!earner) freeToStart--;
                // Miners keep the priority they always had in the action budget (High, Critical in a deficit): below it,
                // production and army clicks took the budget first and its income fell by half in the bench.
                float priority = math.max(PriorityOf(w.Score), earner ? (w.Urgency >= 3f ? AiPriority.Critical - 1f : AiPriority.High - 2f) : AiPriority.Building);
                state.RequestBuilding(w.Type, w.Near, w.Radius, priority, w.Key, w.Gap, lane: w.Lane);
                item.Waiting = "";
                item.Eta = travel;
                Items.Add(item);
                Requested++;
            }

            // A backlog waiting on Builders (not money): the Staff goal counts it (part 3 §5).
            if (waitedOnBuilders)
            {
                if (double.IsNaN(builderWaitSince)) builderWaitSince = ai.Now;
            }
            else builderWaitSince = double.NaN;
            BacklogWaiting = waitedOnBuilders && ai.Now - builderWaitSince >= cfg.BuilderWaitSeconds;
            Staff(ai, state);
        }

        /// <summary>v0.21 part 3 §5: the Builders its work needs, once every want is in (the Economy queues to it).</summary>
        private void Staff(AiContext ai, AiState state)
        {
            int target = Staffing.Target(ai, out float work, out float repair, out int claimed);
            // A backlog that waited on Builders (not money) adds one more on top of what the work says.
            if (BacklogWaiting) target = math.min(target + 1, math.max(ai.Difficulty.Builders, ai.Difficulty.MaxBuilders));
            state.BuilderTarget = target;
            state.StaffText = $"{state.Builders.Count} of {target} Builders (work {work:0} s, repair {repair:0} s, {claimed} claimed by expansions{(BacklogWaiting ? ", backlog" : "")})";
        }

        /// <summary>True while items have waited on Builders (not money) for <c>BuilderWaitSeconds</c> (the Staff goal adds Builders).</summary>
        public bool BacklogWaiting { get; private set; }

        private void SendNearest(AiContext ai, TeamView view, AiState state, int2 at, int key)
        {
            int best = -1;
            float bestD = float.MaxValue;
            float2 p = (float2)at + 0.5f;
            for (int k = 0; k < state.IdleBuilders.Count; k++)
            {
                AiUnit u = view.OwnUnits[state.IdleBuilders[k]];
                if (!state.MayWork(u.Id, p)) continue;
                float d = math.distancesq(u.Position, p);
                if (d < bestD) { bestD = d; best = k; }
            }
            if (best < 0) return;
            ids.Clear();
            ids.Add(view.OwnUnits[state.IdleBuilders[best]].Id);
            state.IdleBuilders.RemoveAt(best);
            int2 goal = state.GroundNear(p, 4);
            ai.Propose(AiPriority.Normal + 2f, AiAction.OrderUnits(ids, OrderKind.Move, goal), AiKeys.Of(AiKeys.Expand, 7000 + (key & 0xFFF)));
            sentFor[key] = ai.Now;
            if (sentFor.Count > 128) sentFor.Clear();
            ai.Log.Add(ai.Now, AiLogKind.Order, "Timeline", key, goal, () => "a Builder sent ahead for a far item");
        }

        /// <summary>Distance from the nearest Builder that is idle (or, with none idle, any Builder) to a tile; infinity with no Builders.</summary>
        private static float NearestFree(TeamView view, AiState state, int2 at)
        {
            float best = float.PositiveInfinity;
            float2 p = (float2)at + 0.5f;
            List<int> pool = state.IdleBuilders.Count > 0 ? state.IdleBuilders : state.Builders;
            foreach (int i in pool)
                if (state.MayWork(view.OwnUnits[i].Id, p)) best = math.min(best, math.distance(view.OwnUnits[i].Position, p));
            return best;
        }

        /// <summary>The timeline as text lines for the panel.</summary>
        public void Describe(List<string> into)
        {
            foreach (Item it in Items)
            {
                string state = it.Waiting == "" ? "placing" : it.Waiting == "category" ? "after its category" : $"waits on {it.Waiting}";
                string eta = it.Eta >= 0f && !float.IsInfinity(it.Eta) ? $", {it.Eta:0} s" : "";
                into.Add($"{it.Want.Type} ({it.Want.Category}, {it.Want.Score:0.00}) {state}{eta}, {it.Cost:0}");
            }
        }
    }
}
