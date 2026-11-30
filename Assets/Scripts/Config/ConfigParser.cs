using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml;

namespace Config
{
    /// <summary>
    /// Strict, culture-invariant parser and validator for GameConfig.xml.
    /// Every problem is appended to <c>errors</c>; nothing silently falls back to a default.
    /// </summary>
    public static class ConfigParser
    {
        public static GameConfigData Parse(string xmlText, List<string> errors)
        {
            var config = new GameConfigData();
            XmlDocument doc = new XmlDocument();
            try
            {
                doc.LoadXml(xmlText);
            }
            catch (XmlException e)
            {
                errors.Add($"GameConfig.xml is not valid XML: {e.Message}");
                return config;
            }

            XmlNode root = doc.SelectSingleNode("GameConfig");
            if (root == null)
            {
                errors.Add("Missing <GameConfig> root element.");
                return config;
            }

            XmlNode resources = Require(root, "Resources", errors);
            if (resources != null)
            {
                config.Resources.PassiveGenerationRate = Float(resources, "PassiveGenerationRate", "Resources", errors, min: 0);
                config.Resources.StartingResources = Float(resources, "StartingResources", "Resources", errors, min: 0);
                config.Resources.MiningRate = Float(resources, "MiningRate", "Resources", errors, min: 0);
                config.Resources.RichGemMultiplier = Float(resources, "RichGemMultiplier", "Resources", errors, min: 1, max: 100);
                config.Resources.DecayPercentPerSecond = Float(resources, "DecayPercentPerSecond", "Resources", errors, min: 0, max: 100);
            }

            XmlNode release = Require(root, "Release", errors);
            if (release != null)
            {
                string version = release.SelectSingleNode("Version")?.InnerText?.Trim();
                if (string.IsNullOrEmpty(version) || !System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+\.\d+\.\d+$"))
                    errors.Add("Release: <Version> must be major.minor.patch, like 0.16.0.");
                else config.Release.Version = version;
                string name = release.SelectSingleNode("Name")?.InnerText?.Trim() ?? "";
                if (name.Length > 32) errors.Add("Release: <Name> is longer than 32 characters.");
                else config.Release.Name = name;
            }

            XmlNode match = Require(root, "Match", errors);
            if (match != null)
            {
                string scene = match.SelectSingleNode("Scene")?.InnerText?.Trim();
                if (string.IsNullOrEmpty(scene)) errors.Add("Match: <Scene> is missing or empty.");
                else config.Match.Scene = scene;
                config.Match.CountdownSeconds = Float(match, "CountdownSeconds", "Match", errors, min: 0, max: 60);
                config.Match.ReconnectSeconds = Float(match, "ReconnectSeconds", "Match", errors, min: 0, max: 600);
                XmlNode map = Require(match, "Map", errors);
                if (map != null)
                {
                    config.Match.Map.Size = Int(map, "Size", "Map", errors, min: 0, max: 4096);
                    if (config.Match.Map.Size != 0 && config.Match.Map.Size < 128)
                        errors.Add($"Map: <Size> {config.Match.Map.Size} must be 0 or in [128, 4096].");
                    config.Match.Map.Seed = UInt(map, "Seed", "Map", errors);
                    config.Match.Map.GemChance = Float(map, "GemChance", "Map", errors, min: 0, max: 1);
                    MapConfig m = config.Match.Map;
                    m.LayoutSizes = IntList(map, "LayoutSizes", "Map", errors, 64, 4096);
                    m.StartSites = IntList(map, "StartSites", "Map", errors, 2, 256);
                    m.Expansions = IntList(map, "Expansions", "Map", errors, 0, 256);
                    m.CentralAreas = IntList(map, "CentralAreas", "Map", errors, 0, 64, ascending: false);
                    m.RegionScale = IntList(map, "RegionScale", "Map", errors, 50, 1000, ascending: false);
                    m.LaneScale = IntList(map, "LaneScale", "Map", errors, 50, 1000, ascending: false);
                    m.CaveDepth = IntList(map, "CaveDepth", "Map", errors, 0, 64, ascending: false);
                    if (m.StartSites.Length != m.LayoutSizes.Length || m.Expansions.Length != m.LayoutSizes.Length || m.CentralAreas.Length != m.LayoutSizes.Length
                        || m.RegionScale.Length != m.LayoutSizes.Length || m.LaneScale.Length != m.LayoutSizes.Length || m.CaveDepth.Length != m.LayoutSizes.Length)
                        errors.Add("Map: <LayoutSizes>, <StartSites>, <Expansions>, <CentralAreas>, <RegionScale>, <LaneScale> and <CaveDepth> must have the same number of entries.");
                    m.OutcropShare = Float(map, "OutcropShare", "Map", errors, min: 0, max: 0.3f);
                    m.ChokepointShare = Float(map, "ChokepointShare", "Map", errors, min: 0, max: 1);
                    int[] lane = IntList(map, "LaneWidth", "Map", errors, 2, 64), choke = IntList(map, "ChokeWidth", "Map", errors, 2, 64);
                    if (lane.Length == 2 && choke.Length == 2 && lane[0] <= lane[1] && choke[0] <= choke[1]) { m.LaneWidthMin = lane[0]; m.LaneWidthMax = lane[1]; m.ChokeWidthMin = choke[0]; m.ChokeWidthMax = choke[1]; }
                    else errors.Add("Map: <LaneWidth> and <ChokeWidth> need two values each, min then max.");
                    m.MinStartDistance = Float(map, "MinStartDistance", "Map", errors, min: 0, max: 2);
                    m.MaxStartDistance = Float(map, "MaxStartDistance", "Map", errors, min: 0, max: 4);
                    m.ExpansionGemTiles = Int(map, "ExpansionGemTiles", "Map", errors, min: 1, max: 200);
                    m.CentralRichGemTiles = IntList(map, "CentralRichGemTiles", "Map", errors, 0, 400);
                    if (m.CentralRichGemTiles.Length != m.LayoutSizes.Length)
                        errors.Add("Map: <CentralRichGemTiles> must have one entry per <LayoutSizes> entry.");
                    m.RichMinStartDistance = Float(map, "RichMinStartDistance", "Map", errors, min: 0, max: 2);
                    m.RichStartClearance = Int(map, "RichStartClearance", "Map", errors, min: 0, max: 256);
                    m.EdgeTiles = Int(map, "EdgeTiles", "Map", errors, min: 1, max: 16);
                }
            }

            XmlNode units = Require(root, "Units", errors);
            if (units != null)
            {
                foreach (XmlNode node in units.SelectNodes("Unit"))
                {
                    string typeName = node.Attributes?["type"]?.Value;
                    if (!Enum.TryParse(typeName, false, out UnitType type) || type == UnitType.None)
                    {
                        errors.Add(Renamed(typeName, out string now) ? $"Units: \"{typeName}\" was renamed in v0.20: use \"{now}\"." : $"Units: unknown unit type \"{typeName}\".");
                        continue;
                    }
                    string ctx = $"Unit {type}";
                    config.Units[type] = new UnitConfig
                    {
                        Health = Int(node, "Health", ctx, errors, min: 1),
                        Damage = Int(node, "Damage", ctx, errors, min: 0),
                        Range = Float(node, "Range", ctx, errors, min: 0.1f),
                        AttackInterval = Float(node, "AttackInterval", ctx, errors, min: 0.01f),
                        MoveSpeed = Float(node, "MoveSpeed", ctx, errors, min: 0.01f),
                        UpfrontCost = Float(node, "UpfrontCost", ctx, errors, min: 0),
                        RunningCost = Float(node, "RunningCost", ctx, errors, min: 0),
                        Radius = Float(node, "Radius", ctx, errors, min: 0.1f, max: 2),
                        SizeClass = Int(node, "SizeClass", ctx, errors, min: 0, max: 1),
                        Sight = Float(node, "Sight", ctx, errors, min: 1, max: 32),
                        Armour = Armour(node, ctx, errors),
                        BuildSeconds = Float(node, "BuildSeconds", ctx, errors, min: 0.1f, max: 600),
                        Splash = OptionalFloat(node, "Splash", ctx, errors, 0, 8),
                        MinRange = OptionalFloat(node, "MinRange", ctx, errors, 0, 32),
                        BlastRadius = OptionalFloat(node, "BlastRadius", ctx, errors, 0, 8),
                        BlastDamage = OptionalFloat(node, "BlastDamage", ctx, errors, 0, 100000),
                        BlastResist = OptionalFloat(node, "BlastResist", ctx, errors, 0, 0.99f),
                        FlatArmour = OptionalFloat(node, "FlatArmour", ctx, errors, 0, 1000),
                    };
                }
            }

            XmlNode sim = Require(root, "Simulation", errors);
            if (sim != null)
            {
                const string c = "Simulation";
                config.Simulation.TickRate = Int(sim, "TickRate", c, errors, min: 5, max: 60);
                config.Simulation.TargetSearchSliceTicks = Int(sim, "TargetSearchSliceTicks", c, errors, min: 1, max: 32);
                config.Simulation.SeparationIntervalTicks = Int(sim, "SeparationIntervalTicks", c, errors, min: 1, max: 8);
                config.Simulation.SeparationStrength = Float(sim, "SeparationStrength", c, errors, min: 0, max: 4);
                config.Simulation.HashCellSize = Int(sim, "HashCellSize", c, errors, min: 2, max: 16);
                config.Simulation.MaxFieldRebuildsPerTick = Int(sim, "MaxFieldRebuildsPerTick", c, errors, min: 1, max: 16);
                config.Simulation.MaxUnits = Int(sim, "MaxUnits", c, errors, min: 1, max: 1048576);
                config.Simulation.MaxEntities = Int(sim, "MaxEntities", c, errors, min: 1024, max: 1048576);
                // The cap is a match's units and every one needs an id (buildings need some too), so it must fit in the id space.
                if (config.Simulation.MaxUnits > config.Simulation.MaxEntities)
                    errors.Add($"{c}: <MaxUnits> ({config.Simulation.MaxUnits}) is more than <MaxEntities> ({config.Simulation.MaxEntities}); every unit needs an id.");
                if (sim.SelectSingleNode("MaxUnitsPerPlayer") != null)
                    errors.Add($"{c}: <MaxUnitsPerPlayer> was replaced by <MaxUnits>, the match's total, split evenly between its players at the start.");
                config.Simulation.FogCellSize = Int(sim, "FogCellSize", c, errors, min: 1, max: 8);
                config.Simulation.VisionIntervalTicks = Int(sim, "VisionIntervalTicks", c, errors, min: 1, max: 20);
            }

            XmlNode rep = Require(root, "Replication", errors);
            if (rep != null)
            {
                const string c = "Replication";
                config.Replication.CorrectionIntervalTicks = Int(rep, "CorrectionIntervalTicks", c, errors, min: 1, max: 20);
                config.Replication.CorrectionThreshold = Float(rep, "CorrectionThreshold", c, errors, min: 0.01f, max: 8);
                config.Replication.DeltaScale = Int(rep, "DeltaScale", c, errors, min: 0, max: 127);
                config.Replication.OffscreenThreshold = Float(rep, "OffscreenThreshold", c, errors, min: 0.01f, max: 32);
                config.Replication.OffscreenIntervalTicks = Int(rep, "OffscreenIntervalTicks", c, errors, min: 1, max: 200);
                config.Replication.SnapshotBytesPerSecond = Int(rep, "SnapshotBytesPerSecond", c, errors, min: 16384, max: 16777216);
                config.Replication.RouteTolerance = Float(rep, "RouteTolerance", c, errors, min: 0, max: 4);
            }

            XmlNode orders = Require(root, "Orders", errors);
            if (orders != null)
            {
                config.Orders.MaxQueued = Int(orders, "MaxQueued", "Orders", errors, min: 0, max: 516);
                config.Orders.MaxDigArea = Int(orders, "MaxDigArea", "Orders", errors, min: 1, max: 64);
            }

            XmlNode lines = Require(root, "TargetLines", errors);
            if (lines != null)
            {
                config.TargetLines.HoldSeconds = Float(lines, "HoldSeconds", "TargetLines", errors, min: 0.1f, max: 10f);
                config.TargetLines.Max = Int(lines, "Max", "TargetLines", errors, min: 1, max: 2000);
            }

            XmlNode attackOrder = Require(root, "AttackOrder", errors);
            if (attackOrder != null)
            {
                config.AttackOrder.RepathTiles = Float(attackOrder, "RepathTiles", "AttackOrder", errors, min: 0.1f, max: 64f);
                config.AttackOrder.RepathSeconds = Float(attackOrder, "RepathSeconds", "AttackOrder", errors, min: 0f, max: 10f);
            }

            XmlNode rangeRings = Require(root, "RangeRings", errors);
            if (rangeRings != null)
            {
                config.RangeRings.Max = Int(rangeRings, "Max", "RangeRings", errors, min: 1, max: 1024);
                config.RangeRings.MergeOverlap = Float(rangeRings, "MergeOverlap", "RangeRings", errors, min: 0f, max: 1f);
            }

            XmlNode summary = Require(root, "Summary", errors);
            if (summary != null)
            {
                config.Summary.SampleSeconds = Float(summary, "SampleSeconds", "Summary", errors, min: 1f, max: 600f);
                config.Summary.MaxPoints = Int(summary, "MaxPoints", "Summary", errors, min: 8, max: 4096);
                config.Summary.FightCellTiles = Int(summary, "FightCellTiles", "Summary", errors, min: 4, max: 256);
                config.Summary.FightWindowSeconds = Float(summary, "FightWindowSeconds", "Summary", errors, min: 1f, max: 600f);
                config.Summary.FightMinWorth = Float(summary, "FightMinWorth", "Summary", errors, min: 1f);
                config.Summary.MaxFights = Int(summary, "MaxFights", "Summary", errors, min: 1, max: 256);
            }

            XmlNode bomber = Require(root, "Bomber", errors);
            if (bomber != null)
            {
                foreach (string retired in new[] { "AimTiles", "FriendlyWeight", "AimReachTiles", "GoodEnough" })
                    if (bomber.SelectSingleNode(retired) != null) errors.Add($"Bomber: <{retired}> was retired in v0.20 (Bombers leap at the nearest army's centre).");
                config.Bomber.LastGaspHealth = Float(bomber, "LastGaspHealth", "Bomber", errors, min: 0f, max: 1f);
                config.Bomber.ChainPasses = Int(bomber, "ChainPasses", "Bomber", errors, min: 1, max: 16);
                config.Bomber.FriendlyDamage = Float(bomber, "FriendlyDamage", "Bomber", errors, min: 0f, max: 1f);
                config.Bomber.LeapReach = Float(bomber, "LeapReach", "Bomber", errors, min: 0.5f, max: 32f);
                config.Bomber.LeapSeconds = Float(bomber, "LeapSeconds", "Bomber", errors, min: 0.05f, max: 5f);
                config.Bomber.ArmyTiles = Float(bomber, "ArmyTiles", "Bomber", errors, min: 0f, max: 32f);
                config.Bomber.ContactTiles = Float(bomber, "ContactTiles", "Bomber", errors, min: 0f, max: 8f);
            }

            XmlNode combat = Require(root, "Combat", errors);
            if (combat != null) config.Combat.MinHit = Float(combat, "MinHit", "Combat", errors, min: 0f, max: 1000f);

            XmlNode burn = Require(root, "Burn", errors);
            if (burn != null)
            {
                config.Burn.Dps = Float(burn, "Dps", "Burn", errors, min: 0f, max: 10000f);
                config.Burn.Seconds = Float(burn, "Seconds", "Burn", errors, min: 0.05f, max: 120f);
                config.Burn.LightUnit = Float(burn, "LightUnit", "Burn", errors, min: 0f, max: 10f);
                config.Burn.HeavyUnit = Float(burn, "HeavyUnit", "Burn", errors, min: 0f, max: 10f);
                config.Burn.Building = Float(burn, "Building", "Burn", errors, min: 0f, max: 10f);
            }

            XmlNode artillery = Require(root, "Artillery", errors);
            if (artillery != null)
            {
                const string a = "Artillery";
                config.Artillery.ShellSpeed = Float(artillery, "ShellSpeed", a, errors, min: 1f, max: 200f);
                config.Artillery.LeadAim = Int(artillery, "LeadAim", a, errors, min: 0, max: 1) != 0;
                config.Artillery.LeadCapTiles = Float(artillery, "LeadCapTiles", a, errors, min: 0f, max: 32f);
                config.Artillery.FriendlyDamage = Float(artillery, "FriendlyDamage", a, errors, min: 0f, max: 1f);
                config.Artillery.IncomingSeconds = Float(artillery, "IncomingSeconds", a, errors, min: 0.05f, max: 10f);
            }

            XmlNode sniper = Require(root, "Sniper", errors);
            if (sniper != null)
            {
                config.Sniper.AimSeconds = Float(sniper, "AimSeconds", "Sniper", errors, min: 0f, max: 30f);
                config.Sniper.StillSpeed = Float(sniper, "StillSpeed", "Sniper", errors, min: 0f, max: 10f);
            }

            XmlNode effects = Require(root, "Effects", errors);
            if (effects != null)
            {
                config.Effects.MaxFires = Int(effects, "MaxFires", "Effects", errors, min: 0, max: 8192);
                // Nothing drew the smouldering wreck it timed, so a config that still sets it fails loudly.
                if (effects.SelectSingleNode("SmoulderSeconds") != null) errors.Add("Effects: <SmoulderSeconds> was removed (nothing read it): delete it.");
            }

            XmlNode pulses = Require(root, "MinimapCombat", errors);
            if (pulses != null)
            {
                config.MinimapCombat.CellTiles = Int(pulses, "CellTiles", "MinimapCombat", errors, min: 4, max: 128);
                config.MinimapCombat.PulseSeconds = Float(pulses, "PulseSeconds", "MinimapCombat", errors, min: 0.2f, max: 10f);
                config.MinimapCombat.QuietSeconds = Float(pulses, "QuietSeconds", "MinimapCombat", errors, min: 0f, max: 60f);
                config.MinimapCombat.Max = Int(pulses, "Max", "MinimapCombat", errors, min: 1, max: 256);
            }

            XmlNode placement = Require(root, "PlacementMinimap", errors);
            if (placement != null)
                config.PlacementMinimap.MarkerPixels = Int(placement, "MarkerPixels", "PlacementMinimap", errors, min: 4, max: 64);

            XmlNode formation = Require(root, "Formation", errors);
            if (formation != null)
            {
                config.Formation.Spacing = Float(formation, "Spacing", "Formation", errors, min: 0.5f, max: 4f);
                config.Formation.LooseTiles = Float(formation, "LooseTiles", "Formation", errors, min: 0f, max: 32f);
                config.Formation.SlotTiles = Float(formation, "SlotTiles", "Formation", errors, min: 1f, max: 64f);
                config.Formation.LostTiles = Float(formation, "LostTiles", "Formation", errors, min: 1f, max: 256f);
            }

            XmlNode autoWork = Require(root, "AutoWork", errors);
            if (autoWork != null)
            {
                config.AutoWork.Radius = Float(autoWork, "Radius", "AutoWork", errors, min: 1f, max: 10000f);
                config.AutoWork.RepairBelow = Float(autoWork, "RepairBelow", "AutoWork", errors, min: 0.05f, max: 1f);
                config.AutoWork.SliceTicks = Int(autoWork, "SliceTicks", "AutoWork", errors, min: 1, max: 200);
            }

            XmlNode pings = Require(root, "Pings", errors);
            if (pings != null)
            {
                config.Pings.CooldownSeconds = Float(pings, "CooldownSeconds", "Pings", errors, min: 0f, max: 60f);
                config.Pings.ShowSeconds = Float(pings, "ShowSeconds", "Pings", errors, min: 0.5f, max: 60f);
            }

            XmlNode defend = Require(root, "Defend", errors);
            if (defend != null)
            {
                config.Defend.RespondTiles = Float(defend, "RespondTiles", "Defend", errors, min: 0f, max: 64f);
                config.Defend.StepTiles = Float(defend, "StepTiles", "Defend", errors, min: 1f, max: 64f);
                config.Defend.AlarmCellTiles = Float(defend, "AlarmCellTiles", "Defend", errors, min: 1f, max: 128f);
                config.Defend.IntervalTicks = Int(defend, "IntervalTicks", "Defend", errors, min: 1, max: 200);
            }

            XmlNode diplomacy = Require(root, "Diplomacy", errors);
            if (diplomacy != null)
                config.Diplomacy.ChangeCooldownSeconds = Float(diplomacy, "ChangeCooldownSeconds", "Diplomacy", errors, min: 0, max: 60);

            XmlNode lobby = Require(root, "Lobby", errors);
            if (lobby != null)
            {
                config.Lobby.MapSizes = IntList(lobby, "MapSizes", "Lobby", errors, 128, 4096);
                config.Lobby.StartingResources = FloatList(lobby, "StartingResources", "Lobby", errors, 0f, 1e7f);
                int[] options = IntList(lobby, "StartOptions", "Lobby", errors, 1, 8);
                if (options.Length == 3) { config.Lobby.StartOptionsMin = options[0]; config.Lobby.StartOptionsDefault = options[1]; config.Lobby.StartOptionsMax = options[2]; }
                else errors.Add("Lobby: <StartOptions> needs three values: min, default, max.");
                config.Lobby.StartPickSeconds = IntList(lobby, "StartPickSeconds", "Lobby", errors, 0, 3600);
                config.Lobby.StartPickDefault = Int(lobby, "StartPickDefault", "Lobby", errors, min: 0, max: 3600);
                if (System.Array.IndexOf(config.Lobby.StartPickSeconds, config.Lobby.StartPickDefault) < 0)
                    errors.Add("Lobby: <StartPickDefault> must be one of <StartPickSeconds>.");
                config.Lobby.SpareStartSites = Int(lobby, "SpareStartSites", "Lobby", errors, min: 0, max: 16);
                config.Lobby.Visibility = Named(lobby, "Visibility", "Lobby", errors, LobbyVisibility.Friends);
            }

            XmlNode ai = Require(root, "Ai", errors);
            if (ai != null) ParseAi(ai, config.Ai, errors);

            XmlNode menuBattle = Require(root, "MenuBattle", errors);
            if (menuBattle != null)
            {
                config.MenuBattle.UnitsPerArmy = Int(menuBattle, "UnitsPerArmy", "MenuBattle", errors, min: 0, max: 10000);
                config.MenuBattle.MapSize = Int(menuBattle, "MapSize", "MenuBattle", errors, min: 128, max: 1024);
                config.MenuBattle.Seed = (uint)Int(menuBattle, "Seed", "MenuBattle", errors, min: 1, max: int.MaxValue);
            }

            XmlNode gifting = Require(root, "Gifting", errors);
            if (gifting != null)
                config.Gifting.CooldownSeconds = Float(gifting, "CooldownSeconds", "Gifting", errors, min: 0, max: 300);

            XmlNode alerts = Require(root, "Alerts", errors);
            if (alerts != null)
            {
                config.Alerts.ThrottleSeconds = Float(alerts, "ThrottleSeconds", "Alerts", errors, min: 0, max: 300);
                config.Alerts.AreaTiles = Int(alerts, "AreaTiles", "Alerts", errors, min: 1, max: 1024);
                config.Alerts.ShowSeconds = Float(alerts, "ShowSeconds", "Alerts", errors, min: 1, max: 300);
            }

            XmlNode siege = Require(root, "Siege", errors);
            if (siege != null)
            {
                const string s = "Siege";
                config.Siege.BuildPower = Float(siege, "BuildPower", s, errors, min: 0.1f, max: 1000);
                config.Siege.DemolishRefund = Float(siege, "DemolishRefund", s, errors, min: 0, max: 1);
                config.Siege.RepairCostPerHealth = Float(siege, "RepairCostPerHealth", s, errors, min: 0, max: 100);
                config.Siege.WorkReach = Float(siege, "WorkReach", s, errors, min: 0.1f, max: 8);
                config.Siege.DigTime = Float(siege, "DigTime", s, errors, min: 0.05f, max: 60);
                config.Siege.GemPayout = Float(siege, "GemPayout", s, errors, min: 0, max: 100000);
                config.Siege.RichGemPayout = Float(siege, "RichGemPayout", s, errors, min: 0, max: 100000);
                config.Siege.WallCost = Float(siege, "WallCost", s, errors, min: 0, max: 10000);
                config.Siege.WallHealth = Int(siege, "WallHealth", s, errors, min: 1, max: 100000);
                config.Siege.MaxWallLine = Int(siege, "MaxWallLine", s, errors, min: 1, max: 256);
                config.Siege.BlastRadius = Float(siege, "BlastRadius", s, errors, min: 0.5f, max: 16);
                foreach (string retired in new[] { "BombTriggerRadius", "BombFriendlyDamage" })
                    if (siege.SelectSingleNode(retired) != null) errors.Add($"Siege: <{retired}> was renamed in v0.20: use <{retired.Replace("Bomb", "Mine")}>.");
                config.Siege.MineTriggerRadius = Float(siege, "MineTriggerRadius", s, errors, min: 0.5f, max: 8);
                config.Siege.MineFriendlyDamage = Float(siege, "MineFriendlyDamage", s, errors, min: 0f, max: 1f);
                config.Siege.BlastDamage = Float(siege, "BlastDamage", s, errors, min: 0, max: 100000);
                config.Siege.RadarClearSeconds = Float(siege, "RadarClearSeconds", s, errors, min: 0, max: 600);
                config.Siege.RadarAlertCooldownSeconds = Float(siege, "RadarAlertCooldownSeconds", s, errors, min: 0, max: 600);
                config.Siege.JamRadius = Float(siege, "JamRadius", s, errors, min: 0.5f, max: 64);
                config.Siege.JamSight = Float(siege, "JamSight", s, errors, min: 0.5f, max: 32);
                if (config.Siege.JamSight >= config.Siege.JamRadius)
                    errors.Add($"Siege: <JamSight> {config.Siege.JamSight} must be less than <JamRadius> {config.Siege.JamRadius}.");
            }

            XmlNode audio = Require(root, "Audio", errors);
            if (audio != null)
            {
                config.Audio.BattleDeathsPerSecond = Int(audio, "BattleDeathsPerSecond", "Audio", errors, min: 1, max: 1000);
                config.Audio.BattleHoldSeconds = Float(audio, "BattleHoldSeconds", "Audio", errors, min: 1, max: 600);
            }

            XmlNode replays = Require(root, "Replays", errors);
            if (replays != null)
            {
                config.Replays.Enabled = Int(replays, "Enabled", "Replays", errors, min: 0, max: 1) == 1;
                config.Replays.MaxMegabytes = Int(replays, "MaxMegabytes", "Replays", errors, min: 1, max: 8192);
                config.Replays.KeepCount = Int(replays, "KeepCount", "Replays", errors, min: 1, max: 10000);
                config.Replays.FogSeconds = Float(replays, "FogSeconds", "Replays", errors, min: 0.2f, max: 60f);
                config.Replays.MarkerLeadSeconds = Float(replays, "MarkerLeadSeconds", "Replays", errors, min: 0f, max: 60f);
            }

            var explicitEntries = new HashSet<(UnitType, TargetClass)>();
            var explicitBuildingEntries = new HashSet<(BuildingType, TargetClass)>();
            XmlNode damage = Require(root, "DamageTable", errors);
            if (damage != null)
            {
                foreach (XmlNode node in damage.SelectNodes("Entry"))
                {
                    string attackerName = node.Attributes?["attacker"]?.Value;
                    string targetName = node.Attributes?["target"]?.Value;
                    // The attacker is a unit type or (v0.13) a building type; the names don't overlap.
                    bool unitAttacker = Enum.TryParse(attackerName, false, out UnitType attacker) && attacker != UnitType.None
                                        && Enum.IsDefined(typeof(UnitType), attacker);
                    BuildingType building = BuildingType.None;
                    bool buildingAttacker = !unitAttacker && Enum.TryParse(attackerName, false, out building) && building != BuildingType.None
                                            && Enum.IsDefined(typeof(BuildingType), building);
                    // "Unit" is shorthand for both unit armour classes.
                    bool bothUnits = targetName == "Unit";
                    TargetClass target = TargetClass.LightUnit;
                    bool targetOk = bothUnits || (Enum.TryParse(targetName, false, out target) && Enum.IsDefined(typeof(TargetClass), target));
                    if (!unitAttacker && !buildingAttacker) { errors.Add($"DamageTable: unknown attacker type \"{attackerName}\"."); continue; }
                    if (!targetOk) { errors.Add($"DamageTable: unknown target class \"{targetName}\"."); continue; }
                    string text = node.InnerText?.Trim();
                    if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float m) || float.IsNaN(m) || m < 0 || m > 100)
                    {
                        errors.Add($"DamageTable: multiplier \"{text}\" for {attackerName} vs {targetName} must be a number in [0, 100].");
                        continue;
                    }
                    if (buildingAttacker)
                    {
                        AddEntry(config.Damage.BuildingEntries, explicitBuildingEntries, building, bothUnits, target, m);
                        continue;
                    }
                    AddEntry(config.Damage.Entries, explicitEntries, attacker, bothUnits, target, m);
                }
            }

