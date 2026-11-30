using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>v0.21.4 §3.2: the parts of a held region's package Restore puts back.</summary>
    [System.Flags]
    public enum RestoreParts : byte
    {
        /// <summary>Nothing missing.</summary>
        None = 0,
        /// <summary>Its Miner (gems left there).</summary>
        Miner = 1,
        /// <summary>A Gun turret.</summary>
        Turret = 2,
        /// <summary>A tile of its top lane's wall line (walling styles).</summary>
        Wall = 4,
    }

    /// <summary>
    /// v0.21.4 §3: Develop region. Which regions it grows (<see cref="Developable"/>), how built-up they are
    /// (<see cref="Level"/>), what each upgrade needs there (0..1), and the proposals each ambition makes:
    /// value = ambition value × the kind's worth × need × the style's lean on the kind × 1 / (1 + level / LevelRef)
    /// (Restore not decayed), the best <c>Candidates</c> regions per kind, and any it is already developing.
    /// </summary>
    public static class RegionDevelopment
    {
        private static readonly BuildingType[] ProducerTypes = { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.SiegeWorkshop };
        private static readonly List<(int Region, float Score)> scratch = new List<(int, float)>(16);
        private static readonly System.Comparison<(int Region, float Score)> ByScore = (a, b) =>
        {
            int c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : a.Region.CompareTo(b.Region);
        };

        /// <summary>The half-side of the square a region's own buildings are counted in: its radius + 4.</summary>
        public static float Reach(AiRegion region) => region.Radius + 4f;

        /// <summary>
        /// True for a region other than home that one of its plans took or developed (<see cref="AiState.PlanRegions"/> or
        /// <see cref="AiState.HeldExpansions"/>) with a finished building of its own in <see cref="Reach"/>, no enemy building
        /// believed there, not avoided, and no Take region running on it.
        /// </summary>
        public static bool Developable(AiContext ai, int index, CommanderManager c)
        {
            AiRegion[] regions = ai.View.Regions;
            if (index < 0 || index >= regions.Length) return false;
            AiState s = ai.State;
            if (index == s.RegionAt(s.Home)) return false;
            // Final review I3: only a region a plan took or developed (not home's sprawl or a lane's Mines reaching a neighbour).
            if (!s.PlanRegions.ContainsKey(index) && !s.HeldExpansions.Contains(index)) return false;
            if (s.AvoidRegions.TryGetValue(index, out double until) && ai.Now < until) return false;
            if (c != null && c.Running(ObjectiveKind.TakeRegion, index)) return false;
            AiRegion region = regions[index];
            if (RegionScore.EnemyBuildingNear(ai, region.Centre, region.Radius)) return false;
            return Level(ai, index) > 0f;
        }

        /// <summary>Its finished buildings in the region's <see cref="Reach"/>, a Mine counting <c>MineLevel</c>.</summary>
        public static float Level(AiContext ai, int index)
        {
            AiRegion region = ai.View.Regions[index];
            float reach = Reach(region), mine = ai.Config.Commander.Develop.MineLevel, level = 0f;
            float2 centre = region.Centre;
            foreach (AiBuilding b in ai.View.Buildings)
            {
                if (b.OwnerId != ai.Owner || b.Ghost || b.Progress < 100) continue;
                if (math.cmax(math.abs((float2)b.Anchor - centre)) > reach) continue;
                level += b.Type == BuildingType.Mine ? mine : 1f;
            }
            return level;
        }

        /// <summary>1 / (1 + level / <c>LevelRef</c>): each further upgrade of a built-up region is worth less.</summary>
        public static float Decay(AiContext ai, int index) =>
            1f / (1f + Level(ai, index) / math.max(0.1f, ai.Config.Commander.Develop.LevelRef));

        /// <summary>Its producers in the region (blueprints and pending ones included), within radius + 8 as forward bases count them.</summary>
        public static int ProducersAt(AiContext ai, int index)
        {
            AiRegion region = ai.View.Regions[index];
            int n = 0;
            foreach (BuildingType t in ProducerTypes) n += ai.State.CountNear(t, region.Centre, region.Radius + 8f);
            return n;
        }

        /// <summary>
        /// Defences: want = the style's Turrets × (1 + DefencePressure × the enemy pressure on it), at most MaxTurrets; the
        /// share of that its Gun turrets (blueprints included) don't cover.
        /// </summary>
        public static float DefencesNeed(AiContext ai, int index)
        {
            AiDevelopConfig d = ai.Config.Commander.Develop;
            AiRegion region = ai.View.Regions[index];
            float want = math.min(d.MaxTurrets, ai.Style.Turrets * (1f + d.DefencePressure * RegionScore.Pressure(ai, region)));
            if (want <= 0f) return 0f;
            int cover = ai.State.CountNear(BuildingType.GunTurret, region.Centre, Reach(region));
            return math.saturate((want - cover) / want);
        }

        /// <summary>Producers: 1 / (1 + producers there); 0 at MaxProducers, or for a first one while it has MaxForwardBases.</summary>
        public static float ProducersNeed(AiContext ai, int index)
        {
            int there = ProducersAt(ai, index);
            if (there >= ai.Config.Commander.Develop.MaxProducers) return 0f;
            if (there == 0 && ai.State.ForwardRegions.Count >= ai.MaxForwardBases) return 0f;
            return 1f / (1f + there);
        }

        /// <summary>Intel: 1 when no Radar of its own (blueprints included) is within a Radar's sight of the region's centre, else 0.</summary>
        public static float IntelNeed(AiContext ai, int index)
        {
            BuildingConfig radar = ai.State.BuildingOf(BuildingType.Radar);
            float sight = radar != null ? radar.Sight : 0f;
            return ai.State.CountNear(BuildingType.Radar, ai.View.Regions[index].Centre, sight) > 0 ? 0f : 1f;
        }

        /// <summary>The top lane's wall line of the region's layout (claimed, else a draft), or null.</summary>
        public static WallLine TopWall(AiContext ai, int index) =>
            MethodBase.WallOf(ai.Layouts.OfOrDraft(ai, index), 0);

        /// <summary>What of the Full package the region lacks (blueprints count as there).</summary>
        public static RestoreParts Missing(AiContext ai, int index)
        {
            AiRegion region = ai.View.Regions[index];
            float reach = Reach(region);
            RestoreParts m = RestoreParts.None;
            if (region.Worth(ai.Game.Resources.RichGemMultiplier) > 0f && ai.State.CountNear(BuildingType.Miner, region.Centre, reach) == 0) m |= RestoreParts.Miner;
            if (ai.State.CountNear(BuildingType.GunTurret, region.Centre, reach) == 0) m |= RestoreParts.Turret;
            if (ai.Style.Walls)
            {
                WallLine line = TopWall(ai, index);
                if (line != null && line.Span <= ai.Config.Commander.MaxWallSpan)
                    foreach (int2 t in line.Tiles)
                        if (ai.View.TileAt(t) != TileType.PlayerWall) { m |= RestoreParts.Wall; break; }
            }
            return m;
        }

        /// <summary>Restore: the share of the parts it could lack (Miner, turret, and the wall for a walling style) that it lacks.</summary>
        public static float RestoreNeed(AiContext ai, int index)
        {
            RestoreParts m = Missing(ai, index);
            int lacking = ((m & RestoreParts.Miner) != 0 ? 1 : 0) + ((m & RestoreParts.Turret) != 0 ? 1 : 0) + ((m & RestoreParts.Wall) != 0 ? 1 : 0);
            return lacking / (ai.Style.Walls ? 3f : 2f);
        }

        /// <summary>
        /// The developable region nearest <paramref name="enemy"/>, when it is at most <c>ForwardRatio</c> × home's distance
        /// from it; else -1.
        /// </summary>
        public static int FrontRegion(AiContext ai, CommanderManager c, float2 enemy)
        {
            float limit = ai.Config.Commander.Develop.ForwardRatio * math.distance(ai.State.Home, enemy);
            int best = -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < ai.View.Regions.Length; i++)
            {
                if (!Developable(ai, i, c)) continue;
                float d = math.distance((float2)ai.View.Regions[i].Centre + 0.5f, enemy);
                if (d < bestD) { bestD = d; best = i; }
            }
            return best >= 0 && bestD <= limit ? best : -1;
        }

        /// <summary>True while a Develop region of this upgrade runs at the region (final review M4: not any upgrade's).</summary>
        private static bool Developing(CommanderManager c, int region, UpgradeKind kind)
        {
            IReadOnlyList<Objective> all = c.All;
            for (int i = 0; i < all.Count; i++)
                if (all[i].Running && all[i].Kind == ObjectiveKind.DevelopRegion && all[i].Region == region && all[i].Upgrade == kind) return true;
            return false;
        }

        /// <summary>A kind's need at a region.</summary>
        public static float Need(AiContext ai, UpgradeKind kind, int index) => kind switch
        {
            UpgradeKind.Defences => DefencesNeed(ai, index),
            UpgradeKind.Producers => ProducersNeed(ai, index),
            UpgradeKind.Intel => IntelNeed(ai, index),
            UpgradeKind.Restore => RestoreNeed(ai, index),
            _ => 0f,
        };

        private static float WorthOf(AiDevelopConfig d, UpgradeKind kind) => kind switch
        {
            UpgradeKind.Defences => d.DefencesWorth,
            UpgradeKind.Producers => d.ProducersWorth,
            UpgradeKind.Intel => d.IntelWorth,
            UpgradeKind.Restore => d.RestoreWorth,
            _ => 0f,
        };

        /// <summary>
        /// Proposes Develop region objectives of one kind under an ambition worth <paramref name="value"/>: Producers only at
        /// <see cref="FrontRegion"/> of <paramref name="enemy"/> (none without one); the other kinds at every developable
        /// region with a need, best first, at most <c>Candidates</c> of them besides those already running.
        /// </summary>
        private static readonly Objective probe = new Objective { Kind = ObjectiveKind.DevelopRegion };

        /// <summary>True when some Develop region method of the commander's would apply to developing region <paramref name="r"/> this way.</summary>
        internal static bool AnyMethod(AiContext ai, CommanderManager c, int r, UpgradeKind kind)
        {
            probe.Region = r;
            probe.Upgrade = kind;
            IReadOnlyList<IMethod> methods = c.Methods.For(ObjectiveKind.DevelopRegion);
            for (int i = 0; i < methods.Count; i++) if (methods[i].Applies(ai, probe)) return true;
            return false;
        }

        public static void Propose(AiContext ai, CommanderManager c, UpgradeKind kind, AmbitionKind ambition, float value, float2 enemy = default, bool hasEnemy = false)
        {
            if (c == null || kind == UpgradeKind.None) return;
            AiDevelopConfig d = ai.Config.Commander.Develop;
            TeamView view = ai.View;
            scratch.Clear();
            if (kind == UpgradeKind.Producers)
            {
                int r = hasEnemy ? FrontRegion(ai, c, enemy) : -1;
                if (r >= 0)
                {
                    float n = ProducersNeed(ai, r);
                    if (n > 0f) scratch.Add((r, n * Decay(ai, r)));
                }
            }
            else
                for (int i = 0; i < view.Regions.Length; i++)
                {
                    if (!Developable(ai, i, c)) continue;
                    float n = Need(ai, kind, i);
                    if (n > 0f) scratch.Add((i, kind == UpgradeKind.Restore ? n : n * Decay(ai, i)));
                }
            // Playtest 2026-12-01: a region no method could develop this way now isn't proposed (its need can outrun what its
            // layout holds: more turrets wanted than it has free turret plots, a non-walling style's Mines all laid), else it
            // was picked, dropped at once for NoMethod, rested and proposed again. One it is developing stays proposed.
            for (int k = scratch.Count - 1; k >= 0; k--)
                if (!Developing(c, scratch[k].Region, kind) && !AnyMethod(ai, c, scratch[k].Region, kind)) scratch.RemoveAt(k);
            if (scratch.Count == 0) return;
            scratch.Sort(ByScore);
            float worth = WorthOf(d, kind) * ai.Style.DevelopLeanOf((int)kind - 1);
            for (int k = 0; k < scratch.Count; k++)
            {
                (int r, float score) = scratch[k];
                if (k >= d.Candidates && !Developing(c, r, kind)) continue;
                float v = value * worth * score;
                v = math.isfinite(v) ? math.max(0f, v) : 0f;
                c.Propose(ObjectiveKind.DevelopRegion, ambition, v, view.Regions[r].Centre, r, detail: kind.ToString(), upgrade: kind);
            }
        }
    }
}
