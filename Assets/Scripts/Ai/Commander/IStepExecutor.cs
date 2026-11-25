namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.4: a manager that carries out steps of some kinds.</summary>
    public interface IStepExecutor
    {
        /// <summary>True when this executor carries out steps of the kind.</summary>
        /// <param name="kind">The step kind.</param>
        bool Handles(StepKind kind);
        /// <summary>Starts (or continues) a due step this think; returns its new state.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective the step belongs to.</param>
        /// <param name="s">The due step.</param>
        StepState Run(AiContext ai, Objective o, Step s);
        /// <summary>Lets go of a step's work (its objective ended or switched method).</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective the step belongs to.</param>
        /// <param name="s">The step.</param>
        void Release(AiContext ai, Objective o, Step s);
    }
}
