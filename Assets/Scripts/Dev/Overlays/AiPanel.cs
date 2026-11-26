// AiPanel.cs
using System.Collections.Generic;
using UnityEngine;

namespace WAR2D.Dev.Overlays
{
    /// <summary>
    /// v0.21 part 2 §3.3: the dev side panel for the AI the F10 layer shows (IMGUI, dev builds only, never a player's HUD):
    /// its header, state rows, its managers' sections, a colour legend for the blueprints, and its last log lines.
    /// </summary>
    public static class AiPanel
    {
        private const int LogLines = 30;
        private static readonly List<AiLogLine> lines = new List<AiLogLine>(LogLines);
        private static GUIStyle text, title, cancel;
        private static Texture2D shade;

        private static void Styles()
        {
            if (text != null) return;
            shade = new Texture2D(1, 1);
            shade.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.72f));
            shade.Apply();
            text = new GUIStyle(GUI.skin.label) { fontSize = 11, wordWrap = false, richText = false, clipping = TextClipping.Clip };
            text.normal.textColor = new Color(0.92f, 0.92f, 0.92f);
            title = new GUIStyle(text) { fontSize = 13, fontStyle = FontStyle.Bold };
            cancel = new GUIStyle(text);
            cancel.normal.textColor = new Color(1f, 0.45f, 0.45f);
        }

        /// <summary>Draws the panel for <paramref name="s"/> in <paramref name="area"/> (call from <c>OnGUI</c>).</summary>
        public static void Draw(AiDebugSnapshot s, IAiBrainDebug brain, Rect area)
        {
            Styles();
            GUI.DrawTexture(area, shade);
            GUILayout.BeginArea(new Rect(area.x + 8, area.y + 6, area.width - 16, area.height - 12));
            GUILayout.Label(s.Header + "   (F10 off · Shift+F10 next AI)", title);
            GUILayout.Space(4);
            foreach (var (name, value) in s.Rows)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(name, text, GUILayout.Width(110));
                GUILayout.Label(value, text);
                GUILayout.EndHorizontal();
            }
            string section = null;
            foreach (var (name, line) in s.Sections)
            {
                if (name != section)
                {
                    section = name;
                    GUILayout.Space(6);
                    GUILayout.Label(name, title);
                }
                GUILayout.Label(line, text);
            }
            GUILayout.Space(6);
            GUILayout.Label("Blueprints: yellow no Builder · white Builder coming · green building · red cancelled", text);
            GUILayout.Label("Plots: blue production · red defence · purple Radar/Jammer (crossed: free) · grey ticks: corridors", text);
            GUILayout.Label("Commander: objective rings white (Kind · method · value) · cyan outlines planned buildings not yet placed · yellow line force to its step", text);
            GUILayout.Label("Cyan ring \"Miner (region)\": near here, site not chosen · grey ring \"wall (centre)\": wall line to build · magenta hollow: a building it believes that isn't there", text);
            GUILayout.Label("Objectives white · forces green (lines to their task) · forecasts orange · ally claims teal · walls: grey line, red missing", text);
            GUILayout.Space(6);
            GUILayout.Label("Log", title);
            lines.Clear();
            brain.ReadLog(s.Time - 600, null, LogLines, lines);
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                AiLogLine l = lines[i];
                GUILayout.Label($"{l.Time,6:0} {l.Kind,-8} {l.Manager}: {l.Text}", l.Kind == AiLogKind.Cancel ? cancel : text);
            }
            GUILayout.EndArea();
        }
    }
}
