using System.Collections.Generic;

/// <summary>How well an AI player plays (v0.14). <see cref="Scripted"/> is the dev-only seat with no brain that the perf harness and tests drive.</summary>
public enum AiDifficulty : byte
{
    Easy,
    Normal,
    Hard,
    /// <summary>Dev only (<c>DevApi.Allowed</c>): a seat with no brain, driven by the perf harness, the control API and tests.</summary>
    Scripted,
}

/// <summary>How an AI player plays (v0.14). <see cref="Random"/> is resolved privately by the server at match start.</summary>
public enum AiStyle : byte
{
    Random,
    Rusher,
    Turtle,
    Expander,
    Balanced,
}

/// <summary>v0.21 part 2 §5: what an AI is about now; it weighs what it builds next (the planner's strategy).</summary>

/// <summary>v0.21 part 2 §6.1: what kind of thing a want is, for the strategy's and style's weights.</summary>
public enum WantCategory : byte { Economy, Production, Army, Defence, Intel, Expansion }

/// <summary>
/// Who may join the host's lobby (v0.14): a public or friends-only Steam lobby, or a private match nobody can join.
/// Friends is 0 so a default <see cref="MatchSettings"/> (dev starts, older replay headers) keeps today's behaviour.
/// </summary>
public enum LobbyVisibility : byte
{
    Public = 1,
    Friends = 0,
    Private = 2,
}

namespace Config
{
    /// <summary>How an AI scouts (spec §6).</summary>
    public enum AiScouting : byte
    {
        /// <summary>One scouting run at the start.</summary>
        Once,
        /// <summary>Re-scouts known bases and expansions every <see cref="AiDifficultyConfig.RescoutSeconds"/>.</summary>
        Regular,
        /// <summary>Regular, plus a Radar whatever the style.</summary>
        RegularWithRadar,
    }

    /// <summary>When an AI accepts peace from a non-teammate (spec §7).</summary>
    public enum AiPeace : byte
    {
        /// <summary>Always.</summary>
        Always,
        /// <summary>Unless it is clearly winning against them (<see cref="AiDiplomacyConfig.WinningRatio"/>).</summary>
        UnlessWinning,
        /// <summary>Only when it is losing against them (<see cref="AiDiplomacyConfig.LosingRatio"/>) or both fight a third player.</summary>
        WhenLosingOrThirdParty,
    }

    /// <summary>The AI players (v0.14, &lt;Ai&gt;): callsigns, difficulties, styles, diplomacy and conceding.</summary>
    public class AiConfig
    {
        /// <summary>Callsigns AIs are named from, unique within a match (at least <see cref="ConfigParser.MinCallsigns"/>).</summary>
        public string[] Callsigns = System.Array.Empty<string>();
        /// <summary>
        /// Easy, Normal and Hard as the managers play them (Scripted has no brain and no settings): the policy resolved with
        /// each difficulty's handicaps (AI overhaul §2, <see cref="AiPolicy.Resolve"/>).
        /// </summary>
        public Dictionary<AiDifficulty, AiDifficultyConfig> Difficulties = new Dictionary<AiDifficulty, AiDifficultyConfig>();
        /// <summary>Each difficulty's two dials, as &lt;Difficulty&gt; lists them (v0.21.3 §3).</summary>
        public Dictionary<AiDifficulty, AiDialsConfig> Dials = new Dictionary<AiDifficulty, AiDialsConfig>();
        /// <summary>The one policy every difficulty plays (Hard unhandicapped; AI overhaul §2).</summary>
        public AiPolicyConfig Policy = new AiPolicyConfig();
        /// <summary>Rusher, Turtle, Expander and Balanced (Random resolves to one of them).</summary>
        public Dictionary<AiStyle, AiStyleConfig> Styles = new Dictionary<AiStyle, AiStyleConfig>();
        public AiDiplomacyConfig Diplomacy = new AiDiplomacyConfig();
        public AiConcedeConfig Concede = new AiConcedeConfig();
        public AiBrainConfig Brain = new AiBrainConfig();
        /// <summary>The reach map and breaches (v0.21 Warpath §3, §4.1).</summary>
        public AiReachConfig Reach = new AiReachConfig();
        /// <summary>The rest of v0.21 Warpath's numbers: threat axes, posts, raids, spending, forward bases, walls.</summary>
        public AiWarpathConfig Warpath = new AiWarpathConfig();
        /// <summary>v0.21 part 2: the planner, the decision log and the blueprint rules.</summary>
        public AiPlannerConfig Planner = new AiPlannerConfig();
        /// <summary>v0.21 part 3: goals, forces and the rest of the commander (&lt;Commander&gt;).</summary>
        public AiCommanderConfig Commander = new AiCommanderConfig();
        /// <summary>v0.21 part 2: base layouts.</summary>
        public AiLayoutConfig Layout = new AiLayoutConfig();
        /// <summary>v0.21 part 2: defence, expansion packages, alarms.</summary>
        public AiDefenceConfig Defence = new AiDefenceConfig();
        /// <summary>How every AI plays, whatever its difficulty and style (plan Task 7's managers).</summary>
        public AiPlayConfig Play = new AiPlayConfig();
        /// <summary>
        /// Counters (spec §5.5): per enemy unit type seen, the combat units weighted against it (Normal and Hard)...
        /// </summary>
        public Dictionary<UnitType, Dictionary<UnitType, float>> SeenCounters = new Dictionary<UnitType, Dictionary<UnitType, float>>();
        /// <summary>... and per enemy building type seen, the units weighted against what it makes (Hard).</summary>
        public Dictionary<BuildingType, Dictionary<UnitType, float>> BuildingCounters = new Dictionary<BuildingType, Dictionary<UnitType, float>>();

        /// <summary>A difficulty's settings. Throws for Scripted or a missing entry (validation guarantees Easy, Normal and Hard).</summary>
        public AiDifficultyConfig GetDifficulty(AiDifficulty difficulty)
        {
            if (Difficulties.TryGetValue(difficulty, out AiDifficultyConfig config)) return config;
            throw new KeyNotFoundException($"GameConfig.xml has no <Ai><Difficulty name=\"{difficulty}\">.");
        }

        /// <summary>A style's settings. Throws for Random (resolve it first) or a missing entry.</summary>
        public AiStyleConfig GetStyle(AiStyle style)
        {
            if (Styles.TryGetValue(style, out AiStyleConfig config)) return config;
            throw new KeyNotFoundException($"GameConfig.xml has no <Ai><Style name=\"{style}\">.");
        }
    }

