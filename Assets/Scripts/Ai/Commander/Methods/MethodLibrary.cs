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

        /// <summary>Every brain's library: the hand-written methods of §4.3, by the objective kind they are for.</summary>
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
    }
}