            XmlNode buildings = Require(root, "Buildings", errors);
            if (buildings != null)
            {
                foreach (XmlNode node in buildings.SelectNodes("Building"))
                {
                    string typeName = node.Attributes?["type"]?.Value;
                    if (!Enum.TryParse(typeName, false, out BuildingType type) || type == BuildingType.None)
                    {
                        errors.Add(Renamed(typeName, out string now) ? $"Buildings: \"{typeName}\" was renamed in v0.20: use \"{now}\"." : $"Buildings: unknown building type \"{typeName}\".");
                        continue;
                    }
                    string ctx = $"Building {type}";
                    var building = new BuildingConfig
                    {
                        Health = Int(node, "Health", ctx, errors, min: 1),
                        Width = Int(node, "Width", ctx, errors, min: 1, max: 16),
                        Height = Int(node, "Height", ctx, errors, min: 1, max: 16),
                        UpfrontCost = Float(node, "UpfrontCost", ctx, errors, min: 0),
                        RunningCost = Float(node, "RunningCost", ctx, errors, min: 0),
                        Sight = Float(node, "Sight", ctx, errors, min: 0, max: 32),
                        BuildSeconds = OptionalFloat(node, "BuildSeconds", ctx, errors, 0, 3600),
                    };
                    Weapon(node, ctx, errors, building);
                    config.Buildings[type] = building;
                }
            }

