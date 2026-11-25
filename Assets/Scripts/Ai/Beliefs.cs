using System.Collections.Generic;
using Config;
using Unity.Mathematics;
using WAR2D.AiView;

namespace WAR2D.Ai
{
    /// <summary>An enemy building the AI believes in: one its blackboard holds, or (Stale) one it saw gone and still believes there.</summary>
    public struct BelievedBuilding
    {
        public int Id, Owner;
        public BuildingType Type;
        public int2 Anchor;
        /// <summary>When it last saw the building itself (not its ghost).</summary>
        public double LastSeen;
        /// <summary>A Stale mistake: it saw the building gone and still believes it there.</summary>
        public bool Stale;
    }

    /// <summary>An enemy army the AI believes in (one per enemy owner: its last sighting, unless forgotten).</summary>
    public struct BelievedForce
    {
        /// <summary>The force's id: its owner (the blackboard keeps one last-seen army per enemy).</summary>
        public int Id, Owner;
        public float2 Centre;
        /// <summary>Its strength as believed (a Misjudge mistake bends it; never below the cheapest unit seen in it).</summary>
        public float Strength;
        public double LastSeen;
        /// <summary>A Misjudge mistake holds for this owner now.</summary>
        public bool Misjudged;
    }

    /// <summary>
    /// v0.21.3 §7: what the AI believes about its enemies, a view over its <see cref="Blackboard"/> and enemy models where the
    /// hallucination mistakes (§3.2) act, so the true records stay true. Stale keeps a building it saw gone; Forget drops a
    /// last-seen army early; Misjudge bends a strength (one factor per owner per <c>SlipSeconds</c>, so beliefs don't
    /// flicker); Misread moves a share of an army's makeup between types it has seen from that enemy. Nothing is ever added
    /// that the blackboard doesn't hold or didn't hold: it never believes in an enemy or attack it hasn't seen. At Mistakes 0
    /// it is the blackboard. Decisions (target choice, fight-model inputs, threat axes, forecasts) read it; code that acts on
    /// what is there (unit control, placement) reads the view.
    /// </summary>
    public sealed class Beliefs
    {
        /// <summary>The <see cref="Misjudge"/> key for what it sees now, of no one owner.</summary>
        public const int Sight = -1;

        /// <summary>A building it lost and didn't register (a class: its <c>Away</c> flag changes in place, and only a mistake makes one).</summary>
        internal sealed class StaleBuilding { public AiBuilding Record; public double LastSeen, Until; public bool Away; }
        private struct MisreadArmy { public int From, To; public float Share; public double Until; }

        private readonly AiContext ai;
        private readonly Dictionary<int, StaleBuilding> stale = new Dictionary<int, StaleBuilding>();
        private Dictionary<int, (AiBuilding B, double Seen)> last = new Dictionary<int, (AiBuilding, double)>(), next = new Dictionary<int, (AiBuilding, double)>();
        private readonly Dictionary<int, double> forgotten = new Dictionary<int, double>(), nextForget = new Dictionary<int, double>(), nextMisread = new Dictionary<int, double>();
        private readonly Dictionary<int, (float Factor, double Until)> factors = new Dictionary<int, (float, double)>();
        private readonly Dictionary<int, MisreadArmy> misreads = new Dictionary<int, MisreadArmy>();
        private readonly Dictionary<UnitType, float> makeup = new Dictionary<UnitType, float>();
        private readonly List<BelievedBuilding> buildings = new List<BelievedBuilding>();
        private readonly List<BelievedForce> forces = new List<BelievedForce>();
        private readonly List<int> drop = new List<int>();
        private float cheapestUnit = -1f;

        internal Beliefs(AiContext ai) { this.ai = ai; }

