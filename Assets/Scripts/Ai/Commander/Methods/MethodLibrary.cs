using System.Collections.Generic;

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

        /// <summary>Every brain's library (empty until the methods of phase 4 are registered here).</summary>
        public static MethodLibrary Standard() => new MethodLibrary();
    }
}