    /// <summary>
    /// How one difficulty plays, as the managers read it: the policy resolved with the difficulty's speed and mistakes by
    /// <see cref="AiPolicy.Resolve"/>. Difficulties differ only in <see cref="ThinkSeconds"/>, <see cref="ActionsPerMinute"/>,
    /// <see cref="ReactionSeconds"/> and <see cref="Mistakes"/> (owner, 2026-11-24); every other field is the policy's.
    /// No difficulty gets more resources, vision or unit speed.
    /// </summary>
    public class AiDifficultyConfig
    {
        /// <summary>Seconds between two thinks.</summary>
        public float ThinkSeconds;
        /// <summary>The action budget: actions it may take per minute.</summary>
        public int ActionsPerMinute;
        /// <summary>Seconds before a new event (an alert, a newly seen army) may be acted on.</summary>
        public float ReactionSeconds;
        /// <summary>Any number >= 0 (a negative dial resolves to 0): how often it slips (Hard 0).</summary>
        public float Mistakes;
        /// <summary>v0.21.3: the Speed dial it was resolved from.</summary>
        public float Speed;
        /// <summary>v0.21.3 §6.1: plan steps a think may spend (methods tried, plans checked).</summary>
        public int PlanSteps;
        /// <summary>Builders it keeps at its main base.</summary>
        public int Builders;
        /// <summary>Extra Builders per expansion it holds.</summary>
        public int BuildersPerExpansion;
        /// <summary>Most expansions it takes (the style may want fewer).</summary>
        public int MaxExpansions;
        /// <summary>Earliest match second it expands; the style scales it (<see cref="AiStyleConfig.ExpandTiming"/>).</summary>
        public float ExpandAfterSeconds;
        /// <summary>True when it plans its upkeep so it is never unpaid (every difficulty since the overhaul; a slip can skip a check).</summary>
        public bool KeepsUpkeepPaid;
        /// <summary>Balance it keeps back, in seconds of its current upkeep, before spending.</summary>
        public float UpkeepReserveSeconds;
        /// <summary>Share (0..1) of the policy's counter shift it makes towards counters of the enemy units it knows.</summary>
        public float CounterWeight;
        /// <summary>Share (0..1) of the building counters (what enemy buildings it has seen will make) it uses.</summary>
        public float BuildingCounterWeight;
        /// <summary>Scales <see cref="AiBrainConfig.ArmyMemorySeconds"/>: how long it remembers an enemy army.</summary>
        public float ArmyMemoryScale;
        /// <summary>True when it pulls back from a losing fight (on its attentive thinks).</summary>
        public bool Retreats;
        /// <summary>Fight-model advantage (ours over theirs) it needs to start an attack; the style scales it.</summary>
        public float AttackAdvantage;
        /// <summary>Local fight-model advantage below which it retreats.</summary>
        public float RetreatAdvantage;
        /// <summary>True when its units in range focus fire on the weakest enemy they see.</summary>
        public bool FocusFire;
        /// <summary>True when it keeps Artillery and Snipers behind its front line.</summary>
        public bool KeepsBacklineBack;
        /// <summary>v0.20: Scouts it keeps ahead of its Artillery and Snipers as spotters.</summary>
        public int Spotters;
        /// <summary>True when its Diggers tunnel through enemy walls near its attacking army.</summary>
        public bool DigsPastWalls;
        /// <summary>v0.21: true when it attacks targets behind walls by breaching them.</summary>
        public bool Breaches;
        /// <summary>How it scouts.</summary>
        public AiScouting Scouting;
        /// <summary>Seconds between re-scouting runs (Regular scouting).</summary>
        public float RescoutSeconds;
        /// <summary>Share (0..1) of its style's Diggers, Bombers, bombs and Jammers it uses.</summary>
        public float SpecialUse;
        /// <summary>True when it puts defences at chokepoints between its base and known enemies (else beside its buildings).</summary>
        public bool DefendsChokepoints;
        /// <summary>Gun turrets it puts up in front of its HQ early (from <c>EarlyTurretSeconds</c>), against an early rush.</summary>
        public int EarlyTurrets;
        /// <summary>Income it needs per producer it already has before it adds another (0: the style's producers whatever its income); skipped while it banks.</summary>
        public float IncomePerProducer;
        /// <summary>Producers it may add beyond its style's while money piles up (AI overhaul §3.3).</summary>
        public int ExtraProducers;
        /// <summary>Scouts it keeps running its scouting route at once.</summary>
        public int Scouts;
        /// <summary>True when it keeps putting Miners on every gem it can reach at its base and expansions (and expands when they are full), not only its style's count.</summary>
        public bool SaturatesMiners;
        /// <summary>When it accepts peace (spec §7).</summary>
        public AiPeace Peace;
        /// <summary>True when it gifts surplus to teammates (spec O5).</summary>
        public bool GiftsSurplus;

        // ---- v0.21 part 3 §3: planning depth and unit control (the commander's numbers) ----
        public int MaxGoals, MaxForces, MaxBuilders, ExpansionBuilders;
        public float GoalHorizonSeconds, ForecastSeconds;
        public bool Forecasts, AttackMemory, Allied;
        public bool MatchupTargeting, PullsBack, KeepsRange, PartialRetreat;
    }

    /// <summary>v0.21.3 §3: a difficulty's two dials. Any finite number works for either.</summary>
    public class AiDialsConfig
    {
        /// <summary>How fast it thinks and acts and how much it plans a think (Easy 0, Normal 0.5, Hard 1; any number).</summary>
        public float Speed;
        /// <summary>How often it is wrong (Hard 0; any number, negative counts as 0).</summary>
        public float Mistakes;
    }

    /// <summary>v0.21.3 §3.1: the curves Speed resolves through (&lt;Brain&gt;&lt;Speed&gt;).</summary>
    public class AiSpeedConfig
    {
        public SpeedCurve ThinkSeconds, ActionsPerMinute, ReactionSeconds, PlanSteps;
    }

    /// <summary>
    /// The policy (&lt;Ai&gt;&lt;Policy&gt;, AI overhaul §2 to §6): the best play the managers know. Hard plays it as is; the
    /// other difficulties play it through their handicaps (<see cref="AiPolicy.Resolve"/>).
    /// </summary>
    /// <summary>v0.21.3 §3.2: the kinds of mistake an AI makes. Hallucinations bend beliefs; judgment and attention bend choices and checks. No misinputs.</summary>
    public enum AiMistake : byte
    {
        /// <summary>Hallucination: an enemy's strength estimated high or low.</summary>
        Misjudge,
        /// <summary>Hallucination: an enemy army's makeup read with one seen type's share moved to another seen type.</summary>
        Misread,
        /// <summary>Hallucination: something seen destroyed or gone is still believed there for a while.</summary>
        Stale,
        /// <summary>Hallucination: a sighting dropped from memory early.</summary>
        Forget,
        /// <summary>Judgment: a method or target picked by weighted chance among the top three.</summary>
        Choice,
        /// <summary>Judgment: an attack starts without its advantage, or a retreat check is missed.</summary>
        Timing,
        /// <summary>Judgment: a broken assumption tolerated for a while before repair.</summary>
        Commit,
        /// <summary>Judgment: one purchase skips the upkeep check.</summary>
        Upkeep,
        /// <summary>Attention: a plan, force or base left out of this think's checks.</summary>
        Skip,
        /// <summary>Attention: an alarm noticed late.</summary>
        Late,
        /// <summary>Attention: an idle Builder or producer not noticed for a while.</summary>
        Idle,
    }

