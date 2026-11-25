using System;
using Config;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// One AI player's brain (v0.14): each think it learns its <see cref="TeamView"/> into the <see cref="Blackboard"/>,
    /// asks every manager for proposals, and spends its <see cref="ActionBudget"/> on them, highest priority first.
    /// It acts only through <see cref="AiAction.Execute"/> (that is, <see cref="PlayerActions"/>).
    /// </summary>
    public sealed class AiBrain : IAiBrain, IAiBrainStatus, IAiBrainDebug
    {
        private readonly IAiManager[] managers;

        /// <param name="managers">The managers in order (null: the standard set).</param>
        /// <param name="seed">The seat's variation seed (AI overhaul §6.1); 0 plays the styles as configured (tests).</param>
        public AiBrain(int owner, AiDifficulty difficulty, AiStyle style, AiConfig config, IAiManager[] managers = null, GameConfigData game = null, uint seed = 0)
        {
            game ??= ConfigLoader.LoadConfig();
            this.config = config;
            Owner = owner;
            Difficulty = config.GetDifficulty(difficulty);
            Dice = new AiDice(seed, Difficulty.Mistakes, config.Policy.SlipSeconds, config.Policy.Mistakes);
            Variation = new AiVariation(Dice, config.Policy);
            foreach (AiStyle s in PlayedStyles) styles[s] = Variation.Apply(config.GetStyle(s));
            AiStyle start = style == AiStyle.Random ? AiStyle.Balanced : style;
            Style = styles[start];
            Budget = new ActionBudget(Difficulty.ActionsPerMinute, config.Brain.BudgetBurstSeconds, config.Brain.ProposalWaitSeconds, config.Policy.EconomyShare);
            Board = new Blackboard(owner, Difficulty.ReactionSeconds, config.Brain, config.Brain.ArmyMemorySeconds * Difficulty.ArmyMemoryScale);
            Context = new AiContext(owner, Difficulty, start, Style, config, game, Board, Budget, Dice, Variation);
            Context.SwitchStyle = SetStyle;
            this.managers = managers ?? StandardManagers();
            // v0.21 part 3 §4: the goal planner it runs is the one every manager proposes to (a fresh one without it).
            foreach (IAiManager m in this.managers) if (m is GoalPlanner g) Context.Goals = g;
            // v0.21.3 §6.1: the commander it runs drives every manager that carries out steps.
            foreach (IAiManager m in this.managers)
            {
                if (m is not CommanderManager commander) continue;
                Context.Commander = commander;
                foreach (IAiManager e in this.managers) if (e is IStepExecutor executor) commander.Register(executor);
                break;
            }
            Context.Brain = this;
            managerNames = new string[this.managers.Length];
            managerTicks = new long[this.managers.Length];
            for (int i = 0; i < this.managers.Length; i++) managerNames[i] = this.managers[i].GetType().Name.Replace("Manager", "");
            Context.Log = new AiLog(config.Planner.LogSize);
            Budget.Dropped = (action, key, priority) =>
            {
                if (action.Kind == AiActionKind.PlaceBuilding) PlaceDropped++;
                droppedByKind[(int)action.Kind]++;
                if (action.Kind == AiActionKind.PlaceWall) Context.WallOutcome?.Invoke(action, false);
                Context.Log.Add(Context.Now, AiLogKind.Dropped, "Budget", key, action.Tile, () => $"{action.Kind} (priority {priority:0.#}) waited too long");
            };
            Execute = action => action.Execute(Owner);
            take = action =>
            {
                bool accepted = Execute(action);
                if (action.Kind == AiActionKind.PlaceBuilding) { if (accepted) PlaceAccepted++; else PlaceRefused++; }
                takenByKind[(int)action.Kind]++;
                if (action.Kind == AiActionKind.PlaceWall && accepted) Context.WallOutcome?.Invoke(action, true);
                Context.State.OnExecuted(action, accepted);
                return accepted;
            };
        }

        private readonly Func<AiAction, bool> take;
        private readonly AiConfig config;
        private readonly System.Collections.Generic.Dictionary<AiStyle, AiStyleConfig> styles = new System.Collections.Generic.Dictionary<AiStyle, AiStyleConfig>();

        /// <summary>The styles a brain can play (and switch between).</summary>
        public static readonly AiStyle[] PlayedStyles = { AiStyle.Rusher, AiStyle.Turtle, AiStyle.Expander, AiStyle.Balanced };

        /// <summary>A brain for a seat at match start (its style resolved), from the loaded config.</summary>
        public static AiBrain For(AiSeat seat) => new AiBrain(seat.OwnerId, seat.Difficulty, seat.ResolvedStyle, ConfigLoader.LoadConfig().Ai, seed: seat.VariationSeed);

        /// <summary>A brain for <paramref name="seat"/> that plays <paramref name="ai"/> (a bench champion) instead of the loaded config.</summary>
        public static AiBrain ForWith(AiSeat seat, AiConfig ai) => new AiBrain(seat.OwnerId, seat.Difficulty, seat.ResolvedStyle, ai, seed: seat.VariationSeed);

        /// <summary>Its random stream and its per-match variation.</summary>
        public AiDice Dice { get; private set; }
        public AiVariation Variation { get; }

        /// <summary>Plays another style from now on (its varied copy; AI overhaul §4.4). Everything built stays.</summary>
        public void SetStyle(AiStyle style)
        {
            if (!styles.TryGetValue(style, out AiStyleConfig s)) return;
            Style = s;
            Context.Style = s;
            Context.StyleName = style;
        }

        /// <summary>The managers every brain runs, in the order they propose (spec §5.3; v0.21.3 §6.1: the commander first).</summary>
        public static IAiManager[] StandardManagers() => new IAiManager[]
        {
            new CommanderManager(), new OpeningManager(), new StrategyManager(), new GoalPlanner(), new EconomyManager(), new SpendingManager(), new BuilderManager(), new ProductionManager(),
            new ScoutingManager(), new ForecastManager(), new AllyManager(), new ForceCommander(), new RaidManager(), new PostManager(), new AlarmManager(), new ArmyManager(), new DiplomacyManager(), new ConcedeManager(),
        };

        public int Owner { get; }
        public AiDifficultyConfig Difficulty { get; private set; }

        /// <summary>
        /// Tests and the bench: re-resolve this brain at other dials (rebuilds its dice; the action budget follows the new
        /// speed). Its style variation, reaction delay and army memory stay as made.
        /// </summary>
        internal void SetDials(float speed, float mistakes)
        {
            Difficulty = AiPolicy.Resolve(config.Policy, new AiDialsConfig { Speed = speed, Mistakes = mistakes }, config.Brain, config.Commander);
            Dice = new AiDice(Dice.Seed, Difficulty.Mistakes, config.Policy.SlipSeconds, config.Policy.Mistakes);
            Budget.SetRate(Difficulty.ActionsPerMinute, config.Brain.BudgetBurstSeconds);
            Context.Difficulty = Difficulty;
            Context.Dice = Dice;
        }
        /// <summary>The style it plays now.</summary>
        public AiStyleConfig Style { get; private set; }
        public ActionBudget Budget { get; }
        public Blackboard Board { get; }
        public AiContext Context { get; }

        /// <summary>Takes an action (by default through <see cref="PlayerActions"/>; tests count them instead).</summary>
        public Func<AiAction, bool> Execute;

        /// <summary>Resources its income earned while the match was playing (v0.21 phase 0: how much of it it spent; dev reads).</summary>
        public double Earned { get; private set; }
        private double lastViewTime = double.NaN;

        /// <summary>Thinks so far.</summary>
        public int Thinks { get; private set; }

        public float ThinkSeconds => Difficulty.ThinkSeconds;

        /// <summary>The manager of a type in this brain, or null.</summary>
        public T Manager<T>() where T : class, IAiManager
        {
            foreach (IAiManager m in managers) if (m is T t) return t;
            return null;
        }

        /// <summary>What it is doing, for the control API's <c>aistate</c> (dev only).</summary>
        public System.Collections.Generic.Dictionary<string, object> Status()
        {
            AiState s = Context.State;
            ArmyManager army = Manager<ArmyManager>();
            var units = new System.Collections.Generic.Dictionary<string, int>();
            for (int t = 1; t < s.UnitCount.Length; t++) if (s.UnitCount[t] > 0) units[((UnitType)t).ToString()] = s.UnitCount[t];
            var buildings = new System.Collections.Generic.Dictionary<string, int>();
            for (int t = 1; t < s.BuildingCount.Length; t++) if (s.BuildingCount[t] > 0) buildings[((BuildingType)t).ToString()] = s.BuildingCount[t];
            return new System.Collections.Generic.Dictionary<string, object>
            {
                ["thinks"] = Thinks, ["actions"] = Budget.Spent, ["accepted"] = Budget.Accepted, ["waiting"] = Budget.Pending,
                ["openingDone"] = s.OpeningDone, ["playing"] = s.PlayingSeconds, ["incomeEst"] = s.Income, ["upkeepEst"] = s.Upkeep,
                ["units"] = units, ["buildings"] = buildings,
                ["army"] = army != null ? army.Mode.ToString() : "", ["attacks"] = army?.Attacks ?? 0, ["group"] = army?.Group.Count ?? 0,
                ["target"] = army != null ? $"{army.Target.x},{army.Target.y} (owner {army.TargetOwner}, building {army.TargetId})" : "",
                ["gather"] = $"{s.GatherPoint.x},{s.GatherPoint.y}", ["knownEnemyBuildings"] = Board.EnemyBuildings.Count,
                ["knownEnemyBases"] = Board.EnemyBases.Count, ["retreats"] = army?.Retreats ?? 0,
                ["conceded"] = Manager<ConcedeManager>()?.Conceded ?? false,
                ["scout"] = Manager<ScoutingManager>()?.Stops ?? "",
                ["armyLog"] = army != null ? army.Log.ToArray() : new string[0],
                ["blueprints"] = s.Blueprints.Count, ["idleBuilders"] = s.IdleBuilders.Count, ["requests"] = s.BuildRequests.Count,
                ["requestList"] = RequestList(s), ["free"] = s.Free,
                ["expansions"] = $"{Manager<EconomyManager>()?.Held ?? 0}/{Manager<EconomyManager>()?.Claimed.Count ?? 0}",
                // AI overhaul: what it plays now, what it learned and reacts to.
                ["style"] = Context.StyleName.ToString(),
                ["switches"] = Manager<StrategyManager>()?.Switches.ToArray() ?? new string[0],
                ["strategy"] = Manager<StrategyManager>()?.Reacting ?? "",
                ["caution"] = army?.Caution ?? 1f,
                ["trades"] = army != null ? army.Trades.ToArray() : new string[0],
                ["sieging"] = army?.Sieging ?? false,
                ["raids"] = Manager<RaidManager>()?.Raids ?? 0,
                ["raiding"] = Manager<RaidManager>()?.Active ?? false,
                ["banked"] = s.Banked,
                ["slips"] = Dice.Total,
                ["killed"] = Board.EnemyLost,
                ["lost"] = Board.OwnLost,
                ["enemyGuess"] = Guesses(),
                // v0.21 phase 0: the idle army clock, give-ups and what its income earned.
                ["idleArmy"] = army?.IdleArmySeconds ?? 0.0,
                ["giveUps"] = army?.GiveUps ?? 0,
                ["earned"] = Earned,
                ["reach"] = Context.Reach != null ? $"v{Context.Reach.Version} {Context.Reach.Components} parts{(Context.Reach.Pending ? " relabelling" : "")}" : "",
                ["breach"] = army?.BreachStatus ?? "",
                ["idle"] = army?.Idle ?? 0.0,
                ["posts"] = Manager<PostManager>()?.Sites ?? "",
                ["raidsOut"] = Manager<RaidManager>()?.Out ?? 0,
                ["axes"] = Axes(),
                ["fortify"] = s.Fortify,
                ["forward"] = string.Join(",", s.ForwardRegions),
                ["forwardStarted"] = Manager<SpendingManager>()?.ForwardBasesStarted ?? 0,
                ["postsTaken"] = Manager<PostManager>()?.Taken ?? 0,
                ["breaches"] = army?.BreachesStarted ?? 0,
                ["managerMs"] = ManagerMs(),
                ["builderPartsMs"] = BuilderParts(),
                ["cancels"] = CancelCounts(),
                ["unstarted"] = Unstarted(),
                ["waitFirstMean"] = WaitFirst(mean: true),
                ["waitFirstMax"] = WaitFirst(mean: false),
                ["oldRuleCancels"] = Manager<BuilderManager>()?.OldRuleCancels ?? 0,
                ["goals"] = GoalLines(), ["goalsStarted"] = Context.Goals.Started, ["goalsDone"] = Context.Goals.Finished, ["goalsDropped"] = Context.Goals.Dropped,
                ["goalDrops"] = GoalDrops(), ["goalStarts"] = GoalStarts(), ["holding"] = s.Holding,
                ["timeline"] = TimelineLines(), ["layouts"] = Context.Layouts.All.Count, ["layoutsDrawn"] = Context.Layouts.Drawn,
                ["expansionsTurreted"] = ExpansionPackages.Readout(Context).turreted, ["expansionsHeld"] = ExpansionPackages.Readout(Context).held,
                ["claimToTurret"] = Round(ExpansionPackages.Readout(Context).claimToTurret),
                ["alarmsOpened"] = Manager<AlarmManager>()?.Opened ?? 0, ["alarmsOpen"] = Manager<AlarmManager>()?.Open.Count ?? 0,
                ["alarmResponse"] = Round(Mean(Manager<AlarmManager>()?.ResponseSum ?? 0, Manager<AlarmManager>()?.Responses ?? 0)),
                ["alarmArrival"] = Round(Mean(Manager<AlarmManager>()?.ArrivalSum ?? 0, Manager<AlarmManager>()?.Arrivals ?? 0)),
                ["need"] = army != null ? army.Need(Context) : 0f,
                ["part3"] = Part3(),
            };
        }

        /// <summary>
        /// Keeps its reach map (v0.21 §3) on the ground it knows: built at once from its first view of the map, then
        /// relabelled over thinks after a tile it knows changes (dug, walled, a wall destroyed). Cached answers last one think
        /// (a wall's health moves).
        /// </summary>
        private void UpdateReach(TeamView view)
        {
            if (view.Width <= 0 || view.Height <= 0 || view.Tiles.Length != view.Width * view.Height) return;
            ReachMap reach = Context.Reach;
            if (reach == null || reach.Width != view.Width || reach.Height != view.Height)
            {
                Context.Reach = reach = new ReachMap(view.Width, view.Height, Context.Config.Reach.TilesPerThink);
                reach.Rebuild(view.Tiles);
                return;
            }
            if (view.TerrainChanged.Count > 0) reach.MarkDirty();
            reach.ForgetAnswers();
            reach.Step(view.Tiles);
        }

        /// <summary>v0.21 part 3 §14: the commander's readouts for <c>aistate</c> and the bench.</summary>
        private System.Collections.Generic.Dictionary<string, object> Part3()
        {
            AiState s = Context.State;
            EconomyManager eco = Manager<EconomyManager>();
            BuilderManager builder = Manager<BuilderManager>();
            ForceCommander forces = Manager<ForceCommander>();
            ForecastManager forecast = Manager<ForecastManager>();
            AllyManager allies = Manager<AllyManager>();
            ArmyManager army = Manager<ArmyManager>();
            ProductionManager production = Manager<ProductionManager>();
            // How developed its expansions are at the end: Miners on held expansions, producers on its forward bases.
            int expansionMiners = 0, forwardProducers = 0;
            int expandRunning = 0;
            foreach (Goal g in Context.Goals.All) if (g.Running && g.Kind == GoalKind.Expand) expandRunning++;
            if (Context.View?.Regions != null)
            {
                foreach (int r in s.HeldExpansions)
                    if (r >= 0 && r < Context.View.Regions.Length)
                        expansionMiners += s.CountNear(BuildingType.Miner, Context.View.Regions[r].Centre, Context.View.Regions[r].Radius + 4f);
                foreach (int r in s.ForwardRegions)
                    if (r >= 0 && r < Context.View.Regions.Length)
                    {
                        float reach = Context.View.Regions[r].Radius + 8f;
                        forwardProducers += s.CountNear(BuildingType.Barracks, Context.View.Regions[r].Centre, reach)
                            + s.CountNear(BuildingType.HeavyFactory, Context.View.Regions[r].Centre, reach)
                            + s.CountNear(BuildingType.SiegeWorkshop, Context.View.Regions[r].Centre, reach);
                    }
            }
            var formed = new System.Collections.Generic.Dictionary<string, int>();
            if (forces != null) foreach (var kv in forces.Formed) formed[kv.Key.ToString()] = kv.Value;
            return new System.Collections.Generic.Dictionary<string, object>
            {
                ["goalsStarted"] = Context.Goals.Started, ["goalsDone"] = Context.Goals.Finished, ["goalsDropped"] = Context.Goals.Dropped,
                ["goalDrops"] = GoalDrops(), ["goalStarts"] = GoalStarts(),
                ["builders"] = s.Builders.Count, ["builderTarget"] = s.BuilderTarget, ["claimedBuilders"] = s.ClaimedBuilders.Count,
                ["expansionsStarted"] = eco?.ExpansionsStarted ?? 0, ["expansionsBuilt"] = eco?.ExpansionsBuilt ?? 0, ["expansionsDropped"] = eco?.ExpansionsDropped ?? 0, ["expansionsLost"] = eco?.ExpansionsLost ?? 0, ["expansionGoalsRunning"] = expandRunning, ["eliminated"] = !s.HasHq,
                ["expansionsHeldNow"] = s.HeldExpansions.Count, ["expansionMiners"] = expansionMiners, ["forwardBasesNow"] = s.ForwardRegions.Count, ["forwardProducers"] = forwardProducers,
                ["startToPackage"] = eco != null && eco.ExpansionsBuilt > 0 ? System.Math.Round(eco.StartToPackageSum / eco.ExpansionsBuilt, 1) : -1.0,
                ["wallsWanted"] = builder?.WallsWanted ?? 0, ["wallsFinished"] = builder?.WallsFinished ?? 0, ["wallTilesMissing"] = builder?.WallTilesMissing ?? 0, ["wallTilesUnbuilt"] = builder?.WallTilesUnbuilt ?? 0, ["wallTilesBlocked"] = builder?.WallTilesBlocked ?? 0, ["wallsOverdue"] = builder?.WallsOverdue ?? 0, ["wallsOverduePeak"] = builder?.WallsOverduePeak ?? 0,
                ["wallsRemoved"] = builder?.WallsRemoved ?? 0, ["wallsRebuilt"] = builder?.RebuiltWalls ?? 0,
                ["wallTilesRetried"] = builder?.WallTilesRetried ?? 0, ["wallOrdersDropped"] = builder?.WallOrdersDropped ?? 0, ["wallBlueprintsRested"] = builder?.WallBlueprintsRested ?? 0, ["wallTilesRefused"] = builder?.WallTilesRefused ?? 0, ["wallTilesUnseen"] = builder?.WallTilesUnseen ?? 0, ["wallLooks"] = builder?.WallLooks ?? 0, ["wallBuildersEarly"] = builder?.WallBuildersEarly ?? 0, ["wallsKeptByGrace"] = builder?.WallsKeptByGrace ?? 0,
                ["forcesFormed"] = formed, ["forcesNow"] = forces?.Run.Count ?? 0, ["pincersTimed"] = forces?.PincersTimed ?? 0, ["idleForceSeconds"] = forces?.IdleForceSeconds ?? 0.0,
                ["forecastsMade"] = forecast?.Made ?? 0, ["forecastHits"] = forecast?.Hits ?? 0, ["forecastAttacks"] = forecast?.Attacks ?? 0, ["forecastsPassed"] = forecast?.Passed ?? 0,
                ["forecastLead"] = forecast != null && forecast.Hits > 0 ? System.Math.Round(forecast.LeadSum / forecast.Hits, 1) : -1.0,
                ["controlActions"] = s.ControlActions, ["modelPicks"] = production?.ModelPicks ?? 0,
                ["repeatFailures"] = army?.RepeatFailures ?? 0, ["memoryEntries"] = army?.Memory.Entries ?? 0,
                ["allyHelp"] = allies?.HelpSent ?? 0, ["allyJoinedAi"] = allies?.JoinedAi ?? 0, ["allyJoinedHuman"] = allies?.JoinedHuman ?? 0, ["claimConflicts"] = allies?.ClaimConflicts ?? 0, ["placeAccepted"] = PlaceAccepted, ["placeRefused"] = PlaceRefused, ["placeDropped"] = PlaceDropped, ["takenByKind"] = ByKind(takenByKind), ["droppedByKind"] = ByKind(droppedByKind), ["requestOutcomes"] = Manager<BuilderManager>()?.RequestOutcomes() ?? "",
                ["allies"] = allies?.Allies.Count ?? 0,
                // 2026-11-23: the army's new rules, the forecasts' trust, repeated orders skipped, and each manager's mean ms a think.
                ["stragglers"] = army?.Stragglers ?? 0, ["bleedRetreats"] = army?.BleedRetreats ?? 0,
                ["repeatOrdersSkipped"] = Context.RepeatOrdersSkipped, ["forecastTrusted"] = forecast != null && forecast.Trusted(Context),
                ["managerMs"] = ManagerMs(),
            };
        }

        private string[] GoalLines()
        {
            var lines = new System.Collections.Generic.List<string>(8);
            Context.Goals.Describe(lines);
            return lines.ToArray();
        }

        private System.Collections.Generic.Dictionary<string, int> GoalDrops()
        {
            var d = new System.Collections.Generic.Dictionary<string, int>();
            foreach (var kv in Context.Goals.Drops) d[kv.Key.ToString()] = kv.Value;
            return d;
        }

        private System.Collections.Generic.Dictionary<string, string> GoalStarts()
        {
            var d = new System.Collections.Generic.Dictionary<string, string>();
            foreach (var kv in Context.Goals.StartedByKind)
            {
                Context.Goals.DoneByKind.TryGetValue(kv.Key, out int done);
                d[kv.Key.ToString()] = $"{kv.Value}/{done}";
            }
            return d;
        }

        private string Axes()
        {
            var sb = new System.Text.StringBuilder();
            int n = 0;
            foreach (ThreatAxes.Axis a in Board.Axes.Axes)
            {
                if (n++ >= 4) break;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(a.Region).Append('/').Append(a.Lane).Append(':').Append(a.Score.ToString("F2"));
            }
            return sb.ToString();
        }

        private string Guesses()
        {
            var sb = new System.Text.StringBuilder();
            foreach (EnemyModel m in Board.Models.Values) { if (sb.Length > 0) sb.Append(','); sb.Append(m.Owner).Append(':').Append(m.Guess); }
            return sb.ToString();
        }

        private static string RequestList(AiState s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (BuildRequest r in s.BuildRequests) { if (sb.Length > 0) sb.Append(','); sb.Append(r.Type); if (s.IsSaturated(r.Key)) sb.Append("(full)"); }
            foreach (UnitRequest r in s.UnitRequests) { if (sb.Length > 0) sb.Append(','); sb.Append('u').Append(r.Type); }
            return sb.ToString();
        }

        /// <summary>Building placements: taken and accepted by the game, taken and refused, dropped by the action budget (waited too long).</summary>
        public int PlaceAccepted, PlaceRefused, PlaceDropped;
        private readonly int[] takenByKind = new int[32], droppedByKind = new int[32];

        /// <summary>Actions taken and dropped by kind (dev reads: what spends its action budget).</summary>
        private string ByKind(int[] counts)
        {
            var sb = new System.Text.StringBuilder();
            for (int k = 0; k < counts.Length; k++)
                if (counts[k] > 0) sb.Append(sb.Length > 0 ? " " : "").Append((AiActionKind)k).Append('=').Append(counts[k]);
            return sb.ToString();
        }

        public void Think(TeamView view)
        {
            if (view == null) return;
            Thinks++;
            Context.View = view;
            Budget.Refill(view.Time);
            Context.Attentive = !Context.Mistake(AiMistake.Skip, "army micro", windowed: false); // a mistake: this think skips its army micro
            long b0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Board.Observe(view);
            if (view.State == GameState.Playing && !double.IsNaN(lastViewTime)) Earned += view.Income * (view.Time - lastViewTime);
            lastViewTime = view.Time;
            UpdateReach(view);
            Context.State.Update(view);
            Board.UpdateModels(view, Context.State.PlayingSeconds, Context.Policy, Context.Game);
            Context.Beliefs.Refresh(Context);
            brainTicks += System.Diagnostics.Stopwatch.GetTimestamp() - b0;
            for (int i = 0; i < managers.Length; i++)
            {
                IAiManager manager = managers[i];
                Context.ArmyPool = manager is ArmyManager || manager is ScoutingManager || manager is RaidManager || manager is PostManager || manager is AlarmManager || manager is ForceCommander;
                Context.Manager = managerNames[i];
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                manager.Think(Context);
                managerTicks[i] += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            }
            Context.ArmyPool = false;
            Context.Manager = "";
            Budget.Spend(view.Time, take);
            if (DebugEnabled)
            {
                snapshot ??= new AiDebugSnapshot();
                AiDebugView.Fill(this, snapshot);
                snapshot.Time = view.Time;
            }
        }

        /// <summary>v0.21 part 3 §14: the panel's sections beyond Goals (each part adds its own lines).</summary>
        internal void FillSections(AiDebugSnapshot into)
        {
            var lines = new System.Collections.Generic.List<string>(16);
            foreach (IAiManager m in managers)
            {
                if (m is not IAiSections sections) continue;
                lines.Clear();
                string title = sections.Describe(Context, lines);
                foreach (string l in lines) into.Sections.Add((title, l));
            }
        }

        private string[] TimelineLines()
        {
            var lines = new System.Collections.Generic.List<string>();
            Context.Timeline.Describe(lines);
            return lines.ToArray();
        }

        private static double Mean(double sum, int n) => n > 0 ? sum / n : double.NaN;

        private static double Round(double v) => double.IsNaN(v) ? -1 : System.Math.Round(v, 1);

        private System.Collections.Generic.Dictionary<string, int> CancelCounts()
        {
            var d = new System.Collections.Generic.Dictionary<string, int>();
            foreach (var e in Context.Cancels) d[e.Key.ToString()] = e.Value;
            return d;
        }

        private System.Collections.Generic.List<object> Unstarted()
        {
            var raw = new System.Collections.Generic.List<(int id, BuildingType type, double waited)>();
            Manager<BuilderManager>()?.Unstarted(Context, raw);
            var list = new System.Collections.Generic.List<object>();
            foreach (var u in raw) list.Add(new System.Collections.Generic.Dictionary<string, object> { ["id"] = u.id, ["type"] = u.type.ToString(), ["waited"] = System.Math.Round(u.waited, 1) });
            return list;
        }

        private double WaitFirst(bool mean)
        {
            BuilderManager b = Manager<BuilderManager>();
            if (b == null || b.WaitFirstCount == 0) return 0;
            return System.Math.Round(mean ? b.WaitFirstSum / b.WaitFirstCount : b.WaitFirstMax, 1);
        }

        private readonly string[] managerNames;
        private System.Collections.Generic.Dictionary<string, double> BuilderParts()
        {
            var d = new System.Collections.Generic.Dictionary<string, double>();
            BuilderManager b = Manager<BuilderManager>();
            if (b != null && Thinks > 0) foreach (var e in b.PartMs) d[e.Key] = System.Math.Round(e.Value / Thinks, 3);
            return d;
        }

        private long[] managerTicks;
        private long brainTicks;

        /// <summary>Mean milliseconds per think spent in each manager so far (dev reads, for the perf gate's AI part).</summary>
        private System.Collections.Generic.Dictionary<string, double> ManagerMs()
        {
            var d = new System.Collections.Generic.Dictionary<string, double>();
            d["(view, reach, state)"] = Thinks > 0 ? System.Math.Round(brainTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Thinks, 3) : 0;
            for (int i = 0; i < managers.Length; i++)
                d[managerNames[i]] = Thinks > 0 ? System.Math.Round(managerTicks[i] * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Thinks, 3) : 0;
            return d;
        }
        private AiDebugSnapshot snapshot;

        /// <inheritdoc/>
        public bool DebugEnabled { get => Context.Log.Enabled; set => Context.Log.Enabled = value; }

        /// <inheritdoc/>
        public AiDebugSnapshot Snapshot => snapshot;

        /// <inheritdoc/>
        public void ReadLog(double since, AiLogKind? kind, int limit, System.Collections.Generic.List<AiLogLine> into) => Context.Log.Read(since, kind, limit, into);

        /// <inheritdoc/>
        public System.Collections.Generic.IReadOnlyDictionary<AiCancelReason, int> Cancels => Context.Cancels;
    }
}
