using System.Collections.Generic;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §4.2: a concrete job with a place, a value, a deadline and a plan.</summary>
    public sealed class Objective
    {
        /// <summary>The objective's id.</summary>
        public int Id;
        /// <summary>What is planned.</summary>
        public ObjectiveKind Kind;
        /// <summary>The lasting purpose it serves.</summary>
        public AmbitionKind Ambition;
        /// <summary>The tile it is about.</summary>
        public int2 At;
        /// <summary>The region it is about (-1 none).</summary>
        public int Region = -1;
        /// <summary>The lane it is about (-1 none).</summary>
        public int Lane = -1;
        /// <summary>The enemy or ally owner it is about (0 none).</summary>
        public int Owner;
        /// <summary>A target building or force id it is about (0 none).</summary>
        public int Target;
        /// <summary>True when Owner is an ally rather than an enemy.</summary>
        public bool Ally;
        /// <summary>The aim of a Capability objective.</summary>
        public CapabilityKind Capability;
        /// <summary>Develop region: what it adds to the held region (None for other kinds).</summary>
        public UpgradeKind Upgrade;
        /// <summary>Army: the strength wanted.</summary>
        public float Strength;
        /// <summary>Army: the time it is wanted by.</summary>
        public double By = double.PositiveInfinity;
        /// <summary>Army: only units of this producer (the opening's first producer, §4.3); None: the whole makeup.</summary>
        public BuildingType Producer;
        /// <summary>How much the objective is worth.</summary>
        public float Value;
        /// <summary>When it was proposed.</summary>
        public double Proposed;
        /// <summary>When it started (NaN until it does).</summary>
        public double Started = double.NaN;
        /// <summary>When it must end by (infinity: no deadline).</summary>
        public double Deadline = double.PositiveInfinity;
        /// <summary>When it ended (NaN until it does).</summary>
        public double Ended = double.NaN;
        /// <summary>The chosen method's plan (null until one is chosen).</summary>
        public Plan Plan;
        /// <summary>Methods tried and failed for this objective (not tried again until it is re-proposed after ending).</summary>
        public readonly HashSet<string> Failed = new HashSet<string>();
        /// <summary>The state of the objective.</summary>
        public ObjectiveState State;
        /// <summary>Why it ended.</summary>
        public ObjectiveEnd End;
        /// <summary>Under way for real (Builders or a force on their way): can't be outscored.</summary>
        public bool Committed;
        /// <summary>
        /// Stall fix 3 (F4): when the commander first saw it committed (NaN until then; never reset while it runs, so a
        /// commitment that lapses and comes back doesn't start the cap again). <c>CommitMaxSeconds</c> counts from here.
        /// </summary>
        public double CommittedAt = double.NaN;
        /// <summary>
        /// Stall fix 3 review (I1): its deadline is to be estimated again (a Destroy base's army wait passed). The next fit that
        /// fits its plan replaces the deadline and clears this; until then the deadline it had stands.
        /// </summary>
        internal bool Reestimate;
        /// <summary>
        /// v0.21.3: its ClaimBuilders step gave up because <c>ClaimLosses</c> of its claimed Builders died (the claim's
        /// executor sets it). The step then fails at every run, and however the objective ends its region is avoided for
        /// <c>AvoidSeconds</c>.
        /// </summary>
        internal bool ClaimLost;
        /// <summary>A Commit mistake: broken assumptions are tolerated until this time.</summary>
        public double GraceUntil = double.NegativeInfinity;
        /// <summary>The objective that asked for it (an Army for a Destroy base), 0 none.</summary>
        public int Parent;
        /// <summary>A short text for the log.</summary>
        public string Detail = "";
        /// <summary>Destroy base: an ally pushes the same target, so the plan joins it (the Joint method reads this).</summary>
        public bool Joint;
        /// <summary>Set when the objective was seen in the latest planning pass.</summary>
        internal bool Seen;
        /// <summary>When the commander last checked its plan (plans are checked oldest first).</summary>
        internal double Checked = double.NegativeInfinity;
        /// <summary>The plan given up at the last repair, kept so the next method keeps its done steps (Plan.KeepDone).</summary>
        internal Plan Replaced;
        /// <summary>The best plan built so far that didn't fit (kept, waiting, when no method fits).</summary>
        internal Plan Waiting;
        /// <summary>Methods tried in this search for a plan (a search may span thinks when plan steps run out).</summary>
        internal readonly HashSet<string> Tried = new HashSet<string>();
        /// <summary>When it last logged that its plan didn't fit.</summary>
        internal double UnfitLogged = double.NegativeInfinity;
        /// <summary>True while the objective is under way.</summary>
        public bool Running => State == ObjectiveState.Running;

        /// <summary>Builds the key that identifies the same objective across proposals.</summary>
        /// <param name="kind">The objective kind.</param>
        /// <param name="region">The region (-1 none).</param>
        /// <param name="lane">The lane (-1 none).</param>
        /// <param name="owner">The owner it is about.</param>
        /// <param name="target">The target id.</param>
        /// <param name="cap">The capability aim.</param>
        /// <param name="ally">True when the owner is an ally.</param>
        /// <param name="upgrade">v0.21.4: the upgrade of a Develop region objective (None for other kinds).</param>
        public static long KeyOf(ObjectiveKind kind, int region, int lane, int owner, int target, CapabilityKind cap, bool ally, UpgradeKind upgrade = UpgradeKind.None) =>
            ((long)kind << 56) ^ ((long)upgrade << 60) ^ ((long)(region + 1) << 44) ^ ((long)(lane + 1) << 36) ^ ((long)(byte)cap << 32) ^ (uint)(owner * 7919 + target * 31 + (ally ? 1 : 0));

        /// <summary>The key of this objective.</summary>
        internal long Key => KeyOf(Kind, Region, Lane, Owner, Target, Capability, Ally, Upgrade);

        /// <summary>A short description for the log.</summary>
        public override string ToString() => Kind switch
        {
            ObjectiveKind.Capability => $"Capability {Capability}",
            ObjectiveKind.DevelopRegion => $"DevelopRegion region {Region} {Upgrade}",
            ObjectiveKind.Army => $"Army {Strength:0} by {By:0}s",
            _ => Region >= 0 ? $"{Kind} region {Region}" : Lane >= 0 ? $"{Kind} lane {Lane}" : $"{Kind} {At.x},{At.y}",
        };
    }
}