    /// <summary>One mistake kind's numbers (<c>&lt;Policy&gt;&lt;Mistakes&gt;</c>): it fires with chance <c>1 − e^(−Rate × Mistakes)</c>.</summary>
    public class AiMistakeConfig
    {
        /// <summary>The kind's rate: the chance is 1 − e^(−Rate × Mistakes), so roughly Rate × Mistakes while small and never above 1.</summary>
        public float Rate;
        /// <summary>How far off an estimate may be at chance 1 (a share; Misjudge, Misread).</summary>
        public float MaxSpread;
        /// <summary>How long a lasting mistake may last at chance 1, in seconds (Stale, Commit, Late, Idle).</summary>
        public float Seconds;
    }

    public class AiPolicyConfig
    {
        // ---- economy ----
        /// <summary>Builders at its main base.</summary>
        public int Builders;
        /// <summary>Extra Builders per expansion.</summary>
        public int BuildersPerExpansion;
        /// <summary>Most expansions.</summary>
        public int MaxExpansions;
        /// <summary>Earliest match second it expands.</summary>
        public float ExpandAfterSeconds;
        /// <summary>When it accepts peace (every difficulty).</summary>
        public AiPeace Peace;
        /// <summary>True when it gifts surplus to teammates (every difficulty).</summary>
        public bool GiftsSurplus;
        /// <summary>Producers beyond the style's it may add while banking.</summary>
        public int ExtraProducers;
        /// <summary>Income per producer it has before it adds another (0: none needed).</summary>
        public float IncomePerProducer;
        /// <summary>Balance it keeps back, in seconds of its upkeep shortfall.</summary>
        public float UpkeepReserveSeconds;
        /// <summary>Share of its projected income that buildings costing upkeep may take together (producers leave room for an army).</summary>
        public float BuildingUpkeepShare;
        /// <summary>A balance above this ...</summary>
        public float BankHigh;
        /// <summary>... for this long is money piling up: it adds production (AI overhaul §3.3).</summary>
        public float BankSeconds;

        // ---- defence and scouting ----
        /// <summary>Gun turrets in front of its HQ early.</summary>
        public int EarlyTurrets;
        /// <summary>True when it defends the chokepoints out of its start region.</summary>
        public bool DefendsChokepoints;
        /// <summary>Scouts on its route at once.</summary>
        public int Scouts;
        /// <summary>Seconds between re-scouting runs.</summary>
        public float RescoutSeconds;

        // ---- fights (AI overhaul §3.1) ----
        /// <summary>Advantage it needs to attack (scaled by the style and its caution).</summary>
        public float AttackAdvantage;
        /// <summary>Local advantage below which it retreats.</summary>
        public float RetreatAdvantage;
        /// <summary>Home's advantage over a threat above which the rest of the army counter-attacks.</summary>
        public float CounterAttackAdvantage;
        /// <summary>v0.21.3 §3.2: the mistake kinds, one entry per <see cref="AiMistake"/> (replaces EstimateNoise, which is <see cref="AiMistake.Misjudge"/>).</summary>
        public Dictionary<AiMistake, AiMistakeConfig> Mistakes = new Dictionary<AiMistake, AiMistakeConfig>();
        /// <summary>Extra targets a splash hit is counted against.</summary>
        public float SplashTargets;
        /// <summary>v0.20: the share of an Artillery's shells that land on a target that keeps moving (the rest it dodges).</summary>
        public float ShellHitShare;
        /// <summary>Damage bonus for out-ranging the other side, at a full range's lead.</summary>
        public float RangeWeight;
        /// <summary>Seconds of fight a Bomber's blast is spread over.</summary>
        public float BomberFightSeconds;
        /// <summary>True when it retreats from losing fights.</summary>
        public bool Retreats;
        /// <summary>True when its units in range focus fire.</summary>
        public bool FocusFire;
        /// <summary>True when it keeps Artillery and Snipers behind the front.</summary>
        public bool KeepsBacklineBack;
        /// <summary>v0.20: Scouts kept ahead of its Artillery and Snipers to spot for them.</summary>
        public int Spotters;
        /// <summary>True when its Diggers dig past enemy walls.</summary>
        public bool DigsPastWalls;

        // ---- targets and squads (AI overhaul §3.4, §3.5) ----
        /// <summary>Tiles of distance that halve a target's score.</summary>
        public float TargetDistanceScale;
        /// <summary>An enemy HQ's value as a target.</summary>
        public float HqValue;
        /// <summary>Its advantage over an enemy's remembered army from which that enemy's HQ is worth this many times more (a finishing blow).</summary>
        public float FinishAdvantage;
        /// <summary>Value added to a Miner target for the income it denies.</summary>
        public float MinerIncomeValue;
        /// <summary>Score factor of a target where an attack lost badly ...</summary>
        public float AvoidFactor;
        /// <summary>... for this long.</summary>
        public float AvoidSeconds;
        /// <summary>Share of its army's value an attack leaves at home after a threat at its base ...</summary>
        public float HomeGuardShare;
        /// <summary>... for this long after that threat.</summary>
        public float HomeGuardSeconds;
        /// <summary>Most units in a raid.</summary>
        public int RaidSize;
        /// <summary>Slowest move speed a raider may have.</summary>
        public float RaidMinSpeed;
        /// <summary>Advantage a raid needs over its target's known defence.</summary>
        public float RaidAdvantage;
        /// <summary>Most seconds a raid lasts.</summary>
        public float RaidSeconds;

