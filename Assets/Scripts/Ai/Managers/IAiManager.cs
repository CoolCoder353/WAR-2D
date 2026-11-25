using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>Rough priorities managers propose at (the budget spends the highest first).</summary>
    public static class AiPriority
    {
        /// <summary>The match is at stake: the HQ, a defence under attack, upkeep about to go unpaid.</summary>
        public const float Critical = 100f;
        public const float High = 75f;
        public const float Normal = 50f;
        /// <summary>Placing a building, a wall or a blueprint's Builders: above production and army orders (Normal), below
        /// Builders and miners (High), so planned buildings get placed rather than dropped from the budget (owner, 2026-11-23).</summary>
        public const float Building = 70f;
        public const float Low = 25f;
    }

    /// <summary>What a manager sees and how it proposes, for one think (one per brain, reused).</summary>
    public sealed class AiContext
    {
        internal AiContext(int owner, AiDifficultyConfig difficulty, AiStyle styleName, AiStyleConfig style, AiConfig config, GameConfigData game, Blackboard board, ActionBudget budget, AiDice dice, AiVariation variation)
        {
            Owner = owner;
            Difficulty = difficulty;
            StyleName = styleName;
            Style = style;
            Config = config;
            Game = game;
            Board = board;
            Budget = budget;
            Dice = dice;
            Variation = variation;
            State = new AiState(this);
            Beliefs = new Beliefs(this);
            WallCostFn = WallCost;
        }

        /// <summary><see cref="WallCost"/> as a delegate made once (for <see cref="ReachMap.Query"/>).</summary>
        public readonly System.Func<int, float> WallCostFn;

        /// <summary>The AI's owner id.</summary>
        public int Owner { get; }

        public AiDifficultyConfig Difficulty { get; internal set; }

        /// <summary>The style it plays now (Random already resolved; varied, and maybe switched mid-game, AI overhaul §4.4).</summary>
        public AiStyleConfig Style { get; internal set; }

        /// <summary>Which style <see cref="Style"/> is.</summary>
        public AiStyle StyleName { get; internal set; }

        /// <summary>Its random stream: slips, noise, attention.</summary>
        public AiDice Dice { get; internal set; }

        /// <summary>Its per-match variation (gathering angle; style numbers are already varied).</summary>
        public AiVariation Variation { get; }

        /// <summary>The policy every difficulty plays (AI overhaul §2).</summary>
        public AiPolicyConfig Policy => Config.Policy;

        /// <summary>Switches the style it plays (the brain's <see cref="AiBrain.SetStyle"/>; AI overhaul §4.4).</summary>
        internal System.Action<AiStyle> SwitchStyle;

        /// <summary>False on a think whose army micro slipped (a <c>Mistakes</c> roll; Hard never slips).</summary>
        public bool Attentive { get; internal set; } = true;

        /// <summary>v0.21.3 §3.2: true when this kind of mistake happens now; logged when it does.</summary>
        public bool Mistake(AiMistake kind, string what = null, bool windowed = true)
        {
            if (!Dice.Roll(kind, Now, windowed)) return false;
            if (Log.Enabled)
            {
                AiMistake k = kind; // copied here so the closure is made only when logging (not on every roll)
                string w = what;
                Log.Add(Now, AiLogKind.Mistake, Manager, (int)k, int2.zero, () => w == null ? k.ToString() : $"{k}: {w}");
            }
            return true;
        }

        /// <summary>A factor to multiply an estimate by: 1 with no mistakes, off by up to this kind's spread.</summary>
        public float Noise(AiMistake kind = AiMistake.Misjudge) => Dice.Noise(kind);

        /// <summary>Every AI number (<c>GameConfig.xml</c> &lt;Ai&gt;).</summary>
        public AiConfig Config { get; }

        /// <summary>The game's public numbers (unit and building costs, sizes, upkeep): what every client's config holds.</summary>
        public GameConfigData Game { get; }

        /// <summary>Its memory: the true records of what it saw.</summary>
        public Blackboard Board { get; }

        /// <summary>v0.21.3 §7: what it believes about its enemies (its memory with its hallucinations); never null, the memory itself at Mistakes 0.</summary>
        public Beliefs Beliefs { get; }

        /// <summary>What the managers share within a think: counts, economy, requests, placements (plan Task 7).</summary>
        public AiState State { get; }

        public ActionBudget Budget { get; }

        /// <summary>Where its units can get over the ground it knows, and the walls in the way (v0.21 §3); null before its first view of the map.</summary>
        public ReachMap Reach { get; internal set; }

        /// <summary>
        /// What breaking player wall tile <paramref name="index"/> costs, for <see cref="ReachMap.Query"/>: its health as last
        /// seen (the wall health times its percent), the full wall health when it never saw it.
        /// </summary>
        public float WallCost(int index) =>
            View != null && View.Walls.TryGetValue(index, out AiWall w) ? Game.Siege.WallHealth * w.Health / 100f : Game.Siege.WallHealth;

        /// <summary>v0.21 §6.2: posts it may hold (every difficulty).</summary>
        public int MaxPosts => Config.Warpath.MaxPosts;

        /// <summary>v0.21 §6.3: raids it may have out at once (at least one).</summary>
        public int MaxRaids => System.Math.Max(1, Config.Warpath.MaxRaids);

        /// <summary>v0.21 §7.2: forward bases it may grow (every difficulty).</summary>
        public int MaxForwardBases => Config.Warpath.MaxForwardBases;

        /// <summary>This think's view: everything it may know.</summary>
        public TeamView View { get; internal set; }

        /// <summary>The AI clock now.</summary>
        public double Now => View != null ? View.Time : 0;

        /// <summary>True while an army manager thinks: its proposals draw on the army pool (AI overhaul §5.1).</summary>
        public bool ArmyPool { get; internal set; }

        /// <summary>Proposes an action (see <see cref="ActionBudget.Propose"/>; a non-zero key replaces the same key's waiting proposal).</summary>
        public void Propose(float priority, in AiAction action, int key = 0)
        {
            // 2026-11-23: a move or attack-move only for the units not already on their way there: an order that changes
            // nothing costs no action (most of its actions were unit orders, many repeating the order a unit had).
            if (action.Kind == AiActionKind.Order && !action.Flag && (action.Order == OrderKind.Move || action.Order == OrderKind.AttackMove)
                && action.Ids != null && State != null && View != null)
            {
                orderScratch.Clear();
                float2 goal = (float2)action.Tile + 0.5f;
                foreach (int id in action.Ids)
                {
                    if (State.UnitIndex.TryGetValue(id, out int i) && i < View.OwnUnits.Count)
                    {
                        AiUnit u = View.OwnUnits[i];
                        if (u.HasOrder && math.distancesq(u.OrderGoal, goal) <= 2.25f) { RepeatOrdersSkipped++; continue; }
                    }
                    orderScratch.Add(id);
                }
                if (orderScratch.Count == 0) return;
                if (orderScratch.Count < action.Ids.Length)
                {
                    Budget.Propose(priority, AiAction.OrderUnits(orderScratch, action.Order, action.Tile), key, Now, ArmyPool);
                    return;
                }
            }
            Budget.Propose(priority, action, key, Now, ArmyPool);
        }

        private readonly System.Collections.Generic.List<int> orderScratch = new System.Collections.Generic.List<int>(64);
        /// <summary>Units left out of move orders because they were already on their way there (dev reads).</summary>
        public int RepeatOrdersSkipped { get; private set; }

        /// <summary>Its bases' layouts (v0.21 part 2 §7.1).</summary>
        public Layouts Layouts { get; } = new Layouts();

        /// <summary>Its alarms (v0.21 part 2 §8.3; set by the alarm manager, null without one).</summary>
        public AlarmManager Alarms { get; internal set; }

        /// <summary>The brain thinking (v0.21 part 3: managers reach each other through it; null in a bare context).</summary>
        public AiBrain Brain { get; internal set; }

        /// <summary>Its goals (v0.21 part 3 §4; set by the brain, the goal planner it runs).</summary>
        public GoalPlanner Goals { get; internal set; } = new GoalPlanner();

        /// <summary>v0.21.3 §6.1: its commander (set by the brain to the one it runs; a fresh one without it).</summary>
        public CommanderManager Commander { get; internal set; } = new CommanderManager();

        /// <summary>Its build timeline (v0.21 part 2 §6).</summary>
        public Timeline Timeline { get; } = new Timeline();

        /// <summary>Its decision log (v0.21 part 2 §3.1).</summary>
        public AiLog Log { get; internal set; } = new AiLog(1);

        /// <summary>The manager thinking now (for the log).</summary>
        public string Manager { get; internal set; } = "";

        /// <summary>Cancels so far by reason (v0.21 part 2 §4).</summary>
        public readonly System.Collections.Generic.Dictionary<AiCancelReason, int> Cancels = new System.Collections.Generic.Dictionary<AiCancelReason, int>();

        /// <summary>Called for every cancel, with the ids and reason (the Builder manager keeps recent ones for the overlay).</summary>
        public System.Action<System.Collections.Generic.IReadOnlyList<int>, AiCancelReason> Cancelled;

        /// <summary>2026-11-24: called when a wall placement runs (true) or waits too long and is dropped (false).</summary>
        public System.Action<AiAction, bool> WallOutcome;

        /// <summary>
        /// Every cancel goes through here (v0.21 part 2 §3.1, §4): proposes <see cref="AiAction.CancelBuildings"/>, counts
        /// the reason and logs it, so nothing is cancelled without a reason.
        /// </summary>
        public void Cancel(System.Collections.Generic.IReadOnlyList<int> ids, AiCancelReason reason, float priority, int key)
        {
            if (ids == null || ids.Count == 0) return;
            Cancels.TryGetValue(reason, out int n);
            Cancels[reason] = n + ids.Count;
            Propose(priority, AiAction.CancelBuildings(ids), key);
            Cancelled?.Invoke(ids, reason);
            Log.Add(Now, AiLogKind.Cancel, Manager, key, Unity.Mathematics.int2.zero, () => $"cancel {string.Join(",", ids)}: {reason}");
        }
    }

    /// <summary>
    /// One part of the AI's play (spec §5.3): each think it reads the view and the blackboard and proposes actions with a
    /// priority. It never acts itself; the brain spends the action budget on the proposals.
    /// </summary>
    public interface IAiManager
    {
        /// <summary>Proposes this think's actions through <see cref="AiContext.Propose"/>.</summary>
        void Think(AiContext ai);
    }

    /// <summary>v0.21 part 3 §14: a manager with a section in the F10 panel.</summary>
    public interface IAiSections
    {
        /// <summary>Adds its lines and returns its section's title.</summary>
        string Describe(AiContext ai, System.Collections.Generic.List<string> into);
    }
}
