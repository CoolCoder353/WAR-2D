using System;
using Config;
using WAR2D.AiView;
using WAR2D.Dev.Logging;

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
            this.managers = managers ?? StandardManagers();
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
            managerFaults = new FaultLog[this.managers.Length];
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

        /// <summary>The managers every brain runs, in the order they propose (spec §5.3; v0.21.3 §6.1: the commander first).</summary>
        public static IAiManager[] StandardManagers() => new IAiManager[]
        {
            new CommanderManager(), new EconomyManager(), new BuilderManager(), new ProductionManager(),
            new ScoutingManager(), new ForecastManager(), new AllyManager(), new ForceCommander(), new AlarmManager(), new ArmyManager(), new DiplomacyManager(), new ConcedeManager(),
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
                ["blueprints"] = s.Blueprints.Count, ["idleBuilders"] = s.IdleBuilders.Count,
                ["requestList"] = RequestList(s), ["free"] = s.Free,
                ["expansions"] = $"{Manager<EconomyManager>()?.Held ?? 0}/{Manager<EconomyManager>()?.Claimed.Count ?? 0}",
                // AI overhaul: what it plays now, what it learned and reacts to.
                ["style"] = Context.StyleName.ToString(),
                ["caution"] = army?.Caution ?? 1f,
                ["trades"] = army != null ? army.Trades.ToArray() : new string[0],
                ["sieging"] = army?.Sieging ?? false,
                ["raids"] = Manager<ForceCommander>()?.Raids ?? 0,
                ["banked"] = s.Banked,
                ["slips"] = Dice.Total,
                ["killed"] = Board.EnemyLost,
                ["lost"] = Board.OwnLost,
                ["enemyGuess"] = Guesses(),
                // v0.21 phase 0: give-ups and what its income earned; stall 2 (G1): the idle clock's seconds in all.
                ["giveUps"] = army?.GiveUps ?? 0, ["idleArmy"] = army != null ? System.Math.Round(army.IdleArmySeconds, 1) : 0.0,
                ["earned"] = Earned,
                ["reach"] = Context.Reach != null ? $"v{Context.Reach.Version} {Context.Reach.Components} parts{(Context.Reach.Pending ? " relabelling" : "")}" : "",
                ["breach"] = army?.BreachStatus ?? "",
                ["axes"] = Axes(),
                ["forward"] = string.Join(",", s.ForwardRegions),
                ["forwardStarted"] = Manager<EconomyManager>()?.ForwardBasesStarted ?? 0,
                ["postsTaken"] = Manager<ForceCommander>()?.PostsTaken ?? 0,
                ["breaches"] = army?.BreachesStarted ?? 0,
                ["managerMs"] = ManagerMs(),
                ["builderPartsMs"] = BuilderParts(),
                ["cancels"] = CancelCounts(),
                ["unstarted"] = Unstarted(),
                ["waitFirstMean"] = WaitFirst(mean: true),
                ["waitFirstMax"] = WaitFirst(mean: false),
                ["oldRuleCancels"] = Manager<BuilderManager>()?.OldRuleCancels ?? 0,
                // v0.21.3 §10: the commander's ambitions and objectives, its plan steps a think, its mistakes by kind and its Speed.
                ["ambitions"] = AmbitionValues(), ["objectives"] = ObjectiveLines(),
                ["planSteps"] = Difficulty.PlanSteps, ["planStepsSpent"] = Context.Commander?.StepsSpentLastThink ?? 0,
                ["mistakes"] = MistakeCounts(), ["speed"] = Difficulty.Speed,
                // §10: the resolved Speed numbers.
                ["thinkSeconds"] = Difficulty.ThinkSeconds, ["actionsPerMinute"] = Difficulty.ActionsPerMinute, ["reactionSeconds"] = Difficulty.ReactionSeconds,
                ["layouts"] = Context.Layouts.All.Count, ["layoutsDrawn"] = Context.Layouts.Drawn,
                ["expansionsTurreted"] = ExpansionPackages.Readout(Context).turreted, ["expansionsHeld"] = ExpansionPackages.Readout(Context).held,
                ["claimToTurret"] = Round(ExpansionPackages.Readout(Context).claimToTurret),
                ["alarmsOpened"] = Manager<AlarmManager>()?.Opened ?? 0, ["alarmsOpen"] = Manager<AlarmManager>()?.Open.Count ?? 0,
                ["alarmResponse"] = Round(Mean(Manager<AlarmManager>()?.ResponseSum ?? 0, Manager<AlarmManager>()?.Responses ?? 0)),
                ["alarmArrival"] = Round(Mean(Manager<AlarmManager>()?.ArrivalSum ?? 0, Manager<AlarmManager>()?.Arrivals ?? 0)),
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
        internal System.Collections.Generic.Dictionary<string, object> Part3()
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
            int takesRunning = 0;
            if (Context.Commander != null) foreach (Objective o in Context.Commander.All) if (o.Running && o.Kind == ObjectiveKind.TakeRegion) takesRunning++;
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
            var dev = DevelopReadout();
            var formed = new System.Collections.Generic.Dictionary<string, int>();
            if (forces != null) foreach (var kv in forces.Formed) formed[kv.Key.ToString()] = kv.Value;
            return new System.Collections.Generic.Dictionary<string, object>
            {
                ["objectivesStarted"] = Context.Commander?.Started ?? 0, ["objectivesDone"] = Context.Commander?.Finished ?? 0, ["objectivesDropped"] = Context.Commander?.Dropped ?? 0,
                ["objectiveEnds"] = ObjectiveEnds(), ["objectiveStarts"] = ObjectiveStarts(), ["objectivesDroppedByKind"] = DroppedKinds(),
                // Stall 2 (G6): ends by kind and reason; who destroyed each enemy HQ it saw fall, and what stands by those it believes in.
                ["objectiveEndsByKind"] = EndsByKind(), ["hqKills"] = army != null ? new System.Collections.Generic.Dictionary<string, int>(army.HqKills) : new System.Collections.Generic.Dictionary<string, int>(),
                ["hqNear"] = army != null ? army.HqNear() : new System.Collections.Generic.Dictionary<string, string>(),
                ["hqKilledBy"] = army != null ? new System.Collections.Generic.Dictionary<string, string>(army.HqKilledBy) : new System.Collections.Generic.Dictionary<string, string>(),
                ["deadlineDrops"] = Context.Commander != null ? Context.Commander.DeadlineNotes.ToArray() : new string[0],
                // Stall fix 3 (F7): when it first believed an enemy HQ (seconds of play, -1 never); Know proposals the Done-block
                // held; Recall take-overs of a force and their seconds; what broke its Take regions; claims that failed in time;
                // claimed Builders that died; claims given up for their lost Builders (v0.21.3).
                ["hqBelievedAt"] = Context.Commander?.Ambitions != null ? System.Math.Round(Context.Commander.Ambitions.HqBelievedAt, 1) : -1.0,
                ["knowBlocked"] = Context.Commander?.KnowBlocked ?? 0,
                ["recallHolds"] = forces?.RecallHolds ?? 0, ["recallSeconds"] = forces != null ? System.Math.Round(forces.RecallSeconds, 1) : 0.0,
                ["takeRegionBreaks"] = Context.Commander != null ? new System.Collections.Generic.Dictionary<string, int>(Context.Commander.TakeRegionBreaks) : new System.Collections.Generic.Dictionary<string, int>(),
                ["claimFailures"] = builder?.ClaimFailures ?? 0, ["claimDeaths"] = s.ClaimDeathsTotal, ["claimsGivenUp"] = builder?.ClaimsGivenUp ?? 0,
                // v0.21.3 §10: repairs, method switches, step lateness (finish against estimate, s), projection fit failures, mistakes by kind, the dials.
                ["objectiveRepairs"] = Context.Commander?.Repairs ?? 0, ["objectiveSwitches"] = Context.Commander?.Switches ?? 0,
                ["latenessMean"] = LatenessMean(), ["latenessP90"] = LatenessP90(), ["latenessSteps"] = Context.Commander?.StepLateness.Count ?? 0,
                ["fitFailures"] = Context.Commander?.Projection?.Failures ?? 0,
                ["mistakes"] = MistakeCounts(), ["mistakesTotal"] = Dice.Total, ["speed"] = Difficulty.Speed, ["mistakesDial"] = Difficulty.Mistakes, ["planSteps"] = Difficulty.PlanSteps,
                ["builders"] = s.Builders.Count, ["builderTarget"] = s.BuilderTarget > 0 ? s.BuilderTarget : Difficulty.Builders, ["minerTarget"] = s.MinerTarget, ["claimedBuilders"] = s.ClaimedBuilders.Count,
                ["expansionsStarted"] = eco?.ExpansionsStarted ?? 0, ["expansionsBuilt"] = eco?.ExpansionsBuilt ?? 0, ["expansionsDropped"] = eco?.ExpansionsDropped ?? 0, ["expansionsLost"] = eco?.ExpansionsLost ?? 0, ["takeRegionsRunning"] = takesRunning, ["eliminated"] = !s.HasHq,
                ["expansionsHeldNow"] = s.HeldExpansions.Count, ["expansionMiners"] = expansionMiners, ["forwardBasesNow"] = s.ForwardRegions.Count, ["forwardProducers"] = forwardProducers,
                ["developStarted"] = Context.Commander != null ? new System.Collections.Generic.Dictionary<string, int>(Context.Commander.DevelopStarted) : new System.Collections.Generic.Dictionary<string, int>(),
                ["developEnded"] = Context.Commander != null ? new System.Collections.Generic.Dictionary<string, int>(Context.Commander.DevelopEnded) : new System.Collections.Generic.Dictionary<string, int>(),
                ["expansionLevelMean"] = System.Math.Round(dev.LevelMean, 2), ["expansionTurrets"] = dev.Turrets, ["expansionProducers"] = dev.Producers,
                ["expansionMines"] = dev.Mines, ["expansionJammers"] = dev.Jammers, ["expansionRadars"] = dev.Radars,
                ["backlineOrders"] = s.BacklineOrders, ["backlineGap"] = s.BacklineGapCount > 0 ? System.Math.Round(s.BacklineGapSum / s.BacklineGapCount, 2) : -1.0,
                ["backlineMade"] = s.BacklineMade, ["backlineLost"] = s.BacklineLost,
                ["startToPackage"] = eco != null && eco.ExpansionsBuilt > 0 ? System.Math.Round(eco.StartToPackageSum / eco.ExpansionsBuilt, 1) : -1.0,
                ["wallsWanted"] = builder?.WallsWanted ?? 0, ["wallsFinished"] = builder?.WallsFinished ?? 0, ["wallTilesMissing"] = builder?.WallTilesMissing ?? 0, ["wallTilesUnbuilt"] = builder?.WallTilesUnbuilt ?? 0, ["wallTilesBlocked"] = builder?.WallTilesBlocked ?? 0, ["wallsOverdue"] = builder?.WallsOverdue ?? 0, ["wallsOverduePeak"] = builder?.WallsOverduePeak ?? 0,
                ["wallsRemoved"] = builder?.WallsRemoved ?? 0, ["wallsRebuilt"] = builder?.RebuiltWalls ?? 0,
                ["wallTilesRetried"] = builder?.WallTilesRetried ?? 0, ["wallOrdersDropped"] = builder?.WallOrdersDropped ?? 0, ["wallBlueprintsRested"] = builder?.WallBlueprintsRested ?? 0, ["wallTilesRefused"] = builder?.WallTilesRefused ?? 0, ["wallTilesUnseen"] = builder?.WallTilesUnseen ?? 0, ["wallLooks"] = builder?.WallLooks ?? 0, ["wallBuildersEarly"] = builder?.WallBuildersEarly ?? 0, ["wallsKeptByGrace"] = builder?.WallsKeptByGrace ?? 0,
                ["forcesFormed"] = formed, ["forcesNow"] = forces?.Groups.Count ?? 0,
                ["forecastsMade"] = forecast?.Made ?? 0, ["forecastHits"] = forecast?.Hits ?? 0, ["forecastAttacks"] = forecast?.Attacks ?? 0, ["forecastsPassed"] = forecast?.Passed ?? 0,
                ["forecastLead"] = forecast != null && forecast.Hits > 0 ? System.Math.Round(forecast.LeadSum / forecast.Hits, 1) : -1.0,
                ["controlActions"] = s.ControlActions, ["produceStepsFailed"] = Manager<ProductionManager>()?.ProduceStepsFailed ?? 0, ["idleUnits"] = Manager<ProductionManager>()?.IdleUnits ?? 0, ["idleProducers"] = builder?.IdleProducers ?? 0,
                ["repeatFailures"] = army?.RepeatFailures ?? 0, ["memoryEntries"] = army?.Memory.Entries ?? 0,
                ["allyHelp"] = allies?.HelpSent ?? 0, ["allyJoinedAi"] = allies?.JoinedAi ?? 0, ["allyJoinedHuman"] = allies?.JoinedHuman ?? 0, ["claimConflicts"] = allies?.ClaimConflicts ?? 0, ["placeAccepted"] = PlaceAccepted, ["placeRefused"] = PlaceRefused, ["placeDropped"] = PlaceDropped, ["takenByKind"] = ByKind(takenByKind), ["droppedByKind"] = ByKind(droppedByKind), ["requestOutcomes"] = Manager<BuilderManager>()?.RequestOutcomes() ?? "",
                ["allies"] = allies?.Allies.Count ?? 0,
                // 2026-11-23: the army's new rules, the forecasts' trust, repeated orders skipped, and each manager's mean ms a think.
                ["stragglers"] = army?.Stragglers ?? 0, ["bleedRetreats"] = army?.BleedRetreats ?? 0,
                ["repeatOrdersSkipped"] = Context.RepeatOrdersSkipped, ["forecastTrusted"] = forecast != null && forecast.Trusted(Context),
                ["managerMs"] = ManagerMs(),
            };
        }

        /// <summary>v0.21.4 §6: its developable regions now: their mean level and their finished buildings of each kind.</summary>
        private (double LevelMean, int Turrets, int Producers, int Mines, int Jammers, int Radars) DevelopReadout()
        {
            AiContext ai = Context;
            double level = 0;
            int n = 0, turrets = 0, producers = 0, mines = 0, jammers = 0, radars = 0;
            if (ai.View?.Regions == null) return (0.0, 0, 0, 0, 0, 0);
            for (int i = 0; i < ai.View.Regions.Length; i++)
            {
                if (!RegionDevelopment.Developable(ai, i, ai.Commander)) continue;
                AiRegion r = ai.View.Regions[i];
                float reach = RegionDevelopment.Reach(r);
                level += RegionDevelopment.Level(ai, i);
                n++;
                turrets += ai.State.FinishedNear(BuildingType.GunTurret, r.Centre, reach);
                producers += ai.State.FinishedNear(BuildingType.Barracks, r.Centre, r.Radius + 8f) + ai.State.FinishedNear(BuildingType.HeavyFactory, r.Centre, r.Radius + 8f) + ai.State.FinishedNear(BuildingType.SiegeWorkshop, r.Centre, r.Radius + 8f);
                mines += ai.State.FinishedNear(BuildingType.Mine, r.Centre, reach);
                jammers += ai.State.FinishedNear(BuildingType.Jammer, r.Centre, reach);
                radars += ai.State.FinishedNear(BuildingType.Radar, r.Centre, reach);
            }
            return (n > 0 ? level / n : 0.0, turrets, producers, mines, jammers, radars);
        }

        /// <summary>v0.21.3 §10: each ambition's value now, by name.</summary>
        private System.Collections.Generic.Dictionary<string, double> AmbitionValues()
        {
            var d = new System.Collections.Generic.Dictionary<string, double>();
            CommanderManager c = Context.Commander;
            if (c == null) return d;
            foreach (AmbitionKind k in (AmbitionKind[])Enum.GetValues(typeof(AmbitionKind))) d[k.ToString()] = System.Math.Round(c.AmbitionValue(k), 3);
            return d;
        }

        /// <summary>v0.21.3 §10: each objective the commander holds (running, and ended lately): its kind and place, state, method, value and the step it is on.</summary>
        private System.Collections.Generic.List<object> ObjectiveLines()
        {
            var list = new System.Collections.Generic.List<object>();
            CommanderManager c = Context.Commander;
            if (c == null) return list;
            foreach (Objective o in c.All)
            {
                string step = "";
                if (o.Plan != null)
                {
                    int done = 0;
                    Step current = null;
                    foreach (Step st in o.Plan.Steps) { if (st.Done) done++; else if (current == null) current = st; }
                    step = current != null ? $"{done + 1}/{o.Plan.Steps.Count} {current.Kind} {current.State}" : $"{done}/{o.Plan.Steps.Count} done";
                }
                list.Add(new System.Collections.Generic.Dictionary<string, object>
                {
                    ["kind"] = o.ToString(), ["state"] = o.State.ToString(), ["method"] = o.Plan?.Method.Name ?? "",
                    ["value"] = System.Math.Round(o.Value, 3), ["step"] = step,
                });
            }
            return list;
        }

        /// <summary>v0.21.3 §10: its mistakes so far by kind.</summary>
        private System.Collections.Generic.Dictionary<string, int> MistakeCounts()
        {
            var d = new System.Collections.Generic.Dictionary<string, int>();
            foreach (AiMistake k in (AiMistake[])Enum.GetValues(typeof(AiMistake)))
            {
                int n = Dice.Mistakes(k);
                if (n > 0) d[k.ToString()] = n;
            }
            return d;
        }

        private System.Collections.Generic.Dictionary<string, int> ObjectiveEnds()
        {
            var d = new System.Collections.Generic.Dictionary<string, int>();
            if (Context.Commander != null) foreach (var kv in Context.Commander.Ends) d[kv.Key.ToString()] = kv.Value;
            return d;
        }

        private System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<string, int>> EndsByKind()
        {
            var d = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<string, int>>();
            if (Context.Commander == null) return d;
            foreach (var kv in Context.Commander.EndsByKind)
            {
                var reasons = new System.Collections.Generic.Dictionary<string, int>();
                foreach (var r in kv.Value) reasons[r.Key.ToString()] = r.Value;
                d[kv.Key.ToString()] = reasons;
            }
            return d;
        }

        private System.Collections.Generic.Dictionary<string, int> DroppedKinds()
        {
            var d = new System.Collections.Generic.Dictionary<string, int>();
            if (Context.Commander != null) foreach (var kv in Context.Commander.DroppedByKind) d[kv.Key.ToString()] = kv.Value;
            return d;
        }

        /// <summary>Mean of the step lateness kept (seconds, -1 with none).</summary>
        private double LatenessMean()
        {
            var l = Context.Commander?.StepLateness;
            if (l == null || l.Count == 0) return -1.0;
            double sum = 0;
            foreach (float v in l) sum += v;
            return System.Math.Round(sum / l.Count, 2);
        }

        /// <summary>90th percentile (nearest rank) of the step lateness kept (seconds, -1 with none).</summary>
        private double LatenessP90()
        {
            var l = Context.Commander?.StepLateness;
            if (l == null || l.Count == 0) return -1.0;
            var s = new System.Collections.Generic.List<float>(l);
            s.Sort();
            return System.Math.Round(s[System.Math.Min(s.Count - 1, (int)System.Math.Ceiling(0.9 * s.Count) - 1)], 2);
        }

        private System.Collections.Generic.Dictionary<string, string> ObjectiveStarts()
        {
            var d = new System.Collections.Generic.Dictionary<string, string>();
            CommanderManager c = Context.Commander;
            if (c == null) return d;
            foreach (var kv in c.StartedByKind)
            {
                c.DoneByKind.TryGetValue(kv.Key, out int done);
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
            foreach (Want w in s.Wants) { if (sb.Length > 0) sb.Append(','); sb.Append(w.Type); if (s.IsSaturated(w.Key)) sb.Append("(full)"); }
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
                Context.ArmyPool = manager is ArmyManager || manager is ScoutingManager || manager is AlarmManager || manager is ForceCommander;
                Context.Manager = managerNames[i];
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    manager.Think(Context);
                }
                catch (Exception e)
                {
                    // Final review I2: one manager's bug costs only its own think; the managers after it and the budget still run.
                    ManagerThrows++;
                    if (managerFaults[i].Due(view.Time, out int skipped)) LogFault($"AI {Owner} {managerNames[i]} think", managerFaults[i].Count, skipped, e);
                }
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

        /// <summary>Exceptions its managers' thinks threw so far; each cost only that manager's think (final review I2; dev reads).</summary>
        public int ManagerThrows { get; private set; }

        private readonly FaultLog[] managerFaults;

        /// <summary>
        /// Logs an AI part's exception (<see cref="FaultLog"/> says when): the first with its stack trace, later ones by
        /// type and message, with how many were not logged since the last line.
        /// </summary>
        internal static void LogFault(string what, int count, int skipped, Exception e)
        {
            if (count <= 1) WarLog.Error(LogCategory.Match, $"{what} threw: {e}");
            else WarLog.Error(LogCategory.Match, $"{what} threw again ({count} times so far, {skipped} not logged since the last line): {e.GetType().Name}: {e.Message}");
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

    /// <summary>
    /// Rate-limits the log lines of an AI part that throws (final review I2): the first throw is logged, later ones at most
    /// once every <see cref="Seconds"/> of game time, so a throw that repeats every think doesn't flood the log.
    /// </summary>
    internal struct FaultLog
    {
        /// <summary>Seconds of game time between log lines after the first.</summary>
        public const double Seconds = 30;

        private double next;
        private int quiet;

        /// <summary>Throws so far.</summary>
        public int Count;

        /// <summary>Counts a throw at <paramref name="now"/>; true when it is to be logged, with the throws not logged since the last line.</summary>
        public bool Due(double now, out int skipped)
        {
            Count++;
            if (Count > 1 && now < next)
            {
                quiet++;
                skipped = 0;
                return false;
            }
            next = now + Seconds;
            skipped = quiet;
            quiet = 0;
            return true;
        }
    }
}
