// AiDebug.cs
using System.Collections.Generic;
using Unity.Mathematics;

/// <summary>What a line of an AI's decision log is about (v0.21 part 2 §3.1).</summary>
public enum AiLogKind : byte
{
    Strategy, Plan, Place, Cancel, Dropped, Order, Alarm, Goal, Force, Forecast, Lesson, Ally,
    /// <summary>v0.21.3: a broken assumption repaired.</summary>
    Repair,
    /// <summary>v0.21.3: a goal's method chosen.</summary>
    Method,
    /// <summary>v0.21.3: an objective ended without being done (distinct from <see cref="Dropped"/>, an action the budget dropped).</summary>
    Drop,
    /// <summary>v0.21.3: a mistake the AI made (<c>AiMistake</c> in the key).</summary>
    Mistake,
}

/// <summary>Why an AI cancelled one of its blueprints or buildings (v0.21 part 2 §4).</summary>
public enum AiCancelReason : byte
{
    /// <summary>Its Builders reached it and it made no progress for <c>StuckBlueprintSeconds</c>.</summary>
    Stuck,
    /// <summary>Its Builders' orders ended short of it <c>UnreachableTries</c> times in a row.</summary>
    Unreachable,
    /// <summary>Upkeep ahead of income with a short balance.</summary>
    Upkeep,
    /// <summary>The plan moved on (phase 2 on).</summary>
    Replanned,
    /// <summary>v0.21.3 §6.4: the commander's plan it was placed for ended or switched method before it started.</summary>
    PlanEnded,
}

/// <summary>One decision an AI took, with its reason (dev only).</summary>
public struct AiLogLine
{
    public double Time;
    public AiLogKind Kind;
    public string Manager;
    public int Key;
    public int2 Tile;
    public string Text;
}

/// <summary>Where an own blueprint stands, as the overlay colours it (v0.21 part 2 §3.2).</summary>
public enum AiBlueprintState : byte { WaitingMoney, WaitingBuilder, BuilderOnWay, Building, Cancelled }

/// <summary>One blueprint of the AI's, for the overlay.</summary>
public struct AiDebugBlueprint
{
    public int Id;
    public BuildingType Type;
    public int2 Anchor, Size;
    public AiBlueprintState State;
    /// <summary>Why it was cancelled (when <see cref="State"/> is Cancelled).</summary>
    public AiCancelReason Reason;
    /// <summary>When it was first seen, or cancelled.</summary>
    public double Since;
}

/// <summary>A marked point (HQ, gathering point, attack target, post, raid, breach tile, expansion).</summary>
public struct AiDebugMark
{
    public string Kind;
    public float2 At;
    public float Radius;
    public string Label;
}

/// <summary>A threat lane into one of its bases: where it enters, its direction out, its score (0..1).</summary>
public struct AiDebugLane
{
    public float2 Spot, Dir;
    public float Score;
}

/// <summary>v0.21.3 §10: a footprint the overlay outlines (a planned Place step not yet placed, or a hallucinated building): its low corner, size and a label.</summary>
public struct AiDebugFootprint
{
    public int2 Lo, Size;
    public string Label;
}

/// <summary>Everything the F10 overlay and panel show of one AI after its last think (dev only, plain data).</summary>
public sealed class AiDebugSnapshot
{
    public double Time;
    public string Header = "";
    public readonly List<AiDebugBlueprint> Blueprints = new List<AiDebugBlueprint>();
    public readonly List<AiDebugMark> Marks = new List<AiDebugMark>();
    public readonly List<AiDebugLane> Lanes = new List<AiDebugLane>();
    public readonly List<(float2 from, float2 to, string kind)> Links = new List<(float2, float2, string)>();
    /// <summary>Name and value rows for the panel (style, money, Builders, budget, cancels).</summary>
    public readonly List<(string name, string value)> Rows = new List<(string, string)>();
    /// <summary>Its layouts' plots (anchor, size, kind name, built on) and corridor tiles (v0.21 part 2 §7.1).</summary>
    public readonly List<(int2 anchor, int2 size, string kind, bool taken)> Plots = new List<(int2, int2, string, bool)>();
    public readonly List<int2> Corridor = new List<int2>();
    /// <summary>v0.21.3 §10: planned Place steps of running objectives that are not yet placed (outlined).</summary>
    public readonly List<AiDebugFootprint> Planned = new List<AiDebugFootprint>();
    /// <summary>v0.21.3 §10: enemy buildings it believes in only through a Stale mistake (drawn hollow, apart from true ghosts).</summary>
    public readonly List<AiDebugFootprint> Hallucinated = new List<AiDebugFootprint>();
    /// <summary>v0.21 part 3 §14: the panel's sections (the commander's, Builders, Forces, Production, Forecasts, Memory, Allies, Walls), a line at a time.</summary>
    public readonly List<(string section, string line)> Sections = new List<(string, string)>();

    /// <summary>Empties every list for a new fill.</summary>
    public void Clear()
    {
        Header = "";
        Blueprints.Clear(); Marks.Clear(); Lanes.Clear(); Links.Clear(); Rows.Clear(); Plots.Clear(); Corridor.Clear(); Planned.Clear(); Hallucinated.Clear(); Sections.Clear();
    }
}

/// <summary>An AI brain the dev overlay and the control API can look into (dev only).</summary>
public interface IAiBrainDebug
{
    /// <summary>While true the brain logs and takes a snapshot after each think; off, both cost nothing.</summary>
    bool DebugEnabled { get; set; }

    /// <summary>Its snapshot after its last think while <see cref="DebugEnabled"/>; null before the first.</summary>
    AiDebugSnapshot Snapshot { get; }

    /// <summary>Its log lines from <paramref name="since"/> (match seconds) on, oldest first, of <paramref name="kind"/> if given, the newest <paramref name="limit"/>.</summary>
    void ReadLog(double since, AiLogKind? kind, int limit, List<AiLogLine> into);

    /// <summary>Cancels so far by reason (counted whether or not the log is on).</summary>
    IReadOnlyDictionary<AiCancelReason, int> Cancels { get; }
}
