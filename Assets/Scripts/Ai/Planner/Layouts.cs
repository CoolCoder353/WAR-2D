using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>
    /// Its bases' layouts (v0.21 part 2 §7.1): one for its HQ's base, one per expansion it claims once the expansion's
    /// centre is explored, and one per forward base. At most one layout is drawn per think; a layout is redrawn when a tile
    /// in it changes, when its top lane turns (over 30°), or every <c>LayoutSeconds</c>. Their corridors reach the placement
    /// search (no building but a Miner is placed on one), and <see cref="TryPlot"/> gives a request its plot.
    /// </summary>
    public sealed class Layouts
    {
        private readonly List<BaseLayout> layouts = new List<BaseLayout>(4);
        private readonly List<int> wanted = new List<int>(8);
        private readonly List<float2> lanes = new List<float2>(4);
        private readonly HashSet<int> dirty = new HashSet<int>();
        private bool corridorsChanged;

        /// <summary>Fewest seconds between two redraws of a layout for changed tiles (perf: 7 Hard AIs mining redrew every think).</summary>
        public const double MinRedrawSeconds = 30;

        /// <summary>Seconds between its checks for a layout to draw.</summary>
        public const double UpdateSeconds = 1.0;
        private double nextUpdate;

        /// <summary>Every layout it holds now.</summary>
        public IReadOnlyList<BaseLayout> All => layouts;

        /// <summary>Layouts drawn so far (dev reads).</summary>
        public int Drawn { get; private set; }

        /// <summary>The home base's layout, or null before it is drawn.</summary>
        public BaseLayout Home
        {
            get { foreach (BaseLayout l in layouts) if (l.Home) return l; return null; }
        }

        /// <summary>The layout of a region, or null.</summary>
        public BaseLayout Of(int region)
        {
            foreach (BaseLayout l in layouts) if (!l.Home && l.Region == region) return l;
            return null;
        }

        /// <summary>
        /// v0.21.3 §4.3: the layout a method plans a base by. The home layout for the home region; else the region's drawn
        /// layout; else a draft drawn now for a region it doesn't hold yet (a Take region plan's plots), kept for
        /// <see cref="MinRedrawSeconds"/> so the methods tried for one objective, and the executor that carries out their
        /// steps soon after, read the same plots. A draft is not in <see cref="All"/>: its corridors reach placement only
        /// once the region is claimed and drawn for real. Null for a region out of range, or home before it is drawn.
        /// </summary>
        public BaseLayout OfOrDraft(AiContext ai, int region)
        {
            AiState state = ai.State;
            if (region == state.RegionAt(state.Home)) return Home;
            BaseLayout l = Of(region);
            if (l != null) return l;
            if (region < 0 || ai.View == null || region >= ai.View.Regions.Length) return null;
            if (drafts.TryGetValue(region, out l) && ai.Now - l.DrawnAt < MinRedrawSeconds) return l;
            l = DrawRegion(ai, region);
            drafts[region] = l;
            return l;
        }

        private readonly Dictionary<int, BaseLayout> drafts = new Dictionary<int, BaseLayout>();

        /// <summary>The layout whose square holds a tile (home first), or null.</summary>
        public BaseLayout At(int2 tile)
        {
            BaseLayout best = null;
            foreach (BaseLayout l in layouts)
                if (math.cmax(math.abs(tile - l.Centre)) <= l.Radius + 4 && (best == null || l.Home)) best = l;
            return best;
        }

        /// <summary>Keeps the layouts current (call once a think, after the defence spots are found, before placements).</summary>
        public void Update(AiContext ai)
        {
            TeamView view = ai.View;
            AiState state = ai.State;
            if (!state.HasHq || view.State != GameState.Playing) return;
            AiLayoutConfig cfg = ai.Config.Layout;
            // Changed tiles are noted every think; drawing is checked once a second (perf: Hard thinks four times a second).
            foreach (int index in view.TerrainChanged)
            {
                int2 c = new int2(index % view.Width, index / view.Width);
                for (int k = 0; k < layouts.Count; k++)
                    if (math.cmax(math.abs(c - layouts[k].Centre)) <= layouts[k].Radius) dirty.Add(k);
            }
            HomeLanes(ai, state);
            if (ai.Now < nextUpdate && Home != null) return;
            nextUpdate = ai.Now + UpdateSeconds;


            // Which bases it lays out: home, then claimed (explored) and held regions (forward bases are held regions, v0.21.3).
            wanted.Clear();
            foreach (int r in state.Claimed) if (!wanted.Contains(r) && r >= 0 && r < view.Regions.Length && state.Placement.Explored(view.Regions[r].Centre)) wanted.Add(r);
            foreach (int r in state.HeldExpansions) if (!wanted.Contains(r)) wanted.Add(r);
            int homeRegion = state.RegionAt(state.Home);
            wanted.Remove(homeRegion);

            // Drop layouts of bases it no longer wants.
            for (int k = layouts.Count - 1; k >= 0; k--)
                if (!layouts[k].Home && !wanted.Contains(layouts[k].Region)) { layouts.RemoveAt(k); corridorsChanged = true; dirty.Clear(); }

            // One draw per think: home first, then the first missing base, then the stalest one due.
            BaseLayout home = Home;
            if (home == null || Due(ai, home, layouts.IndexOf(home)))
            {
                Replace(home, BaseLayout.Draw(ai, homeRegion, (int2)math.floor(state.Home), (int)ai.Config.Play.BaseRadius, true, lanes));
            }
            else
            {
                bool drew = false;
                foreach (int r in wanted)
                {
                    if (Of(r) != null) continue;
                    Replace(null, DrawRegion(ai, r));
                    drew = true;
                    break;
                }
                if (!drew)
                    for (int k = 0; k < layouts.Count; k++)
                    {
                        if (layouts[k].Home || !Due(ai, layouts[k], k)) continue;
                        Replace(layouts[k], DrawRegion(ai, layouts[k].Region));
                        break;
                    }
            }
            if (corridorsChanged) { state.Placement.SetCorridors(layouts); corridorsChanged = false; }
        }

        private bool Due(AiContext ai, BaseLayout l, int index)
        {
            // A changed tile redraws it, but not more often than every MinRedrawSeconds (mining changes gem tiles all the time).
            if (dirty.Contains(index) && ai.Now - l.DrawnAt >= MinRedrawSeconds) return true;
            if (ai.Now - l.DrawnAt >= ai.Config.Layout.LayoutSeconds) return true;
            if (l.Home && lanes.Count > 0 && l.LaneDirs.Count > 0 && math.dot(lanes[0], l.LaneDirs[0]) < 0.87f) return true;
            return false;
        }

        private void Replace(BaseLayout old, BaseLayout fresh)
        {
            int k = old != null ? layouts.IndexOf(old) : -1;
            if (k >= 0) { layouts[k] = fresh; dirty.Remove(k); }
            else layouts.Add(fresh);
            Drawn++;
            corridorsChanged = true;
        }

        /// <summary>Per defended spot (the Builder manager's), the home lane it is, or -1 for a spot of another base.</summary>
        public readonly List<int> HomeLaneOfSpot = new List<int>(8);

        /// <summary>Home lanes: its home defended spots' directions (top threat first), or towards the enemy it knows.</summary>
        private void HomeLanes(AiContext ai, AiState state)
        {
            lanes.Clear();
            HomeLaneOfSpot.Clear();
            float near = ai.Config.Play.BaseRadius * 2.5f;
            for (int s = 0; s < state.DefenceDirs.Count && s < state.DefenceSpots.Count; s++)
            {
                bool home = lanes.Count < 3 && math.distance(state.DefenceSpots[s], state.Home) <= near;
                HomeLaneOfSpot.Add(home ? lanes.Count : -1);
                if (home) lanes.Add(state.DefenceDirs[s]);
            }
            if (lanes.Count == 0) lanes.Add(math.normalizesafe(BuilderManager.ThreatPoint(ai, ai.View, state) - state.Home, new float2(1f, 0f)));
        }

        private BaseLayout DrawRegion(AiContext ai, int r)
        {
            TeamView view = ai.View;
            AiRegion region = view.Regions[r];
            float2 at = (float2)region.Centre + 0.5f;
            float2 enemy = BuilderManager.EnemyDirectionPoint(ai, view, ai.State), home = ai.State.Home;
            var regionLanes = new List<float2>(2);
            // An expansion's lanes are the ways into its region the shortest region-graph routes from the enemy and from home
            // come in by (the direction to the neighbour that way), as the home base's threat axes are: a straight bearing
            // could point at rock, leaving a lane's exit, turrets, wall line and Mines facing a cliff. Bearings only on a
            // map without a region graph.
            int fromEnemy = EntryLane(view, ai.State.RegionAt(enemy, 1e6f), r), fromHome = EntryLane(view, ai.State.RegionAt(home, 1e6f), r);
            if (fromEnemy >= 0) regionLanes.Add(LaneDir(view, r, fromEnemy));
            if (fromHome >= 0 && fromHome != fromEnemy) regionLanes.Add(LaneDir(view, r, fromHome));
            if (regionLanes.Count == 0)
            {
                regionLanes.Add(math.normalizesafe(enemy - at, new float2(1f, 0f)));
                regionLanes.Add(math.normalizesafe(home - at, new float2(-1f, 0f)));
            }
            return BaseLayout.Draw(ai, r, region.Centre, (int)math.ceil(region.Radius + 4f), false, regionLanes);
        }

        private static float[] entryDist = System.Array.Empty<float>();
        private static int[] entryVia = System.Array.Empty<int>();
        private static bool[] entryDone = System.Array.Empty<bool>();

        /// <summary>
        /// The region-graph lane (an index into <c>view.Lanes</c>) by which the shortest way from region
        /// <paramref name="start"/> (centre to centre) enters region <paramref name="target"/>; -1 when either is no region,
        /// they are the same, or no way joins them.
        /// </summary>
        internal static int EntryLane(TeamView view, int start, int target)
        {
            int n = view.Regions.Length;
            if (start < 0 || target < 0 || start >= n || target >= n || start == target) return -1;
            if (entryDist.Length != n) { entryDist = new float[n]; entryVia = new int[n]; entryDone = new bool[n]; }
            for (int i = 0; i < n; i++) { entryDist[i] = float.MaxValue; entryVia[i] = -1; entryDone[i] = false; }
            entryDist[start] = 0f;
            for (int step = 0; step < n; step++)
            {
                int u = -1;
                float best = float.MaxValue;
                for (int i = 0; i < n; i++) if (!entryDone[i] && entryDist[i] < best) { best = entryDist[i]; u = i; }
                if (u < 0) return -1;
                if (u == target) return entryVia[u];
                entryDone[u] = true;
                for (int l = 0; l < view.Lanes.Length; l++)
                {
                    AiLane lane = view.Lanes[l];
                    int v = lane.A == u ? lane.B : lane.B == u ? lane.A : -1;
                    if (v < 0 || v >= n || entryDone[v]) continue;
                    float d = best + math.distance((float2)view.Regions[u].Centre, (float2)view.Regions[v].Centre);
                    if (d < entryDist[v]) { entryDist[v] = d; entryVia[v] = l; }
                }
            }
            return -1;
        }

        /// <summary>The direction out of region <paramref name="r"/> along lane <paramref name="lane"/> (towards its neighbour's centre).</summary>
        internal static float2 LaneDir(TeamView view, int r, int lane)
        {
            AiLane l = view.Lanes[lane];
            int other = l.A == r ? l.B : l.A;
            return math.normalizesafe((float2)(view.Regions[other].Centre - view.Regions[r].Centre), new float2(1f, 0f));
        }

        /// <summary>
        /// A plot for a building near <paramref name="near"/> (in the layout holding it): the first of its kind (and lane, for a
        /// Defence plot; -1 any) whose ground is still free and passes the placement check. A plot that fails the check
        /// <c>PlotFailLimit</c> times is dropped. False when there is none (the request falls back to its search).
        /// </summary>
        public bool TryPlot(AiContext ai, BuildingType type, int2 near, int lane, out int2 anchor)
        {
            anchor = default;
            if (!BaseLayout.KindOf(type, out PlotKind kind)) return false;
            BaseLayout l = At(near);
            if (l == null) return false;
            Placement placement = ai.State.Placement;
            int2 size = ai.State.SizeOf(type);
            foreach (Plot p in l.Plots)
            {
                if (p.Dropped || p.Kind != kind || !p.Size.Equals(math.max(p.Size, size)) || (kind == PlotKind.Defence && lane >= 0 && p.Lane != lane)) continue;
                if (placement.IsUsed(p.Anchor) || ai.State.IsBlocked(p.Anchor)) continue;
                if (placement.Check(type, p.Anchor, 0f) != PlacementResult.Ok)
                {
                    if (++p.Fails >= ai.Config.Layout.PlotFailLimit) p.Dropped = true;
                    continue;
                }
                anchor = p.Anchor;
                return true;
            }
            return false;
        }

        /// <summary>Plots of a kind in a layout not yet built on (dev reads and tests).</summary>
        public static int Free(AiState state, BaseLayout l, PlotKind kind)
        {
            int n = 0;
            foreach (Plot p in l.Plots) if (!p.Dropped && p.Kind == kind && !state.Placement.IsUsed(p.Anchor)) n++;
            return n;
        }
    }
}
