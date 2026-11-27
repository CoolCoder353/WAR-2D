using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.3: one step of a plan.</summary>
    public sealed class Step
    {
        /// <summary>
        /// The <see cref="Building"/> of a Place step that builds a wall line (walls are tiles, not a building type). Its
        /// <see cref="At"/> is the line's centre (<see cref="WallLine.Centre"/>) and its <see cref="Count"/> the line's lane
        /// in the layout holding it: the Builder executor finds the line as the wall line of that layout whose centre is
        /// At, else the one nearest At (a redraw may move it a little).
        /// </summary>
        public const BuildingType Wall = BuildingType.None;

        /// <summary>True for a Place step that builds a wall line (<see cref="Wall"/>).</summary>
        public bool IsWall => Kind == StepKind.Place && Building == Wall;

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
        /// <summary>
        /// An Attack on an area (stall 2, G2: a whole expansion): every building of the objective's owner it believes in within
        /// this many tiles of <see cref="At"/>, nearest first; Done once none is left (0: not an area).
        /// </summary>
        public float Radius;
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
        /// <summary>
        /// True when the last fit reserved its needs in the projection; false when its start fell past the horizon and its
        /// Start and Finish are only estimated after the step it follows (it is reserved once it comes inside).
        /// </summary>
        public bool Reserved;
        /// <summary>True when the step is done.</summary>
        public bool Done => State == StepState.Done;
    }
}