        // ---- adaptation (AI overhaul §4) ----
        /// <summary>A trade (enemy value lost over its own) below this is a bad attack ...</summary>
        public float BadTrade;
        /// <summary>... and above this a good one.</summary>
        public float GoodTrade;
        /// <summary>Caution (the attack threshold's factor) is multiplied by this after a bad trade ...</summary>
        public float CautionUp;
        /// <summary>... and by this after a good one ...</summary>
        public float CautionDown;
        /// <summary>... within these bounds.</summary>
        public float MinCaution, MaxCaution;
        /// <summary>Factor on its building counters against Gun turrets once turrets beat one of its attacks.</summary>
        public float TurretCounterBoost;
        /// <summary>Seconds in which an enemy model's peak counts halve when not seen again.</summary>
        public float ModelHalfLife;
        /// <summary>This many enemy combat units seen at once ...</summary>
        public int RushUnits;
        /// <summary>... before this much play mark a rusher.</summary>
        public float RushSeconds;
        /// <summary>An enemy expansion before this much play marks an expander.</summary>
        public float FastExpandSeconds;
        /// <summary>Factor on its first attack's time against a greedy enemy.</summary>
        public float PunishFactor;
        /// <summary>Factor on its army mix's counters to what scouting found (a rush: Flamethrowers and Tanks; a Turtle: Artillery and Diggers).</summary>
        public float ReactionBias;
        /// <summary>Factor on the wait between raids against an enemy it guesses is a Turtle.</summary>
        public float TurtleRaidFactor;
        /// <summary>Seconds after the last threat at its base that a rush counts as seen off.</summary>
        public float RushOverSeconds;
        /// <summary>Seconds between two style switches.</summary>
        public float StyleSwitchSeconds;
        /// <summary>Play time after which a Turtle with the advantage breaks out.</summary>
        public float TurtleBreakoutSeconds;

        // ---- the brain (AI overhaul §2.3, §5.1, §6.1) ----
        /// <summary>Seconds within which a slip of one kind is rolled at most once.</summary>
        public float SlipSeconds;
        /// <summary>Share of its actions per minute that go to the economy pool.</summary>
        public float EconomyShare;
        /// <summary>Per-match variation of its style's numbers (each × 1 ± this).</summary>
        public float Variation;
        /// <summary>Most degrees its gathering point turns off the line to the enemy.</summary>
        public float GatherAngle;
    }

    /// <summary>How one style plays (spec §5.6): the same managers with different weights.</summary>
    public class AiStyleConfig
    {
        /// <summary>v0.21 part 2 §5: the producer it builds first (the build orders' role).</summary>
        public BuildingType FirstProducer;
        /// <summary>v0.21 part 2 §5: its leaning per <see cref="WantCategory"/> (1 neutral), multiplying the strategy's weights.</summary>
        public float[] Lean = { 1f, 1f, 1f, 1f, 1f, 1f };
        /// <summary>Army composition weights by unit type (before counters).</summary>
        public Dictionary<UnitType, float> ArmyMix = new Dictionary<UnitType, float>();
        /// <summary>Producers it keeps by type (the HQ aside).</summary>
        public Dictionary<BuildingType, int> Producers = new Dictionary<BuildingType, int>();
        /// <summary>Miners at its main base.</summary>
        public int Miners;
        /// <summary>Miners at each expansion.</summary>
        public int MinersPerExpansion;
        /// <summary>Expansions it wants (capped by the difficulty's <see cref="AiDifficultyConfig.MaxExpansions"/>).</summary>
        public int Expansions;
        /// <summary>Scales the difficulty's <see cref="AiDifficultyConfig.ExpandAfterSeconds"/>: below 1 expands early, above 1 late.</summary>
        public float ExpandTiming;
        /// <summary>Earliest match second of its first attack.</summary>
        public float FirstAttackSeconds;
        /// <summary>Fewest combat units it attacks with.</summary>
        public int AttackArmySize;
        /// <summary>Scales the difficulty's <see cref="AiDifficultyConfig.AttackRatio"/>: below 1 attacks more readily.</summary>
        public float AttackRatioScale;
        /// <summary>Seconds between attack waves once it has attacked.</summary>
        public float AttackIntervalSeconds;
        /// <summary>Gun turrets it keeps per defended spot.</summary>
        public int Turrets;
        /// <summary>Gun turrets it rings its HQ with, spread round it (playtest 2026-10-30: Turtles left their HQ open from the sides).</summary>
        public int HomeTurrets;
        /// <summary>Scales <see cref="AiPlayConfig.DefenceAfterSeconds"/>: below 1 it starts its defences sooner.</summary>
        public float DefenceStart;
        /// <summary>Jammers it keeps per defended spot.</summary>
        public int Jammers;
        /// <summary>Mines it keeps per defended spot.</summary>
        public int Mines;
        /// <summary>True when it walls its chokepoints.</summary>
        public bool Walls;
        /// <summary>True when it builds a Radar.</summary>
        public bool Radar;
        /// <summary>True when its army holds its chokepoint (Hold) while it isn't attacking (Turtle).</summary>
        public bool HoldsChokes;
        /// <summary>True when it sends raiders at enemy Miners and expansions (AI overhaul §3.5).</summary>
        public bool Raids;
        /// <summary>
        /// v0.21 §6.1: seconds of idling (its army gathered, big enough and allowed to attack, but not attacking) over which
        /// the advantage it wants falls to <see cref="IdleFloor"/> of itself.
        /// </summary>
        public float IdlePatienceSeconds;
        /// <summary>v0.21 §6.1: the share of the advantage it wants that idling never takes it below.</summary>
        public float IdleFloor;
        /// <summary>v0.21 §6.2: the most of its fighting units it keeps at posts (holding ground away from its base).</summary>
        public float PostShare;
        /// <summary>v0.21 §7.2: producers a forward base gets (one more while money piles up).</summary>
        public int ForwardProducers;
        /// <summary>v0.21 §4.2: how many of its defended lanes (top threat axes first) it walls across.</summary>
        public int WallLanes;
        /// <summary>v0.21 §4.2: wall lines per walled lane while money piles up (1: no extra layers).</summary>
        public int MaxWallLayers;

        /// <summary>
        /// v0.21.3 §4.1: the ambitions by name, in the order of <c>WAR2D.Ai.AmbitionKind</c> (the index into
        /// <see cref="AmbitionLean"/> and <see cref="Opening"/>).
        /// </summary>
        public static readonly string[] AmbitionNames = { "Eliminate", "Survive", "Prosper", "Support" };
        /// <summary>v0.21.3 §4.1: its leaning per ambition (&lt;Lean&gt;&lt;Ambitions&gt;; 1 neutral, missing 1), multiplying each ambition's value.</summary>
        public float[] AmbitionLean = { 1f, 1f, 1f, 1f };
        /// <summary>v0.21.3 §4.3: its leaning per method name (&lt;Lean&gt;&lt;Methods&gt;; a method missing here leans 1).</summary>
        public Dictionary<string, float> MethodLean = new Dictionary<string, float>();
        /// <summary>v0.21.3 §4.3: each ambition's extra factor during the opening (&lt;Opening&gt;; missing 1), the first <c>OpeningSeconds</c> of play.</summary>
        public float[] Opening = { 1f, 1f, 1f, 1f };

