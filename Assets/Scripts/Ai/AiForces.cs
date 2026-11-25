using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// The forces the fight model compares (AI overhaul §3.1), built only from what the AI may know: its own units, enemy
    /// units in its view now, the enemy turrets it knows (seen or ghosts), and its enemy models' remembered armies.
    /// </summary>
    public static class AiForces
    {
        /// <summary>
        /// Its own fighting units (not Builders): those in <paramref name="group"/> when it is given, within
        /// <paramref name="radius"/> of <paramref name="at"/> when the radius is above 0.
        /// </summary>
        public static Force Own(AiContext ai, ICollection<int> group = null, float2 at = default, float radius = 0f)
        {
            var f = new Force();
            float r2 = radius * radius;
            foreach (AiUnit u in ai.View.OwnUnits)
            {
                if (u.Type == UnitType.Builder) continue;
                if (group != null && !group.Contains(u.Id)) continue;
                if (radius > 0f && math.distancesq(u.Position, at) > r2) continue;
                FightModel.AddUnit(ref f, ai.Game, u.Type, Share(u.Health, u.MaxHealth), ai.Policy);
            }
            return f;
        }

        /// <summary>The enemy units it sees now within <paramref name="radius"/> of a point, plus the enemy turrets it knows there.</summary>
        public static Force EnemyNear(AiContext ai, float2 at, float radius)
        {
            var f = new Force();
            float r2 = radius * radius;
            TeamView view = ai.View;
            foreach (AiUnit u in view.OtherUnits)
                if (view.IsEnemy(u.OwnerId) && math.distancesq(u.Position, at) <= r2)
                    FightModel.AddUnit(ref f, ai.Game, u.Type, Share(u.Health, u.MaxHealth), ai.Policy);
            f.Add(KnownTurrets(ai, at, radius));
            return f;
        }

        /// <summary>The finished enemy turrets it believes in (seen now, ghosts, or Stale; v0.21.3 §7) within <paramref name="radius"/> of a point (of one owner when <paramref name="owner"/> ≥ 0).</summary>
        /// <param name="truth">The true records (the blackboard), not its beliefs: for lessons about what really happened.</param>
        public static Force KnownTurrets(AiContext ai, float2 at, float radius, int owner = -1, bool truth = false)
        {
            var f = new Force();
            float r2 = radius * radius;
            if (truth) foreach (AiBuilding b in ai.Board.EnemyBuildings.Values) AddTurret(ref f, ai, b, at, r2, owner);
            else foreach (AiBuilding b in ai.Beliefs.EnemyBuildings) AddTurret(ref f, ai, b, at, r2, owner);
            return f;
        }

        private static void AddTurret(ref Force f, AiContext ai, in AiBuilding b, float2 at, float r2, int owner)
        {
            if (owner >= 0 && b.OwnerId != owner) return;
            if (b.Progress < 100 || !IsAttacker(ai.Game, b.Type)) return;
            if (math.distancesq((float2)b.Anchor + 0.5f, at) > r2) return;
            FightModel.AddTurret(ref f, ai.Game, b.Type, Share(b.Health, b.MaxHealth));
        }

        /// <summary>
        /// An enemy's army as the AI believes it (AI overhaul §4.2, v0.21.3 §7): its model's peak counts at full health (as
        /// it may misread them), else its last sighting (unless forgotten), else nothing.
        /// </summary>
        /// <param name="truth">The true records (its model's peaks, its last sighting), not its beliefs: for lessons.</param>
        public static Force EnemyArmy(AiContext ai, int owner, bool truth = false)
        {
            var f = new Force();
            if (truth)
            {
                if (ai.Board.Models.TryGetValue(owner, out EnemyModel m))
                    for (int t = 0; t < m.Peak.Length; t++)
                    {
                        int n = (int)math.round(m.Peak[t]);
                        for (int k = 0; k < n; k++) FightModel.AddUnit(ref f, ai.Game, (UnitType)t, 1f, ai.Policy);
                    }
            }
            else
                foreach (KeyValuePair<UnitType, float> seen in ai.Beliefs.MakeupOf(owner))
                {
                    int n = (int)math.round(seen.Value);
                    for (int k = 0; k < n; k++) FightModel.AddUnit(ref f, ai.Game, seen.Key, 1f, ai.Policy);
                }
            if (!f.Empty) return f;
            ArmySighting s = default;
            if ((truth ? ai.Board.Armies.TryGetValue(owner, out s) : ai.Beliefs.TryGetArmy(owner, out s)) && s.ByType != null)
                for (int t = 0; t < s.ByType.Length; t++)
                    for (int k = 0; k < s.ByType[t]; k++) FightModel.AddUnit(ref f, ai.Game, (UnitType)t, 1f, ai.Policy);
            return f;
        }

        /// <summary>
        /// Our advantage over <paramref name="theirs"/> as this AI judges it: the fight model with its range weight, times
        /// divided by how it misjudges <paramref name="owner"/>'s strength (<see cref="Beliefs.Sight"/>: what it sees now;
        /// thinking them stronger lowers it; exact at Mistakes 0).
        /// </summary>
        public static float Advantage(AiContext ai, in Force ours, in Force theirs, int owner = Beliefs.Sight) =>
            FightModel.Advantage(ours, theirs, ai.Policy.RangeWeight) / ai.Beliefs.TheirFactor(owner, theirs.Value);

        private static bool IsAttacker(GameConfigData game, BuildingType t) => game.Buildings.TryGetValue(t, out BuildingConfig c) && c.IsAttacker;

        private static float Share(float health, float max) => max > 0f ? health / max : 1f;
    }
}
