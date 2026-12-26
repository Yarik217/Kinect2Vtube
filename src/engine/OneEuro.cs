using System;

namespace KinectVTuber.Engine
{
    // A small, independent One-Euro-style adaptive low-pass filter.  The
    // derivative estimates signal velocity; the cutoff rises with velocity so
    // fast motion stays responsive while stationary signals are smoothed.
    // Timestamps are Kinect TimeSpan ticks, which keeps filtering independent
    // of wall-clock scheduling and of the capture frame rate.
    public sealed class OneEuroFilter
    {
        public double MinCutoff;
        public double Beta;
        public double DerivativeCutoff;

        bool _initialized;
        double _lastRaw;
        double _lastOutput;
        double _lastDerivative;
        long _lastTicks;

        public OneEuroFilter()
        {
            MinCutoff = 1.0;
            Beta = 0.01;
            DerivativeCutoff = 1.0;
        }

        public OneEuroFilter(double minCutoff, double beta, double derivativeCutoff)
        {
            SetParameters(minCutoff, beta, derivativeCutoff);
        }

        public bool IsInitialized { get { return _initialized; } }

        public void SetParameters(double minCutoff, double beta, double derivativeCutoff)
        {
            MinCutoff = FiniteOr(minCutoff, 1.0);
            Beta = FiniteOr(beta, 0.01);
            DerivativeCutoff = FiniteOr(derivativeCutoff, 1.0);
            if (MinCutoff < 0.05) MinCutoff = 0.05;
            if (DerivativeCutoff < 0.05) DerivativeCutoff = 0.05;
            if (Beta < 0.0) Beta = 0.0;
        }

        public void Reset()
        {
            _initialized = false;
            _lastRaw = 0.0;
            _lastOutput = 0.0;
            _lastDerivative = 0.0;
            _lastTicks = 0;
        }

        public double Process(double value, long timestampTicks)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return _initialized ? _lastOutput : 0.0;

            if (!_initialized)
            {
                _initialized = true;
                _lastRaw = value;
                _lastOutput = value;
                _lastDerivative = 0.0;
                _lastTicks = timestampTicks;
                return value;
            }

            double dt = (timestampTicks - _lastTicks) / (double)TimeSpan.TicksPerSecond;
            if (dt <= 0.000001) return _lastOutput;

            // A long gap starts a new signal rather than integrating a large
            // artificial velocity across a camera/tracker outage.
            if (dt > 0.5)
            {
                _lastRaw = value;
                _lastOutput = value;
                _lastDerivative = 0.0;
                _lastTicks = timestampTicks;
                return value;
            }

            double derivative = (value - _lastRaw) / dt;
            double derivativeAlpha = Alpha(dt, DerivativeCutoff);
            double filteredDerivative = derivativeAlpha * derivative +
                (1.0 - derivativeAlpha) * _lastDerivative;
            double cutoff = Math.Max(0.05, MinCutoff + Beta * Math.Abs(filteredDerivative));
            double alpha = Alpha(dt, cutoff);
            double output = alpha * value + (1.0 - alpha) * _lastOutput;

            _lastRaw = value;
            _lastOutput = output;
            _lastDerivative = filteredDerivative;
            _lastTicks = timestampTicks;
            return output;
        }

        static double Alpha(double dt, double cutoff)
        {
            // tau = 1 / (2*pi*cutoff).  This is the discrete low-pass
            // coefficient for the elapsed time, not a frame-count EMA.
            double tau = 1.0 / (2.0 * Math.PI * Math.Max(0.05, cutoff));
            return dt / (dt + tau);
        }

        static double FiniteOr(double value, double fallback)
        {
            return double.IsNaN(value) || double.IsInfinity(value) ? fallback : value;
        }
    }
}