            // A building that attacks needs its own damage-table row; a building that doesn't may not have one.
            foreach (var pair in config.Buildings)
            {
                bool row = config.Damage.HasRow(pair.Key);
                if (pair.Value.IsAttacker && !row) errors.Add($"DamageTable: building attacker {pair.Key} has no <Entry attacker=\"{pair.Key}\">.");
                if (!pair.Value.IsAttacker && row) errors.Add($"DamageTable: {pair.Key} has entries but does not attack (no <Damage> above 0).");
            }

            foreach (UnitType type in Enum.GetValues(typeof(UnitType)))
            {
                if (type != UnitType.None && !config.Units.ContainsKey(type))
                    errors.Add($"Units: missing <Unit type=\"{type}\">.");
            }
            foreach (BuildingType type in Enum.GetValues(typeof(BuildingType)))
            {
                if (type != BuildingType.None && !config.Buildings.ContainsKey(type))
                    errors.Add($"Buildings: missing <Building type=\"{type}\">.");
            }

            return config;
        }

        /// <summary>Fewest callsigns &lt;Ai&gt; must list: one per AI seat a full lobby could hold.</summary>
        public const int MinCallsigns = 8;

        /// <summary>The &lt;Ai&gt; block (v0.14): callsigns, Easy/Normal/Hard, the four styles, diplomacy and conceding.</summary>
        private static void ParseAi(XmlNode ai, AiConfig config, List<string> errors)
        {
            string text = ai.SelectSingleNode("Callsigns")?.InnerText;
            if (string.IsNullOrWhiteSpace(text)) errors.Add("Ai: <Callsigns> is missing or empty.");
            else
            {
                var names = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string part in text.Split(','))
                {
                    string name = part.Trim();
                    if (!CommandValidator.TrySanitizeNickname(name, out string clean) || clean != name || name.Length == 0)
                        errors.Add($"Ai: callsign \"{name}\" must be a valid nickname (1 to {CommandValidator.MaxNicknameLength} plain characters).");
                    else if (!seen.Add(name)) errors.Add($"Ai: callsign \"{name}\" is listed twice.");
                    else names.Add(name);
                }
                if (names.Count < MinCallsigns) errors.Add($"Ai: <Callsigns> needs at least {MinCallsigns} different callsigns (got {names.Count}).");
                config.Callsigns = names.ToArray();
            }

            foreach (XmlNode node in ai.SelectNodes("Difficulty"))
            {
                string name = node.Attributes?["name"]?.Value;
                if (!Enum.TryParse(name, false, out AiDifficulty difficulty) || !Enum.IsDefined(typeof(AiDifficulty), difficulty) || difficulty == AiDifficulty.Scripted)
                {
                    errors.Add($"Ai: unknown difficulty \"{name}\" (Easy, Normal or Hard).");
                    continue;
                }
                if (config.Dials.ContainsKey(difficulty)) { errors.Add($"Ai: difficulty {difficulty} is listed twice."); continue; }
                string c = $"Ai difficulty {difficulty}";
                foreach (string moved in MovedToPolicy)
                    if (node.SelectSingleNode(moved) != null || node.SelectSingleNode("Hands/" + moved) != null)
                        errors.Add($"{c}: <{moved}> moved to <Policy> (the AI overhaul: a difficulty only lists its handicaps).");
                // v0.21.3 §3: a difficulty is only <Speed> and <Mistakes>.
                if (node.SelectSingleNode("Hands") != null)
                    errors.Add($"{c}: <Hands> is gone: a difficulty is only <Speed> and <Mistakes> (v0.21.3).");
                foreach (string gone in new[] { "Mind", "ThinkSeconds", "ActionsPerMinute", "ReactionSeconds", "Insight", "Ambition", "Foresight", "Attention", "Peace", "GiftsSurplus" })
                    if (node.SelectSingleNode(gone) != null)
                        errors.Add($"{c}: <{gone}> is gone: a difficulty is only <Speed> and <Mistakes> (v0.21.3).");
                config.Dials[difficulty] = new AiDialsConfig
                {
                    Speed = Float(node, "Speed", c, errors, min: float.MinValue, max: float.MaxValue),
                    Mistakes = Float(node, "Mistakes", c, errors, min: float.MinValue, max: float.MaxValue),
                };
            }
            foreach (AiDifficulty d in new[] { AiDifficulty.Easy, AiDifficulty.Normal, AiDifficulty.Hard })
                if (!config.Dials.ContainsKey(d)) errors.Add($"Ai: missing <Difficulty name=\"{d}\">.");

