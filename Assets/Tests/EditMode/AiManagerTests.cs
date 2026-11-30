using System.Linq;
using Config;
using NUnit.Framework;
using Unity.Mathematics;
using WAR2D.Ai;
using WAR2D.AiView;
using WAR2D.World;

/// <summary>v0.14 plan Task 7: the managers that play the game, in a scripted world (<see cref="AiSandbox"/>).</summary>
public class AiManagerTests
{
    [TearDown]
    public void TearDown() => ConfigLoader.ResetForTests();

    /// <summary>A sandbox with the AI's HQ placed and the match playing.</summary>
    private static AiSandbox Playing(AiDifficulty difficulty, AiStyle style, uint seed = 5)
    {
        var world = new AiSandbox(256, seed);
        world.MakeBrain(difficulty, style);
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "the HQ is placed while HQs are placed");
        world.State = GameState.Playing;
        return world;
    }

    private static AiBuilding HqOf(AiSandbox world, int owner) => world.Buildings.First(b => b.OwnerId == owner && b.Type == BuildingType.Base);

    [Test]
    public void TheHqGoesInsideItsBestOption()
    {
        // v0.21.3: the HQ is the BuilderManager's reflex while HQs are placed.
        var world = new AiSandbox(256, 5, new[] { 0, 3, 6 });
        AiBrain brain = world.MakeBrain(AiDifficulty.Normal, AiStyle.Balanced);
        world.ThinkNow();
        world.Run(2.0);
        Assert.That(world.Actions.Count(a => a.Kind == AiActionKind.PlaceHq), Is.GreaterThanOrEqualTo(1), "it placed its HQ through the HQ action");
        Assert.That(world.Refused, Is.Empty, "and the server accepted it");
        AiBuilding hq = HqOf(world, world.Ai);
        foreach (int2 tile in Footprint.Tiles(hq.Anchor, world.Size(BuildingType.Base)))
            Assert.That(world.InOwnOptions(tile), Is.True, $"footprint tile {tile} lies inside one of its options");
        BuilderManager builder = brain.Manager<BuilderManager>();
        int best = builder.BestOption(brain.Context, world.View);
        Assert.That(PlacementRules.InClearing(hq.Anchor, world.Sites[best], MapGenerator.HqClearRadius), Is.True, "in the option it scored best");
        foreach (int o in world.Options)
            Assert.That(BuilderManager.OptionScore(brain.Context, world.View, world.Sites[best]), Is.GreaterThanOrEqualTo(BuilderManager.OptionScore(brain.Context, world.View, world.Sites[o])));
        world.Run(5.0);
        Assert.That(world.Count(world.Ai, BuildingType.Base), Is.EqualTo(1), "one HQ only");
    }

    [Test]
    public void AStartOptionCountsARichTileAsRichGemMultiplierGems()
    {
        var world = new AiSandbox(256, 5);
        AiBrain brain = world.MakeBrain(AiDifficulty.Normal, AiStyle.Balanced);
        world.BuildView();
        int2 site = world.Sites[0];
        int at = (site.y + 6) * world.Width + site.x;
        world.View.Tiles[at] = (byte)TileType.Gem;
        float ordinary = BuilderManager.OptionScore(brain.Context, world.View, site);
        world.View.Tiles[at] = (byte)TileType.RichGem;
        float rich = BuilderManager.OptionScore(brain.Context, world.View, site);
        float expected = (world.Game.Resources.RichGemMultiplier - 1f) * brain.Context.Config.Play.OptionGemWeight;
        Assert.AreEqual(expected, rich - ordinary, 1e-3f);
    }

    [Test]
    public void AnOptionWithMoreGemsScoresHigher()
    {
        var world = new AiSandbox(256, 5);
        AiBrain brain = world.MakeBrain(AiDifficulty.Normal, AiStyle.Balanced);
        world.BuildView();
        int2 site = world.Sites[0];
        float before = BuilderManager.OptionScore(brain.Context, world.View, site);
        for (int x = -3; x <= 3; x++) world.View.Tiles[(site.y + 6) * world.Width + site.x + x] = (byte)TileType.Gem;
        Assert.That(BuilderManager.OptionScore(brain.Context, world.View, site), Is.GreaterThan(before), "gems near an option raise its score");
    }

    [Test]
    public void ARegionCountsItsOrdinaryAndRichGems()
    {
        using var map = MapStore.FromAscii("BBBBBBB", "B.g.r.B", "B..r..B", "BBBBBBB");
        TeamViewBuilder.CountGems(map.InitialTiles, 7, 4, new int2(3, 1), 3, out int gems, out int rich);
        Assert.AreEqual(1, gems);
        Assert.AreEqual(2, rich);
        var region = new AiRegion { GemTiles = gems, RichTiles = rich };
        Assert.AreEqual(1f + 2f * 2.5f, region.Worth(2.5f));
    }

    [Test]
    public void ARichAreaOutscoresAnOrdinaryExpansionAtTheSameDistance()
    {
        var ordinary = new AiRegion { Kind = AiRegionKind.Expansion, GemTiles = 30 };
        var rich = new AiRegion { Kind = AiRegionKind.Central, GemTiles = 2, RichTiles = 16 };
        Assert.Greater(EconomyManager.ExpansionScore(rich, 100f, 2.5f, 120f), EconomyManager.ExpansionScore(ordinary, 100f, 2.5f, 120f));
        Assert.Greater(EconomyManager.ExpansionScore(ordinary, 50f, 2.5f, 120f), EconomyManager.ExpansionScore(ordinary, 150f, 2.5f, 120f), "nearer is better");
        Assert.AreEqual(0f, EconomyManager.ExpansionScore(new AiRegion { Kind = AiRegionKind.Central }, 50f, 2.5f, 120f), "a central area without gems is no expansion");
    }

    [Test]
    public void ARichMinerIsAWorthierTarget()
    {
        var world = new AiSandbox(256, 5);
        AiBrain brain = world.MakeBrain(AiDifficulty.Normal, AiStyle.Balanced);
        world.BuildView();
        int2 a = world.Sites[0] + new int2(0, 8), b = a + new int2(0, 4);
        world.View.Tiles[a.y * world.Width + a.x + 1] = (byte)TileType.RichGem; // rotation 0 faces east (+x)
        world.View.Tiles[b.y * world.Width + b.x + 1] = (byte)TileType.Gem;
        var rich = new AiBuilding { Type = BuildingType.Miner, Anchor = a, Rotation = 0 };
        var ordinary = new AiBuilding { Type = BuildingType.Miner, Anchor = b, Rotation = 0 };
        Assert.Greater(ArmyManager.WorthOf(brain.Context, world.View, rich), ArmyManager.WorthOf(brain.Context, world.View, ordinary));
    }

    [Category("Slow")] // over a second (2026-11-09 timings): left out of tools/check.sh --fast
    [TestCase(AiDifficulty.Normal, AiStyle.Expander, 5u)]
    [TestCase(AiDifficulty.Hard, AiStyle.Turtle, 9u)]
    [TestCase(AiDifficulty.Easy, AiStyle.Rusher, 13u)]
    public void PlacementIsAlwaysLegal(AiDifficulty difficulty, AiStyle style, uint seed)
    {
        AiSandbox world = Playing(difficulty, style, seed);
        world.Run(360.0);
        var placed = world.Actions.Where(a => a.Kind == AiActionKind.PlaceBuilding).ToList();
        Assert.That(placed.Count, Is.GreaterThanOrEqualTo(4), "it builds");
        Assert.That(world.IllegalPlacements, Is.Empty,
            "every placement it proposed passed the server's rules: " + string.Join(", ", world.IllegalPlacements));
        Assert.That(world.Count(world.Ai, BuildingType.Miner), Is.GreaterThanOrEqualTo(2), "Miners, each facing a gem");
        foreach (AiBuilding b in world.Buildings.Where(b => b.OwnerId == world.Ai && b.Type == BuildingType.Miner))
            Assert.IsTrue(TileRules.IsGem(world.TileAt(b.Anchor + MinerRules.FacingOffset(b.Rotation * 90f))), "a Miner faces a gem (either kind, v0.17)");
    }

    [Test]
    public void ASearchReturnsALegalSpotOrNone()
    {
        AiSandbox world = Playing(AiDifficulty.Normal, AiStyle.Balanced);
        world.RevealAll();
        world.BuildView();
        AiBrain brain = world.Brain;
        brain.Context.State.Update(world.View);
        Placement placement = brain.Context.State.Placement;
        AiBuilding hq = HqOf(world, world.Ai);
        foreach (BuildingType type in new[] { BuildingType.Barracks, BuildingType.HeavyFactory, BuildingType.Miner, BuildingType.GunTurret })
        {
            PlacementSearch search = PlacementSearch.Around(type, hq.Anchor, 30, 1);
            SearchResult result = SearchResult.Searching;
            int2 anchor = default;
            float rotation = 0f;
            for (int think = 0; think < 100 && result == SearchResult.Searching; think++)
            {
                int tries = 50; // a small budget: the search goes on over thinks
                result = placement.Search(ref search, ref tries, out anchor, out rotation);
            }
            Assert.That(result, Is.EqualTo(SearchResult.Found), $"{type}: a spot near its base");
            Assert.That(world.CheckPlacement(type, anchor, rotation), Is.EqualTo(PlacementResult.Ok), $"{type} at {anchor}: legal on the true map");
        }
        // Deep in the rock there is nothing: the search says so instead of returning a bad spot.
        int2 rock = default;
        for (int i = 0; i < world.Tiles.Length && rock.Equals(default(int2)); i++)
        {
            int2 t = new int2(i % world.Width, i / world.Width);
            bool solid = true;
            for (int y = -4; y <= 4 && solid; y++) for (int x = -4; x <= 4 && solid; x++) solid = world.TileAt(t + new int2(x, y)) == TileType.Wall;
            if (solid) rock = t;
        }
        PlacementSearch none = PlacementSearch.Around(BuildingType.Barracks, rock, 2, 0);
        int budget = 1000;
        Assert.That(placement.Search(ref none, ref budget, out _, out _), Is.EqualTo(SearchResult.NotFound));
    }

    [Category("Slow")] // over a second (2026-11-09 timings): left out of tools/check.sh --fast
    [TestCase(AiStyle.Balanced, 5u)]
    [TestCase(AiStyle.Rusher, 9u)]
    [TestCase(AiStyle.Expander, 13u)]
    public void NormalNeverGoesUnpaidOverFiveMinutes(AiStyle style, uint seed)
    {
        AiSandbox world = Playing(AiDifficulty.Normal, style, seed);
        world.Run(300.0);
        Assert.That(world.UnpaidSeconds, Is.Zero, $"never unpaid (income {world.LastIncome}, upkeep {world.LastUpkeep})");
        Assert.That(world.Count(world.Ai, BuildingType.Miner), Is.GreaterThanOrEqualTo(2), "it mined");
        int producers = world.Count(world.Ai, BuildingType.Barracks, true) + world.Count(world.Ai, BuildingType.HeavyFactory, true) + world.Count(world.Ai, BuildingType.SiegeWorkshop, true);
        Assert.That(producers, Is.GreaterThanOrEqualTo(1), "built a producer");
        int army = world.Units.Count(u => u.OwnerId == world.Ai && u.Type != UnitType.Builder);
        Assert.That(army, Is.GreaterThanOrEqualTo(3), "and an army");
    }

    [Test]
    public void CountersComeFromTheEnemyModelsAtEveryDifficulty()
    {
        float SniperAndArtillery(float[] mix) => mix[(int)UnitType.Sniper] + mix[(int)UnitType.Artillery];
        float[] MixAfterSeeing(AiDifficulty difficulty, bool heavies, bool factory)
        {
            AiSandbox world = Playing(difficulty, AiStyle.Balanced);
            world.RevealAll();
            AiBuilding hq = HqOf(world, world.Ai);
            if (heavies) for (int i = 0; i < 10; i++) world.AddUnit(world.Enemy, UnitType.Heavy, (float2)hq.Anchor + new float2(4 + i % 3, 4 + i / 3));
            if (factory) world.AddBuilding(world.Enemy, BuildingType.HeavyFactory, hq.Anchor + new int2(9, 0));
            world.ThinkNow();
            ProductionManager production = world.Brain.Manager<ProductionManager>();
            production.BuildMix(world.Brain.Context, world.Brain.Context.State);
            return (float[])production.Mix.Clone();
        }
        foreach (AiDifficulty d in new[] { AiDifficulty.Easy, AiDifficulty.Hard })
        {
            float[] none = MixAfterSeeing(d, false, false);
            float[] heavies = MixAfterSeeing(d, true, false);
            float[] factory = MixAfterSeeing(d, false, true);
            Assert.That(SniperAndArtillery(heavies) - SniperAndArtillery(none), Is.GreaterThan(0.1f), $"{d}: Heavies seen, more Snipers and Artillery");
            Assert.That(SniperAndArtillery(factory) - SniperAndArtillery(none), Is.GreaterThan(0.1f), $"{d}: a Heavy Factory seen, anti-Heavy");
            Assert.That(heavies.Sum(), Is.EqualTo(1f).Within(1e-4f), "shares sum to one");
        }
    }

    /// <summary>The commander's ambitions replaced by a test's proposals (the rest of the brain is the real one).</summary>
    private sealed class Proposals : Ambitions
    {
        public System.Action<AiContext, CommanderManager> Do;
        public override void Think(AiContext ai, CommanderManager c) => Do?.Invoke(ai, c);
    }

    /// <summary>
    /// A playing sandbox with an army of Tanks at its gathering point and the enemy's HQ known, whose Destroy base objective
    /// (the only thing proposed: v0.21.3, the Army manager chooses no target of its own) has its main force attacking.
    /// </summary>
    private static AiSandbox ReadyToAttack(AiDifficulty difficulty, out int2 enemyHq, int tanks = 14)
    {
        AiSandbox world = Playing(difficulty, AiStyle.Rusher);
        world.SeeAll = true;
        world.RevealAll();
        AiBuilding hq = HqOf(world, world.Ai);
        int far = 0;
        float farthest = 0f;
        for (int i = 0; i < world.Sites.Length; i++)
        {
            float d = math.distance(world.Sites[i], hq.Anchor);
            if (d > farthest) { farthest = d; far = i; }
        }
        enemyHq = world.Sites[far];
        int2 at = enemyHq;
        int target = world.AddBuilding(world.Enemy, BuildingType.Base, at);
        for (int i = 0; i < tanks; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)hq.Anchor + new float2(-6 + i % 4, -6 - i / 4));
        // Stall 2 (G4): an army never seen counts as its own when the attack is sized: a Tank of theirs, seen then gone, shows it small
        // (review I3: a Scout alone is no army seen).
        int scout = world.AddUnit(world.Enemy, UnitType.Tank, (float2)at + new float2(-3f, -3f));
        world.Run(1.0);
        world.Units.RemoveAll(u => u.Id == scout);
        world.Brain.Manager<CommanderManager>().Ambitions = new Proposals
        {
            Do = (ai, cm) =>
            {
                if (ai.Beliefs.Knows(target))
                    cm.Propose(ObjectiveKind.DestroyBase, AmbitionKind.Eliminate, 1f, at, ai.State.RegionAt((float2)at + 0.5f, 8f), owner: world.Enemy, target: target);
            },
        };
        ArmyManager army = world.Brain.Manager<ArmyManager>();
        for (int t = 0; t < 240 && army.Mode != ArmyMode.Attack; t++) world.Run(1.0);
        return world;
    }

    [Category("Slow")] // over a second (2026-11-09 timings): left out of tools/check.sh --fast
    [TestCase(AiDifficulty.Normal, 2.0)]
    [TestCase(AiDifficulty.Hard, 2.0)]
    [TestCase(AiDifficulty.Easy, 20.0)]
    public void ItRetreatsWhenOutnumbered(AiDifficulty difficulty, double within)
    {
        AiSandbox world = ReadyToAttack(difficulty, out int2 enemyHq);
        world.Run(3.0);
        ArmyManager army = world.Brain.Manager<ArmyManager>();
        Assert.That(army.Mode, Is.EqualTo(ArmyMode.Attack), "it attacks with its Tanks");
        // Halfway there it meets a much bigger enemy force.
        float2 centre = 0;
        int n = 0;
        // Around the attack group's front unit (the group may be strung out between home and the target).
        AiUnit front = world.Units.Where(u => army.Group.Contains(u.Id)).OrderBy(u => math.distance(u.Position, enemyHq)).First();
        foreach (AiUnit u in world.Units.Where(u => army.Group.Contains(u.Id) && math.distance(u.Position, front.Position) < 10f)) { centre += u.Position; n++; }
        centre /= n;
        // Its whole side's worth twice over, in Heavies, right on its army.
        int heavies = math.max(30, world.Units.Count(u => u.OwnerId == world.Ai) * 2);
        for (int i = 0; i < heavies; i++) world.AddUnit(world.Enemy, UnitType.Heavy, centre + new float2(-5 + i % 10, -5 + (i / 10) % 10));
        int before = world.Actions.Count;
        // Easy only checks on its attentive thinks (AI overhaul §2.3): later, but it does.
        for (double t = 0; t < within && army.Retreats == 0; t += 0.5) world.Run(0.5);
        string why = $"mode {army.Mode}, group {army.Group.Count}, centre {centre}, seen {world.View.OtherUnits.Count}, own {world.View.OwnUnits.Count}, attacks {army.Attacks}, target {army.Target}";
        Assert.That(army.Retreats, Is.EqualTo(1), "outnumbered: it pulls back; " + why);
        Assert.That(army.Mode, Is.Not.EqualTo(ArmyMode.Attack), "and stops attacking");
        int2 gather = world.Brain.Context.State.GatherPoint; // where the retreat was sent (it can move later)
        world.Run(1.0); // the retreat Move is proposed; the action budget spends it on a following think
        Assert.That(world.Actions.Skip(before).Any(a => a.Kind == AiActionKind.Order && a.Order == OrderKind.Move && a.Tile.Equals(gather)), Is.True, $"a Move back to its gathering point {gather}; actions since: {string.Join(" ", world.Actions.Skip(before).Select(a => $"{a.Kind}/{a.Order}@{a.Tile}"))}; log {string.Join(" | ", army.Log.Skip(System.Math.Max(0, army.Log.Count - 4)))}");
    }

    [Category("Slow")] // over a second (2026-11-09 timings): left out of tools/check.sh --fast
    [Test]
    public void AnAttackTargetsOnlyBuildingsItKnows()
    {
        // v0.21.3: the attack steps of its Destroy base objectives, and the Raid and Post forces of its Strike objectives, go only
        // at what it believes in (a building its side has seen, a ghost after) or at ground it holds (home, its gathering point,
        // a post's station at a region of the map's plan: public data).
        AiSandbox world = Playing(AiDifficulty.Normal, AiStyle.Rusher);
        AiBuilding hq = HqOf(world, world.Ai);
        int2 enemyHq = world.Sites.OrderByDescending(s => math.distance(s, hq.Anchor)).First();
        world.AddBuilding(world.Enemy, BuildingType.Base, enemyHq);
        for (int i = 0; i < 14; i++) world.AddUnit(world.Ai, UnitType.Tank, (float2)hq.Anchor + new float2(-6 + i % 4, -6 - i / 4));
        int enemyId = world.Buildings.First(b => b.OwnerId == world.Enemy).Id;
        ArmyManager army = world.Brain.Manager<ArmyManager>();
        ForceCommander forces = world.Brain.Manager<ForceCommander>();
        var stations = new System.Collections.Generic.List<int2>();
        var fronts = new System.Collections.Generic.List<(double t, float2 front)>();
        void Watch()
        {
            foreach (ForceGroup f in forces.Groups) if (f.HasStation) stations.Add(f.Station);
            if (army.Mode == ArmyMode.Attack) fronts.Add((world.Time, army.FrontCentre(world.Brain.Context)));
        }
        // v0.21.3: a Main force's reinforcements gather StageDistance behind its own front (towards home) before they join
        // (ground its own force holds, read from its own units): the rally the attack run gives them.
        bool BehindItsFront(AiAction a, double at)
        {
            AiContext c = world.Brain.Context;
            float stage = world.Game.Ai.Play.StageDistance;
            foreach ((double t, float2 front) in fronts)
            {
                if (math.abs(t - at) > 2.0) continue;
                float2 rally = front + math.normalizesafe(c.State.Home - front, float2.zero) * stage;
                if (math.distance((float2)a.Tile, rally) <= stage + 3f) return true;
            }
            return false;
        }
        // Past its first attack time with a big army, it attacks only once its side has seen the enemy HQ (its scouts find it).
        for (int step = 0; step < world.Game.Ai.GetStyle(AiStyle.Rusher).FirstAttackSeconds + 60 && army.Attacks == 0; step++)
        {
            world.Run(1.0);
            Watch();
            if (army.Attacks == 0) continue;
            Assert.That(world.FirstSeen.ContainsKey(enemyId), Is.True, "it attacked: so it had seen the enemy HQ");
        }
        if (army.Attacks == 0)
        {
            Assert.That(world.FirstSeen.ContainsKey(enemyId), Is.False, "a big army, but no target it knows: no attack");
            // Someone of its side sees the enemy HQ once: now it knows it (a ghost after), and attacks it.
            int spotter = world.AddUnit(world.Ai, UnitType.Scout, (float2)enemyHq + new float2(0, 9));
            world.Run(2.0);
            world.Units.RemoveAll(u => u.Id == spotter);
            world.Run(10.0);
        }
        // It stages short of the target first, then engages (at most StageSeconds later).
        for (int t = 0; t < world.Game.Ai.Play.StageSeconds + 120 && !world.Actions.Any(a => a.Kind == AiActionKind.Order && a.Order == OrderKind.AttackMove && a.Tile.Equals(enemyHq)); t++) { world.Run(1.0); Watch(); }
        Assert.That(army.Attacks, Is.GreaterThanOrEqualTo(1), $"it attacks the building it has seen (seen {world.FirstSeen.ContainsKey(enemyId)}, known {world.Brain.Board.EnemyBuildings.Count}, mode {army.Mode}, playing {world.Brain.Context.State.PlayingSeconds}, combat {world.Brain.Context.State.Combat.Count}, scouts {world.Brain.Context.State.Scouts.Count})");
        Assert.That(army.TargetId, Is.EqualTo(enemyId), "the enemy HQ");
        double seen = world.FirstSeen[enemyId];
        for (int i = 0; i < world.Actions.Count; i++)
            if (world.Actions[i].Kind == AiActionKind.Order && world.Actions[i].Order == OrderKind.AttackMove && math.distance(world.Actions[i].Tile, enemyHq) < 8f)
                Assert.That(world.ActionTimes[i], Is.GreaterThanOrEqualTo(seen), "never sent at the HQ before its side saw it");
        Assert.That(world.Actions.Any(a => a.Kind == AiActionKind.Order && a.Order == OrderKind.AttackMove && a.Tile.Equals(enemyHq)), Is.True, "attack-moving at its anchor");
        AiContext ai = world.Brain.Context;
        foreach ((AiAction a, double at) in world.Actions.Select((x, i) => (x, world.ActionTimes[i])).Where(x => x.x.Kind == AiActionKind.Order && x.x.Order == OrderKind.AttackMove))
            Assert.That(world.View.Buildings.Any(b => b.OwnerId == world.Enemy && b.Anchor.Equals(a.Tile))
                || BehindItsFront(a, at)
                || math.distance(a.Tile, ai.State.GatherPoint) < 20f
                || math.distance((float2)a.Tile, ai.State.Home) <= ai.Config.Play.DefendRadius
                || math.distance(a.Tile, enemyHq) < world.Game.Ai.Play.StageDistance + world.Game.Ai.Play.DefenceSpread + 2f
                || stations.Any(site => math.distance(a.Tile, site) <= world.Game.Ai.Warpath.PostRadius),
                Is.True, $"every attack-move goes at what it knows ({a.Tile})");
    }

    [Test]
    public void AHeldRegionWithAProducerIsAForwardBase()
    {
        // v0.21.3 §6.4: the Economy manager keeps the forward bases: a region it holds (a finished Miner of its own) with a
        // producer of its own within the region's radius + 8, counted once however long it stands.
        var world = new AiSandbox(256, 5);
        world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, new EconomyManager());
        world.AddBuilding(world.Ai, BuildingType.Base, world.Sites[0]);
        world.State = GameState.Playing;
        world.RevealAll();
        world.SeeAll = true;
        int index = System.Array.FindIndex(world.Regions, r => r.Kind == AiRegionKind.Expansion);
        Assert.That(index, Is.GreaterThanOrEqualTo(0), "the map has an expansion area");
        AiRegion region = world.Regions[index];
        EconomyManager economy = world.Brain.Manager<EconomyManager>();
        AiState state = world.Brain.Context.State;
        world.Run(3.0);
        Assert.That(state.ForwardRegions, Is.Empty, "no base out there yet");
        world.AddBuilding(world.Ai, BuildingType.Miner, region.Centre);
        // v0.21.3 §6.4: held regions are the commander's: the ones its Take region plans took (ended, the Miner standing).
        state.PlanRegions[index] = 0;
        world.Run(3.0);
        Assert.That(state.HeldExpansions, Does.Contain(index), "a Miner of its own holds the region");
        Assert.That(state.ForwardRegions, Is.Empty, "held, but with no producer it is no forward base");
        Assert.That(economy.ForwardBasesStarted, Is.Zero);
        world.AddBuilding(world.Ai, BuildingType.Barracks, region.Centre + new int2(0, 4));
        world.Run(3.0);
        Assert.That(state.ForwardRegions, Does.Contain(index), "held with a producer: a forward base");
        Assert.That(economy.ForwardBasesStarted, Is.EqualTo(1));
        world.Run(10.0);
        Assert.That(economy.ForwardBasesStarted, Is.EqualTo(1), "counted once while it stands");
    }

    // ---- final review I2: one manager's throw costs only its own think ----

    private sealed class ThrowingManager : IAiManager
    {
        public int Thinks;
        public void Think(AiContext ai) { Thinks++; throw new System.InvalidOperationException("a bug in a manager"); }
    }

    private sealed class ProposingManager : IAiManager
    {
        public int Thinks;
        public void Think(AiContext ai)
        {
            Thinks++;
            ai.Propose(AiPriority.Normal, AiAction.Surrender(), 7);
        }
    }

    [Test]
    public void AThrowingManagerDoesNotStopTheManagersAfterIt()
    {
        var world = new AiSandbox(256, 5);
        var thrower = new ThrowingManager();
        var after = new ProposingManager();
        AiBrain brain = world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced, thrower, after);
        int taken = 0;
        brain.Execute = a => { taken++; return true; };
        world.State = GameState.Playing;
        UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true; // the throws are logged as errors
        long seq = WAR2D.Dev.Logging.WarLog.LastSeq;
        world.Run(5.0);
        Assert.That(brain.Thinks, Is.GreaterThan(4));
        Assert.That(thrower.Thinks, Is.EqualTo(brain.Thinks), "it threw every think");
        Assert.That(brain.ManagerThrows, Is.EqualTo(brain.Thinks));
        Assert.That(after.Thinks, Is.EqualTo(brain.Thinks), "the manager after it thought every think");
        Assert.That(taken, Is.GreaterThan(0), "and the budget was spent");
        int lines = WAR2D.Dev.Logging.WarLog.Tail(1000, WAR2D.Dev.Logging.LogCategory.Match, WAR2D.Dev.Logging.LogLevel.Error, seq)
            .Count(e => e.Message.Contains("Throwing think"));
        Assert.That(lines, Is.EqualTo(1), "logged once in 5 s, not at every think");
    }

    // ---------- Playtest 2026-12-01: a replan's started buildings come with the next plan ----------

    private static (AiSandbox world, AiBrain brain, BuilderManager builder, int region, int2 home) Started()
    {
        var world = new AiSandbox(256, 5);
        AiBrain brain = world.MakeBrain(AiDifficulty.Hard, AiStyle.Balanced);
        world.ThinkNow();
        world.Run(2.0);
        world.State = GameState.Playing;
        world.Run(2.0);
        int2 home = (int2)math.floor(brain.Context.State.Home);
        return (world, brain, brain.Manager<BuilderManager>(), brain.Context.State.RegionAt(home), home);
    }

    private static AiBuilding Blueprint(AiSandbox world, BuildingType type, int2 at, byte progress)
    {
        int id = world.AddBuilding(world.Ai, type, at);
        int i = world.Buildings.FindIndex(b => b.Id == id);
        AiBuilding bp = world.Buildings[i];
        bp.Progress = progress;
        world.Buildings[i] = bp;
        world.UpdateView();
        return bp;
    }

    [Test]
    public void AStartedBlueprintLetGoIsAdoptedByTheNextStepOfItsTypeInItsRegionWhateverItsObjective()
    {
        var (world, brain, builder, region, home) = Started();
        AiBuilding bp = Blueprint(world, BuildingType.GunTurret, home + new int2(9, 0), 40);
        builder.LetGo(brain.Context, bp);

        var o = new Objective { Kind = ObjectiveKind.DevelopRegion, Region = region, Upgrade = UpgradeKind.Defences };
        var plan = new Plan(null);
        var s = new Step { Kind = StepKind.Place, Building = BuildingType.GunTurret, At = home + new int2(0, 9), After = -1, ShareKey = 1, Text = "turret" };
        plan.Add(s);
        o.Plan = plan;
        Assert.That(builder.Run(brain.Context, o, s), Is.EqualTo(StepState.Running));
        Assert.That(builder.JobBuilding(s), Is.EqualTo(bp.Id), "the step took over the half-built turret instead of placing a second one");

        var radar = new Step { Kind = StepKind.Place, Building = BuildingType.Radar, At = home + new int2(0, -9), After = -1, ShareKey = 2, Text = "radar" };
        plan.Add(radar);
        builder.Run(brain.Context, o, radar);
        Assert.That(builder.JobBuilding(radar), Is.Not.EqualTo(bp.Id), "only a step of the same type adopts it");
    }

    [Test]
    public void AStartedBlueprintNoStepAdoptsIsCancelledAndAnUnstartedOneAtOnce()
    {
        var (world, brain, builder, _, home) = Started();
        AiBuilding started = Blueprint(world, BuildingType.Jammer, home + new int2(9, 9), 30);
        AiBuilding unstarted = Blueprint(world, BuildingType.Jammer, home + new int2(-9, 9), 0);
        builder.LetGo(brain.Context, started);
        builder.LetGo(brain.Context, unstarted);
        world.Run(5.0);
        Assert.That(world.Buildings.Exists(b => b.Id == unstarted.Id), Is.False, "an unstarted blueprint let go is cancelled");
        Assert.That(world.Buildings.Exists(b => b.Id == started.Id), Is.True, "a started one waits for a step to adopt it");
        world.Run(130.0);
        Assert.That(world.Buildings.Exists(b => b.Id == started.Id), Is.False, "none did: cancelled, not left half-built for good");
    }
}