        /// <summary>
        /// Rolls this think's hallucinations (call once per think, after the blackboard and models learned the view): Stale
        /// for each enemy building seen gone, Forget for each army out of sight, Misread for each enemy's makeup.
        /// </summary>
        public void Refresh(AiContext ai)
        {
            Blackboard board = ai.Board;
            TeamView view = ai.View;
            if (board == null || view == null) return;
            double now = board.Now, slip = ai.Policy.SlipSeconds;
            string manager = ai.Manager;
            ai.Manager = "Beliefs";

            // Stale: a building that dropped out of its records (lost) may go unregistered, still believed there ...
            foreach (KeyValuePair<int, (AiBuilding B, double Seen)> e in last)
            {
                AiBuilding b = e.Value.B;
                if (board.EnemyBuildings.ContainsKey(e.Key) || !view.IsEnemy(b.OwnerId)) continue;
                if (!ai.Mistake(AiMistake.Stale, "a lost enemy building is still believed there", windowed: false)) continue;
                b.Ghost = true;
                stale[e.Key] = new StaleBuilding
                {
                    Record = b, LastSeen = e.Value.Seen, Until = now + ai.Dice.Seconds(AiMistake.Stale),
                    Away = view.FogAt((float2)b.Anchor + 0.5f) != 2,
                };
            }
            // ... until its time is up, or it looks there again: its tile in sight on a think after it was out of sight.
            drop.Clear();
            foreach (KeyValuePair<int, StaleBuilding> e in stale)
            {
                StaleBuilding s = e.Value;
                bool inSight = view.FogAt((float2)s.Record.Anchor + 0.5f) == 2;
                if (now >= s.Until || board.EnemyBuildings.ContainsKey(e.Key) || !view.IsEnemy(s.Record.OwnerId) || (inSight && s.Away)) drop.Add(e.Key);
                else if (!inSight) s.Away = true;
            }
            foreach (int id in drop) stale.Remove(id);
            next.Clear();
            foreach (AiBuilding b in board.EnemyBuildings.Values)
                next[b.Id] = (b, !b.Ghost || !last.TryGetValue(b.Id, out var was) ? now : was.Seen);
            (last, next) = (next, last);

            // Forget: an army out of sight dropped early (rolled once per army per SlipSeconds), never one inside its own bases.
            drop.Clear();
            foreach (KeyValuePair<int, double> e in forgotten)
                if (!board.Armies.TryGetValue(e.Key, out ArmySighting s) || s.Time != e.Value || !view.IsEnemy(e.Key)) drop.Add(e.Key);
            foreach (int owner in drop) forgotten.Remove(owner);
            if (ai.Dice.Chance(AiMistake.Forget) > 0f)
                foreach (ArmySighting s in board.Armies.Values)
                {
                    if (s.Time >= now || forgotten.ContainsKey(s.OwnerId) || !view.IsEnemy(s.OwnerId)) continue;
                    if (nextForget.TryGetValue(s.OwnerId, out double at) && now < at) continue;
                    nextForget[s.OwnerId] = now + slip;
                    if (InOwnBase(ai, s.Centre)) continue;
                    if (ai.Mistake(AiMistake.Forget, "an enemy army forgotten early", windowed: false)) forgotten[s.OwnerId] = s.Time;
                }

            // Misread: per enemy, per SlipSeconds, a share of its most seen type read as another type seen from it.
            if (ai.Dice.Chance(AiMistake.Misread) > 0f)
                foreach (EnemyModel m in board.Models.Values)
                {
                    if (nextMisread.TryGetValue(m.Owner, out double at) && now < at) continue;
                    nextMisread[m.Owner] = now + slip;
                    misreads.Remove(m.Owner);
                    if (!view.IsEnemy(m.Owner)) continue;
                    int largest = -1, seen = 0;
                    for (int t = 0; t < m.Peak.Length; t++)
                    {
                        if (!IsArmyType(t) || m.Peak[t] <= 0f) continue;
                        seen++;
                        if (largest < 0 || m.Peak[t] > m.Peak[largest]) largest = t;
                    }
                    if (seen < 2 || !ai.Mistake(AiMistake.Misread, "an enemy army's makeup misread", windowed: false)) continue;
                    int pick = ai.Dice.Index(seen - 1), to = -1;
                    for (int t = 0; t < m.Peak.Length && to < 0; t++)
                        if (t != largest && IsArmyType(t) && m.Peak[t] > 0f && pick-- == 0) to = t;
                    if (to >= 0) misreads[m.Owner] = new MisreadArmy { From = largest, To = to, Share = ai.Dice.Spread(AiMistake.Misread), Until = now + slip };
                }
            ai.Manager = manager;
        }