            foreach (XmlNode node in ai.SelectNodes("Style"))
            {
                string name = node.Attributes?["name"]?.Value;
                if (!Enum.TryParse(name, false, out AiStyle style) || !Enum.IsDefined(typeof(AiStyle), style) || style == AiStyle.Random)
                {
                    errors.Add($"Ai: unknown style \"{name}\" (Rusher, Turtle, Expander or Balanced).");
                    continue;
                }
                if (config.Styles.ContainsKey(style)) { errors.Add($"Ai: style {style} is listed twice."); continue; }
                string c = $"Ai style {style}";
                if (node.SelectSingleNode("BuildOrder") != null) errors.Add($"{c}: <BuildOrder> is gone (v0.21 part 2): the commander plans its building from its objectives, its first producer from <FirstProducer>.");
                Removed(node, c, errors, "ForwardProducers", "Raids");
                Unread(node, c, errors, "Expansions", "ExpandTiming", "HomeTurrets", "DefenceStart", "Jammers", "Mines", "Radar", "PostShare", "MaxWallLayers");
                BuildingType first = Named(node, "FirstProducer", c, errors, BuildingType.Barracks);
                if (!SpawnerRules.IsProducer(first) || first == BuildingType.Base) errors.Add($"{c}: <FirstProducer> {first} is not a producer (Barracks, HeavyFactory or SiegeWorkshop).");
                AiStyleConfig styleConfig = new AiStyleConfig
                {
                    FirstProducer = first,
                    ArmyMix = ArmyMix(node, c, errors, first),
                    Producers = Producers(node, c, errors),
                    Miners = Int(node, "Miners", c, errors, min: 0, max: 100),
                    MinersPerExpansion = Int(node, "MinersPerExpansion", c, errors, min: 0, max: 100),
                    FirstAttackSeconds = Float(node, "FirstAttackSeconds", c, errors, min: 0, max: 7200),
                    AttackArmySize = Int(node, "AttackArmySize", c, errors, min: 1, max: 10000),
                    AttackRatioScale = Float(node, "AttackRatioScale", c, errors, min: 0.1f, max: 10),
                    AttackIntervalSeconds = Float(node, "AttackIntervalSeconds", c, errors, min: 5, max: 3600),
                    Turrets = Int(node, "Turrets", c, errors, min: 0, max: 64),
                    Walls = Flag(node, "Walls", c, errors),
                    HoldsChokes = Flag(node, "HoldsChokes", c, errors),
                    IdlePatienceSeconds = Float(node, "IdlePatienceSeconds", c, errors, min: 1, max: 7200),
                    IdleFloor = Float(node, "IdleFloor", c, errors, min: 0.1f, max: 1), // review M4: at 0 a long-idle push wants no army at all
                    WallLanes = Int(node, "WallLanes", c, errors, min: 0, max: 16),
                };
                StyleLeans(node, styleConfig, c, errors);
                config.Styles[style] = styleConfig;
            }
            foreach (AiStyle s in new[] { AiStyle.Rusher, AiStyle.Turtle, AiStyle.Expander, AiStyle.Balanced })
                if (!config.Styles.ContainsKey(s)) errors.Add($"Ai: missing <Style name=\"{s}\">.");

            XmlNode diplomacy = Require(ai, "Diplomacy", errors);
            if (diplomacy != null)
            {
                const string c = "Ai diplomacy";
                config.Diplomacy.PeaceSeconds = Float(diplomacy, "PeaceSeconds", c, errors, min: 0, max: 3600);
                config.Diplomacy.GrudgeSeconds = Float(diplomacy, "GrudgeSeconds", c, errors, min: 0, max: 3600);
                config.Diplomacy.WinningRatio = Float(diplomacy, "WinningRatio", c, errors, min: 1, max: 100);
                config.Diplomacy.LosingRatio = Float(diplomacy, "LosingRatio", c, errors, min: 0, max: 1);
                config.Diplomacy.GiftSurplus = Float(diplomacy, "GiftSurplus", c, errors, min: 0, max: 1e7f);
                config.Diplomacy.GiftSurplusSeconds = Float(diplomacy, "GiftSurplusSeconds", c, errors, min: 0, max: 3600);
                config.Diplomacy.GiftShare = Float(diplomacy, "GiftShare", c, errors, min: 0, max: 1);
                config.Diplomacy.GiftPeaceFactor = Float(diplomacy, "GiftPeaceFactor", c, errors, min: 0, max: 1);
            }

            XmlNode concede = Require(ai, "Concede", errors);
            if (concede != null)
            {
                const string c = "Ai concede";
                config.Concede.MinMinutes = Float(concede, "MinMinutes", c, errors, min: 0, max: 600);
                config.Concede.Seconds = Float(concede, "Seconds", c, errors, min: 0, max: 3600);
                config.Concede.Ratio = Float(concede, "Ratio", c, errors, min: 0, max: 1);
                config.Concede.SeenWindowSeconds = Float(concede, "SeenWindowSeconds", c, errors, min: 1, max: 3600);
                config.Concede.IncomeSeconds = Float(concede, "IncomeSeconds", c, errors, min: 0, max: 3600);
            }

            XmlNode brain = Require(ai, "Brain", errors);
            if (brain != null)
            {
                const string c = "Ai brain";
                config.Brain.BudgetBurstSeconds = Float(brain, "BudgetBurstSeconds", c, errors, min: 0, max: 60);
                config.Brain.ProposalWaitSeconds = Float(brain, "ProposalWaitSeconds", c, errors, min: 0, max: 600);
                config.Brain.ThreatRadius = Float(brain, "ThreatRadius", c, errors, min: 1, max: 256);
                config.Brain.ArmyMemorySeconds = Float(brain, "ArmyMemorySeconds", c, errors, min: 1, max: 3600);
                config.Brain.EventMemorySeconds = Float(brain, "EventMemorySeconds", c, errors, min: 1, max: 3600);
                config.Brain.Speed = ParseSpeed(Require(brain, "Speed", errors), errors);
                if (config.Brain.Speed.ThinkSeconds != null && config.Brain.Speed.ThinkSeconds.Min < 0.05f)
                    errors.Add("Ai Brain Speed ThinkSeconds: <Min> below one sim tick (0.05).");
            }
            else config.Brain.Speed = ParseSpeed(null, errors); // the fallback curves, so resolving the difficulties below can't throw (the missing block is already an error)

            XmlNode reach = Require(ai, "Reach", errors);
            if (reach != null)
            {
                const string c = "Ai reach";
                config.Reach.TilesPerThink = Int(reach, "TilesPerThink", c, errors, min: 1024, max: 16777216);
                Unread(reach, c, errors, "BreachCostScale");
                config.Reach.BreachSeconds = Float(reach, "BreachSeconds", c, errors, min: 5, max: 3600);
                config.Reach.BreachStage = Float(reach, "BreachStage", c, errors, min: 0, max: 64);
            }

            XmlNode warpath = Require(ai, "Warpath", errors);
            if (warpath != null)
            {
                const string c = "Ai warpath";
                AiWarpathConfig w = config.Warpath;
                w.AxisHalfLifeSeconds = Float(warpath, "AxisHalfLifeSeconds", c, errors, min: 1, max: 3600);
                Removed(warpath, c, errors, "MaxPosts", "PostSize", "MaxRaids", "BankedExpansions", "FortifyMines", "OverflowSeconds");
                Unread(warpath, c, errors, "WallAhead");
                w.PostRadius = Float(warpath, "PostRadius", c, errors, min: 1, max: 256);
                w.PostSeconds = Float(warpath, "PostSeconds", c, errors, min: 1, max: 3600);
                w.MaxForwardBases = Int(warpath, "MaxForwardBases", c, errors, min: 0, max: 16);
                w.SafetyWeight = Float(warpath, "SafetyWeight", c, errors, min: 0, max: 100);
                w.WallCheckSeconds = Float(warpath, "WallCheckSeconds", c, errors, min: 1, max: 3600);
                w.WallGraceSeconds = Float(warpath, "WallGraceSeconds", c, errors, min: 0, max: 3600);
                w.WallBuilderWaitSeconds = Float(warpath, "WallBuilderWaitSeconds", c, errors, min: 0, max: 3600);
            }

            XmlNode planner = Require(ai, "Planner", errors);
            if (planner != null)
            {
                const string c = "Ai planner";
                AiPlannerConfig p = config.Planner;
                p.LogSize = Int(planner, "LogSize", c, errors, min: 16, max: 65536);
                p.UnreachableTries = Int(planner, "UnreachableTries", c, errors, min: 1, max: 16);
                if (planner.SelectSingleNode("StrategySeconds") != null || planner.SelectSingleNode("CategoryWeights") != null)
                    errors.Add($"{c}: the strategy is gone (v0.21 part 3: goals replace it; v0.21.3: the commander plans this).");
                Removed(planner, c, errors, "HoldRatio", "RecoverLoss", "TechIncome", "TimelineLength", "ProjectSeconds", "StartWithinSeconds", "BuilderWaitSeconds", "BaseWeights");
                if (planner.SelectSingleNode("RecoverSeconds") != null)
                    errors.Add($"{c}: <RecoverSeconds> moved to <Commander><Ambitions><Survive><RecoverSeconds> (v0.21.3).");
                p.OpenSeconds = Float(planner, "OpenSeconds", c, errors, min: 0, max: 3600);
            }

            XmlNode commander = Require(ai, "Commander", errors);
            if (commander != null)
            {
                const string c = "Ai commander";
                AiCommanderConfig m = config.Commander;
                m.GoalSeconds = Float(commander, "GoalSeconds", c, errors, min: 0.25f, max: 600);
                m.SwitchMargin = Float(commander, "SwitchMargin", c, errors, min: 0, max: 10);
                m.DeadlineSlack = Float(commander, "DeadlineSlack", c, errors, min: 1, max: 20);
                m.CommitSeconds = Float(commander, "CommitSeconds", c, errors, min: 0, max: 3600);
                Removed(commander, c, errors, "MaxGoals", "MaxForces", "BuilderUse", "EscortRadius", "PincerShare");
                Unread(commander, c, errors, "WallThreat", "StyleLean", "TechGain", "CutOffSeconds", "OtherLaneBonus");
                m.GoalHorizonSeconds = Float(commander, "GoalHorizonSeconds", c, errors, min: 10, max: 3600);
                m.ForecastSeconds = Float(commander, "ForecastSeconds", c, errors, min: 0, max: 3600);
                m.MaxBuilders = Int(commander, "MaxBuilders", c, errors, min: 1, max: 200);
                m.ExpansionBuilders = Int(commander, "ExpansionBuilders", c, errors, min: 1, max: 16);
                m.BuilderHorizonSeconds = Float(commander, "BuilderHorizonSeconds", c, errors, min: 10, max: 3600);
                m.BuilderWorkShare = Float(commander, "BuilderWorkShare", c, errors, min: 0.05f, max: 1);
                m.RepairShare = Float(commander, "RepairShare", c, errors, min: 0, max: 100);
                m.WallReach = Float(commander, "WallReach", c, errors, min: 1, max: 128);
                m.MaxWallSpan = Float(commander, "MaxWallSpan", c, errors, min: 2, max: 128);
                m.PincerSlack = Float(commander, "PincerSlack", c, errors, min: 0, max: 600);
                m.CapabilityFirstUnits = Int(commander, "CapabilityFirstUnits", c, errors, min: 1, max: 100);
                m.ProbeStrength = Float(commander, "ProbeStrength", c, errors, min: 1, max: 100000);
                m.DefendClearSeconds = Float(commander, "DefendClearSeconds", c, errors, min: 0, max: 3600);
                m.PullBackHealth = Float(commander, "PullBackHealth", c, errors, min: 0, max: 1);
                m.KiteMargin = Float(commander, "KiteMargin", c, errors, min: 0, max: 32);
                m.KiteSeconds = Float(commander, "KiteSeconds", c, errors, min: 0.25f, max: 60);
                m.ForecastConfidence = Float(commander, "ForecastConfidence", c, errors, min: 0, max: 1);
                m.FailedRaise = Float(commander, "FailedRaise", c, errors, min: 1, max: 10);
                m.GiveUpAttempts = Int(commander, "GiveUpAttempts", c, errors, min: 1, max: 32);
                m.JoinStrength = Float(commander, "JoinStrength", c, errors, min: 0, max: 100);
                m.JoinSeconds = Float(commander, "JoinSeconds", c, errors, min: 0, max: 600);
                m.ForecastTrust = Float(commander, "ForecastTrust", c, errors, min: 0, max: 1);
                m.MaxObjectives = Int(commander, "MaxObjectives", c, errors, min: 1, max: 32);
                m.AmbitionSeconds = Float(commander, "AmbitionSeconds", c, errors, min: 0.25f, max: 600);
                m.BucketSeconds = Float(commander, "BucketSeconds", c, errors, min: 1, max: 600);
                if (m.BucketSeconds > m.GoalHorizonSeconds) errors.Add($"{c}: <BucketSeconds> {m.BucketSeconds} is longer than <GoalHorizonSeconds> {m.GoalHorizonSeconds}.");
                m.RestSeconds = Float(commander, "RestSeconds", c, errors, min: 0, max: 3600);
                m.CommitMaxSeconds = Float(commander, "CommitMaxSeconds", c, errors, min: 0, max: 7200);
                m.PlaceRefusals = Int(commander, "PlaceRefusals", c, errors, min: 1, max: 32);
                m.ProducerWaitSeconds = Float(commander, "ProducerWaitSeconds", c, errors, min: 0, max: 3600);
                m.OpeningScoutSeconds = Float(commander, "OpeningScoutSeconds", c, errors, min: 0, max: 3600);
                m.ClaimMargin = Float(commander, "ClaimMargin", c, errors, min: 0, max: 128);
                m.ClaimLosses = Int(commander, "ClaimLosses", c, errors, min: 1, max: 64);
                MethodWeights(commander, m, errors);
                AmbitionWeights(commander, m.Ambitions, errors);
                DevelopConfig(commander, m.Develop, errors);
                BacklineConfig(commander, m.Backline, errors);
                // v0.21.3 §4.3: a style may lean only on a method <Methods> lists (which is every method, checked above).
                foreach (KeyValuePair<AiStyle, AiStyleConfig> st in config.Styles)
                    foreach (string name in st.Value.MethodLean.Keys)
                        if (!m.Methods.ContainsKey(name)) errors.Add($"Ai style {st.Key}: <Lean><Methods> names \"{name}\", which <Commander><Methods> doesn't list.");
            }

