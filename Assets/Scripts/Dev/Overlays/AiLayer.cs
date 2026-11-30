// AiLayer.cs
using System.Collections.Generic;
using Mirror;
using Unity.Mathematics;
using UnityEngine;

namespace WAR2D.Dev.Overlays
{
    /// <summary>
    /// v0.21 part 2 §3.2: one AI's plans on the map (F10; Shift+F10 the next AI seat; <c>overlay layer=AI on=true owner=N</c>).
    /// Reads the brain's snapshot after its last think through <see cref="IAiBrainDebug"/>, and turns that brain's debug on
    /// while shown (off again when the layer goes off or another AI is shown). The side panel (<see cref="AiPanel"/>) shows
    /// the same AI.
    /// </summary>
    public sealed class AiLayer : OverlayLayer
    {
        public override string Name => "AI";
        public override KeyCode Hotkey => KeyCode.F10;

        /// <summary>The AI seat shown (its owner id); 0 picks the first.</summary>
        public int Owner;

        private IAiBrainDebug shown;
        private readonly List<int> owners = new List<int>(8);

        /// <summary>The brain shown now, or null (no match hosted, or no AI seats).</summary>
        public IAiBrainDebug Brain => Resolve();

        /// <summary>Shows the next AI seat by owner id.</summary>
        public void NextSeat()
        {
            GameCore core = GameCore.Instance;
            if (core == null) return;
            owners.Clear();
            foreach (KeyValuePair<int, AiSeat> e in core.AiPlayers) if (e.Value.Brain is IAiBrainDebug) owners.Add(e.Key);
            if (owners.Count == 0) return;
            owners.Sort();
            int k = owners.IndexOf(Owner);
            Owner = owners[(k + 1) % owners.Count];
        }

        private IAiBrainDebug Resolve()
        {
            GameCore core = GameCore.Instance;
            if (core == null || !NetworkServer.active) return null;
            if (Args != null && Args["owner"] != null) { Owner = (int)Args["owner"]; Args.Remove("owner"); }
            if (Owner == 0 || !core.AiPlayers.ContainsKey(Owner)) NextSeat();
            IAiBrainDebug brain = core.AiPlayers.TryGetValue(Owner, out AiSeat seat) ? seat.Brain as IAiBrainDebug : null;
            if (brain != shown)
            {
                if (shown != null) shown.DebugEnabled = false;
                shown = brain;
            }
            if (brain != null) brain.DebugEnabled = true;
            return brain;
        }

        /// <summary>Switches the shown brain's debug off (the layer went off).</summary>
        public void Release()
        {
            if (shown != null) shown.DebugEnabled = false;
            shown = null;
        }

        public override void Draw(OverlayCanvas canvas)
        {
            AiDebugSnapshot s = Resolve()?.Snapshot;
            if (s != null) DrawSnapshot(s, canvas);
        }

        private static readonly Color32 Grey = new Color32(170, 170, 170, 255), Yellow = new Color32(255, 220, 40, 255),
            White = new Color32(255, 255, 255, 255), Green = new Color32(60, 220, 90, 255), Red = new Color32(255, 60, 60, 255),
            Blue = new Color32(80, 160, 255, 255), Orange = new Color32(255, 150, 40, 255), Purple = new Color32(190, 110, 255, 255),
            Teal = new Color32(60, 220, 220, 255), Magenta = new Color32(255, 80, 220, 255), Cyan = new Color32(60, 230, 255, 255), Dim = new Color32(200, 200, 200, 90),
            PlotProduction = new Color32(80, 150, 255, 140), PlotDefence = new Color32(255, 90, 90, 140), PlotIntel = new Color32(190, 110, 255, 140);

        /// <summary>The colour of a blueprint in a state (the panel's legend uses the same).</summary>
        public static Color32 ColourOf(AiBlueprintState state) => state switch
        {
            AiBlueprintState.WaitingMoney => Grey,
            AiBlueprintState.WaitingBuilder => Yellow,
            AiBlueprintState.BuilderOnWay => White,
            AiBlueprintState.Building => Green,
            _ => Red,
        };

