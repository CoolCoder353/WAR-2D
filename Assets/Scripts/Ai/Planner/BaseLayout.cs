using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>What a plot is for (v0.21 part 2 §7.1).</summary>
    public enum PlotKind : byte { Production, Defence, Intel }

    /// <summary>A spot a layout keeps for one building.</summary>
    public sealed class Plot
    {
        public PlotKind Kind;
        public int2 Anchor, Size;
        /// <summary>The lane it defends (Defence plots), else -1.</summary>
        public int Lane = -1;
        /// <summary>Placement checks it failed; at <c>PlotFailLimit</c> it is dropped.</summary>
        public int Fails;
        public bool Dropped;
    }

    /// <summary>
    /// v0.21 part 3 §13: a lane's wall line: the tiles to wall (rock to rock, or to a building, across the lane at its
    /// narrowest cross-section in reach), and the gate tiles left open where its base's corridor crosses.
    /// </summary>
    public sealed class WallLine
    {
        public int Lane;
        public int2 Centre;
        /// <summary>Floor tiles from one rock edge to the other.</summary>
        public int Span;
        public readonly List<int2> Tiles = new List<int2>(24);
        public readonly List<int2> Gate = new List<int2>(4);
    }

    /// <summary>
    /// One base's layout (v0.21 part 2 §7.1), drawn over the tiles its side knows: corridors kept free of buildings (from
    /// the base's centre to each lane exit and each gem field), production plots in rows behind the centre (away from the
    /// top lane, a free row every second one so units walk out), two turret plots at each lane exit beside its corridor,
    /// no further out than <c>DefenceReach</c> past the base's own buildings, and Radar and Jammer plots between production
    /// and the top lane. Pure: it reads the view and the placement's used ground, and writes nothing else.
    /// </summary>
    public sealed class BaseLayout
    {
        /// <summary>The region it lays out (-1 for a home base outside every region), its centre and radius.</summary>
        public int Region;
        public int2 Centre;
        public int Radius;
        /// <summary>True for the HQ's base.</summary>
        public bool Home;
        /// <summary>The lanes out of it (unit directions, top threat first) and where each leaves the base.</summary>
        public readonly List<float2> LaneDirs = new List<float2>(4);
        public readonly List<int2> Exits = new List<int2>(4);
        /// <summary>Per lane, where its defences stand: along the lane, no further than <c>DefenceReach</c> past the base's buildings.</summary>
        public readonly List<int2> DefencePoints = new List<int2>(4);
        /// <summary>Tiles kept free of buildings.</summary>
        public readonly HashSet<int2> Corridor = new HashSet<int2>();
        public readonly List<Plot> Plots = new List<Plot>(16);
        /// <summary>v0.21 part 3 §13: per lane, its wall line (null: no cross-section narrow enough in reach).</summary>
        public readonly List<WallLine> Walls = new List<WallLine>(4);
        /// <summary>When it was drawn (AI clock).</summary>
        public double DrawnAt;

        /// <summary>
        /// v0.21.3 §6.4: the wall line whose centre is <paramref name="centre"/>, else the one nearest it (a redraw may move a
        /// line a little), or null when it has none.
        /// </summary>
        public WallLine WallNear(int2 centre)
        {
            WallLine best = null;
            float bestD = float.MaxValue;
            foreach (WallLine l in Walls)
            {
                if (l == null) continue;
                if (l.Centre.Equals(centre)) return l;
                float d = math.distancesq((float2)l.Centre, (float2)centre);
                if (d < bestD) { bestD = d; best = l; }
            }
            return best;
        }

        private static readonly int2[] Steps = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };

        /// <summary>The plot of a kind (and lane, for Defence; -1 any) a building type goes on, or Production/Intel/Defence by type.</summary>
        public static bool KindOf(BuildingType type, out PlotKind kind)
        {
            switch (type)
            {
                case BuildingType.Barracks: case BuildingType.HeavyFactory: case BuildingType.SiegeWorkshop: kind = PlotKind.Production; return true;
                case BuildingType.Radar: case BuildingType.Jammer: kind = PlotKind.Intel; return true;
                case BuildingType.GunTurret: kind = PlotKind.Defence; return true;
                default: kind = PlotKind.Production; return false;
            }
        }

        /// <summary>Draws a base's layout. <paramref name="lanes"/>: directions out of the base, top threat first (at least one).</summary>
        public static BaseLayout Draw(AiContext ai, int region, int2 centre, int radius, bool home, IReadOnlyList<float2> lanes)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            AiLayoutConfig cfg = ai.Config.Layout;
            var layout = new BaseLayout { Region = region, Centre = centre, Radius = radius, Home = home, DrawnAt = ai.Now };
            foreach (float2 d in lanes) if (math.lengthsq(d) > 1e-6f) layout.LaneDirs.Add(math.normalize(d));
            if (layout.LaneDirs.Count == 0) layout.LaneDirs.Add(new float2(1f, 0f));

            // ---- routes: a breadth-first search over floor from the centre, within the base (flat arrays over its square) ----
            var parent = new Routes(centre, radius);
            int2 start = Nearest(view, state, centre, math.min(8, radius));
            if (!parent.Inside(start)) start = centre;
            parent.Set(start, start);
            int[] queue = new int[parent.Side * parent.Side];
            int head = 0, tail = 0;
            queue[tail++] = parent.Index(start);
            int budget = cfg.LayoutTilesPerThink;
            while (head < tail && budget-- > 0)
            {
                int2 t = parent.Tile(queue[head++]);
                foreach (int2 step in Steps)
                {
                    int2 n = t + step;
                    if (!parent.Inside(n) || parent.Has(n)) continue;
                    if (!Walkable(view, n) || state.Placement.IsUsed(n)) continue; // round what stands (units can't walk through it)
                    parent.Set(n, t);
                    queue[tail++] = parent.Index(n);
                }
            }

            // Lane exits: the reached tile furthest out along each lane, near its line.
            foreach (float2 d in layout.LaneDirs)
            {
                int2 best = start;
                float bestScore = float.MinValue;
                float2 perp = new float2(-d.y, d.x);
                for (int q = 0; q < tail; q++)
                {
                    int2 t = parent.Tile(queue[q]);
                    float2 o = (float2)(t - centre);
                    float score = math.dot(o, d) - 2f * math.abs(math.dot(o, perp));
                    if (score > bestScore) { bestScore = score; best = t; }
                }
                layout.Exits.Add(best);
            }

            // Gem fields: the gems in reach, grouped (a gem 6 tiles from the last field's starts a new one), nearest first.
            var fields = new List<int2>(4);
            for (int r = 1; r <= radius && fields.Count < 4; r++)
                for (int i = 0, n = 8 * r; i < n && fields.Count < 4; i++)
                {
                    int2 g = centre + Placement.RingOffset(r, i);
                    if (!TileRules.IsGem(view.TileAt(g))) continue;
                    bool near = false;
                    foreach (int2 f in fields) if (math.cmax(math.abs(f - g)) < 6) near = true;
                    if (near) continue;
                    foreach (int2 step in Steps) if (parent.Inside(g + step) && parent.Has(g + step)) { fields.Add(g + step); break; }
                }

            int half = (cfg.CorridorWidth - 1) / 2;
            foreach (int2 exit in layout.Exits) Trace(layout.Corridor, parent, exit, half, state.Placement);
            foreach (int2 field in fields) Trace(layout.Corridor, parent, field, half, state.Placement);

            // ---- plots ----
            float2 top = layout.LaneDirs[0], back = -top, side = new float2(-top.y, top.x);
            int2 hqSize = state.SizeOf(BuildingType.Base);
            float hqHalf = home ? math.cmax(hqSize) * 0.5f : 0f;
            int gap = math.max(1, ai.Config.Play.BuildingGap);

            // Each lane's defence point: where it leaves the base, within reach of the base's buildings.
            int2 turret = state.SizeOf(BuildingType.GunTurret);
            var defenceAt = new float2[layout.LaneDirs.Count];
            for (int lane = 0; lane < layout.LaneDirs.Count; lane++)
            {
                float2 d = layout.LaneDirs[lane];
                float reach = Furthest(ai, view, centre, d, radius) + cfg.DefenceReach;
                float along = math.min(math.dot((float2)(layout.Exits[lane] - centre), d), reach);
                along = math.max(along, hqHalf + 3f);
                defenceAt[lane] = (float2)centre + d * along;
                layout.DefencePoints.Add((int2)math.floor(defenceAt[lane]));
            }

            // v0.21 part 3 §13: each lane's wall line, at its narrowest cross-section within reach of its defences. Drawn
            // before the plots: nothing is built on a wall line or its gate, so no plot lands on one (a turret on a line tile
            // would leave the line a tile short for good) and each lane still gets its full set of turret plots.
            for (int lane = 0; lane < layout.LaneDirs.Count; lane++)
            {
                WallLine line = FindWall(ai, view, state, layout, lane, half);
                layout.Walls.Add(line);
                if (line != null) { foreach (int2 t in line.Tiles) layout.Corridor.Add(t); foreach (int2 t in line.Gate) layout.Corridor.Add(t); }
            }

            // Production: rows behind the centre, a free row every second one.
            int2 prod = math.max(math.max(state.SizeOf(BuildingType.Barracks), state.SizeOf(BuildingType.HeavyFactory)), state.SizeOf(BuildingType.SiegeWorkshop));
            float pitch = math.cmax(prod) + gap;
            for (int row = 0; row < 4; row++)
                for (int col = -2; col <= 2; col++)
                {
                    float dist = hqHalf + gap + pitch * 0.5f + row * pitch + (row / 2) * 1f;
                    float2 at = (float2)centre + back * dist + side * (col * pitch);
                    TryAdd(ai, layout, PlotKind.Production, -1, AnchorFor(at, prod), prod, radius, gap);
                }

            // Defence: two turret plots at each lane's defence point, beside its corridor (further back when a wall line or
            // another plot is in the way).
            for (int lane = 0; lane < layout.LaneDirs.Count; lane++)
            {
                float2 d = layout.LaneDirs[lane], perp = new float2(-d.y, d.x);
                float2 at = defenceAt[lane];
                float off = half + 1.5f + math.cmax(turret) * 0.5f;
                for (int k = 0; k < 3; k++)
                {
                    float back2 = k * 2f;
                    TryAdd(ai, layout, PlotKind.Defence, lane, AnchorFor(at - d * back2 + perp * off, turret), turret, radius, 0);
                    if (CountLane(layout, lane) >= 2) break; // never a third (one side blocked at k = 0, both clear at k = 1)
                    TryAdd(ai, layout, PlotKind.Defence, lane, AnchorFor(at - d * back2 - perp * off, turret), turret, radius, 0);
                    if (CountLane(layout, lane) >= 2) break;
                }
            }

            // Intel: between production and the top lane.
            int2 radar = math.max(state.SizeOf(BuildingType.Radar), state.SizeOf(BuildingType.Jammer));
            for (int k = -1; k <= 1; k += 2)
            {
                float2 at = (float2)centre + top * (hqHalf + gap + math.cmax(radar)) + side * k * (hqHalf + gap + math.cmax(radar));
                TryAdd(ai, layout, PlotKind.Intel, -1, AnchorFor(at, radar), radar, radius, gap);
            }
            return layout;
        }

        private static readonly List<int2> wallScratch = new List<int2>(64);
        private static readonly int2[] Eight = { new int2(1, 0), new int2(1, 1), new int2(0, 1), new int2(-1, 1), new int2(-1, 0), new int2(-1, -1), new int2(0, -1), new int2(1, -1) };

        /// <summary>
        /// v0.21 part 3 §13: the narrowest cross-section of a lane from its defence point out to <c>WallReach</c>, measured
        /// across the lane (snapped to 45°) from one stop to the other (rock, water, a wall, a building); the line runs from
        /// stop to stop, corner tiles filled on a diagonal so nothing slips through, its gate (<c>WallGap</c> tiles) where the
        /// corridor crosses it, else in the middle. Null when no cross-section is under <c>MaxWallSpan</c>.
        /// </summary>
        private static WallLine FindWall(AiContext ai, TeamView view, AiState state, BaseLayout layout, int lane, int corridorHalf)
        {
            AiCommanderConfig cfg = ai.Config.Commander;
            float2 d = layout.LaneDirs[lane];
            float2 perp = new float2(-d.y, d.x);
            float angle = math.atan2(perp.y, perp.x);
            int dir = ((int)math.round(angle / (math.PI / 4f)) % 8 + 8) % 8;
            int2 across = Eight[dir];
            int maxSpan = (int)cfg.MaxWallSpan;
            float2 from = (float2)layout.DefencePoints[lane] + 0.5f;
            int bestSpan = int.MaxValue;
            int2 bestCentre = default, bestA = default, bestB = default;
            for (float along = 2f; along <= cfg.WallReach; along += 1f)
            {
                int2 c = (int2)math.floor(from + d * along);
                if (!Open(view, state, c)) continue;
                int a = 0, b = 0;
                while (a <= maxSpan && Open(view, state, c + across * (a + 1))) a++;
                while (b <= maxSpan && Open(view, state, c - across * (b + 1))) b++;
                int span = a + b + 1;
                if (a > maxSpan || b > maxSpan || span > maxSpan) continue;
                if (span < bestSpan) { bestSpan = span; bestCentre = c; bestA = c + across * a; bestB = c - across * b; }
            }
            if (bestSpan == int.MaxValue) return null;
            var line = new WallLine { Lane = lane, Centre = bestCentre, Span = bestSpan };
            // The game's own 4-connected wall line (what a wall drag draws: a diagonal is a staircase with no corner gaps),
            // less any tile that is already rock.
            WallRules.Line(bestB, bestA, wallScratch);
            foreach (int2 t in wallScratch) if (Open(view, state, t)) line.Tiles.Add(t);
            wallScratch.Clear();
            // The gate: where the corridor crosses (its own routes stay open), else the middle.
            int gap = math.max(1, ai.Config.Play.WallGap);
            int gateAt = -1;
            for (int i = 0; i < line.Tiles.Count && gateAt < 0; i++) if (layout.Corridor.Contains(line.Tiles[i])) gateAt = i;
            if (gateAt < 0) gateAt = line.Tiles.Count / 2;
            int lo = math.max(0, gateAt - (gap - 1) / 2), hi = math.min(line.Tiles.Count - 1, lo + gap - 1);
            for (int i = hi; i >= lo; i--) { line.Gate.Add(line.Tiles[i]); line.Tiles.RemoveAt(i); }
            return line;
        }

        /// <summary>Ground a wall line may cross: floor or its own wall (blueprint or built: part of a line already), with no building on it.</summary>
        private static bool Open(TeamView view, AiState state, int2 t)
        {
            TileType k = view.TileAt(t);
            if (k == TileType.PlayerWall)
                return t.x >= 0 && t.y >= 0 && view.Walls.TryGetValue(t.y * view.Width + t.x, out AiWall w) && w.OwnerId == state.Context.Owner;
            return (k == TileType.Ground || k == TileType.WallBlueprint) && !state.Placement.IsUsed(t);
        }

        private static int CountLane(BaseLayout layout, int lane)
        {
            int n = 0;
            foreach (Plot p in layout.Plots) if (p.Kind == PlotKind.Defence && p.Lane == lane) n++;
            return n;
        }

        /// <summary>How far along a direction its own buildings in the base reach (0 with none).</summary>
        private static float Furthest(AiContext ai, TeamView view, int2 centre, float2 d, int radius)
        {
            float best = 0f;
            foreach (AiBuilding b in view.Buildings)
            {
                if (b.OwnerId != ai.Owner || b.Ghost) continue;
                // Defences don't count: each turret would push the lane's defence point further out.
                if (b.Type == BuildingType.GunTurret || b.Type == BuildingType.Mine || b.Type == BuildingType.Jammer) continue;
                float2 o = ai.State.CentreOf(b) - (float2)centre;
                if (math.cmax(math.abs(o)) > radius) continue;
                best = math.max(best, math.dot(o, d));
            }
            return best;
        }

        private static int2 AnchorFor(float2 centre, int2 size) => Footprint.SnapAnchor(centre, size);

        private static void TryAdd(AiContext ai, BaseLayout layout, PlotKind kind, int lane, int2 anchor, int2 size, int radius, int gap)
        {
            TeamView view = ai.View;
            if (math.cmax(math.abs(anchor - layout.Centre)) > radius) return;
            int2 start = Footprint.Start(anchor, size);
            for (int x = -gap; x < size.x + gap; x++)
                for (int y = -gap; y < size.y + gap; y++)
                {
                    int2 t = start + new int2(x, y);
                    bool inside = x >= 0 && y >= 0 && x < size.x && y < size.y;
                    if (inside && (view.TileAt(t) != TileType.Ground || layout.Corridor.Contains(t) || ai.State.Placement.IsUsed(t))) return;
                    // Playtest 2026-12-01: the gap is kept from what stands too, not only from other plots (a plot drawn
                    // against a building packed them shoulder to shoulder and units stuck between them).
                    if (!inside && ai.State.Placement.IsUsed(t)) return;
                    foreach (Plot p in layout.Plots)
                    {
                        int2 ps = Footprint.Start(p.Anchor, p.Size);
                        if (t.x >= ps.x && t.y >= ps.y && t.x < ps.x + p.Size.x && t.y < ps.y + p.Size.y) return;
                    }
                }
            layout.Plots.Add(new Plot { Kind = kind, Anchor = anchor, Size = size, Lane = lane });
        }

        private static void Trace(HashSet<int2> corridor, Routes parent, int2 from, int half, Placement placement)
        {
            if (!parent.Inside(from) || !parent.Has(from)) return;
            int2 t = from;
            for (int guard = 0; guard < 4096; guard++)
            {
                for (int y = -half; y <= half; y++)
                    for (int x = -half; x <= half; x++)
                        if (!placement.IsUsed(t + new int2(x, y))) corridor.Add(t + new int2(x, y)); // never over what stands
                int2 p = parent.Get(t);
                if (p.Equals(t)) break;
                t = p;
            }
        }

        /// <summary>The route search's parents over a base's square, as flat arrays (−1: not reached).</summary>
        private sealed class Routes
        {
            private readonly int2 origin;
            public readonly int Side;
            private readonly int[] parent;

            public Routes(int2 centre, int radius)
            {
                origin = centre - radius;
                Side = 2 * radius + 1;
                parent = new int[Side * Side];
                System.Array.Fill(parent, -1);
            }

            public bool Inside(int2 t) { int2 o = t - origin; return o.x >= 0 && o.y >= 0 && o.x < Side && o.y < Side; }
            public int Index(int2 t) { int2 o = t - origin; return o.y * Side + o.x; }
            public int2 Tile(int i) => origin + new int2(i % Side, i / Side);
            public bool Has(int2 t) => parent[Index(t)] >= 0;
            public void Set(int2 t, int2 from) => parent[Index(t)] = Index(from);
            public int2 Get(int2 t) => Tile(parent[Index(t)]);
        }

        private static bool Walkable(TeamView view, int2 t) => TileRules.IsFloor(view.TileAt(t));

        private static int2 Nearest(TeamView view, AiState state, int2 c, int radius)
        {
            for (int r = 0; r <= radius; r++)
                for (int i = 0, n = r == 0 ? 1 : 8 * r; i < n; i++)
                {
                    int2 t = c + Placement.RingOffset(r, i);
                    if (Walkable(view, t) && !state.Placement.IsUsed(t)) return t;
                }
            return c;
        }

        /// <summary>True when the footprint of a building at <paramref name="anchor"/> touches a corridor tile.</summary>
        public bool OnCorridor(int2 anchor, int2 size)
        {
            int2 start = Footprint.Start(anchor, size);
            for (int x = 0; x < size.x; x++)
                for (int y = 0; y < size.y; y++)
                    if (Corridor.Contains(start + new int2(x, y))) return true;
            return false;
        }
    }
}