        /// <summary>Its leaning on ambition <paramref name="index"/> (an <c>AmbitionKind</c>; 1 when out of range).</summary>
        public float AmbitionLeanOf(int index) => AmbitionLean != null && index >= 0 && index < AmbitionLean.Length ? AmbitionLean[index] : 1f;

        /// <summary>Its opening factor on ambition <paramref name="index"/> (an <c>AmbitionKind</c>; 1 when out of range).</summary>
        public float OpeningOf(int index) => Opening != null && index >= 0 && index < Opening.Length ? Opening[index] : 1f;

        /// <summary>Its leaning on the method named <paramref name="name"/> (1 when it has none).</summary>
        public float MethodLeanOf(string name) => name != null && MethodLean != null && MethodLean.TryGetValue(name, out float w) ? w : 1f;

        /// <summary>A deep copy (a brain varies its own).</summary>
        public AiStyleConfig Clone()
        {
            var copy = (AiStyleConfig)MemberwiseClone();
            copy.Lean = (float[])Lean.Clone();
            copy.AmbitionLean = (float[])AmbitionLean.Clone();
            copy.Opening = (float[])Opening.Clone();
            copy.MethodLean = new Dictionary<string, float>(MethodLean);
            copy.ArmyMix = new Dictionary<UnitType, float>(ArmyMix);
            copy.Producers = new Dictionary<BuildingType, int>(Producers);
            return copy;
        }
    }

    /// <summary>
    /// How every AI plays (&lt;Ai&gt;&lt;Play&gt;, plan Task 7): the managers' shared numbers, the same at every difficulty and
    /// style. Difficulty and style change behaviour through their own blocks; these only size and pace it.
    /// </summary>
    public class AiPlayConfig
    {
        /// <summary>Tiles around a start option counted for its gems and open ground.</summary>
        public float OptionRadius;
        /// <summary>Score per gem tile within <see cref="OptionRadius"/> of an option.</summary>
        public float OptionGemWeight;
        /// <summary>Score per ground tile within <see cref="OptionRadius"/>.</summary>
        public float OptionOpenWeight;
        /// <summary>Score per rich field (expansion) within <see cref="OptionExpansionReach"/>, falling to 0 at the reach.</summary>
        public float OptionExpansionWeight;
        /// <summary>Tiles within which an expansion counts for an option.</summary>
        public float OptionExpansionReach;
        /// <summary>Score lost per tile from the nearest teammate's pick (Teams).</summary>
        public float OptionTeammateWeight;
        /// <summary>v0.17: tiles of distance from home that halve an expansion candidate's score (its gem worth).</summary>
        public float ExpansionDistanceScale;
        /// <summary>Tiles from the HQ (or an expansion's centre, by its radius) within which buildings are placed.</summary>
        public float BaseRadius;
        /// <summary>Free tiles kept around a new producer, Radar or Jammer, so paths stay open (not Miners, turrets or bombs).</summary>
        public int BuildingGap;
        /// <summary>Candidate anchors a placement search tries per think (a longer search goes on next think).</summary>
        public int PlacementTriesPerThink;
        /// <summary>Seconds a placed building's footprint stays reserved until the building shows up in its view.</summary>
        public float PendingSeconds;
        /// <summary>Seconds an anchor where a placement was refused (or never showed up) stays out of its search.</summary>
        public float BlockedSeconds;
        /// <summary>Seconds before a building request whose search found no spot is searched again.</summary>
        public float SearchRetrySeconds;
        /// <summary>Seconds between two re-plans of its defended spots and gathering point.</summary>
        public float ReplanSeconds;
        /// <summary>Tiles around a defended spot its turrets, bombs and Jammers go within.</summary>
        public float DefenceSpread;
        /// <summary>Builders sent to each blueprint.</summary>
        public int BuildersPerBlueprint;
        /// <summary>Seconds before the same blueprint, repair or scout target is assigned again.</summary>
        public float AssignSeconds;
        /// <summary>Health share below which a finished building is repaired.</summary>
        public float RepairBelow;
        /// <summary>Units kept queued on each producer.</summary>
        public int QueueAhead;
        /// <summary>Units queued at once on an empty army producer when it can pay for them all (a queue button's step).</summary>
        public int QueueBatch;
        /// <summary>Share of its income its upkeep may reach (upkeep-keeping difficulties), without a bank.</summary>
        public float UpkeepIncomeShare;
        /// <summary>Seconds of its upkeep Normal and Hard always keep in hand.</summary>
        public float UpkeepFloorSeconds;
        /// <summary>Seconds of an upkeep deficit its balance must cover before it accepts one.</summary>
        public float UpkeepBankSeconds;
        /// <summary>Income left over its upkeep (per second) below which it builds Miners beyond its style's count.</summary>
        public float UpkeepHeadroom;
        /// <summary>Balance above which an AI whose upkeep has caught up with its income expands before its time.</summary>
        public float CappedExpandResources;
        /// <summary>Tiles from the HQ towards the enemy where the army gathers.</summary>
        public float GatherDistance;
        /// <summary>Tiles around an army's centre that count as its fight (strength on both sides).</summary>
        public float ArmyRadius;
        /// <summary>Seconds between two re-orders of the same group.</summary>
        public float OrderSeconds;
        /// <summary>Units gathered at home sent on as reinforcements to an attack.</summary>
        public int ReinforceSize;
        /// <summary>Tiles from the HQ within which home units come to defend.</summary>
        public float DefendRadius;
        /// <summary>Share (0..1) of the army mix moved to counters when it has seen enemy units.</summary>
        public float CounterShift;
        /// <summary>Weight of the building counters against the unit counters (Hard).</summary>
        public float BuildingCounterWeight;
        /// <summary>Share of light units among the enemies seen above which it adds a turret per defended spot (Normal, Hard).</summary>
        public float LightTurretShare;
        /// <summary>Tiles behind the front its Artillery and Snipers stay (Hard).</summary>
        public float BacklineDistance;
        /// <summary>v0.20: tiles ahead of the front its spotters go, so its gun line can fire to full range.</summary>
        public float SpotterLead;
        /// <summary>Visible enemy units within a bomber's blast that make it detonate.</summary>
        public int BomberClump;
        /// <summary>Bombers it checks for a detonation per think (a bound on its work in a huge fight).</summary>
        public int BomberChecks;
        /// <summary>Match seconds before it scouts with any unit when it has no Scout.</summary>
        public float ScoutAfterSeconds;
        /// <summary>Match seconds before it builds defences beyond its build order's.</summary>
        public float DefenceAfterSeconds;
        /// <summary>Tiles past its start region's edge along a lane where a chokepoint defence goes.</summary>
        public float DefenceDistance;
        /// <summary>Most chokepoints it defends.</summary>
        public int MaxDefendedSpots;
        /// <summary>Tiles left open in the middle of a chokepoint wall for its own army.</summary>
        public int WallGap;
        /// <summary>Most seconds a retreat lasts.</summary>
        public float RetreatSeconds;
        /// <summary>A Gun turret's strength as a share of its cost (it can't move, but hits hard).</summary>
        public float TurretStrength;
        /// <summary>Tiles short of its target where an attack group stages (gathers) before it engages.</summary>
        public float StageDistance;
        /// <summary>Share of the group at the staging point that starts the engagement ...</summary>
        public float StageShare;
        /// <summary>... or after this long staging, whichever comes first.</summary>
        public float StageSeconds;
        /// <summary>Normal, Hard: upkeep-capped (no room for another unit) with this much in hand, it attacks without the strength check.</summary>
        public float MaxedAttackResources;
        /// <summary>A blueprint that makes no progress this long is cancelled (unreachable, or never staffed).</summary>
        public float StuckBlueprintSeconds;
        /// <summary>A threat to its base worth at least this share of its attack group (and more than home holds) calls the attack back.</summary>
        public float RecallShare;
        /// <summary>Most seconds an attack group marches to its staging point before the staging wait starts anyway.</summary>
        public float MarchSeconds;
        /// <summary>Seconds of play after which a difficulty's <c>EarlyTurrets</c> go up.</summary>
        public float EarlyTurretSeconds;
        /// <summary>Map size (tiles a side) at which a difficulty runs all its <c>Scouts</c>; smaller maps get proportionally fewer (at least one).</summary>
        public int ScoutsFullMapSize;
        /// <summary>A scout gives up a route stop it hasn't reached or seen in this long.</summary>
        public float ScoutStopSeconds;
        /// <summary>A march's staging wait starts at the latest after its slowest unit's travel time times this (and never before <see cref="MarchSeconds"/>).</summary>
        public float MarchSlack;
        /// <summary>A losing fight at the front whose units are under this share of the attack group's strength is a strung-out vanguard: the group regroups instead of retreating.</summary>
        public float RegroupShare;
        /// <summary>A Miner search that found no spot (and nothing to explore) marks that area full for this long (Miner saturation, expansions).</summary>
        public float SaturatedSeconds;
        /// <summary>Half-side of the patch of anchors kept out of its search around a stuck blueprint it cancelled (its Builders couldn't reach it).</summary>
        public int StuckPatch;
        /// <summary>An attack's staging timer starts the fight only once at least this share of the group is there (2026-11-23).</summary>
        public float StageMinShare;
        /// <summary>Past its march limit, group units still farther than this many army radii from the stage are let go (they gather again).</summary>
        public float StragglerRadius;
        /// <summary>An attack that has lost this share of the group's worth at a bad trade so far retreats (2026-11-23).</summary>
        public float RetreatLossShare;
        /// <summary>A target's score is divided by 1 + this × (what defends it over its own force): weakly defended targets first.</summary>
        public float DefenceWeight;
    }

