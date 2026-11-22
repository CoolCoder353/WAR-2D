using System.Collections.Generic;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Fills an <see cref="AiDebugSnapshot"/> from a brain after its think (v0.21 part 2 §3.2–3.3): its blueprints by state,
    /// its HQ, gathering point, attack target, breach, posts, raids, expansions and threat lanes, and the panel's rows.
    /// Dev only: called only while the brain's debug is on.
    /// </summary>
    public static class AiDebugView
    {
        private static readonly List<int2> points = new List<int2>(8);
        private static readonly List<(int2 site, int units)> posts = new List<(int2, int)>(4);

        public static void Fill(AiBrain brain, AiDebugSnapshot into)
        {
            into.Clear();
            AiContext ai = brain.Context;
            AiState state = ai.State;
            TeamView view = ai.View;
            ArmyManager army = brain.Manager<ArmyManager>();
            into.Header = $"AI {brain.Owner} · {ai.StyleName}";

            // ---- the panel's rows ----
            into.Rows.Add(("style", ai.StyleName.ToString()));
            into.Rows.Add(("strategy", $"{state.Strategy} for {ai.Now - state.StrategySince:0} s: {state.StrategyReason}"));
            into.Rows.Add(("playing", $"{state.PlayingSeconds:0} s"));
            if (army != null) into.Rows.Add(("army", $"{army.Mode}{(army.Mode == ArmyMode.Attack ? $" → {army.Target.x},{army.Target.y}" : "")}"));
            into.Rows.Add(("free", $"{state.Free:0}"));
            into.Rows.Add(("income / upkeep", $"{state.Income:0} / {state.Upkeep:0} per s"));
            into.Rows.Add(("Builders", $"{state.IdleBuilders.Count} idle of {state.Builders.Count}"));
            into.Rows.Add(("blueprints", state.Blueprints.Count.ToString()));
            into.Rows.Add(("budget", $"{ai.Budget.Tokens:0.0} tokens, {ai.Budget.Pending} waiting"));
            var cancels = new System.Text.StringBuilder();
            foreach (KeyValuePair<AiCancelReason, int> c in ai.Cancels) cancels.Append(cancels.Length > 0 ? ", " : "").Append(c.Key).Append(' ').Append(c.Value);
            into.Rows.Add(("cancels", cancels.Length > 0 ? cancels.ToString() : "none"));
            if (army != null && army.BreachStatus.Length > 0) into.Rows.Add(("breach", army.BreachStatus));
            var exp = ExpansionPackages.Readout(ai);
            into.Rows.Add(("expansions", $"{exp.turreted} of {exp.held} held have a turret"));
            if (ai.Alarms != null) into.Rows.Add(("alarms", $"{ai.Alarms.Open.Count} open, {ai.Alarms.Opened} so far"));
            ai.Timeline.Describe(into.Timeline);

            if (view == null || !state.HasHq) return;

            // ---- the map ----
            brain.Manager<BuilderManager>()?.BlueprintStates(ai, into.Blueprints);
            into.Marks.Add(new AiDebugMark { Kind = "hq", At = state.Home, Radius = ai.Config.Play.BaseRadius, Label = "base" });
            if (state.HasGatherPoint) into.Marks.Add(new AiDebugMark { Kind = "gather", At = (float2)state.GatherPoint + 0.5f, Radius = 2f, Label = "gather" });
            if (army != null)
            {
                if (army.Mode == ArmyMode.Attack)
                {
                    float2 target = (float2)army.Target + 0.5f;
                    into.Marks.Add(new AiDebugMark { Kind = "target", At = target, Radius = 3f, Label = "target" });
                    into.Links.Add((state.HasGatherPoint ? (float2)state.GatherPoint + 0.5f : state.Home, target, "attack"));
                }
                foreach (int2 t in army.Breach) into.Marks.Add(new AiDebugMark { Kind = "breach", At = (float2)t + 0.5f, Radius = 0.6f, Label = "breach" });
            }
            posts.Clear();
            brain.Manager<PostManager>()?.Positions(posts);
            foreach (var (site, units) in posts)
                into.Marks.Add(new AiDebugMark { Kind = "post", At = (float2)site + 0.5f, Radius = ai.Config.Warpath.PostRadius, Label = $"post ({units})" });
            points.Clear();
            brain.Manager<RaidManager>()?.Targets(points);
            foreach (int2 t in points)
            {
                into.Marks.Add(new AiDebugMark { Kind = "raid", At = (float2)t + 0.5f, Radius = 2f, Label = "raid" });
                into.Links.Add((state.Home, (float2)t + 0.5f, "raid"));
            }
            EconomyManager economy = brain.Manager<EconomyManager>();
            if (economy != null)
                foreach (int r in economy.Claimed)
                {
                    if (r < 0 || r >= view.Regions.Length) continue;
                    AiRegion region = view.Regions[r];
                    into.Marks.Add(new AiDebugMark { Kind = "expansion", At = (float2)region.Centre + 0.5f, Radius = region.Radius, Label = state.HeldExpansions.Contains(r) ? "held" : "claimed" });
                }
            foreach (BaseLayout l in ai.Layouts.All)
            {
                foreach (Plot p in l.Plots)
                    if (!p.Dropped) into.Plots.Add((p.Anchor, p.Size, p.Kind.ToString(), state.Placement.IsUsed(p.Anchor)));
                foreach (int2 t in l.Corridor) into.Corridor.Add(t);
            }
            if (ai.Alarms != null)
                foreach (AlarmManager.Alarm a in ai.Alarms.Open)
                {
                    into.Marks.Add(new AiDebugMark { Kind = "alarm", At = a.At, Radius = ai.Config.Defence.AlarmRadius, Label = $"alarm {a.Id} ({a.Responders.Count})" });
                    foreach (int id in a.Responders)
                        foreach (AiUnit u in view.OwnUnits) if (u.Id == id) { into.Links.Add((u.Position, a.At, "respond")); break; }
                }
            for (int k = 0; k < ai.Timeline.Items.Count; k++)
            {
                Timeline.Item it = ai.Timeline.Items[k];
                into.Marks.Add(new AiDebugMark { Kind = "plan", At = (float2)it.Want.Near + 0.5f, Radius = 1f, Label = $"{k + 1}. {it.Want.Type}" });
            }
            float top = 0f;
            foreach (float w in state.DefenceWeights) top = math.max(top, w);
            for (int s = 0; s < state.DefenceSpots.Count && s < state.DefenceDirs.Count; s++)
            {
                float w = s < state.DefenceWeights.Count ? state.DefenceWeights[s] : 1f;
                into.Lanes.Add(new AiDebugLane { Spot = state.DefenceSpots[s], Dir = state.DefenceDirs[s], Score = top > 0f ? w / top : 1f });
            }
        }
    }
}