        /// <summary>Draws a snapshot (static and pure, for tests).</summary>
        public static void DrawSnapshot(AiDebugSnapshot s, OverlayCanvas canvas)
        {
            foreach (int2 t in s.Corridor) canvas.Line((float2)t + 0.2f, (float2)t + 0.8f, Dim);
            foreach (var (anchor, size, kind, taken) in s.Plots)
            {
                int2 lo = Footprint.Start(anchor, size);
                Box(canvas, lo, lo + size, kind == "Defence" ? PlotDefence : kind == "Intel" ? PlotIntel : PlotProduction);
                if (!taken) canvas.Line((float2)lo, (float2)(lo + size), kind == "Defence" ? PlotDefence : kind == "Intel" ? PlotIntel : PlotProduction);
            }
            foreach (AiDebugBlueprint b in s.Blueprints)
            {
                // The blueprint's anchor is its footprint's centre tile (as a plot's), not its lower corner.
                int2 size = math.max(b.Size, new int2(1, 1));
                float2 lo = Footprint.Start(b.Anchor, size), hi = lo + size;
                Box(canvas, lo, hi, ColourOf(b.State));
                if (b.State == AiBlueprintState.Cancelled) canvas.Line(lo, hi, Red); // crossed out
            }
            foreach (AiDebugFootprint f in s.Planned) Box(canvas, f.Lo, f.Lo + f.Size, Cyan); // planned, not yet placed
            foreach (AiDebugFootprint f in s.Hallucinated) Box(canvas, f.Lo, f.Lo + f.Size, Magenta); // hollow: believed, not so
            foreach (AiDebugLane l in s.Lanes)
                canvas.Line(l.Spot, l.Spot + l.Dir * (4f + 12f * math.saturate(l.Score)), Orange);
            foreach (AiDebugMark m in s.Marks)
            {
                Color32 c = m.Kind switch
                {
                    "target" => Red, "gather" => Blue, "post" => Purple, "raid" => Orange, "breach" => Red, "expansion" => Teal, "alarm" => Red, "plan" => Yellow,
                    "goal" => White, "force" => Green, "forecast" => Orange, "claim" => Teal, "wall" => Grey, "wallgap" => Red, "minerplan" => Cyan, "wallplan" => Grey, _ => White,
                };
                Circle(canvas, m.At, math.max(0.5f, m.Radius), c);
            }
            foreach (var (from, to, kind) in s.Links)
                canvas.Line(from, to, kind == "raid" ? Orange : kind == "attack" ? Red : kind == "respond" ? Purple : kind == "force" ? Green : kind == "step" ? Yellow : kind == "forecast" ? Orange : kind == "wall" ? Grey : kind == "ally" ? Teal : White);
        }

        private static void Box(OverlayCanvas c, int2 lo, int2 hi, Color32 col) => Box(c, (float2)lo, (float2)hi, col);

        private static void Box(OverlayCanvas c, float2 lo, float2 hi, Color32 col)
        {
            c.Line(lo, new float2(hi.x, lo.y), col);
            c.Line(new float2(hi.x, lo.y), hi, col);
            c.Line(hi, new float2(lo.x, hi.y), col);
            c.Line(new float2(lo.x, hi.y), lo, col);
        }

        private static void Circle(OverlayCanvas c, float2 at, float r, Color32 col)
        {
            const int n = 20;
            for (int i = 0; i < n; i++)
            {
                float a0 = i * 2f * math.PI / n, a1 = (i + 1) * 2f * math.PI / n;
                c.Line(at + r * new float2(math.cos(a0), math.sin(a0)), at + r * new float2(math.cos(a1), math.sin(a1)), col);
            }
        }
    }
}
