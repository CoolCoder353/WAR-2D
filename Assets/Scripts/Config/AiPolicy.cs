using System;

namespace Config
{
    /// <summary>
    /// Resolves a difficulty: the one policy, played at the difficulty's speed and with its mistakes. Difficulties differ
    /// only in <c>ThinkSeconds</c>, <c>ActionsPerMinute</c>, <c>ReactionSeconds</c> and <c>Mistakes</c> (owner,
    /// 2026-11-24); everything else comes from the policy and the commander, the same for every difficulty.
    /// </summary>
    public static class AiPolicy
    {
        /// <summary>The fields of <see cref="AiDifficultyConfig"/> a difficulty may set; every other field is the policy's.</summary>
        public static readonly string[] DifficultyFields = { nameof(AiDifficultyConfig.ThinkSeconds), nameof(AiDifficultyConfig.ActionsPerMinute), nameof(AiDifficultyConfig.ReactionSeconds), nameof(AiDifficultyConfig.Mistakes) };

        /// <summary>The settings the managers play by for one difficulty.</summary>
        public static AiDifficultyConfig Resolve(AiPolicyConfig p, AiHandicapConfig h, AiCommanderConfig m = null)
        {
            m ??= new AiCommanderConfig { MaxGoals = 6, MaxForces = 4, GoalHorizonSeconds = 240, ForecastSeconds = 90, MaxBuilders = 24, ExpansionBuilders = 2 };
            return new AiDifficultyConfig
            {
                // The difficulty: speed and mistakes.
                ThinkSeconds = h.ThinkSeconds,
                ActionsPerMinute = h.ActionsPerMinute,
                ReactionSeconds = h.ReactionSeconds,
                Mistakes = Clamp01(h.Mistakes),

                // The policy, the same for every difficulty.
                Builders = p.Builders,
                BuildersPerExpansion = p.BuildersPerExpansion,
                MaxExpansions = p.MaxExpansions,
                ExpandAfterSeconds = p.ExpandAfterSeconds,
                SaturatesMiners = true,
                ExtraProducers = p.ExtraProducers,
                IncomePerProducer = p.IncomePerProducer,
                KeepsUpkeepPaid = true,
                UpkeepReserveSeconds = p.UpkeepReserveSeconds,

                CounterWeight = 1f,
                BuildingCounterWeight = 1f,
                ArmyMemoryScale = 1f,
                Scouts = Math.Max(1, p.Scouts),
                RescoutSeconds = p.RescoutSeconds,
                Scouting = AiScouting.RegularWithRadar,

                SpecialUse = 1f,
                Retreats = p.Retreats,
                FocusFire = p.FocusFire,
                KeepsBacklineBack = p.KeepsBacklineBack,
                Spotters = p.Spotters,
                DigsPastWalls = p.DigsPastWalls,
                Breaches = p.DigsPastWalls,
                AttackAdvantage = p.AttackAdvantage,
                RetreatAdvantage = p.RetreatAdvantage,
                DefendsChokepoints = p.DefendsChokepoints,
                EarlyTurrets = p.EarlyTurrets,

                Peace = p.Peace,
                GiftsSurplus = p.GiftsSurplus,

                // v0.21 part 3 §3: planning depth and unit control.
                MaxGoals = Math.Max(1, m.MaxGoals),
                MaxForces = Math.Max(1, m.MaxForces),
                GoalHorizonSeconds = m.GoalHorizonSeconds,
                Forecasts = true,
                ForecastSeconds = m.ForecastSeconds,
                AttackMemory = true,
                Allied = true,
                MaxBuilders = Math.Max(p.Builders, m.MaxBuilders),
                ExpansionBuilders = Math.Max(1, m.ExpansionBuilders),
                MatchupTargeting = true,
                PullsBack = true,
                KeepsRange = true,
                PartialRetreat = true,
            };
        }

        /// <summary>Fills <see cref="AiConfig.Difficulties"/> from the policy and every difficulty's speed and mistakes.</summary>
        public static void ResolveAll(AiConfig config)
        {
            config.Difficulties.Clear();
            foreach (var h in config.Handicaps) config.Difficulties[h.Key] = Resolve(config.Policy, h.Value, config.Commander);
        }

        private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
    }
}