        /// <summary>The enemy buildings it believes in (dev reads and tests; decisions use <see cref="EnemyBuildings"/>).</summary>
        public IReadOnlyList<BelievedBuilding> Buildings
        {
            get
            {
                buildings.Clear();
                foreach (AiBuilding b in ai.Board.EnemyBuildings.Values)
                    buildings.Add(new BelievedBuilding { Id = b.Id, Owner = b.OwnerId, Type = b.Type, Anchor = b.Anchor, LastSeen = last.TryGetValue(b.Id, out var l) ? l.Seen : ai.Board.Now });
                foreach (StaleBuilding s in stale.Values)
                    buildings.Add(new BelievedBuilding { Id = s.Record.Id, Owner = s.Record.OwnerId, Type = s.Record.Type, Anchor = s.Record.Anchor, LastSeen = s.LastSeen, Stale = true });
                return buildings;
            }
        }

        /// <summary>The enemy armies it believes in with any strength (dev reads and tests; a sighting of Builders alone is no force).</summary>
        public IReadOnlyList<BelievedForce> Forces
        {
            get
            {
                forces.Clear();
                foreach (ArmySighting s in Armies)
                {
                    float factor = factors.TryGetValue(s.OwnerId, out var f) && ai.Now < f.Until ? f.Factor : 1f;
                    float value = StrengthEstimate.Of(ai.Game, s);
                    float strength = value * Floored(factor, s.OwnerId, value);
                    if (strength <= 0f) continue;
                    forces.Add(new BelievedForce { Id = s.OwnerId, Owner = s.OwnerId, Centre = s.Centre, Strength = strength, LastSeen = s.Time, Misjudged = factor != 1f });
                }
                return forces;
            }
        }

        /// <summary>The enemy buildings it believes in, as their records (the blackboard's, then the Stale ones), without allocating.</summary>
        public BuildingSet EnemyBuildings => new BuildingSet(ai.Board.EnemyBuildings, stale);

        /// <summary>The last-seen enemy armies it believes in (the blackboard's, less the forgotten), without allocating.</summary>
        public ArmySet Armies => new ArmySet(ai.Board.Armies, forgotten);

        /// <summary>True when it believes in building <paramref name="id"/>.</summary>
        public bool Knows(int id) => ai.Board.EnemyBuildings.ContainsKey(id) || stale.ContainsKey(id);

        /// <summary>A building it believes in, by id.</summary>
        public bool TryGetBuilding(int id, out AiBuilding building)
        {
            if (ai.Board.EnemyBuildings.TryGetValue(id, out building)) return true;
            if (stale.TryGetValue(id, out StaleBuilding s)) { building = s.Record; return true; }
            return false;
        }

        /// <summary>The last-seen army of <paramref name="owner"/> it believes in (none when forgotten).</summary>
        public bool TryGetArmy(int owner, out ArmySighting army) =>
            ai.Board.Armies.TryGetValue(owner, out army) && !(forgotten.TryGetValue(owner, out double t) && t == army.Time);

        /// <summary>True when building <paramref name="id"/> is believed only by a Stale mistake (the overlay).</summary>
        public bool IsHallucinated(int id) => stale.ContainsKey(id);

        /// <summary>Hallucinations holding now: Stale buildings, forgotten armies, misread makeups and misjudged owners.</summary>
        public int Hallucinated
        {
            get
            {
                double now = ai.Now;
                int n = stale.Count + forgotten.Count;
                foreach (MisreadArmy r in misreads.Values) if (now < r.Until) n++;
                foreach ((float factor, double until) in factors.Values) if (factor != 1f && now < until) n++;
                return n;
            }
        }