            XmlNode layout = Require(ai, "Layout", errors);
            if (layout != null)
            {
                const string c = "Ai layout";
                AiLayoutConfig l = config.Layout;
                l.CorridorWidth = Int(layout, "CorridorWidth", c, errors, min: 1, max: 9);
                l.DefenceReach = Float(layout, "DefenceReach", c, errors, min: 1, max: 64);
                l.PlotFailLimit = Int(layout, "PlotFailLimit", c, errors, min: 1, max: 16);
                l.LayoutSeconds = Float(layout, "LayoutSeconds", c, errors, min: 1, max: 3600);
                l.LayoutTilesPerThink = Int(layout, "LayoutTilesPerThink", c, errors, min: 256, max: 1 << 22);
            }

            XmlNode defence = Require(ai, "Defence", errors);
            if (defence != null)
            {
                const string c = "Ai defence";
                AiDefenceConfig d = config.Defence;
                d.AlarmRadius = Float(defence, "AlarmRadius", c, errors, min: 1, max: 128);
                d.AlarmQuietSeconds = Float(defence, "AlarmQuietSeconds", c, errors, min: 1, max: 600);
                d.ResponseAdvantage = Float(defence, "ResponseAdvantage", c, errors, min: 0.1f, max: 100);
                d.MainResponseShare = Float(defence, "MainResponseShare", c, errors, min: 0, max: 10);
            }

            XmlNode play = Require(ai, "Play", errors);
            if (play != null)
            {
                const string c = "Ai play";
                AiPlayConfig p = config.Play;
                Removed(play, c, errors, "DefenceWeight");
                Unread(play, c, errors, "CappedExpandResources", "LightTurretShare", "DefenceAfterSeconds", "RecallShare", "EarlyTurretSeconds");
                p.OptionRadius = Float(play, "OptionRadius", c, errors, min: 1, max: 128);
                p.OptionGemWeight = Float(play, "OptionGemWeight", c, errors, min: 0, max: 1000);
                p.OptionOpenWeight = Float(play, "OptionOpenWeight", c, errors, min: 0, max: 1000);
                p.OptionExpansionWeight = Float(play, "OptionExpansionWeight", c, errors, min: 0, max: 100000);
                p.OptionExpansionReach = Float(play, "OptionExpansionReach", c, errors, min: 1, max: 4096);
                p.OptionTeammateWeight = Float(play, "OptionTeammateWeight", c, errors, min: 0, max: 1000);
                p.ExpansionDistanceScale = Float(play, "ExpansionDistanceScale", c, errors, min: 1, max: 10000);
                p.BaseRadius = Float(play, "BaseRadius", c, errors, min: 4, max: 128);
                p.BuildingGap = Int(play, "BuildingGap", c, errors, min: 0, max: 4);
                p.PlacementTriesPerThink = Int(play, "PlacementTriesPerThink", c, errors, min: 1, max: 100000);
                p.PendingSeconds = Float(play, "PendingSeconds", c, errors, min: 0, max: 60);
                p.BlockedSeconds = Float(play, "BlockedSeconds", c, errors, min: 0, max: 3600);
                p.SearchRetrySeconds = Float(play, "SearchRetrySeconds", c, errors, min: 0, max: 3600);
                p.ReplanSeconds = Float(play, "ReplanSeconds", c, errors, min: 1, max: 3600);
                p.DefenceSpread = Float(play, "DefenceSpread", c, errors, min: 1, max: 64);
                p.BuildersPerBlueprint = Int(play, "BuildersPerBlueprint", c, errors, min: 1, max: 32);
                p.AssignSeconds = Float(play, "AssignSeconds", c, errors, min: 0, max: 600);
                p.RepairBelow = Float(play, "RepairBelow", c, errors, min: 0, max: 1);
                p.QueueAhead = Int(play, "QueueAhead", c, errors, min: 1, max: SpawnerRules.MaxQueue);
                p.QueueBatch = Int(play, "QueueBatch", c, errors, min: 1, max: SpawnerRules.MaxQueue);
                if (!SpawnerRules.IsQueueStep(p.QueueBatch)) errors.Add($"{c}: <QueueBatch> {p.QueueBatch} must be a queue button's step ({string.Join(", ", SpawnerRules.QueueSteps)}).");
                p.UpkeepIncomeShare = Float(play, "UpkeepIncomeShare", c, errors, min: 0, max: 1);
                p.UpkeepFloorSeconds = Float(play, "UpkeepFloorSeconds", c, errors, min: 0, max: 600);
                p.UpkeepBankSeconds = Float(play, "UpkeepBankSeconds", c, errors, min: 0, max: 3600);
                p.UpkeepHeadroom = Float(play, "UpkeepHeadroom", c, errors, min: 0, max: 10000);
                p.GatherDistance = Float(play, "GatherDistance", c, errors, min: 0, max: 256);
                p.ArmyRadius = Float(play, "ArmyRadius", c, errors, min: 1, max: 256);
                p.OrderSeconds = Float(play, "OrderSeconds", c, errors, min: 0, max: 600);
                p.ReinforceSize = Int(play, "ReinforceSize", c, errors, min: 1, max: 10000);
                p.DefendRadius = Float(play, "DefendRadius", c, errors, min: 1, max: 4096);
                p.CounterShift = Float(play, "CounterShift", c, errors, min: 0, max: 1);
                p.BuildingCounterWeight = Float(play, "BuildingCounterWeight", c, errors, min: 0, max: 100);
                if (play.SelectSingleNode("BacklineDistance") != null)
                    errors.Add($"{c}: <BacklineDistance> was removed in v0.21.4: it is <Commander><Backline><TrailTiles>.");
                p.SpotterLead = Float(play, "SpotterLead", c, errors, min: 0, max: 64);
                p.BomberClump = Int(play, "BomberClump", c, errors, min: 1, max: 1000);
                p.BomberChecks = Int(play, "BomberChecks", c, errors, min: 1, max: 10000);
                p.ScoutAfterSeconds = Float(play, "ScoutAfterSeconds", c, errors, min: 0, max: 3600);
                p.DefenceDistance = Float(play, "DefenceDistance", c, errors, min: 0, max: 128);
                p.MaxDefendedSpots = Int(play, "MaxDefendedSpots", c, errors, min: 0, max: 16);
                p.WallGap = Int(play, "WallGap", c, errors, min: 0, max: 16);
                p.RetreatSeconds = Float(play, "RetreatSeconds", c, errors, min: 1, max: 600);
                p.TurretStrength = Float(play, "TurretStrength", c, errors, min: 0, max: 100);
                p.StageDistance = Float(play, "StageDistance", c, errors, min: 0, max: 200);
                p.StageShare = Float(play, "StageShare", c, errors, min: 0, max: 1);
                p.StageSeconds = Float(play, "StageSeconds", c, errors, min: 0, max: 600);
                p.MaxedAttackResources = Float(play, "MaxedAttackResources", c, errors, min: 0, max: 1e7f);
                p.StuckBlueprintSeconds = Float(play, "StuckBlueprintSeconds", c, errors, min: 5, max: 3600);
                p.MarchSeconds = Float(play, "MarchSeconds", c, errors, min: 0, max: 3600);
                p.ScoutsFullMapSize = Int(play, "ScoutsFullMapSize", c, errors, min: 1, max: 100000);
                p.ScoutStopSeconds = Float(play, "ScoutStopSeconds", c, errors, min: 5, max: 3600);
                p.MarchSlack = Float(play, "MarchSlack", c, errors, min: 1, max: 10);
                p.RegroupShare = Float(play, "RegroupShare", c, errors, min: 0, max: 1);
                p.SaturatedSeconds = Float(play, "SaturatedSeconds", c, errors, min: 1, max: 3600);
                p.StuckPatch = Int(play, "StuckPatch", c, errors, min: 0, max: 32);
                p.StageMinShare = Float(play, "StageMinShare", c, errors, min: 0, max: 1);
                p.StragglerRadius = Float(play, "StragglerRadius", c, errors, min: 1, max: 100);
                p.RetreatLossShare = Float(play, "RetreatLossShare", c, errors, min: 0, max: 10);
            }

            XmlNode policy = Require(ai, "Policy", errors);
            if (policy != null) Policy(policy, config.Policy, errors);

            XmlNode counters = Require(ai, "Counters", errors);
            if (counters != null) Counters(counters, config, errors);

