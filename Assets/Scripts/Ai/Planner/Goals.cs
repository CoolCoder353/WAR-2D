using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>v0.21 part 3 §4: what a goal is for.</summary>
    public enum GoalKind : byte { Open, Staff, Expand, Tech, Fortify, Defend, Push, Harass, Deny, Clear, Recover }

    /// <summary>Where a goal is in its life.</summary>
    public enum GoalState : byte { Proposed, Running, Done, Dropped }

    /// <summary>Why a goal was dropped (logged with it).</summary>
    public enum GoalDrop : byte { None, Deadline, StepFailed, Assumption, Outscored, Lost, Memory, AllyWithdrew, ForecastPassed, NoLongerNeeded }

    /// <summary>
    /// v0.21 part 3 §4: something the AI commits to: a kind and a place, a score, a deadline from its steps' estimated
    /// time, and the step it is on. Goals replace the stance; the planner keeps up to the difficulty's <c>MaxGoals</c>
    /// running and drops one for a stated reason.
    /// </summary>
    public sealed class Goal
    {
        public int Id;
        public GoalKind Kind;
        /// <summary>Where it is about (a tile), its region and lane (-1 none), the building it targets, and the owner it is for (an ally's base) or against.</summary>
        public int2 At;
        public int Region = -1, Lane = -1, TargetId, Owner;
        /// <summary>v0.21 part 3 §12: about an ally's base, not its own (a Defend for an ally doesn't put its own defences first).</summary>
        public bool Ally;
        /// <summary>A building type it is about (Tech: the producer).</summary>
        public BuildingType Building;
        /// <summary>This choice's score (value × lean × situation over cost).</summary>
        public float Score;
        public double Proposed, Started = double.NaN, Deadline = double.PositiveInfinity, Ended = double.NaN;
        /// <summary>The step it is on (0 first) and a line on it for the panel.</summary>
        public int Step;
        /// <summary>Under way for real (an Expand goal's Builders on their way or there): it can't be outscored (2026-11-23).</summary>
        public bool Committed;
        public string StepText = "";
        public GoalState State;
        public GoalDrop Why;
        public string Detail = "";
        /// <summary>The proposer saw it this round (a running goal whose proposer stopped seeing it may be done or dropped).</summary>
        internal bool Seen;

        /// <summary>True while it runs.</summary>
        public bool Running => State == GoalState.Running;

        /// <summary>A stable identity for a goal of a kind about a place (a proposer proposes the same goal again each round).</summary>
        public static long KeyOf(GoalKind kind, int region, int lane, int target, BuildingType building) =>
            ((long)kind << 56) ^ ((long)(region + 1) << 40) ^ ((long)(lane + 1) << 32) ^ (uint)(target * 31 + (int)building);

        internal long Key => KeyOf(Kind, Region, Lane, TargetId, Building);

        public override string ToString()
        {
            string where = Kind == GoalKind.Tech ? Building.ToString() : Region >= 0 ? $"region {Region}" : $"{At.x},{At.y}";
            if (Lane >= 0) where += $" lane {Lane}";
            return $"{Kind} {where}";
        }
    }
}
