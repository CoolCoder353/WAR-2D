using System;
using System.Collections.Generic;

namespace WAR2D.Ai
{
    /// <summary>v0.21.3 §6.2: the next minutes in buckets; plans reserve their steps' needs in it.</summary>
    public sealed class Projection
    {
        private static readonly BuildingType[] BuildingTypes = (BuildingType[])Enum.GetValues(typeof(BuildingType));

        private readonly float[] _money;
        private readonly int[] _builders;
        private readonly float[] _strength;
        private readonly float[] _builderWork;
        private readonly float[] _moneyS;
        private readonly int[] _buildersS;
        private readonly float[] _strengthS;
        private readonly float[] _builderWorkS;
        private readonly Dictionary<BuildingType, float[]> _production = new Dictionary<BuildingType, float[]>();
        private readonly Dictionary<BuildingType, float[]> _productionS = new Dictionary<BuildingType, float[]>();
        private double _now;
        private int _failures;
        private int _failuresS;

        /// <summary>Creates a projection of <paramref name="horizonSeconds"/> in buckets of <paramref name="bucketSeconds"/>.</summary>
        public Projection(float horizonSeconds, float bucketSeconds)
        {
            BucketSeconds = bucketSeconds;
            Buckets = Math.Max(1, (int)Math.Ceiling(horizonSeconds / bucketSeconds));
            _money = new float[Buckets];
            _builders = new int[Buckets];
            _strength = new float[Buckets];
            _builderWork = new float[Buckets];
            _moneyS = new float[Buckets];
            _buildersS = new int[Buckets];
            _strengthS = new float[Buckets];
            _builderWorkS = new float[Buckets];
        }

        /// <summary>How many buckets the horizon spans.</summary>
        public int Buckets { get; }

        /// <summary>Seconds per bucket.</summary>
        public float BucketSeconds { get; }

        /// <summary>Fit failures this think (dev reads).</summary>
        public int Failures => _failures;

        /// <summary>Starts a think's projection from what it has now. Money is the bank at the start of each bucket.</summary>
        public void Reset(double now, float bank, float incomePerSecond, float upkeepPerSecond, float reserve, int builders, IReadOnlyDictionary<BuildingType, int> producers, float strength)
        {
            _now = now;
            _failures = 0;
            float net = incomePerSecond - upkeepPerSecond;
            for (int b = 0; b < Buckets; b++)
            {
                _money[b] = bank - reserve + net * b * BucketSeconds;
                _builders[b] = builders;
                _strength[b] = strength;
                _builderWork[b] = 0f;
            }
            for (int i = 0; i < BuildingTypes.Length; i++)
            {
                BuildingType type = BuildingTypes[i];
                int count = 0;
                if (producers != null) producers.TryGetValue(type, out count);
                if (!_production.TryGetValue(type, out float[] arr))
                {
                    if (count <= 0) continue;
                    arr = new float[Buckets];
                    _production[type] = arr;
                    _productionS[type] = new float[Buckets];
                }
                float free = Math.Max(0, count) * BucketSeconds;
                for (int b = 0; b < Buckets; b++) arr[b] = free;
            }
        }

        /// <summary>Adds income from a planned Miner from <paramref name="at"/> on.</summary>
        public void AddIncome(double at, float perSecond)
        {
            for (int b = 0; b < Buckets; b++)
            {
                double t = _now + b * (double)BucketSeconds;
                if (t > at) _money[b] += (float)((t - at) * perSecond);
            }
        }

        /// <summary>Adds the production seconds of a planned producer of a type from <paramref name="at"/> on (a Place step's finish).</summary>
        public void AddProducer(double at, BuildingType type)
        {
            if (!_production.TryGetValue(type, out float[] arr))
            {
                arr = new float[Buckets];
                _production[type] = arr;
                _productionS[type] = new float[Buckets];
            }
            for (int b = 0; b < Buckets; b++)
                if (_now + b * (double)BucketSeconds >= at - 1e-6) arr[b] += BucketSeconds;
        }

        /// <summary>True when a step that may start no sooner than <paramref name="notBefore"/> can start inside the horizon (its first bucket is in it).</summary>
        public bool Within(double notBefore) =>
            notBefore < _now + Buckets * (double)BucketSeconds && FirstBucket(notBefore) < Buckets;

        private int FirstBucket(double notBefore) => Math.Max(0, (int)Math.Ceiling((notBefore - _now) / BucketSeconds - 1e-6));