            AiPolicy.ResolveAll(config);
        }

        /// <summary>The v0.14 difficulty knobs that moved to &lt;Policy&gt; (refused in a &lt;Difficulty&gt;, so a stale config fails loudly).</summary>
        private static readonly string[] MovedToPolicy =
        {
            "Builders", "BuildersPerExpansion", "MaxExpansions", "ExpandAfterSeconds", "KeepsUpkeepPaid", "UpkeepReserveSeconds",
            "Counters", "Retreats", "RetreatRatio", "FocusFire", "KeepsBacklineBack", "DigsPastWalls", "Scouting", "RescoutSeconds",
            "SpecialUse", "DefendsChokepoints", "EarlyTurrets", "IncomePerProducer", "Scouts", "SaturatesMiners", "AttackRatio",
        };

        /// <summary>The &lt;Ai&gt;&lt;Policy&gt; block (AI overhaul §2 to §6): the one policy every difficulty plays.</summary>
        private static void Policy(XmlNode node, AiPolicyConfig p, List<string> errors)
        {
            const string c = "Ai policy";
            p.Builders = Int(node, "Builders", c, errors, min: 1, max: 50);
            p.Peace = Named(node, "Peace", c, errors, AiPeace.Always);
            p.GiftsSurplus = Flag(node, "GiftsSurplus", c, errors);
            p.ExtraProducers = Int(node, "ExtraProducers", c, errors, min: 0, max: 64);
            p.IncomePerProducer = Float(node, "IncomePerProducer", c, errors, min: 0, max: 10000);
            p.UpkeepReserveSeconds = Float(node, "UpkeepReserveSeconds", c, errors, min: 0, max: 600);
            p.BuildingUpkeepShare = Float(node, "BuildingUpkeepShare", c, errors, min: 0.05f, max: 1);
            p.BankHigh = Float(node, "BankHigh", c, errors, min: 0, max: 1e7f);
            p.BankSeconds = Float(node, "BankSeconds", c, errors, min: 0, max: 3600);
            p.EarlyTurrets = Int(node, "EarlyTurrets", c, errors, min: 0, max: 20);
            p.DefendsChokepoints = Flag(node, "DefendsChokepoints", c, errors);
            p.Scouts = Int(node, "Scouts", c, errors, min: 1, max: 8);
            p.AttackAdvantage = Float(node, "AttackAdvantage", c, errors, min: 0.1f, max: 100);
            p.RetreatAdvantage = Float(node, "RetreatAdvantage", c, errors, min: 0, max: 10);
            if (node.SelectSingleNode("EstimateNoise") != null) errors.Add($"{c}: <EstimateNoise> moved to <Mistakes><Misjudge><MaxSpread> (v0.21.3).");
            Mistakes(node, p, errors);
            p.SplashTargets = Float(node, "SplashTargets", c, errors, min: 0, max: 20);
            p.ShellHitShare = Float(node, "ShellHitShare", c, errors, min: 0, max: 1);
            p.RangeWeight = Float(node, "RangeWeight", c, errors, min: 0, max: 10);
            p.BomberFightSeconds = Float(node, "BomberFightSeconds", c, errors, min: 1, max: 600);
            p.Retreats = Flag(node, "Retreats", c, errors);
            p.FocusFire = Flag(node, "FocusFire", c, errors);
            p.KeepsBacklineBack = Flag(node, "KeepsBacklineBack", c, errors);
            p.Spotters = Int(node, "Spotters", c, errors, min: 0, max: 16);
            p.DigsPastWalls = Flag(node, "DigsPastWalls", c, errors);
            p.HqValue = Float(node, "HqValue", c, errors, min: 0, max: 1e7f);
            p.MinerIncomeValue = Float(node, "MinerIncomeValue", c, errors, min: 0, max: 1e7f);
            p.AvoidSeconds = Float(node, "AvoidSeconds", c, errors, min: 0, max: 3600);
            p.HomeGuardShare = Float(node, "HomeGuardShare", c, errors, min: 0, max: 1);
            p.HomeGuardSeconds = Float(node, "HomeGuardSeconds", c, errors, min: 0, max: 3600);
            p.RaidSize = Int(node, "RaidSize", c, errors, min: 0, max: 64);
            p.RaidMinSpeed = Float(node, "RaidMinSpeed", c, errors, min: 0, max: 100);
            p.BadTrade = Float(node, "BadTrade", c, errors, min: 0, max: 100);
            p.GoodTrade = Float(node, "GoodTrade", c, errors, min: 0, max: 100);
            if (p.GoodTrade < p.BadTrade) errors.Add($"{c}: <GoodTrade> must be at least <BadTrade>.");
            p.CautionUp = Float(node, "CautionUp", c, errors, min: 1, max: 10);
            p.CautionDown = Float(node, "CautionDown", c, errors, min: 0.1f, max: 1);
            p.MinCaution = Float(node, "MinCaution", c, errors, min: 0.1f, max: 1);
            p.MaxCaution = Float(node, "MaxCaution", c, errors, min: 1, max: 10);
            p.TurretCounterBoost = Float(node, "TurretCounterBoost", c, errors, min: 1, max: 10);
            p.ModelHalfLife = Float(node, "ModelHalfLife", c, errors, min: 1, max: 3600);
            p.RushUnits = Int(node, "RushUnits", c, errors, min: 1, max: 1000);
            p.RushSeconds = Float(node, "RushSeconds", c, errors, min: 0, max: 3600);
            p.FastExpandSeconds = Float(node, "FastExpandSeconds", c, errors, min: 0, max: 3600);
            Removed(node, c, errors, "PunishFactor", "ReactionBias", "TurtleRaidFactor", "RushOverSeconds", "StyleSwitchSeconds", "TurtleBreakoutSeconds");
            Unread(node, c, errors, "BuildersPerExpansion", "MaxExpansions", "ExpandAfterSeconds", "RescoutSeconds", "CounterAttackAdvantage",
                "TargetDistanceScale", "FinishAdvantage", "AvoidFactor", "RaidAdvantage", "RaidSeconds");
            p.SlipSeconds = Float(node, "SlipSeconds", c, errors, min: 0.1f, max: 3600);
            p.EconomyShare = Float(node, "EconomyShare", c, errors, min: 0.05f, max: 0.95f);
            p.Variation = Float(node, "Variation", c, errors, min: 0, max: 0.9f);
            p.GatherAngle = Float(node, "GatherAngle", c, errors, min: 0, max: 90);
        }

        /// <summary>
        /// &lt;Commander&gt;&lt;Methods&gt; (v0.21.3 §4.3): one &lt;Method name="..."&gt;weight&lt;/Method&gt; per method, each name
        /// once, weights in [0, 100]. The names are exactly <see cref="AiCommanderConfig.MethodNames"/>: an unknown name, or a
        /// method missing, is an error.
        /// </summary>
        private static bool IsMethodName(string name)
        {
            foreach (string n in AiCommanderConfig.MethodNames) if (n == name) return true;
            return false;
        }

        private static void MethodWeights(XmlNode commander, AiCommanderConfig m, List<string> errors)
        {
            const string c = "Ai commander methods";
            m.Methods.Clear();
            XmlNode node = Require(commander, "Methods", errors);
            if (node == null) return;
            var listed = new HashSet<string>();   // every name given, a bad weight or not (each is reported once)
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;
                if (child.Name != "Method") { errors.Add($"{c}: unknown element <{child.Name}>."); continue; }
                string name = child.Attributes?["name"]?.Value?.Trim();
                if (string.IsNullOrEmpty(name)) { errors.Add($"{c}: a <Method> needs a name=\"...\"."); continue; }
                if (!listed.Add(name)) { errors.Add($"{c}: <Method name=\"{name}\"> is listed twice."); continue; }
                if (!IsMethodName(name)) { errors.Add($"{c}: <Method name=\"{name}\"> is not a method (known: {string.Join(", ", AiCommanderConfig.MethodNames)})."); continue; }
                string text = child.InnerText?.Trim();
                if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float w) || float.IsNaN(w) || float.IsInfinity(w) || w < 0f || w > 100f)
                {
                    errors.Add($"{c}: <Method name=\"{name}\"> \"{text}\" must be a number in [0, 100].");
                    continue;
                }
                m.Methods[name] = w;
            }
            foreach (string name in AiCommanderConfig.MethodNames)
                if (!listed.Contains(name)) errors.Add($"{c}: <Method name=\"{name}\"> is missing: every method needs a weight.");
        }

        /// <summary>v0.21.4 §5: &lt;Commander&gt;&lt;Develop&gt;, every value required and range-checked.</summary>
        private static void DevelopConfig(XmlNode commander, AiDevelopConfig d, List<string> errors)
        {
            const string c = "Ai commander develop";
            XmlNode n = Require(commander, "Develop", errors);
            if (n == null) return;
            Known(n, c, errors, "Candidates", "DefencesWorth", "ProducersWorth", "IntelWorth", "RestoreWorth", "LevelRef", "MineLevel",
                "DefencePressure", "MaxTurrets", "TurretsPerPlan", "ForwardRatio", "MaxProducers", "MinesPerLane", "MineAhead", "MineSpacing", "JammerReach");
            d.Candidates = Int(n, "Candidates", c, errors, min: 0, max: 16);
            d.DefencesWorth = Float(n, "DefencesWorth", c, errors, min: 0, max: 10);
            d.ProducersWorth = Float(n, "ProducersWorth", c, errors, min: 0, max: 10);
            d.IntelWorth = Float(n, "IntelWorth", c, errors, min: 0, max: 10);
            d.RestoreWorth = Float(n, "RestoreWorth", c, errors, min: 0, max: 10);
            d.LevelRef = Float(n, "LevelRef", c, errors, min: 0.1f, max: 100);
            d.MineLevel = Float(n, "MineLevel", c, errors, min: 0, max: 1);
            d.DefencePressure = Float(n, "DefencePressure", c, errors, min: 0, max: 10);
            d.MaxTurrets = Int(n, "MaxTurrets", c, errors, min: 0, max: 32);
            d.TurretsPerPlan = Int(n, "TurretsPerPlan", c, errors, min: 1, max: 8);
            d.ForwardRatio = Float(n, "ForwardRatio", c, errors, min: 0, max: 2);
            d.MaxProducers = Int(n, "MaxProducers", c, errors, min: 0, max: 16);
            d.MinesPerLane = Int(n, "MinesPerLane", c, errors, min: 0, max: 16);
            d.MineAhead = Float(n, "MineAhead", c, errors, min: 0, max: 64);
            d.MineSpacing = Float(n, "MineSpacing", c, errors, min: 1, max: 16);
            d.JammerReach = Float(n, "JammerReach", c, errors, min: 0, max: 1024);
        }

        /// <summary>v0.21.4 §5: &lt;Commander&gt;&lt;Backline&gt;: Units as <c>Type:share</c> pairs (combat unit types, shares in (0, 1]).</summary>
        private static void BacklineConfig(XmlNode commander, AiBacklineConfig b, List<string> errors)
        {
            const string c = "Ai commander backline";
            XmlNode n = Require(commander, "Backline", errors);
            if (n == null) return;
            Known(n, c, errors, "Units", "TrailTiles", "Seconds", "Slack");
            b.Units = new Dictionary<UnitType, float>();
            foreach ((string name, float share) in Pairs(n, "Units", c, errors))
            {
                if (!Enum.TryParse(name, false, out UnitType unit) || !Enum.IsDefined(typeof(UnitType), unit) || unit == UnitType.None || unit == UnitType.Builder)
                    errors.Add($"{c}: <Units> \"{name}\" is not a combat unit type.");
                else if (!(share > 0f) || share > 1f) errors.Add($"{c}: <Units> share {share} for {name} must be in (0, 1].");
                else if (b.Units.ContainsKey(unit)) errors.Add($"{c}: <Units> lists {name} twice.");
                else b.Units[unit] = share;
            }
            b.TrailTiles = Float(n, "TrailTiles", c, errors, min: 0, max: 64);
            b.Seconds = Float(n, "Seconds", c, errors, min: 0.25f, max: 60);
            b.Slack = Float(n, "Slack", c, errors, min: 0, max: 32);
        }

        /// <summary>
        /// &lt;Commander&gt;&lt;Ambitions&gt; (v0.21.3 §4.1): <c>OpeningSeconds</c> and one block per ambition, every number
        /// required; an unknown element is an error.
        /// </summary>
        private static void AmbitionWeights(XmlNode commander, AiAmbitionsConfig a, List<string> errors)
        {
            const string c = "Ai commander ambitions";
            XmlNode node = Require(commander, "Ambitions", errors);
            if (node == null) return;
            Known(node, c, errors, "OpeningSeconds", "Eliminate", "Survive", "Prosper", "Support");
            a.OpeningSeconds = Float(node, "OpeningSeconds", c, errors, min: 0, max: 3600);

            XmlNode e = Require(node, "Eliminate", errors);
            if (e != null)
            {
                const string ce = c + " Eliminate";
                Known(e, ce, errors, "Base", "DefenceWeight", "AllyPushBonus", "ArmyLeadSeconds", "KnowFreshSeconds", "ArmyWorth", "KnowWorth", "StrikeWorth", "BreachWorth");
                a.Eliminate.Base = Float(e, "Base", ce, errors, min: 0, max: 100);
                a.Eliminate.DefenceWeight = Float(e, "DefenceWeight", ce, errors, min: 0, max: 100);
                a.Eliminate.AllyPushBonus = Float(e, "AllyPushBonus", ce, errors, min: 0, max: 100);
                a.Eliminate.ArmyLeadSeconds = Float(e, "ArmyLeadSeconds", ce, errors, min: 0, max: 3600);
                a.Eliminate.KnowFreshSeconds = Float(e, "KnowFreshSeconds", ce, errors, min: 1, max: 3600);
                a.Eliminate.ArmyWorth = Float(e, "ArmyWorth", ce, errors, min: 0, max: 1);
                a.Eliminate.KnowWorth = Float(e, "KnowWorth", ce, errors, min: 0, max: 1);
                a.Eliminate.StrikeWorth = Float(e, "StrikeWorth", ce, errors, min: 0, max: 1);
                a.Eliminate.BreachWorth = Float(e, "BreachWorth", ce, errors, min: 0, max: 1);
            }
            XmlNode v = Require(node, "Survive", errors);
            if (v != null)
            {
                const string cv = c + " Survive";
                Known(v, cv, errors, "Base", "ThreatWeight", "ForecastWeight", "LossWeight", "ThreatMin", "HoldThreat", "DefendMargin", "DefendValue", "RecoverSeconds");
                a.Survive.Base = Float(v, "Base", cv, errors, min: 0, max: 100);
                a.Survive.ThreatWeight = Float(v, "ThreatWeight", cv, errors, min: 0, max: 100);
                a.Survive.ForecastWeight = Float(v, "ForecastWeight", cv, errors, min: 0, max: 100);
                a.Survive.LossWeight = Float(v, "LossWeight", cv, errors, min: 0, max: 100);
                a.Survive.ThreatMin = Float(v, "ThreatMin", cv, errors, min: 0, max: 1e6f);
                a.Survive.HoldThreat = Float(v, "HoldThreat", cv, errors, min: 0, max: 1);
                a.Survive.DefendMargin = Float(v, "DefendMargin", cv, errors, min: 0.1f, max: 10);
                a.Survive.DefendValue = Float(v, "DefendValue", cv, errors, min: 0, max: 1e6f);
                a.Survive.RecoverSeconds = Float(v, "RecoverSeconds", cv, errors, min: 1, max: 3600);
            }
            XmlNode p = Require(node, "Prosper", errors);
            if (p != null)
            {
                const string cp = c + " Prosper";
                Known(p, cp, errors, "Base", "IncomeWantAt0", "IncomeWantPerMinute", "BankWeight", "BankRef", "ExpandCandidates");
                a.Prosper.Base = Float(p, "Base", cp, errors, min: 0, max: 100);
                a.Prosper.IncomeWantAt0 = Float(p, "IncomeWantAt0", cp, errors, min: 0, max: 1e6f);
                a.Prosper.IncomeWantPerMinute = Float(p, "IncomeWantPerMinute", cp, errors, min: 0, max: 1e6f);
                a.Prosper.BankWeight = Float(p, "BankWeight", cp, errors, min: 0, max: 100);
                a.Prosper.BankRef = Float(p, "BankRef", cp, errors, min: 1, max: 1e7f);
                a.Prosper.ExpandCandidates = Int(p, "ExpandCandidates", cp, errors, min: 0, max: 32);
            }
            XmlNode s = Require(node, "Support", errors);
            if (s != null)
            {
                const string cs = c + " Support";
                Known(s, cs, errors, "AllyAttacked", "AllyPush");
                a.Support.AllyAttacked = Float(s, "AllyAttacked", cs, errors, min: 0, max: 100);
                a.Support.AllyPush = Float(s, "AllyPush", cs, errors, min: 0, max: 100);
            }
        }

        /// <summary>
        /// A style's v0.21.3 leanings (§4.1, §4.3): &lt;Lean&gt;&lt;Ambitions&gt; (a number per ambition by name, missing 1),
        /// &lt;Lean&gt;&lt;Methods&gt; (&lt;Method name="..."&gt;lean&lt;/Method&gt;, missing 1) and &lt;Opening&gt; (a factor per
        /// ambition during the opening, missing 1), all optional; unknown names are errors. Factors are in [0, 10].
        /// </summary>
        private static void StyleLeans(XmlNode style, AiStyleConfig s, string ctx, List<string> errors)
        {
            XmlNode lean = style.SelectSingleNode("Lean");
            if (lean != null)
            {
                foreach (XmlNode child in lean.ChildNodes)
                {
                    if (child.NodeType != XmlNodeType.Element || child.Name == "Ambitions" || child.Name == "Methods" || child.Name == "Develop") continue;
                    if (Array.IndexOf(RemovedLeanCategories, child.Name) >= 0)
                        errors.Add($"{ctx} lean: <{child.Name}> was removed in v0.21.3 (the commander plans this).");
                    else errors.Add($"{ctx} lean: unknown element <{child.Name}>.");
                }
                s.AmbitionLean = PerAmbition(lean.SelectSingleNode("Ambitions"), ctx + " lean ambitions", errors);
                s.DevelopLean = PerName(lean.SelectSingleNode("Develop"), AiStyleConfig.UpgradeNames, ctx + " lean develop", errors);
                s.MethodLean = new Dictionary<string, float>();
                XmlNode methods = lean.SelectSingleNode("Methods");
                if (methods != null)
                    foreach (XmlNode child in methods.ChildNodes)
                    {
                        if (child.NodeType != XmlNodeType.Element) continue;
                        string c = ctx + " lean methods";
                        if (child.Name != "Method") { errors.Add($"{c}: unknown element <{child.Name}>."); continue; }
                        string name = child.Attributes?["name"]?.Value?.Trim();
                        if (string.IsNullOrEmpty(name)) { errors.Add($"{c}: a <Method> needs a name=\"...\"."); continue; }
                        if (s.MethodLean.ContainsKey(name)) { errors.Add($"{c}: <Method name=\"{name}\"> is listed twice."); continue; }
                        string text = child.InnerText?.Trim();
                        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float w) || float.IsNaN(w) || float.IsInfinity(w) || w < 0f || w > 10f)
                        {
                            errors.Add($"{c}: <Method name=\"{name}\"> \"{text}\" must be a number in [0, 10].");
                            continue;
                        }
                        s.MethodLean[name] = w;
                    }
            }
            s.Opening = PerAmbition(style.SelectSingleNode("Opening"), ctx + " opening", errors);
        }

        /// <summary>One optional factor per ambition, each a child named after it (missing 1, in [0, 10]); unknown names are errors.</summary>
        private static float[] PerAmbition(XmlNode node, string ctx, List<string> errors) => PerName(node, AiStyleConfig.AmbitionNames, ctx, errors);

        /// <summary>One optional factor per name, each a child named after it (missing 1, in [0, 10]); unknown names are errors.</summary>
        private static float[] PerName(XmlNode node, string[] names, string ctx, List<string> errors)
        {
            var values = new float[names.Length];
            for (int i = 0; i < values.Length; i++) values[i] = 1f;
            if (node == null) return values;
            Known(node, ctx, errors, names);
            for (int i = 0; i < names.Length; i++)
                if (node.SelectSingleNode(names[i]) != null) values[i] = Float(node, names[i], ctx, errors, min: 0, max: 10);
            return values;
        }

        /// <summary>Adds an error for each child element of <paramref name="node"/> not named in <paramref name="names"/>.</summary>
        private static void Known(XmlNode node, string ctx, List<string> errors, params string[] names)
        {
            foreach (XmlNode child in node.ChildNodes)
                if (child.NodeType == XmlNodeType.Element && Array.IndexOf(names, child.Name) < 0)
                    errors.Add($"{ctx}: unknown element <{child.Name}>.");
        }

        /// <summary>v0.21.3: refuses elements the old decision path read (the goal planner, timeline, strategy, spending, raids and posts), so a stale config fails loudly.</summary>
        private static void Removed(XmlNode node, string ctx, List<string> errors, params string[] names)
        {
            foreach (string name in names)
                if (node.SelectSingleNode(name) != null)
                    errors.Add($"{ctx}: <{name}> was removed in v0.21.3 (the commander plans this).");
        }

        /// <summary>
        /// v0.21.3 final review I1: refuses numbers nothing played by any more (the commander has no method for them yet;
        /// known-issues), so a stale config or champion fails loudly instead of tuning nothing. Delete them: they had no effect.
        /// </summary>
        private static void Unread(XmlNode node, string ctx, List<string> errors, params string[] names)
        {
            foreach (string name in names)
                if (node.SelectSingleNode(name) != null)
                    errors.Add($"{ctx}: <{name}> was removed in v0.21.3 (nothing read it): delete it.");
        }

        /// <summary>&lt;Policy&gt;&lt;Mistakes&gt; (v0.21.3 §3.2): one child per <see cref="AiMistake"/>, each with Rate and optional MaxSpread and Seconds.</summary>
        private static void Mistakes(XmlNode policy, AiPolicyConfig p, List<string> errors)
        {
            const string c = "Ai mistakes";
            XmlNode node = Require(policy, "Mistakes", errors);
            if (node == null) return;
            foreach (XmlNode child in node.ChildNodes)
                if (child.NodeType == XmlNodeType.Element && !Enum.TryParse(child.Name, false, out AiMistake _))
                    errors.Add($"{c}: unknown kind <{child.Name}>.");
            foreach (AiMistake kind in Enum.GetValues(typeof(AiMistake)))
            {
                XmlNode k = node.SelectSingleNode(kind.ToString());
                if (k == null) { errors.Add($"{c}: <{kind}> is missing."); continue; }
                string ctx = $"{c} {kind}";
                p.Mistakes[kind] = new AiMistakeConfig
                {
                    Rate = Float(k, "Rate", ctx, errors, min: 0, max: 100),
                    MaxSpread = OptionalFloat(k, "MaxSpread", ctx, errors, 0, 1),
                    Seconds = OptionalFloat(k, "Seconds", ctx, errors, 0, 600),
                };
            }
        }

        /// <summary>
        /// &lt;Counters&gt;: each &lt;Counter seen="Unit"&gt; or &lt;Counter building="Building"&gt; lists combat units weighted
        /// against that enemy unit or what that building makes (<c>Type:weight</c>, weights in (0, 100]).
        /// </summary>
        private static void Counters(XmlNode counters, AiConfig config, List<string> errors)
        {
            foreach (XmlNode node in counters.SelectNodes("Counter"))
            {
                string seen = node.Attributes?["seen"]?.Value, building = node.Attributes?["building"]?.Value;
                if ((seen == null) == (building == null)) { errors.Add("Ai counters: a <Counter> needs exactly one of seen=\"Unit\" or building=\"Building\"."); continue; }
                string c = seen != null ? $"Ai counter seen={seen}" : $"Ai counter building={building}";
                var weights = new Dictionary<UnitType, float>();
                foreach ((string name, float weight) in Pairs(node, ".", c, errors))
                {
                    if (!Enum.TryParse(name, false, out UnitType unit) || !Enum.IsDefined(typeof(UnitType), unit) || unit == UnitType.None || unit == UnitType.Builder)
                        errors.Add($"{c}: \"{name}\" is not a combat unit type.");
                    else if (!(weight > 0f) || weight > 100f) errors.Add($"{c}: weight {weight} for {name} must be in (0, 100].");
                    else if (weights.ContainsKey(unit)) errors.Add($"{c}: lists {name} twice.");
                    else weights[unit] = weight;
                }
                if (seen != null)
                {
                    if (!Enum.TryParse(seen, false, out UnitType unit) || !Enum.IsDefined(typeof(UnitType), unit) || unit == UnitType.None) errors.Add($"{c}: \"{seen}\" is not a unit type.");
                    else if (config.SeenCounters.ContainsKey(unit)) errors.Add($"{c}: listed twice.");
                    else config.SeenCounters[unit] = weights;
                }
                else
                {
                    if (!Enum.TryParse(building, false, out BuildingType type) || !Enum.IsDefined(typeof(BuildingType), type) || type == BuildingType.None) errors.Add($"{c}: \"{building}\" is not a building type.");
                    else if (config.BuildingCounters.ContainsKey(type)) errors.Add($"{c}: listed twice.");
                    else config.BuildingCounters[type] = weights;
                }
            }
        }

        /// <summary>v0.21 part 2's per-category leanings (the timeline's weights), refused since v0.21.3.</summary>
        private static readonly string[] RemovedLeanCategories = { "Economy", "Production", "Army", "Defence", "Intel", "Expansion" };

        /// <summary>A style's army weights: <c>Type:weight</c> pairs of combat units (not Builders), each weight above 0, at least one of them a unit its <paramref name="first"/> producer makes.</summary>
        private static Dictionary<UnitType, float> ArmyMix(XmlNode node, string ctx, List<string> errors, BuildingType first)
        {
            var mix = new Dictionary<UnitType, float>();
            foreach ((string name, float weight) in Pairs(node, "ArmyMix", ctx, errors))
            {
                if (!Enum.TryParse(name, false, out UnitType unit) || !Enum.IsDefined(typeof(UnitType), unit) || unit == UnitType.None || unit == UnitType.Builder)
                    errors.Add($"{ctx}: <ArmyMix> \"{name}\" is not a combat unit type.");
                else if (!(weight > 0f) || weight > 100f) errors.Add($"{ctx}: <ArmyMix> weight {weight} for {name} must be in (0, 100].");
                else if (mix.ContainsKey(unit)) errors.Add($"{ctx}: <ArmyMix> lists {name} twice.");
                else mix[unit] = weight;
            }
            if (mix.Count == 0) errors.Add($"{ctx}: <ArmyMix> needs at least one unit.");
            else
            {
                // v0.21.3: the opening Army is the first producer's units of the mix; with none it could never be made.
                bool any = false;
                foreach (UnitType unit in mix.Keys) if (SpawnerRules.MayProduce(first, unit)) any = true;
                if (!any) errors.Add($"{ctx}: <ArmyMix> has no unit of its <FirstProducer> {first} (the opening Army is made of them).");
            }
            return mix;
        }

        /// <summary>A style's producers: <c>Building:count</c> pairs of producer buildings (not the HQ), each count a whole number in [0, 8].</summary>
        private static Dictionary<BuildingType, int> Producers(XmlNode node, string ctx, List<string> errors)
        {
            var producers = new Dictionary<BuildingType, int>();
            foreach ((string name, float count) in Pairs(node, "Producers", ctx, errors))
            {
                if (!Enum.TryParse(name, false, out BuildingType building) || !Enum.IsDefined(typeof(BuildingType), building) || building == BuildingType.Base || !SpawnerRules.IsProducer(building))
                    errors.Add($"{ctx}: <Producers> \"{name}\" is not a producer building.");
                else if (count != (int)count || count < 0 || count > 8) errors.Add($"{ctx}: <Producers> count {count} for {name} must be a whole number in [0, 8].");
                else if (producers.ContainsKey(building)) errors.Add($"{ctx}: <Producers> lists {name} twice.");
                else producers[building] = (int)count;
            }
            return producers;
        }

        /// <summary>A required, space-separated list of <c>Name:number</c> pairs.</summary>
        private static List<(string, float)> Pairs(XmlNode node, string name, string ctx, List<string> errors)
        {
            var pairs = new List<(string, float)>();
            string text = node.SelectSingleNode(name)?.InnerText?.Trim();
            if (string.IsNullOrEmpty(text)) { errors.Add($"{ctx}: <{name}> is missing or empty."); return pairs; }
            foreach (string part in text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = part.IndexOf(':');
                if (colon <= 0 || !float.TryParse(part.Substring(colon + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || float.IsNaN(value) || float.IsInfinity(value))
                {
                    errors.Add($"{ctx}: <{name}> entry \"{part}\" must be Name:number.");
                    continue;
                }
                pairs.Add((part.Substring(0, colon), value));
            }
            return pairs;
        }

        /// <summary>A required 0 or 1.</summary>
        private static bool Flag(XmlNode parent, string name, string ctx, List<string> errors) => Int(parent, name, ctx, errors, min: 0, max: 1) == 1;

        /// <summary>A required enum value by name (case-sensitive).</summary>
        private static T Named<T>(XmlNode parent, string name, string ctx, List<string> errors, T fallback) where T : struct, Enum
        {
            string text = parent.SelectSingleNode(name)?.InnerText?.Trim();
            if (text == null) { errors.Add($"{ctx}: missing <{name}>."); return fallback; }
            if (Enum.TryParse(text, false, out T value) && Enum.IsDefined(typeof(T), value) && !int.TryParse(text, out _)) return value;
            errors.Add($"{ctx}: <{name}> \"{text}\" must be one of {string.Join(", ", Enum.GetNames(typeof(T)))}.");
            return fallback;
        }

        /// <summary>Adds one damage-table entry; the "Unit" shorthand sets both unit classes unless one was given explicitly.</summary>
        private static void AddEntry<T>(Dictionary<(T, TargetClass), float> entries, HashSet<(T, TargetClass)> explicitEntries, T attacker, bool bothUnits, TargetClass target, float m)
        {
            if (bothUnits)
            {
                // An explicit LightUnit or HeavyUnit entry wins over the shorthand, whatever the order.
                if (!explicitEntries.Contains((attacker, TargetClass.LightUnit))) entries[(attacker, TargetClass.LightUnit)] = m;
                if (!explicitEntries.Contains((attacker, TargetClass.HeavyUnit))) entries[(attacker, TargetClass.HeavyUnit)] = m;
            }
            else
            {
                entries[(attacker, target)] = m;
                explicitEntries.Add((attacker, target));
            }
        }

        /// <summary>
        /// A building's optional weapon (v0.13): &lt;Damage&gt;, &lt;Range&gt; and &lt;AttackInterval&gt;, all three or none.
        /// Damage above 0 makes it an attacker, which then needs a positive range and interval.
        /// </summary>
        private static void Weapon(XmlNode node, string ctx, List<string> errors, BuildingConfig building)
        {
            int present = (node.SelectSingleNode("Damage") != null ? 1 : 0) + (node.SelectSingleNode("Range") != null ? 1 : 0) + (node.SelectSingleNode("AttackInterval") != null ? 1 : 0);
            if (present == 0) return;
            if (present != 3)
            {
                errors.Add($"{ctx}: a weapon needs all of <Damage>, <Range> and <AttackInterval>, or none.");
                return;
            }
            building.Damage = Int(node, "Damage", ctx, errors, min: 0, max: 100000);
            building.Range = Float(node, "Range", ctx, errors, max: 32);
            building.AttackInterval = Float(node, "AttackInterval", ctx, errors, max: 600);
            if (!building.IsAttacker) return;
            if (building.Range <= 0f) errors.Add($"{ctx}: <Range> {building.Range} must be above 0 for a building that attacks.");
            if (building.AttackInterval <= 0f) errors.Add($"{ctx}: <AttackInterval> {building.AttackInterval} must be above 0 for a building that attacks.");
        }

        /// <summary>The required &lt;Armour&gt; text: Light or Heavy.</summary>
        private static TargetClass Armour(XmlNode parent, string ctx, List<string> errors)
        {
            string text = parent.SelectSingleNode("Armour")?.InnerText?.Trim();
            if (text == "Light") return TargetClass.LightUnit;
            if (text == "Heavy") return TargetClass.HeavyUnit;
            errors.Add($"{ctx}: <Armour> must be Light or Heavy (got \"{text}\").");
            return TargetClass.LightUnit;
        }

        /// <summary>v0.20: a unit or building type name from before the renames, and its new name.</summary>
        private static bool Renamed(string old, out string now)
        {
            now = old switch { "SuicideBomber" => "Bomber", "Bomb" => "Mine", _ => null };
            return now != null;
        }

        /// <summary>An optional number (0 when the element is missing) in [min, max].</summary>
        private static float OptionalFloat(XmlNode parent, string name, string ctx, List<string> errors, float min, float max) =>
            parent.SelectSingleNode(name) == null ? 0f : Float(parent, name, ctx, errors, min, max);

        /// <summary>The &lt;Brain&gt;&lt;Speed&gt; curves (v0.21.3 §3.1).</summary>
        private static AiSpeedConfig ParseSpeed(XmlNode node, List<string> errors)
        {
            SpeedCurve Fallback() => new SpeedCurve { At0 = 1, At1 = 1, Min = 0, Max = 1 };
            if (node == null) return new AiSpeedConfig { ThinkSeconds = Fallback(), ActionsPerMinute = Fallback(), ReactionSeconds = Fallback(), PlanSteps = Fallback() };
            SpeedCurve Curve(string name)
            {
                XmlNode n = Require(node, name, errors);
                if (n == null) return Fallback();
                string c = $"Ai Brain Speed {name}";
                var curve = new SpeedCurve
                {
                    At0 = Float(n, "At0", c, errors, min: 1e-4f, max: 1e6f),
                    At1 = Float(n, "At1", c, errors, min: 1e-4f, max: 1e6f),
                    Min = Float(n, "Min", c, errors, min: 0f, max: 1e6f),
                    Max = Float(n, "Max", c, errors, min: 0f, max: 1e6f),
                };
                if (curve.Min > curve.Max) errors.Add($"{c}: <Min> is above <Max>.");
                return curve;
            }
            return new AiSpeedConfig { ThinkSeconds = Curve("ThinkSeconds"), ActionsPerMinute = Curve("ActionsPerMinute"), ReactionSeconds = Curve("ReactionSeconds"), PlanSteps = Curve("PlanSteps") };
        }

        private static XmlNode Require(XmlNode parent, string name, List<string> errors)
        {
            XmlNode node = parent.SelectSingleNode(name);
            if (node == null) errors.Add($"Missing <{name}> section.");
            return node;
        }

        /// <summary>A required, space-separated, strictly ascending list of whole numbers in [min, max].</summary>
        private static int[] IntList(XmlNode parent, string name, string ctx, List<string> errors, int min, int max, bool ascending = true)
        {
            float[] values = FloatList(parent, name, ctx, errors, min, max, ascending);
            var ints = new int[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                ints[i] = (int)values[i];
                if (ints[i] != values[i]) errors.Add($"{ctx}: <{name}> value {values[i]} must be a whole number.");
            }
            return ints;
        }

        /// <summary>A required, space-separated, strictly ascending list of numbers in [min, max].</summary>
        private static float[] FloatList(XmlNode parent, string name, string ctx, List<string> errors, float min, float max, bool ascending = true)
        {
            string text = parent.SelectSingleNode(name)?.InnerText?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                errors.Add($"{ctx}: <{name}> is missing or empty.");
                return System.Array.Empty<float>();
            }
            string[] parts = text.Split((char[])null, System.StringSplitOptions.RemoveEmptyEntries);
            var values = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out values[i]) ||
                    float.IsNaN(values[i]) || values[i] < min || values[i] > max)
                {
                    errors.Add($"{ctx}: <{name}> value '{parts[i]}' must be a number in [{min}, {max}].");
                    return System.Array.Empty<float>();
                }
                if (ascending && i > 0 && values[i] <= values[i - 1])
                {
                    errors.Add($"{ctx}: <{name}> must be in ascending order.");
                    return System.Array.Empty<float>();
                }
            }
            return values;
        }

        private static float Float(XmlNode parent, string name, string ctx, List<string> errors, float min = float.MinValue, float max = float.MaxValue)
        {
            string text = parent.SelectSingleNode(name)?.InnerText;
            if (text == null)
            {
                errors.Add($"{ctx}: missing <{name}>.");
                return 0;
            }
            if (!float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || float.IsNaN(value) || float.IsInfinity(value))
            {
                errors.Add($"{ctx}: <{name}> \"{text}\" is not a number.");
                return 0;
            }
            if (value < min || value > max)
            {
                errors.Add($"{ctx}: <{name}> {value} is outside [{min}, {max}].");
            }
            return value;
        }

        private static uint UInt(XmlNode parent, string name, string ctx, List<string> errors)
        {
            string text = parent.SelectSingleNode(name)?.InnerText;
            if (text == null)
            {
                errors.Add($"{ctx}: missing <{name}>.");
                return 0;
            }
            if (!uint.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint value))
            {
                errors.Add($"{ctx}: <{name}> \"{text}\" is not a non-negative whole number.");
                return 0;
            }
            return value;
        }

        private static int Int(XmlNode parent, string name, string ctx, List<string> errors, int min = int.MinValue, int max = int.MaxValue)
        {
            string text = parent.SelectSingleNode(name)?.InnerText;
            if (text == null)
            {
                errors.Add($"{ctx}: missing <{name}>.");
                return 0;
            }
            if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                errors.Add($"{ctx}: <{name}> \"{text}\" is not a whole number.");
                return 0;
            }
            if (value < min || value > max)
            {
                errors.Add($"{ctx}: <{name}> {value} is outside [{min}, {max}].");
            }
            return value;
        }
    }
}
