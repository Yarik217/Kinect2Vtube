using System;

namespace KinectVTuber.Engine {
    // Exponential moving average smoother with:
    //  - configurable alpha (attack / symmetric coefficient),
    //  - optional ASYMMETRIC speed: fast attack (target rising), slow release (target falling),
    //  - dead zone with re-normalization of the remaining range,
    //  - per-channel clamp [MinValue, MaxValue].
    // Deterministic, no allocations after construction (all state in fields).
    public sealed class Smoother {
        // --- public tuning parameters (defaults are sane) ---
        public double Alpha = 0.35;         // attack coefficient, 0..1 (bigger = snappier)
        public double ReleaseAlpha = 0.12;  // release coefficient, 0..1 (smaller = slower decay)
        public double DeadZone = 0.02;      // |v| <= DeadZone maps to 0, rest re-normalized
        public double MinValue = 0.0;
        public double MaxValue = 1.0;
        public bool Asymmetric = false;     // true: use ReleaseAlpha when value < current

        double _value;
        bool _initialized;
        long _lastMs = -1;

        public double Value { get { return _value; } }
        public bool IsInitialized { get { return _initialized; } }

        public void SetAlpha(double alpha) { Alpha = ClampParam(alpha, 0.001, 1.0); }

        public void SetReleaseAlpha(double alpha) { ReleaseAlpha = ClampParam(alpha, 0.001, 1.0); }

        public void SetDeadZone(double deadZone) { DeadZone = ClampParam(deadZone, 0.0, 0.99); }

        public void SetLimits(double min, double max) {
            if (max <= min) return;
            MinValue = min;
            MaxValue = max;
        }

        public void Reset() {
            _initialized = false;
            _value = 0.0;
            _lastMs = -1;
        }

        // Seed internal state without producing output (e.g. after loading calibration).
        public void Seed(double value) {
            _value = Clamp(value);
            _initialized = true;
        }

        // Feed a raw sample; returns the smoothed, dead-zoned, clamped value.
        // nowMs: frame-rate independent alpha (borrowed from MC Skin VTuber
        // Studio, 19.12.2026): Alpha defined per 33 ms frame and scaled by dt,
        // so behaviour does not depend on capture rate; identical at 30 fps.
        public double Process(double value, long nowMs) {
            if (double.IsNaN(value)) value = _value;
            if (!_initialized) {
                _value = Clamp(value);
                _initialized = true;
                _lastMs = nowMs;
                // The first sample is an output sample too: do not bypass the
                // dead zone just because the EMA has no previous value.
                return ApplyDeadZone(_value);
            }

            double a = Alpha;
            if (Asymmetric && value < _value) a = ReleaseAlpha; // falling target -> slow release
            if (_lastMs >= 0 && nowMs > _lastMs) {
                double dt = (nowMs - _lastMs) / 33.33;
                if (dt > 0.0) a = 1.0 - Math.Pow(1.0 - a, dt);
            }
            _lastMs = nowMs;

            _value = _value + (value - _value) * a;

            return ApplyDeadZone(_value);
        }

        double ApplyDeadZone(double value) {
            // Dead zone with re-normalization of the remaining range.
            double v = value;
            double sign = v < 0.0 ? -1.0 : 1.0;
            double av = v < 0.0 ? -v : v;
            if (av <= DeadZone) {
                v = 0.0;
            } else {
                double span = 1.0 - DeadZone;
                if (span <= 0.0) span = 1.0;
                v = sign * ((av - DeadZone) / span);
            }
            return Clamp(v);
        }

        double Clamp(double v) {
            if (v < MinValue) return MinValue;
            if (v > MaxValue) return MaxValue;
            return v;
        }

        static double ClampParam(double v, double lo, double hi) {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