        /// <summary>
        /// Misjudge: the factor it believes <paramref name="owner"/>'s strength (or, with <see cref="Sight"/>, what it sees
        /// now) to be of the truth: above 1 it thinks them stronger. 1 with no mistakes; drawn once per owner per
        /// <c>SlipSeconds</c>. One convention everywhere: it scales THEIR strength, so an advantage (ours over theirs) is
        /// divided by it. Unfloored: use <see cref="TheirFactor"/> on a strength.
        /// </summary>
        public float Misjudge(int owner)
        {
            if (ai.Dice.Spread(AiMistake.Misjudge) <= 0f) return 1f;
            double now = ai.Now;
            if (factors.TryGetValue(owner, out var held) && now < held.Until) return held.Factor;
            float factor = ai.Dice.Noise(AiMistake.Misjudge);
            factors[owner] = (factor, now + ai.Policy.SlipSeconds);
            if (factor != 1f && ai.Log.Enabled)
            {
                int who = owner; // copied here so the closure is made only when logging
                float judged = factor;
                ai.Log.Add(now, AiLogKind.Mistake, ai.Manager, (int)AiMistake.Misjudge, int2.zero,
                    () => $"Misjudge: {(who == Sight ? "what it sees" : $"enemy {who}")} judged x{judged:0.00}");
            }
            return factor;
        }

        /// <summary>
        /// The factor to scale <paramref name="theirs"/> (a strength of <paramref name="owner"/>'s, or of what it sees) by as
        /// it believes it: <see cref="Misjudge"/>, floored so the believed strength is never below the cheapest fighting unit
        /// it has seen of them (nor above the truth because of the floor). Divide an advantage by it.
        /// </summary>
        public float TheirFactor(int owner, float theirs) => Floored(Misjudge(owner), owner, theirs);

        /// <summary><paramref name="factor"/> floored as in <see cref="TheirFactor"/>.</summary>
        public float Floored(float factor, int owner, float theirs)
        {
            if (factor >= 1f || theirs <= 0f) return factor;
            float floor = math.min(theirs, Cheapest(owner));
            return math.max(factor, floor / theirs);
        }

        /// <summary>A last-seen army's strength as believed: misjudged, never below the cheapest fighting unit seen of them.</summary>
        public float StrengthOf(in ArmySighting army)
        {
            float value = StrengthEstimate.Of(ai.Game, army);
            return value * TheirFactor(army.OwnerId, value);
        }

        /// <summary>An enemy's strength as believed: its army (unless forgotten) and the turrets it believes in, misjudged.</summary>
        public float StrengthOf(int owner)
        {
            float sum = 0f;
            if (TryGetArmy(owner, out ArmySighting army)) sum += StrengthEstimate.Of(ai.Game, army);
            foreach (AiBuilding b in EnemyBuildings)
                if (b.OwnerId == owner) sum += StrengthEstimate.Of(ai.Game, b, ai.Config.Play.TurretStrength);
            return sum * TheirFactor(owner, sum);
        }

        /// <summary>
        /// The army of <paramref name="owner"/> its model remembers (peak counts by type), with a Misread applied: a dictionary
        /// reused by the next call, so read it at once and don't change it (the concrete type, so <c>foreach</c> doesn't box).
        /// </summary>
        public Dictionary<UnitType, float> MakeupOf(int owner)
        {
            makeup.Clear();
            if (!ai.Board.Models.TryGetValue(owner, out EnemyModel m)) return makeup;
            for (int t = 0; t < m.Peak.Length; t++) if (m.Peak[t] > 0f) makeup[(UnitType)t] = m.Peak[t];
            if (misreads.TryGetValue(owner, out MisreadArmy r) && ai.Now < r.Until
                && makeup.TryGetValue((UnitType)r.From, out float from) && makeup.TryGetValue((UnitType)r.To, out float to))
            {
                float moved = from * r.Share;
                makeup[(UnitType)r.From] = from - moved;
                makeup[(UnitType)r.To] = to + moved;
            }
            return makeup;
        }

        private static bool IsArmyType(int t) => (UnitType)t != UnitType.None && (UnitType)t != UnitType.Builder;

