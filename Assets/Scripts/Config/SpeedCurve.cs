using System;

namespace Config
{
    /// <summary>
    /// v0.21.3 §3.1: one number Speed sets: a geometric curve through its value at Speed 0 and at Speed 1, extended past
    /// both, held inside hard limits. Any finite speed resolves; the limits are what the game can carry out.
    /// </summary>
    public sealed class SpeedCurve
    {
        public float At0, At1, Min, Max;

        /// <summary>The value at <paramref name="speed"/>: <c>clamp(At0 × (At1 / At0)^speed, Min, Max)</c>.</summary>
        public float Resolve(float speed)
        {
            double v = At0 * Math.Pow(At1 / (double)At0, speed);
            if (double.IsNaN(v)) v = speed > 0 ? Max : Min;
            return (float)Math.Max(Min, Math.Min(Max, v));
        }

        /// <summary>The value rounded to the nearest integer (actions, steps).</summary>
        public int ResolveInt(float speed) => (int)Math.Round(Resolve(speed), MidpointRounding.AwayFromZero);
    }
}
