using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.3: one step of a plan.</summary>
    public sealed class Step
    {
        /// <summary>What the step asks an executor to do.</summary>
        public StepKind Kind;
        /// <summary>What the step reserves in the projection.</summary>
        public Needs Needs;
        /// <summary>Index of the step it follows in its plan (-1: none).</summary>
        public int After = -1;
        /// <summary>The building type it is about (Place, Produce's producer use).</summary>
        public BuildingType Building;
        /// <summary>The unit type it is about.</summary>
        public UnitType Unit;
        /// <summary>A count (units, Builders) it is about.</summary>
        public int Count;
        /// <summary>A tile it is about.</summary>
        public int2 At;
        /// <summary>A target id it is about (0 none).</summary>
        public int Target;
        /// <summary>A force id it is about (0 none).</summary>
        public int ForceId;
        /// <summary>A WaitUntil's condition.</summary>
        public System.Func<AiContext, bool> Until;
        /// <summary>A key that is the same across methods for the same work (keeps done steps across a method switch: §6.3).</summary>
        public long ShareKey;
        /// <summary>When the step started (NaN until it does).</summary>
        public double Start = double.NaN;
        /// <summary>When the step finished (NaN until it does).</summary>
        public double Finish = double.NaN;
        /// <summary>The state of the step.</summary>
        public StepState State;
        /// <summary>The executor's handle on its work (a placement key, a force id).</summary>
        public int Handle;
        /// <summary>Failures of this step so far.</summary>
        public int Fails;
        /// <summary>A short text for the log.</summary>
        public string Text = "";
        /// <summary>True when the step is done.</summary>
        public bool Done => State == StepState.Done;
    }
}
