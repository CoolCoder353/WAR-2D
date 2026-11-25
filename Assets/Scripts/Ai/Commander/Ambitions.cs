namespace WAR2D.Ai
{
    /// <summary>
    /// v0.21.3 §4.1: the AI's lasting purposes. Each ambition round they are re-weighed and propose objectives to the
    /// commander (<see cref="CommanderManager.Propose"/>). Task 3.4 fills them in; for now they propose nothing.
    /// </summary>
    public class Ambitions
    {
        /// <summary>Re-weighs the ambitions and proposes this round's objectives.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="c">The commander to propose to.</param>
        public virtual void Think(AiContext ai, CommanderManager c) { }

        /// <summary>An ambition's weight now (0 until Task 3.4).</summary>
        /// <param name="k">The ambition.</param>
        public float Value(AmbitionKind k) => 0f;
    }
}
