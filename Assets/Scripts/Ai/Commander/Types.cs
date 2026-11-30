namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §4.1: the AI's lasting purposes.</summary>
    public enum AmbitionKind : byte
    {
        /// <summary>Destroy the enemy's base and army.</summary>
        Eliminate,
        /// <summary>Keep the base and the army alive.</summary>
        Survive,
        /// <summary>Grow the economy and territory.</summary>
        Prosper,
        /// <summary>Help an ally win.</summary>
        Support,
    }

    /// <summary>v0.21.3 §4.2: what gets planned.</summary>
    public enum ObjectiveKind : byte
    {
        /// <summary>Take a region of the map.</summary>
        TakeRegion,
        /// <summary>Hold a lane between regions.</summary>
        HoldLane,
        /// <summary>Raise an army of a given strength by a time.</summary>
        Army,
        /// <summary>Get a capability (breach, anti-heavy, vision).</summary>
        Capability,
        /// <summary>Gain knowledge (scout an area or an enemy).</summary>
        Know,
        /// <summary>Strike a place or a target with the army.</summary>
        Strike,
        /// <summary>Destroy an enemy base.</summary>
        DestroyBase,
        /// <summary>Defend a place or a base.</summary>
        Defend,
        /// <summary>v0.21.4: grow a held region (its <see cref="Objective.Upgrade"/> says how).</summary>
        DevelopRegion,
    }

    /// <summary>v0.21.4 §3.2: what a Develop region objective adds to a held region.</summary>
    public enum UpgradeKind : byte
    {
        /// <summary>Not a Develop region objective.</summary>
        None,
        /// <summary>Turrets, walls and Mines (Survive).</summary>
        Defences,
        /// <summary>Producers and a Jammer (Eliminate).</summary>
        Producers,
        /// <summary>A Radar (Prosper).</summary>
        Intel,
        /// <summary>Rebuild its lost Miner, turret or wall (Prosper).</summary>
        Restore,
    }

    /// <summary>A Capability objective's aim.</summary>
    public enum CapabilityKind : byte
    {
        /// <summary>Not a Capability objective.</summary>
        None,
        /// <summary>Break walls and defences.</summary>
        Breach,
        /// <summary>Counter heavy units.</summary>
        AntiHeavy,
        /// <summary>See into fog.</summary>
        Vision,
    }

    /// <summary>v0.21.3 §6.3: what a step asks an executor to do.</summary>
    public enum StepKind : byte
    {
        /// <summary>Place a building.</summary>
        Place,
        /// <summary>Produce units from a producer.</summary>
        Produce,
        /// <summary>Claim Builders for a job.</summary>
        ClaimBuilders,
        /// <summary>Form a force from the army pool.</summary>
        FormForce,
        /// <summary>Move a force.</summary>
        Move,
        /// <summary>Attack with a force.</summary>
        Attack,
        /// <summary>Scout an area.</summary>
        Scout,
        /// <summary>Wait until a condition holds.</summary>
        WaitUntil,
    }

    /// <summary>The state of one step.</summary>
    public enum StepState : byte
    {
        /// <summary>Not yet due: its predecessor is not done.</summary>
        Waiting,
        /// <summary>Due and waiting for an executor to start it.</summary>
        Due,
        /// <summary>An executor is carrying it out.</summary>
        Running,
        /// <summary>Finished.</summary>
        Done,
        /// <summary>Failed (the method may switch).</summary>
        Failed,
    }

    /// <summary>The state of one objective.</summary>
    public enum ObjectiveState : byte
    {
        /// <summary>Proposed, not yet started.</summary>
        Proposed,
        /// <summary>Under way.</summary>
        Running,
        /// <summary>Finished successfully.</summary>
        Done,
        /// <summary>Ended without success.</summary>
        Dropped,
    }

    /// <summary>Why an objective ended (logged).</summary>
    public enum ObjectiveEnd : byte
    {
        /// <summary>Has not ended.</summary>
        None,
        /// <summary>Completed.</summary>
        Done,
        /// <summary>Its deadline passed.</summary>
        Deadline,
        /// <summary>No method could be used for it.</summary>
        NoMethod,
        /// <summary>Another objective scored higher.</summary>
        Outscored,
        /// <summary>It is no longer needed.</summary>
        NoLongerNeeded,
        /// <summary>The place or thing it was about was lost.</summary>
        Lost,
        /// <summary>Dropped because of what the AI remembers.</summary>
        Memory,
        /// <summary>An ally it depended on withdrew.</summary>
        AllyWithdrew,
    }
}
