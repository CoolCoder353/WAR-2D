using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Unit control in fights (v0.21 part 3 §9), on the AI's attentive thinks, for any group in a fight (the Main force and
    /// the forces the commander runs), every order an action from its normal budget, below retreats and alarm responses:
    /// <list type="bullet">
    /// <item><b>Matchup targeting</b> (<c>MatchupInsight</c>): each unit type goes after the nearest enemy of the class it
    /// does most damage per second to (<see cref="FightModel.Rate"/>), one action per type.</item>
    /// <item><b>Pull back the hurt</b> (<c>ControlInsight</c>): units under <c>PullBackHealth</c> step out of a fight that
    /// holds without them (the local advantage stays over the retreat line).</item>
    /// <item><b>Keep range</b> (<c>ControlInsight</c>): units that outrange the nearest enemy by <c>KiteMargin</c> step
    /// back when it comes inside their range, at most once per <c>KiteSeconds</c> per group.</item>
    /// </list>
    /// Partial retreats are the Army's regroup (only the losing front falls back).
    /// </summary>
    public static class UnitControl
    {
        private static readonly List<int> ids = new List<int>(64);
        private static readonly List<AiUnit> enemies = new List<AiUnit>(64);
        private static readonly List<AiUnit> own = new List<AiUnit>(64);
        private static readonly Dictionary<long, double> lastAt = new Dictionary<long, double>();

        /// <summary>Control actions proposed so far, by any AI (dev reads; per brain in <see cref="ArmyManager.ControlActions"/>).</summary>
        public static int Proposed { get; private set; }

        /// <summary>Controls a group in a fight round <paramref name="centre"/>; returns true when it targeted by matchup (no focus fire needed).</summary>
        public static bool Fight(AiContext ai, TeamView view, AiState state, ICollection<int> group, float2 centre, int key)
        {
            AiDifficultyConfig d = ai.Difficulty;
            if (!ai.Attentive || (!d.MatchupTargeting && !d.PullsBack && !d.KeepsRange)) return false;
            AiPlayConfig play = ai.Config.Play;
            AiCommanderConfig cfg = ai.Config.Commander;
            float r = play.ArmyRadius;
            enemies.Clear();
            foreach (AiUnit u in view.OtherUnits)
                if (view.IsEnemy(u.OwnerId) && math.distancesq(u.Position, centre) <= r * r) enemies.Add(u);
            if (enemies.Count == 0) return false;
            own.Clear();
            foreach (AiUnit u in view.OwnUnits)
                if (group.Contains(u.Id) && math.distancesq(u.Position, centre) <= 4f * r * r) own.Add(u);
            if (own.Count == 0) return false;
            if (lastAt.Count > 4096) lastAt.Clear();
            long brainKey = (long)ai.Owner << 40;
            bool targeted = false;

            // Pull back the hurt, if the fight holds without them.
            if (d.PullsBack && Due(ai, brainKey ^ ((long)key << 8) ^ 1, play.OrderSeconds))
            {
                ids.Clear();
                foreach (AiUnit u in own)
                    if (u.MaxHealth > 0f && u.Health < u.MaxHealth * cfg.PullBackHealth && u.Type != UnitType.Bomber) ids.Add(u.Id);
                if (ids.Count > 0 && ids.Count < own.Count)
                {
                    Force theirs = AiForces.EnemyNear(ai, centre, r);
                    var keep = new HashSet<int>(group);
                    foreach (int id in ids) keep.Remove(id);
                    Force without = AiForces.Own(ai, keep, centre, 2f * r);
                    if (AiForces.Advantage(ai, without, theirs) >= d.RetreatAdvantage * 1.5f)
                    {
                        float2 away = centre - EnemyCentre();
                        float len = math.length(away);
                        float2 to = centre + (len > 0.01f ? away / len : new float2(1f, 0f)) * (r * 0.8f);
                        ai.Propose(AiPriority.Normal + 6f, AiAction.OrderUnits(ids, OrderKind.Move, state.GroundNear(to, 4)), AiKeys.Of(AiKeys.Backline, key, 1));
                        Counted(ai);
                        foreach (int id in ids) for (int k = own.Count - 1; k >= 0; k--) if (own[k].Id == id) own.RemoveAt(k);
                    }
                }
            }

            // Keep range: units that outrange the nearest enemy step back when it closes in.
            if (d.KeepsRange && Due(ai, brainKey ^ ((long)key << 8) ^ 2, cfg.KiteSeconds))
            {
                ids.Clear();
                float2 stepTo = 0f;
                foreach (AiUnit u in own)
                {
                    UnitConfig c = state.UnitOf(u.Type);
                    if (c == null || c.Range <= 0f) continue;
                    AiUnit near = Nearest(u.Position, out float dist);
                    UnitConfig e = state.UnitOf(near.Type);
                    float theirs = e != null ? e.Range : 0f;
                    if (c.Range < theirs + cfg.KiteMargin || dist >= c.Range - 0.5f) continue;
                    ids.Add(u.Id);
                    float2 away = u.Position - near.Position;
                    float len = math.length(away);
                    stepTo += u.Position + (len > 0.01f ? away / len : 0f) * math.min(3f, c.Range - dist);
                }
                if (ids.Count > 0)
                {
                    stepTo /= ids.Count;
                    ai.Propose(AiPriority.Normal + 5f, AiAction.OrderUnits(ids, OrderKind.Move, state.GroundNear(stepTo, 3)), AiKeys.Of(AiKeys.Backline, key, 2));
                    Counted(ai);
                    foreach (int id in ids) for (int k = own.Count - 1; k >= 0; k--) if (own[k].Id == id) own.RemoveAt(k);
                }
            }

            // Matchup targeting: each type at the nearest enemy of the class it hurts most.
            if (d.MatchupTargeting && Due(ai, brainKey ^ ((long)key << 8) ^ 3, play.OrderSeconds))
            {
                types.Clear();
                foreach (AiUnit u in own) if (u.Type != UnitType.Bomber && u.Type != UnitType.Digger && u.Type != UnitType.Builder) types.Add(u.Type);
                foreach (UnitType t in types)
                {
                    UnitConfig c = state.UnitOf(t);
                    if (c == null) continue;
                    ids.Clear();
                    float2 at = 0f;
                    foreach (AiUnit u in own) if (u.Type == t) { ids.Add(u.Id); at += u.Position; }
                    if (ids.Count == 0) continue;
                    at /= ids.Count;
                    AiUnit best = default;
                    float bestScore = 0f;
                    foreach (AiUnit e in enemies)
                    {
                        UnitConfig ec = state.UnitOf(e.Type);
                        if (ec == null) continue;
                        float rate = FightModel.Rate(ai.Game, t, c, ec.Armour, ai.Policy);
                        float score = rate / (1f + math.distance(at, e.Position) / 8f) * (e.MaxHealth > 0f ? 1.5f - 0.5f * e.Health / e.MaxHealth : 1f);
                        if (score > bestScore) { bestScore = score; best = e; }
                    }
                    if (bestScore <= 0f) continue;
                    ai.Propose(AiPriority.Normal + 4f, AiAction.AttackUnit(ids, best.Id, (int2)math.floor(best.Position)), AiKeys.Of(AiKeys.Focus, key, (int)t));
                    Counted(ai);
                    targeted = true;
                }
            }
            return targeted;
        }

        private static readonly HashSet<UnitType> types = new HashSet<UnitType>();

        private static void Counted(AiContext ai)
        {
            Proposed++;
            ai.State.ControlActions++;
        }

        private static bool Due(AiContext ai, long key, float every)
        {
            if (lastAt.TryGetValue(key, out double at) && ai.Now - at < every && ai.Now >= at) return false;
            lastAt[key] = ai.Now;
            return true;
        }

        private static float2 EnemyCentre()
        {
            float2 s = 0f;
            foreach (AiUnit e in enemies) s += e.Position;
            return enemies.Count > 0 ? s / enemies.Count : 0f;
        }

        private static AiUnit Nearest(float2 p, out float dist)
        {
            AiUnit best = default;
            float bestD = float.MaxValue;
            foreach (AiUnit e in enemies)
            {
                float d = math.distancesq(p, e.Position);
                if (d < bestD) { bestD = d; best = e; }
            }
            dist = math.sqrt(bestD);
            return best;
        }
    }
}
