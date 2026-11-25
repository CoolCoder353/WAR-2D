namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.2: what a step reserves in the projection.</summary>
    public struct Needs
    {
        /// <summary>Money the step reserves.</summary>
        public float Money;
        /// <summary>Builder work (Builder-seconds) and how many Builders at once.</summary>
        public float BuilderSeconds;
        /// <summary>How many Builders work at once.</summary>
        public int Builders;
        /// <summary>Units to produce (Produce) and from which producer type.</summary>
        public UnitType Unit;
        /// <summary>How many units to produce.</summary>
        public int Units;
        /// <summary>The producer building a Produce step uses.</summary>
        public BuildingType Producer;
        /// <summary>Army strength it takes out of the pool while it runs (FormForce, Attack).</summary>
        public float Strength;
        /// <summary>Its own estimate of how long it takes once started (seconds).</summary>
        public float Seconds;
    }
}