    /// <summary>The AI's diplomacy (spec §7, O5, O6).</summary>
    public class AiDiplomacyConfig
    {
        /// <summary>Seconds a non-teammate sharing vision must go without hitting it before it is offered peace.</summary>
        public float PeaceSeconds;
        /// <summary>Seconds it refuses peace from someone who broke it.</summary>
        public float GrudgeSeconds;
        /// <summary>Its strength over theirs (as seen) above which it is clearly winning.</summary>
        public float WinningRatio;
        /// <summary>Its strength over theirs (as seen) below which it is losing.</summary>
        public float LosingRatio;
        /// <summary>Resources above which it has a surplus to gift.</summary>
        public float GiftSurplus;
        /// <summary>Seconds the surplus must last before it gifts.</summary>
        public float GiftSurplusSeconds;
        /// <summary>Share (0..1) of its balance it gifts.</summary>
        public float GiftShare;
        /// <summary>Factor applied once to <see cref="PeaceSeconds"/> by a gift from a non-teammate.</summary>
        public float GiftPeaceFactor;
    }

    /// <summary>The brain's own bookkeeping (plan Task 6): the action budget, proposals, threats and memory. The same for every difficulty.</summary>
    public class AiBrainConfig
    {
        /// <summary>v0.21.3 §3.1: the curves Speed resolves through.</summary>
        public AiSpeedConfig Speed = new AiSpeedConfig();
        /// <summary>Seconds of its actions per minute the budget may save up (a burst after a quiet spell).</summary>
        public float BudgetBurstSeconds;
        /// <summary>Seconds a proposal the budget couldn't afford waits before it is dropped (managers propose again).</summary>
        public float ProposalWaitSeconds;
        /// <summary>Tiles from its own buildings within which a seen enemy unit is a threat.</summary>
        public float ThreatRadius;
        /// <summary>Seconds a last-seen enemy army is remembered.</summary>
        public float ArmyMemorySeconds;
        /// <summary>Seconds an event (an alert, a threat) stays on the blackboard.</summary>
        public float EventMemorySeconds;
    }

    /// <summary>The reach map and breaches (v0.21 Warpath §3, §4.1), the same at every difficulty.</summary>
    public class AiReachConfig
    {
        /// <summary>Tiles a relabel of the reach map labels per think (it is spread over thinks).</summary>
        public int TilesPerThink;
        /// <summary>A walled target's worth is divided by (1 + its breach's wall health / this).</summary>
        public float BreachCostScale;
        /// <summary>Seconds a breach may take once its group is at the wall before it gives the target up.</summary>
        public float BreachSeconds;
        /// <summary>Tiles short of the first breach wall its group stages.</summary>
        public float BreachStage;
    }

