using System.Collections.Generic;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.3: a check on beliefs a running plan depends on.</summary>
    public interface IAssumption
    {
        /// <summary>The assumption's name, for the log.</summary>
        string Name { get; }
        /// <summary>True while the belief still holds for this objective.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective the plan is for.</param>
        bool Holds(AiContext ai, Objective o);
    }

    /// <summary>v0.21.3 §4.3: a hand-written recipe for an objective.</summary>
    public interface IMethod
    {
        /// <summary>Its name, as in &lt;Commander&gt;&lt;Methods&gt; and the log.</summary>
        string Name { get; }
        /// <summary>The objective kind it is a recipe for.</summary>
        ObjectiveKind For { get; }
        /// <summary>True when it can be used for this objective now.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective.</param>
        bool Applies(AiContext ai, Objective o);
        /// <summary>Its weight now: the config weight × the style's leaning × the situation.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective.</param>
        float Weight(AiContext ai, Objective o);
        /// <summary>Its plan for this objective.</summary>
        /// <param name="ai">The context of this think.</param>
        /// <param name="o">The objective.</param>
        Plan Build(AiContext ai, Objective o);
        /// <summary>The beliefs a plan from this method depends on.</summary>
        IReadOnlyList<IAssumption> Assumptions { get; }
    }
}