        /// <summary>
        /// The worth of the cheapest fighting unit type it has seen of <paramref name="owner"/> (its model and its last
        /// sighting); for <see cref="Sight"/> or an owner it saw no fighting unit of, the cheapest fighting unit in the game.
        /// </summary>
        private float Cheapest(int owner)
        {
            float cheapest = float.MaxValue;
            if (owner != Sight)
            {
                if (ai.Board.Models.TryGetValue(owner, out EnemyModel m))
                    for (int t = 0; t < m.Peak.Length; t++) if (m.Peak[t] > 0f) cheapest = Cheaper(cheapest, (UnitType)t);
                if (ai.Board.Armies.TryGetValue(owner, out ArmySighting s) && s.ByType != null)
                    for (int t = 0; t < s.ByType.Length; t++) if (s.ByType[t] > 0) cheapest = Cheaper(cheapest, (UnitType)t);
            }
            if (cheapest < float.MaxValue) return cheapest;
            if (cheapestUnit < 0f)
            {
                cheapestUnit = float.MaxValue;
                foreach (UnitType t in ai.Game.Units.Keys) cheapestUnit = Cheaper(cheapestUnit, t);
                if (cheapestUnit == float.MaxValue) cheapestUnit = 0f;
            }
            return cheapestUnit;
        }

        private float Cheaper(float cheapest, UnitType t)
        {
            float v = StrengthEstimate.Value(ai.Game, t);
            return v > 0f ? math.min(cheapest, v) : cheapest;
        }

        private static bool InOwnBase(AiContext ai, float2 at)
        {
            if (ai.State.HasHq && math.distancesq(at, ai.State.Home) <= ai.Config.Play.BaseRadius * ai.Config.Play.BaseRadius) return true;
            foreach (BaseLayout l in ai.Layouts.All)
                if (math.distancesq(at, (float2)l.Centre) <= (float)l.Radius * l.Radius) return true;
            return false;
        }

        /// <summary>The believed enemy buildings, for <c>foreach</c> without allocating.</summary>
        public readonly struct BuildingSet
        {
            private readonly Dictionary<int, AiBuilding> board;
            private readonly Dictionary<int, StaleBuilding> stale;
            internal BuildingSet(Dictionary<int, AiBuilding> board, Dictionary<int, StaleBuilding> stale) { this.board = board; this.stale = stale; }
            public Enumerator GetEnumerator() => new Enumerator(board, stale);

            public struct Enumerator
            {
                private Dictionary<int, AiBuilding>.ValueCollection.Enumerator board;
                private Dictionary<int, StaleBuilding>.ValueCollection.Enumerator stale;
                private bool onStale;
                internal Enumerator(Dictionary<int, AiBuilding> board, Dictionary<int, StaleBuilding> stale)
                {
                    this.board = board.Values.GetEnumerator();
                    this.stale = stale.Values.GetEnumerator();
                    onStale = false;
                    Current = default;
                }
                public AiBuilding Current { get; private set; }
                public bool MoveNext()
                {
                    if (!onStale)
                    {
                        if (board.MoveNext()) { Current = board.Current; return true; }
                        onStale = true;
                    }
                    if (!stale.MoveNext()) return false;
                    Current = stale.Current.Record;
                    return true;
                }
            }
        }

        /// <summary>The believed last-seen armies, for <c>foreach</c> without allocating.</summary>
        public readonly struct ArmySet
        {
            private readonly Dictionary<int, ArmySighting> board;
            private readonly Dictionary<int, double> forgotten;
            internal ArmySet(Dictionary<int, ArmySighting> board, Dictionary<int, double> forgotten) { this.board = board; this.forgotten = forgotten; }
            public Enumerator GetEnumerator() => new Enumerator(board, forgotten);

            public struct Enumerator
            {
                private Dictionary<int, ArmySighting>.ValueCollection.Enumerator board;
                private readonly Dictionary<int, double> forgotten;
                internal Enumerator(Dictionary<int, ArmySighting> board, Dictionary<int, double> forgotten)
                {
                    this.board = board.Values.GetEnumerator();
                    this.forgotten = forgotten;
                    Current = default;
                }
                public ArmySighting Current { get; private set; }
                public bool MoveNext()
                {
                    while (board.MoveNext())
                    {
                        ArmySighting s = board.Current;
                        if (forgotten.Count > 0 && forgotten.TryGetValue(s.OwnerId, out double t) && t == s.Time) continue;
                        Current = s;
                        return true;
                    }
                    return false;
                }
            }
        }
    }
}