    /// <summary>
    /// v0.21 Warpath (§5 to §7), the same at every style. The Max counts are Hard's; Normal and Easy scale them (see
    /// <c>AiContext.MaxPosts</c> and the others).
    /// </summary>
    public class AiWarpathConfig
    {
        /// <summary>Seconds over which what it saw come through a lane counts half as much (§5).</summary>
        public float AxisHalfLifeSeconds;
        /// <summary>Most posts.</summary>
        public int MaxPosts;
        /// <summary>Units a post holds.</summary>
        public int PostSize;
        /// <summary>Tiles round a post site its group guards.</summary>
        public float PostRadius;
        /// <summary>Seconds between post site choices.</summary>
        public float PostSeconds;
        /// <summary>Most raids out at once.</summary>
        public int MaxRaids;
        /// <summary>Expansions beyond its most while money piles up (§7.1).</summary>
        public int BankedExpansions;
        /// <summary>Most forward bases.</summary>
        public int MaxForwardBases;
        /// <summary>An expansion's score is divided by 1 + this × the enemy pressure near it (§7.3).</summary>
        public float SafetyWeight;
        /// <summary>Tiles ahead of a defended spot (out of its base) where its wall line crosses the lane (§4.2).</summary>
        public float WallAhead;
        /// <summary>Seconds between its checks for destroyed wall tiles to put back (§4.2).</summary>
        public float WallCheckSeconds;
        /// <summary>Seconds a started wall line stays wanted after its lane stops asking for it (a turret lost, the threat dipped).</summary>
        public float WallGraceSeconds;
        /// <summary>Seconds a wall blueprint waits before a Builder is sent to it ahead of building blueprints.</summary>
        public float WallBuilderWaitSeconds;
        /// <summary>Mines added per defended spot while it fortifies (§7.1 rung 5).</summary>
        public int FortifyMines;
        /// <summary>
        /// §7.1: the late rungs (more expansions, forward bases, fortifying) wait until it is overflowing: banked, its opening
        /// done, and at least this many seconds of income in hand (and four times <c>BankHigh</c>).
        /// </summary>
        public float OverflowSeconds;
    }

    /// <summary>v0.21 part 2: the planner, the decision log and the blueprint rules (spec 2026-11-22-v0.21-planner).</summary>
    public class AiPlannerConfig
    {
        /// <summary>Decision log lines kept per AI (dev only).</summary>
        public int LogSize;
        /// <summary>Times in a row a blueprint's Builders may stop short of it before it is cancelled as unreachable.</summary>
        public int UnreachableTries;

        // ---- goal triggers (part 3: the stance is gone; these feed the Defend, Recover, Tech and Open proposers) ----
        /// <summary>Enemy army near its bases over its own by this much: a Defend goal.</summary>
        public float HoldRatio;
        /// <summary>Share of its buildings' worth lost within <see cref="RecoverSeconds"/>: Recover.</summary>
        public float RecoverLoss;
        public float RecoverSeconds;
        /// <summary>Income per producer over which, with no threat and a producer type its style wants missing, it techs.</summary>
        public float TechIncome;
        /// <summary>Most seconds of Open (it leaves when its first producer and home Miners stand, or after this).</summary>
        public float OpenSeconds;

        // ---- the timeline (§6) ----
        /// <summary>Items the timeline keeps.</summary>
        public int TimelineLength;
        /// <summary>Seconds of income it counts on when reserving money for items ahead.</summary>
        public float ProjectSeconds;
        /// <summary>An item is placed only when a Builder can start it within this many seconds.</summary>
        public float StartWithinSeconds;
        /// <summary>Items waiting this long on Builders (not money) count towards the Staff goal's backlog.</summary>
        public float BuilderWaitSeconds;
        /// <summary>v0.21 part 3: weight per category of a want no goal claims (by <see cref="WantCategory"/>).</summary>
        public float[] BaseWeights = new float[6];

        /// <summary>The weight of a category for a want no goal claims.</summary>
        public float Weight(WantCategory category) => BaseWeights[(int)category];
    }

    /// <summary>
    /// v0.21 part 3 (spec 2026-11-23-v0.21-commander): goals, Builders, walls, forces, production, unit control,
    /// forecasts, the attack memory and allies. Every difficulty plays them.
    /// </summary>
    public class AiCommanderConfig
    {
        // ---- goals (§4) ----
        public float GoalSeconds, SwitchMargin, DeadlineSlack;
        /// <summary>Seconds a started goal runs before a newcomer may outscore it (commitment).</summary>
        public float CommitSeconds;
        /// <summary>Goals at once, forces besides guards, plan horizon, forecast reach.</summary>
        public int MaxGoals, MaxForces;
        public float GoalHorizonSeconds, ForecastSeconds;
        // ---- Builders and expansions (§5, §6) ----
        /// <summary>Most Builders; share of a Builder's time spent building; Builders an expansion claims; escort radius.</summary>
        public int MaxBuilders, ExpansionBuilders;
        public float BuilderUse, EscortRadius;
        // ---- walls (§13) ----
        public float WallReach, MaxWallSpan, WallThreat;
        // ---- forces (§7) ----
        public float PincerShare, PincerSlack;
        // ---- production (§8) ----
        public float StyleLean, TechGain;
        /// <summary>v0.21.3 §4.3: units a Capability's Tech method makes first (Produce after its producer stands).</summary>
        public int CapabilityFirstUnits;
        /// <summary>v0.21.3 §4.3: the strength of a Know probe's force (about two Tanks).</summary>
        public float ProbeStrength;
        /// <summary>v0.21.3 §4.3: a Defend's attack is beaten once no enemy force it believes in is within the base for this long.</summary>
        public float DefendClearSeconds;
        // ---- unit control (§9) ----
        public float PullBackHealth, KiteMargin, KiteSeconds, CutOffSeconds;
        // ---- forecasts (§10) ----
        public float ForecastConfidence;
        // ---- attack memory (§11) ----
        public float FailedRaise, OtherLaneBonus;
        public int GiveUpAttempts;
        // ---- allies (§12) ----
        public float JoinStrength, JoinSeconds;
        /// <summary>Forecasts act (a Defend goal, the army waiting, an attack held) only once this share of the attacks it saw were forecast, after <c>3</c> attacks.</summary>
        public float ForecastTrust;
        // ---- v0.21.3 objectives and plans (§4.2, §6) ----
        /// <summary>Objectives running at once (Defend runs besides them).</summary>
        public int MaxObjectives;
        /// <summary>Seconds between ambition rounds (objectives proposed and chosen).</summary>
        public float AmbitionSeconds;
        /// <summary>Seconds per bucket of the projection (it spans <see cref="GoalHorizonSeconds"/>).</summary>
        public float BucketSeconds;
        /// <summary>Seconds a dropped objective's key rests before it may start again.</summary>
        public float RestSeconds;
        /// <summary>
        /// v0.21.3 §6.1: seconds after an objective started during which commitment (Builders or a force on their way) keeps
        /// it past its deadline; after that its deadline applies again (part 3's Expand goals waited as long).
        /// </summary>
        public float CommitMaxSeconds = 600f;
        /// <summary>v0.21.3 §6.4: placements of a Place step refused (or searches without a spot) before the step fails.</summary>
        public int PlaceRefusals = 3;
        /// <summary>v0.21.3 §6.4: seconds a Produce step waits with no producer of its type standing, being built or planned before it fails.</summary>
        public float ProducerWaitSeconds = 30f;
        /// <summary>v0.21.3 §6.4: seconds of Playing during which the Scouting reflex sweeps the start sites for the first enemy bases (after that its Scout steps are the commander's).</summary>
        public float OpeningScoutSeconds = 120f;
        /// <summary>
        /// Tiles past a region's radius that Builders claimed for it (an expansion, a Take region plan) may work in, and count
        /// as arrived within.
        /// </summary>
        public float ClaimMargin = 10f;
        /// <summary>
        /// v0.21.3 §4.3: the name of every method the commander has (<c>MethodLibrary.Standard</c> registers exactly these;
        /// <c>MethodLibrary.Names</c> is this array). &lt;Methods&gt; must list each of them once and nothing else. Kept here so
        /// the parser, which can't see the AI assembly, checks the config against it.
        /// </summary>
        public static readonly System.Collections.Generic.IReadOnlyList<string> MethodNames = System.Array.AsReadOnly(new[]
        {
            "TakeRegion.Full", "TakeRegion.Quick", "TakeRegion.Forward",
            "HoldLane.Turrets", "HoldLane.Wall", "HoldLane.Guard",
            "Army.Produce", "Army.ExpandProduction",
            "Capability.Tech",
            "Know.Scout", "Know.Radar", "Know.Probe",
            "Strike.Raid", "Strike.Post",
            "DestroyBase.Timing", "DestroyBase.Siege", "DestroyBase.Starve", "DestroyBase.Joint",
            "Defend.Hold", "Defend.Respond", "Defend.Recall",
        });