        /// <summary>
        /// Reserves a step's needs at the earliest time at or after <paramref name="notBefore"/> where every bucket it spans
        /// inside the horizon has them (a step that runs past the horizon holds only the buckets inside it); returns the
        /// start time, or NaN when it can't start inside the horizon. <c>Needs.Strength &gt; 0</c> is
        /// strength held while the step runs; <c>Strength &lt; 0</c> is strength the step adds from its finish on.
        /// <c>Needs.Producer</c> (unless None) consumes <c>Needs.Seconds</c> producer-seconds over the span.
        /// </summary>
        public double TryReserve(in Needs needs, double notBefore)
        {
            // NaN, infinity or a time past the horizon never fits (and must not reach the cast to a bucket index).
            if (!(notBefore < _now + Buckets * (double)BucketSeconds))
            {
                _failures++;
                return double.NaN;
            }
            int span = Math.Max(1, (int)Math.Ceiling(needs.Seconds / BucketSeconds - 1e-6));
            int first = FirstBucket(notBefore);

            bool usesProducer = needs.Producer != BuildingType.None && needs.Seconds > 0f;
            float[] prod = null;
            if (usesProducer && !_production.TryGetValue(needs.Producer, out prod))
            {
                _failures++;
                return double.NaN;
            }
            float perBucketProd = usesProducer ? needs.Seconds / span : 0f;

            for (int b = first; b < Buckets; b++)
            {
                int len = Math.Min(span, Buckets - b);
                if (!Fits(needs, b, len, prod, perBucketProd)) continue;
                Commit(needs, b, span, len, prod, perBucketProd);
                return _now + b * (double)BucketSeconds;
            }
            _failures++;
            return double.NaN;
        }

        private bool Fits(in Needs needs, int b, int len, float[] prod, float perBucketProd)
        {
            if (needs.Money > 0f)
            {
                for (int i = b; i < Buckets; i++)
                    if (_money[i] < needs.Money) return false;
            }
            for (int i = b; i < b + len; i++)
            {
                if (needs.Builders > 0 && _builders[i] < needs.Builders) return false;
                if (prod != null && prod[i] + 1e-4f < perBucketProd) return false;
            }
            if (needs.Strength > 0f && _strength[b] < needs.Strength) return false;
            return true;
        }

        private void Commit(in Needs needs, int b, int span, int len, float[] prod, float perBucketProd)
        {
            if (needs.Money > 0f)
                for (int i = b; i < Buckets; i++) _money[i] -= needs.Money;
            float work = needs.BuilderSeconds / span;
            for (int i = b; i < b + len; i++)
            {
                if (needs.Builders > 0) _builders[i] -= needs.Builders;
                if (prod != null) prod[i] -= perBucketProd;
                if (needs.BuilderSeconds > 0f) _builderWork[i] += work;
                if (needs.Strength > 0f) _strength[i] -= needs.Strength;
            }
            if (needs.Strength < 0f)
                for (int i = b + span; i < Buckets; i++) _strength[i] -= needs.Strength;
        }

        private int BucketOf(double t)
        {
            int b = (int)Math.Floor((t - _now) / BucketSeconds + 1e-6);
            return b < 0 ? 0 : b >= Buckets ? Buckets - 1 : b;
        }

        /// <summary>Money left (bank) at a time, after reservations.</summary>
        public float BankAt(double t) => _money[BucketOf(t)];

        /// <summary>
        /// The lowest bank over the horizon after reservations: what may be spent now (spending lowers every bucket alike)
        /// without leaving a reserved step short.
        /// </summary>
        public float MinBank()
        {
            float min = float.PositiveInfinity;
            for (int b = 0; b < Buckets; b++) min = Math.Min(min, _money[b]);
            return min;
        }

        /// <summary>Builders free at a time, after reservations.</summary>
        public int BuildersAt(double t) => _builders[BucketOf(t)];

        /// <summary>Strength available at a time (owned + produced so far − reserved).</summary>
        public float StrengthAt(double t) => _strength[BucketOf(t)];

        /// <summary>Builder-seconds reserved over the first <paramref name="seconds"/> (for the Builder need, §5).</summary>
        public float BuilderWork(float seconds)
        {
            float sum = 0f;
            for (int b = 0; b < Buckets; b++)
            {
                float start = b * BucketSeconds;
                if (start >= seconds) break;
                float frac = Math.Min(1f, (seconds - start) / BucketSeconds);
                sum += _builderWork[b] * frac;
            }
            return sum;
        }

        /// <summary>Saves the reservation state, one level deep, so a method's fit can be tried and rolled back.</summary>
        public void Snapshot()
        {
            Array.Copy(_money, _moneyS, Buckets);
            Array.Copy(_builders, _buildersS, Buckets);
            Array.Copy(_strength, _strengthS, Buckets);
            Array.Copy(_builderWork, _builderWorkS, Buckets);
            foreach (KeyValuePair<BuildingType, float[]> kv in _production)
                Array.Copy(kv.Value, _productionS[kv.Key], Buckets);
            _failuresS = _failures;
        }

        /// <summary>Restores the state saved by the last <see cref="Snapshot"/>.</summary>
        /// <param name="keepFailures">True keeps the fit failures counted since (a plan that didn't fit this think still counts).</param>
        public void Restore(bool keepFailures = false)
        {
            Array.Copy(_moneyS, _money, Buckets);
            Array.Copy(_buildersS, _builders, Buckets);
            Array.Copy(_strengthS, _strength, Buckets);
            Array.Copy(_builderWorkS, _builderWork, Buckets);
            foreach (KeyValuePair<BuildingType, float[]> kv in _production)
                Array.Copy(_productionS[kv.Key], kv.Value, Buckets);
            if (!keepFailures) _failures = _failuresS;
        }
    }
}
