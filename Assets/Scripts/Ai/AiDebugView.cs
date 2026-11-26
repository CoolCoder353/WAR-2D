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
            brain.FillSections(into);
            FillMistakes(ai, into);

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
            // Posts and raids: the force commander's Post and Raid forces (a Strike objective's methods).
            ForceCommander forceCommander = brain.Manager<ForceCommander>();
            if (forceCommander != null)
                foreach (ForceGroup f in forceCommander.Groups)
                {
                    if (f.Objective == 0) continue;
                    if (f.Kind == ForceKind.Post && f.HasStation)
                        into.Marks.Add(new AiDebugMark { Kind = "post", At = (float2)f.Station + 0.5f, Radius = ai.Config.Warpath.PostRadius, Label = $"post ({f.Units.Count})" });
                    else if (f.Kind == ForceKind.Raid)
                    {
                        into.Marks.Add(new AiDebugMark { Kind = "raid", At = (float2)f.Target + 0.5f, Radius = 2f, Label = "raid" });
                        into.Links.Add((state.Home, (float2)f.Target + 0.5f, "raid"));
                    }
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
            BuilderManager builder = brain.Manager<BuilderManager>();
            if (builder != null)
                foreach (WallLine line in builder.WantedWallLines)
                    for (int i = 0; i < line.Tiles.Count; i++)
                    {
                        int2 t = line.Tiles[i];
                        bool built = view.TileAt(t) == TileType.PlayerWall;
                        into.Marks.Add(new AiDebugMark { Kind = built ? "wall" : "wallgap", At = (float2)t + 0.5f, Radius = 0.45f, Label = "" });
                    }
            if (ai.Alarms != null)
                foreach (AlarmManager.Alarm a in ai.Alarms.Open)
                {
                    into.Marks.Add(new AiDebugMark { Kind = "alarm", At = a.At, Radius = ai.Config.Defence.AlarmRadius, Label = $"alarm {a.Id} ({a.Responders.Count})" });
                    foreach (int id in a.Responders)
                        foreach (AiUnit u in view.OwnUnits) if (u.Id == id) { into.Links.Add((u.Position, a.At, "respond")); break; }
                }
            // v0.21 part 3 §14: forces (outline and a line to their task), forecasts, allies' claims.
            ForceCommander forces = brain.Manager<ForceCommander>();
            if (forces != null)
                foreach (ForceGroup f in forces.Groups)
                {
                    float2 c = 0f;
                    int n = 0;
                    foreach (AiUnit u in view.OwnUnits) if (f.Units.Contains(u.Id)) { c += u.Position; n++; }
                    if (n == 0) continue;
                    c /= n;
                    into.Marks.Add(new AiDebugMark { Kind = "force", At = c, Radius = 3f, Label = $"{f.Kind} {f.Id} ({n})" });
                    into.Links.Add((c, (float2)f.Target + 0.5f, "force"));
                }
            ForecastManager forecast = brain.Manager<ForecastManager>();
            if (forecast != null)
                foreach (AttackForecast f in forecast.Forecasts)
                {
                    into.Marks.Add(new AiDebugMark { Kind = "forecast", At = f.Spot, Radius = 4f, Label = $"{f.Owner} in {f.When - ai.Now:0} s ({f.Confidence:0.0})" });
                    into.Links.Add((f.Spot, state.Home, "forecast"));
                }
            foreach (int r in state.AllyClaims)
                if (r >= 0 && r < view.Regions.Length) into.Marks.Add(new AiDebugMark { Kind = "claim", At = (float2)view.Regions[r].Centre + 0.5f, Radius = view.Regions[r].Radius, Label = "ally's" });
            // v0.21.3 §10: the commander's running objectives where they are about (the "goal" mark kind the overlay draws).
            if (ai.Commander != null)
                foreach (Objective o in ai.Commander.All)
                    if (o.Running) into.Marks.Add(new AiDebugMark { Kind = "goal", At = (float2)o.At + 0.5f, Radius = 2.5f, Label = $"{o.Kind} · {(o.Plan != null ? o.Plan.Method.Name : "no method")} · {o.Value:0.00}" });
            FillCommanderMap(ai, state, view, forces, into);
            foreach (BelievedBuilding b in ai.Beliefs.Buildings)
                if (b.Stale) into.Hallucinated.Add(new AiDebugFootprint { Lo = Footprint.Start(b.Anchor, state.SizeOf(b.Type)), Size = state.SizeOf(b.Type) });
            float top = 0f;
            foreach (float w in state.DefenceWeights) top = math.max(top, w);
            for (int s = 0; s < state.DefenceSpots.Count && s < state.DefenceDirs.Count; s++)
            {
                float w = s < state.DefenceWeights.Count ? state.DefenceWeights[s] : 1f;
                into.Lanes.Add(new AiDebugLane { Spot = state.DefenceSpots[s], Dir = state.DefenceDirs[s], Score = top > 0f ? w / top : 1f });
            }
        }

        private static readonly Config.AiMistake[] MistakeKinds = (Config.AiMistake[])System.Enum.GetValues(typeof(Config.AiMistake));

        /// <summary>v0.21.3 §10: the panel's Mistakes section: counts by kind this minute and in all (the dice's own counters), and how many things it believes that aren't so.</summary>
        private static void FillMistakes(AiContext ai, AiDebugSnapshot into)
        {
            const string name = "Mistakes";
            foreach (Config.AiMistake k in MistakeKinds)
            {
                int total = ai.Dice.Mistakes(k);
                if (total > 0) into.Sections.Add((name, $"{k}: {ai.Dice.MistakesThisMinute(k, ai.Now)} this minute, {total} in all"));
            }
            into.Sections.Add((name, ai.Dice.Total == 0 ? "none so far" : $"total {ai.Dice.Total}"));
            int h = ai.Beliefs.Hallucinated;
            if (h > 0) into.Sections.Add((name, $"believes {h} thing{(h == 1 ? "" : "s")} that aren't so"));
        }

        /// <summary>v0.21.3 §10: the planned Place steps not yet placed (outlines) and a line from each force to its running step's place.</summary>
        private static void FillCommanderMap(AiContext ai, AiState state, TeamView view, ForceCommander forces, AiDebugSnapshot into)
        {
            if (ai.Commander == null) return;
            foreach (Objective o in ai.Commander.All)
            {
                if (!o.Running || o.Plan == null) continue;
                foreach (Step s in o.Plan.Steps)
                {
                    bool pending = s.State == StepState.Waiting || s.State == StepState.Due || s.State == StepState.Failed;
                    if (s.Kind == StepKind.Place && s.IsWall && pending)
                        into.Marks.Add(new AiDebugMark { Kind = "wallplan", At = (float2)s.At + 0.5f, Radius = 1f, Label = "wall (centre)" });
                    else if (s.Kind == StepKind.Place && s.Building == BuildingType.Miner && pending)
                        into.Marks.Add(new AiDebugMark { Kind = "minerplan", At = (float2)s.At + 0.5f, Radius = 2f, Label = "Miner (region)" });
                    else if (s.Kind == StepKind.Place && !s.IsWall && (s.State == StepState.Waiting || s.State == StepState.Due || s.State == StepState.Failed))
                    {
                        int2 size = state.SizeOf(s.Building);
                        into.Planned.Add(new AiDebugFootprint { Lo = Footprint.Start(s.At, size), Size = size });
                    }
                    else if (s.ForceId != 0 && s.State == StepState.Running && forces != null)
                        foreach (ForceGroup f in forces.Groups)
                        {
                            if (f.Id != s.ForceId) continue;
                            float2 c = 0f;
                            int n = 0;
                            foreach (AiUnit u in view.OwnUnits) if (f.Units.Contains(u.Id)) { c += u.Position; n++; }
                            if (n > 0) into.Links.Add((c / n, (float2)s.At + 0.5f, "step"));
                        }
                }
            }
        }
    }
}