        /// <summary>Method weights by name (&lt;Methods&gt;&lt;Method name="..."&gt;weight&lt;/Method&gt;).</summary>
        public System.Collections.Generic.Dictionary<string, float> Methods = new System.Collections.Generic.Dictionary<string, float>();
        /// <summary>v0.21.3 §4.1: the ambitions' weights (&lt;Ambitions&gt;).</summary>
        public AiAmbitionsConfig Ambitions = new AiAmbitionsConfig();
    }

    /// <summary>v0.21.3 §4.1: how the four ambitions value the situation (&lt;Commander&gt;&lt;Ambitions&gt;).</summary>
    public class AiAmbitionsConfig
    {
        /// <summary>Seconds of play from the start during which the styles' &lt;Opening&gt; factors apply (§4.3).</summary>
        public float OpeningSeconds;
        public AiEliminateConfig Eliminate = new AiEliminateConfig();
        public AiSurviveConfig Survive = new AiSurviveConfig();
        public AiProsperConfig Prosper = new AiProsperConfig();
        public AiSupportConfig Support = new AiSupportConfig();
    }

    /// <summary>
    /// Eliminate: per enemy, with r = our strength now / max(1, their believed army + DefenceWeight × their known defence),
    /// <c>Base × 2r / (1 + r)</c>, + <c>AllyPushBonus</c> when an ally pushes them.
    /// </summary>
    public class AiEliminateConfig
    {
        public float Base, DefenceWeight, AllyPushBonus;
        /// <summary>Seconds ahead its Army objective is wanted by (and its strength projected to).</summary>
        public float ArmyLeadSeconds;
        /// <summary>An enemy base last seen longer ago than this is scouted again (a Know objective).</summary>
        public float KnowFreshSeconds;
        /// <summary>Each objective's worth against the ambition's value (Destroy base 1).</summary>
        public float ArmyWorth, KnowWorth, StrikeWorth, BreachWorth;
    }

    /// <summary>
    /// Survive: <c>Base + ThreatWeight × the top lane threat + ForecastWeight × trusted forecast strength / own strength +
    /// LossWeight × worth lost in RecoverSeconds / worth</c>.
    /// </summary>
    public class AiSurviveConfig
    {
        public float Base, ThreatWeight, ForecastWeight, LossWeight;
        /// <summary>Believed enemy strength on a lane at or under this is no threat (about three of the cheapest fighting unit).</summary>
        public float ThreatMin;
        /// <summary>A lane threat (0..1) above this, lacking its turrets, is held (a Hold lane objective).</summary>
        public float HoldThreat;
        /// <summary>Its defence Army's strength is the threat's times this.</summary>
        public float DefendMargin;
        /// <summary>A Defend objective's value (very high: it always starts).</summary>
        public float DefendValue;
    }

    /// <summary>
    /// Prosper: <c>Base × max(0, IncomeWant − income) / IncomeWant + BankWeight × bank / BankRef</c>, IncomeWant =
    /// <c>IncomeWantAt0 + IncomeWantPerMinute × minutes of play</c>.
    /// </summary>
    public class AiProsperConfig
    {
        public float Base, IncomeWantAt0, IncomeWantPerMinute, BankWeight, BankRef;
        /// <summary>The best regions (by region score) proposed for taking each round.</summary>
        public int ExpandCandidates;
    }

    /// <summary>Support: per ally, <c>AllyAttacked × worth threatened / their worth + AllyPush × (an ally push it could join)</c>.</summary>
    public class AiSupportConfig
    {
        public float AllyAttacked, AllyPush;
    }

    /// <summary>v0.21 part 2 §7.1: base layouts.</summary>
    public class AiLayoutConfig
    {
        /// <summary>Tiles across a corridor kept clear of buildings.</summary>
        public int CorridorWidth;
        /// <summary>Most tiles from the nearest own building a defence plot stands.</summary>
        public float DefenceReach;
        /// <summary>Times a plot may fail its placement check before it is dropped.</summary>
        public int PlotFailLimit;
        /// <summary>Seconds after which a layout is redrawn anyway.</summary>
        public float LayoutSeconds;
        /// <summary>Most tiles a layout's route search visits.</summary>
        public int LayoutTilesPerThink;
    }

    /// <summary>v0.21 part 2 §7.2, §8: defence, expansion packages, alarms and responses.</summary>
    public class AiDefenceConfig
    {
        /// <summary>Tiles round an own building within which an enemy raises an alarm.</summary>
        public float AlarmRadius;
        /// <summary>Seconds with no enemy seen after which an alarm closes.</summary>
        public float AlarmQuietSeconds;
        /// <summary>The advantage a response wants over the enemy at an alarm.</summary>
        public float ResponseAdvantage;
        /// <summary>An enemy force over this share of its army (or any at home) is the army's to meet.</summary>
        public float MainResponseShare;
    }

    /// <summary>When the AI surrenders (spec §8).</summary>
    public class AiConcedeConfig
    {
        /// <summary>Match minutes before it may concede.</summary>
        public float MinMinutes;
        /// <summary>Seconds both conditions must hold.</summary>
        public float Seconds;
        /// <summary>Its strength over the strongest enemy force seen recently below which it is hopeless.</summary>
        public float Ratio;
        /// <summary>Seconds back the strongest enemy force seen counts.</summary>
        public float SeenWindowSeconds;
        /// <summary>Seconds of income it counts on when asking whether it can afford a unit.</summary>
        public float IncomeSeconds;
    }
}
