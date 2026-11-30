using System.Collections.Generic;
using Unity.Mathematics;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §4.3: the methods the commander may use, by the objective kind they are for.</summary>
    public sealed class MethodLibrary
    {
        private static readonly IMethod[] None = new IMethod[0];
        private readonly Dictionary<ObjectiveKind, List<IMethod>> byKind = new Dictionary<ObjectiveKind, List<IMethod>>();

        /// <summary>Adds a method (under the objective kind it is for).</summary>
        /// <param name="m">The method.</param>
        public void Add(IMethod m)
        {
            if (m == null) return;
            if (!byKind.TryGetValue(m.For, out List<IMethod> list)) byKind[m.For] = list = new List<IMethod>(4);
            if (!list.Contains(m)) list.Add(m);
        }

        /// <summary>The methods for an objective kind, in the order added (empty when none).</summary>
        /// <param name="k">The objective kind.</param>
        public IReadOnlyList<IMethod> For(ObjectiveKind k) => byKind.TryGetValue(k, out List<IMethod> list) ? list : None;

        /// <summary>
        /// The name of every method <see cref="Standard"/> registers, which &lt;Commander&gt;&lt;Methods&gt; must list exactly
        /// (the list lives in <see cref="Config.AiCommanderConfig.MethodNames"/> so the config parser can check it).
        /// </summary>
        public static IReadOnlyList<string> Names => Config.AiCommanderConfig.MethodNames;

        /// <summary>Every method of every objective kind, in kind order then the order added.</summary>
        public IEnumerable<IMethod> All
        {
            get
            {
                foreach (ObjectiveKind k in System.Enum.GetValues(typeof(ObjectiveKind)))
                    foreach (IMethod m in For(k)) yield return m;
            }
        }

        /// <summary>Every brain's library: the hand-written methods of §4.3, by the objective kind they are for (28).</summary>
        public static MethodLibrary Standard()
        {
            var lib = new MethodLibrary();
            lib.Add(new TakeRegionFull());
            lib.Add(new TakeRegionQuick());
            lib.Add(new TakeRegionForward());
            lib.Add(new HoldLaneTurrets());
            lib.Add(new HoldLaneWall());
            lib.Add(new HoldLaneGuard());
            lib.Add(new ArmyProduce());
            lib.Add(new ArmyExpandProduction());
            lib.Add(new CapabilityTech());
            lib.Add(new KnowScout());
            lib.Add(new KnowRadar());
            lib.Add(new KnowProbe());
            lib.Add(new StrikeRaid());
            lib.Add(new StrikePost());
            lib.Add(new DestroyBaseTiming());
            lib.Add(new DestroyBaseSiege());
            lib.Add(new DestroyBaseStarve());
            lib.Add(new DestroyBaseJoint());
            lib.Add(new DefendHold());
            lib.Add(new DefendRespond());
            lib.Add(new DefendRecall());
            lib.Add(new DevelopTurrets());
            lib.Add(new DevelopWall());
            lib.Add(new DevelopMines());
            lib.Add(new DevelopProducer());
            lib.Add(new DevelopJammer());
            lib.Add(new DevelopRadar());
            lib.Add(new DevelopRebuild());
            return lib;
        }
    }

    /// <summary>Share keys for steps that mean the same work in several methods (Plan.KeepDone).</summary>
    public static class ShareKeys
    {
        /// <summary>Placing a building of a type at an anchor (a wall line: <see cref="Step.Wall"/> at the line's centre).</summary>
        public static long Place(BuildingType t, int2 at) => 1L << 60 | (long)t << 40 | (uint)(at.x << 16 | at.y);
        /// <summary>Claiming Builders for a region.</summary>
        public static long Claim(int region) => 2L << 60 | (uint)region;
        /// <summary>Producing a unit type for an objective.</summary>
        public static long Produce(UnitType u, int objective) => 3L << 60 | (long)u << 32 | (uint)objective;
        /// <summary>Forming a force for an objective.</summary>
        public static long Force(int objective) => 4L << 60 | (uint)objective;
        /// <summary>Forming a force to strike one target (a Starve method's expansion).</summary>
        public static long ForceFor(int target) => 5L << 60 | (uint)target;
        /// <summary>True for a <see cref="ForceFor"/> or <see cref="ForceForExpansion"/> key (a force for one target, not the objective's own).</summary>
        public static bool IsForceFor(long key) => key >> 60 == 5L || key >> 60 == 7L;
        /// <summary>Attacking one target (a Starve method's expansion).</summary>
        public static long Hit(int target) => 6L << 60 | (uint)target;
        /// <summary>
        /// Forming a force to strike one expansion, by its region and the lowest id of its Miners (stall 2, G2: a Starve
        /// method's strike; review M8: an expansion rebuilt there has new Miners, so a new key, and is struck again).
        /// </summary>
        public static long ForceForExpansion(int region, int miner) => 7L << 60 | (long)((uint)region & 0x0FFFFFFFu) << 32 | (uint)miner;
        /// <summary>Attacking one expansion, by its region and the lowest id of its Miners (stall 2, G2; review M8).</summary>
        public static long HitExpansion(int region, int miner) => 8L << 60 | (long)((uint)region & 0x0FFFFFFFu) << 32 | (uint)miner;
    }
}
