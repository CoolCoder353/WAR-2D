using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21 part 3 §17, the staging march (a force's <c>Move</c> and an attack's march to its staging point): the group is
    /// sent to a point and counts as there once <c>StageShare</c> of it is within <c>ArmyRadius</c> of it. The staging wait
    /// (<c>StageSeconds</c>) starts when its first unit gets there, at the latest once the march has had its time (the
    /// slowest unit's travel time × <c>MarchSlack</c>, at least the given minimum); the timer alone doesn't call it there with
    /// under <c>StageMinShare</c> there: the units still <c>StragglerRadius</c> army radii off are let go and it waits for
    /// the rest. A march nobody reached in its time and the wait is not reached. Units that lost their order are sent on
    /// (at most every <c>OrderSeconds</c>). One per march under way; its orders go under the key it was given.
    /// </summary>
    internal sealed class March
    {
        /// <summary>Where a march stands after a think.</summary>
        public enum Result : byte
        {
            /// <summary>On its way.</summary>
            Marching,
            /// <summary>Enough of it is there.</summary>
            Arrived,
            /// <summary>Nobody got there in its time and the staging wait.</summary>
            NotReached,
            /// <summary>No unit of it is left.</summary>
            Lost,
        }

        /// <summary>Where it goes.</summary>
        public int2 To { get; private set; }
        /// <summary>The order it marches with (an attack-move towards the enemy, a move home).</summary>
        public OrderKind Order { get; private set; }
        /// <summary>Seconds the march may take before its staging wait starts anyway.</summary>
        public float Limit { get; private set; }
        /// <summary>When it set off.</summary>
        public double Started { get; private set; }

        private double stagedAt, orderedAt = double.NegativeInfinity;
        private float arrival;
        private readonly List<int> ids = new List<int>(64);

        /// <summary>
        /// Sets off: its time is the slowest unit's travel to <paramref name="to"/> × <c>MarchSlack</c>, at least
        /// <paramref name="minSeconds"/>; the whole group is ordered there. <paramref name="skip"/>: units left to the
        /// backline (not ordered, not counted, not dropped).
        /// </summary>
        public void Begin(AiContext ai, HashSet<int> units, float2 from, int2 to, OrderKind order, float minSeconds, float priority, int key, ICollection<int> skip = null)
        {
            To = to;
            Order = order;
            Started = stagedAt = ai.Now;
            float slowest = float.MaxValue;
            ids.Clear();
            foreach (AiUnit u in ai.View.OwnUnits)
            {
                if (!units.Contains(u.Id) || (skip != null && skip.Contains(u.Id))) continue;
                ids.Add(u.Id);
                UnitConfig c = ai.State.UnitOf(u.Type);
                if (c != null && c.MoveSpeed > 0f) slowest = math.min(slowest, c.MoveSpeed);
            }
            arrival = slowest < float.MaxValue ? math.distance(from, (float2)to + 0.5f) / slowest * ai.Config.Play.MarchSlack : 0f;
            Limit = math.max(minSeconds, arrival);
            if (ids.Count > 0) ai.Propose(priority, AiAction.OrderUnits(ids, order, to), key);
            orderedAt = ai.Now;
        }

        /// <summary>
        /// One think of the march: how many are there, the staging timer, stragglers let go (removed from
        /// <paramref name="units"/> into <paramref name="dropped"/>), and units without an order sent on. <paramref name="skip"/>: units left to the backline (not ordered, not counted, not dropped).
        /// </summary>
        public Result Tick(AiContext ai, HashSet<int> units, List<int> dropped, float priority, int key, ICollection<int> skip = null)
        {
            dropped.Clear();
            AiPlayConfig play = ai.Config.Play;
            double now = ai.Now;
            float2 at = (float2)To + 0.5f;
            float r2 = play.ArmyRadius * play.ArmyRadius;
            int there = 0, count = 0;
            ids.Clear();
            foreach (AiUnit u in ai.View.OwnUnits)
            {
                if (!units.Contains(u.Id) || (skip != null && skip.Contains(u.Id))) continue;
                count++;
                if (math.distancesq(u.Position, at) <= r2) there++;
                else if (!u.HasOrder) ids.Add(u.Id);
            }
            if (count == 0) return Result.Lost;
            // The wait starts when the first unit gets there (a long march is not a wait), at the latest once its time is up.
            if (there == 0 && now - Started < Limit) stagedAt = now;
            // On a long march its fast units get there first: the timer doesn't call it there before the slowest could be.
            bool timedOut = now - stagedAt > play.StageSeconds && now - Started >= arrival;
            if (timedOut && there == 0) return Result.NotReached;
            if (timedOut && there < count * play.StageShare && there < count * play.StageMinShare)
            {
                float sr = play.StragglerRadius * play.ArmyRadius;
                foreach (AiUnit u in ai.View.OwnUnits)
                    if (units.Contains(u.Id) && !(skip != null && skip.Contains(u.Id)) && math.distancesq(u.Position, at) > sr * sr) dropped.Add(u.Id);
                foreach (int id in dropped) units.Remove(id);
                count -= dropped.Count;
                timedOut = count > 0 && there >= count * play.StageMinShare;
            }
            if (count == 0) return Result.Lost;
            if (there >= count * play.StageShare || timedOut) return Result.Arrived;
            if (ids.Count > 0 && now - orderedAt >= play.OrderSeconds)
            {
                ai.Propose(priority, AiAction.OrderUnits(ids, Order, To), key);
                orderedAt = now;
            }
            return Result.Marching;
        }
    }
}
