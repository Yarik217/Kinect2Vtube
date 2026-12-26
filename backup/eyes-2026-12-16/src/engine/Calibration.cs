using System;
using System.Globalization;
using System.IO;
using System.Text;
using KinectVTuber.Capture;

namespace KinectVTuber.Engine {
    // Neutral-face calibration.
    //
    // Collection layout (channel indices):
    //   0..16  raw AnimWeights (same order as FaceShapeAnimations enum)
    //   17     YawDeg, 18 PitchDeg, 19 RollDeg
    //
    // Baseline flow:
    //   BeginBaseline(frames) -> Update(FaceInput) per frame -> when enough frames are
    //   collected, IsReady=true and Offsets[] hold the per-channel neutral average.
    //   Optional per-channel gains (UseGains=true): gain = 1 / (max-min observed during
    //   baseline) to normalize amplitude; default coefficient is 1.0 (gains disabled).
    //
    // Persistence: simple line-based key=value text format, no external JSON libs.
    public sealed class Calibration {
        public const int WeightChannelCount = 17;
        public const int YawIndex = 17;
        public const int PitchIndex = 18;
        public const int RollIndex = 19;
        public const int ChannelCount = 20; // 17 weights + 3 head angles
        public const int DefaultBaselineFrames = 90;

        // Neutral base subtracted from every channel before normalization.
        public readonly double[] Offsets = new double[ChannelCount];
        // Per-channel amplitude normalization coefficients (default 1.0).
        public readonly double[] Gains = new double[ChannelCount];

        // When true, Finish() derives gains from observed baseline ranges.
        public bool UseGains = false;

        // Калибровка глаз (этап 2): нейтральный шум и насыщение полного закрытия.
        // Движок использует их как окно закрытия на глаз вместо глобальных констант.
        public double EyeNoiseL, EyeNoiseR;   // max веса eyeClosed во время baseline
        public double EyeFullL, EyeFullR;     // max веса eyeClosed при полном закрытии

        bool _eyeCapturing;
        int _eyeFrames, _eyeTarget;
        double _eyeMaxL, _eyeMaxR;
        // Аудит W-4: состояние меняется из потока Kinect/пайплайна и читается/мутируется
        // из UI (TuneForm.CalibTick) — сериализуем переходы состояний одним локом.
        readonly object _sync = new object();

        public bool EyeCapturing { get { return _eyeCapturing; } }
        public double EyeMaxL { get { return _eyeMaxL; } }
        public double EyeMaxR { get { return _eyeMaxR; } }

        // True когда данные этапа 2 существуют и могут вести окно глаз движка.
        public bool EyeCalibrationReady {
            get { return EyeFullL > 0.05 && EyeFullR > 0.05; }
        }

        public void BeginEyeCapture(int frames) {
            lock (_sync) {
                if (frames < 1) frames = 1;
                _eyeTarget = frames;
                _eyeFrames = 0;
                _eyeMaxL = 0.0;
                _eyeMaxR = 0.0;
                _eyeCapturing = true;
            }
        }

        public void UpdateEye(FaceInput input) {
            UpdateEyeLocked(input);
        }

        public bool IsCalibrating { get; private set; }
        public bool IsReady { get; private set; }
        public int CollectedFrames { get; private set; }
        public int TargetFrames { get; private set; }

        double[] _sums = new double[ChannelCount];
        double[] _mins = new double[ChannelCount];
        double[] _maxs = new double[ChannelCount];
        // Буфера весов глаз за baseline: шум берётся p90-перцентилем, а не максимумом
        // (естественные моргания на нейтральном baseline — выбросы, максимум их впускал).
        double[] _eyeBufL;
        double[] _eyeBufR;
        int _eyeIdx;

        public Calibration() {
            TargetFrames = DefaultBaselineFrames;
            ResetGains();
        }

        // Start collecting a new baseline. Previous calibration stays active
        // (IsReady unchanged) until the new one completes.
        public void BeginBaseline(int frames) {
            lock (_sync) {
                if (frames < 1) frames = 1;
                TargetFrames = frames;
                CollectedFrames = 0;
                for (int i = 0; i < ChannelCount; i++) {
                    _sums[i] = 0.0;
                    _mins[i] = double.MaxValue;
                    _maxs[i] = double.MinValue;
                }
                _eyeBufL = new double[frames];
                _eyeBufR = new double[frames];
                _eyeIdx = 0;
                IsCalibrating = true;
            }
        }

        // Accumulate one raw frame. Called by BlendshapeEngine.Process every frame.
        public void Update(FaceInput input) {
            if (input == null || !input.FaceTracked) return; // пустые кадры в baseline не считаем
            // GUI-калибровка идёт поверх живого конвейера: Process вызывает Update
            // каждый кадр, поэтому этап 2 глаз обрабатывается здесь же.
            lock (_sync) {
                if (_eyeCapturing) { UpdateEyeLocked(input); return; }
                UpdateLocked(input);
            }
        }

        private void UpdateEyeLocked(FaceInput input) {
            if (input == null || !input.FaceTracked) return;
            lock (_sync) {
                if (!_eyeCapturing) return;
                float[] w = input.AnimWeights;
                double vl = (w != null && w.Length > 11) ? w[11] : 0.0;
                double vr = (w != null && w.Length > 12) ? w[12] : 0.0;
                if (vl > _eyeMaxL) _eyeMaxL = vl;
                if (vr > _eyeMaxR) _eyeMaxR = vr;
                _eyeFrames++;
                if (_eyeFrames >= _eyeTarget) {
                    EyeFullL = _eyeMaxL;
                    EyeFullR = _eyeMaxR;
                    _eyeCapturing = false;
                }
            }
        }

        private void UpdateLocked(FaceInput input) {
            if (!IsCalibrating) return;

            float[] w = input.AnimWeights;
            for (int i = 0; i < WeightChannelCount; i++) {
                double v = (w != null && i < w.Length) ? w[i] : 0.0;
                Accumulate(v, i);
            }
            if (_eyeIdx < TargetFrames) {
                _eyeBufL[_eyeIdx] = (w != null && w.Length > 11) ? w[11] : 0.0;
                _eyeBufR[_eyeIdx] = (w != null && w.Length > 12) ? w[12] : 0.0;
                _eyeIdx++;
            }
            Accumulate(input.YawDeg, YawIndex);
            Accumulate(input.PitchDeg, PitchIndex);
            Accumulate(input.RollDeg, RollIndex);

            CollectedFrames++;
            if (CollectedFrames >= TargetFrames) Finish();
        }

        void Accumulate(double v, int index) {
            if (double.IsNaN(v)) v = 0.0;
            _sums[index] += v;
            if (v < _mins[index]) _mins[index] = v;
            if (v > _maxs[index]) _maxs[index] = v;
        }

        void Finish() {
            int n = CollectedFrames;
            if (n < 1) n = 1;
            for (int i = 0; i < ChannelCount; i++) {
                Offsets[i] = _sums[i] / n;
                if (UseGains) {
                    double range = _maxs[i] - _mins[i];
                    Gains[i] = range > 1e-4 ? 1.0 / range : 1.0;
                } else {
                    Gains[i] = 1.0;
                }
            }
            // Нейтральный шум глаз = p90-перцентиль весов за baseline (моргания отсекаются).
            EyeNoiseL = Percentile(_eyeBufL, _eyeIdx, 0.9);
            EyeNoiseR = Percentile(_eyeBufR, _eyeIdx, 0.9);
            IsCalibrating = false;
            IsReady = true;
        }

        static double Percentile(double[] buf, int n, double p) {
            if (n <= 0) return 0.0;
            Array.Sort(buf, 0, n);
            int idx = (int)(p * (n - 1));
            if (idx < 0) idx = 0;
            if (idx > n - 1) idx = n - 1;
            return buf[idx];
        }

        public double GetOffset(int channel) {
            if (channel < 0 || channel >= ChannelCount) return 0.0;
            return Offsets[channel];
        }

        public double GetGain(int channel) {
            if (channel < 0 || channel >= ChannelCount) return 1.0;
            return Gains[channel];
        }

        // Drop all calibration data (back to "no calibration, offsets = 0").
        public void Reset() {
            for (int i = 0; i < ChannelCount; i++) {
                Offsets[i] = 0.0;
                Gains[i] = 1.0;
            }
            EyeNoiseL = EyeNoiseR = EyeFullL = EyeFullR = 0.0;
            IsCalibrating = false;
            IsReady = false;
            CollectedFrames = 0;
        }

        void ResetGains() {
            for (int i = 0; i < ChannelCount; i++) Gains[i] = 1.0;
        }

        // --- persistence: line-based key=value, '#' comments ---

        public void Save(string path) {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# KinectVTuber face calibration");
            sb.AppendLine("TargetFrames=" + TargetFrames.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("IsReady=" + (IsReady ? "1" : "0"));
            sb.AppendLine("UseGains=" + (UseGains ? "1" : "0"));
            for (int i = 0; i < ChannelCount; i++) {
                sb.AppendLine("offset." + i.ToString(CultureInfo.InvariantCulture) + "=" +
                    Offsets[i].ToString("R", CultureInfo.InvariantCulture));
            }
            for (int i = 0; i < ChannelCount; i++) {
                sb.AppendLine("gain." + i.ToString(CultureInfo.InvariantCulture) + "=" +
                    Gains[i].ToString("R", CultureInfo.InvariantCulture));
            }
            sb.AppendLine("eyeNoise.L=" + EyeNoiseL.ToString("R", CultureInfo.InvariantCulture));
            sb.AppendLine("eyeNoise.R=" + EyeNoiseR.ToString("R", CultureInfo.InvariantCulture));
            sb.AppendLine("eyeFull.L=" + EyeFullL.ToString("R", CultureInfo.InvariantCulture));
            sb.AppendLine("eyeFull.R=" + EyeFullR.ToString("R", CultureInfo.InvariantCulture));
            File.WriteAllText(path, sb.ToString());
        }

        // Returns true on success. Missing/invalid file -> false, state untouched.
        public bool Load(string path) {
            string[] lines;
            try {
                lines = File.ReadAllLines(path);
            } catch (Exception) {
                return false;
            }

            double[] newOffsets = (double[])Offsets.Clone();
            double[] newGains = (double[])Gains.Clone();
            double newEyeNoiseL = EyeNoiseL, newEyeNoiseR = EyeNoiseR;
            double newEyeFullL = EyeFullL, newEyeFullR = EyeFullR;
            bool seenOffsets = false;
            int target = TargetFrames;

            for (int li = 0; li < lines.Length; li++) {
                string line = lines[li].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                double num;

                if (key == "TargetFrames") {
                    int t;
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out t) && t >= 1) target = t;
                } else if (key.StartsWith("offset.")) {
                    int idx = ParseIndex(key, 7);
                    if (idx >= 0 && idx < ChannelCount &&
                        double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) {
                        newOffsets[idx] = num;
                        seenOffsets = true;
                    }
                } else if (key.StartsWith("gain.")) {
                    int idx = ParseIndex(key, 5);
                    if (idx >= 0 && idx < ChannelCount &&
                        double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) {
                        newGains[idx] = num;
                    }
                } else if (key.StartsWith("eyeNoise.") || key.StartsWith("eyeFull.")) {
                    bool isFull = key.StartsWith("eyeFull.");
                    char side = key[key.Length - 1];
                    if ((side == 'L' || side == 'R') &&
                        double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) {
                        if (isFull) { if (side == 'L') newEyeFullL = num; else newEyeFullR = num; }
                        else { if (side == 'L') newEyeNoiseL = num; else newEyeNoiseR = num; }
                    }
                }
            }

            if (!seenOffsets) return false;

            for (int i = 0; i < ChannelCount; i++) {
                Offsets[i] = newOffsets[i];
                Gains[i] = newGains[i];
            }
            EyeNoiseL = newEyeNoiseL;
            EyeNoiseR = newEyeNoiseR;
            EyeFullL = newEyeFullL;
            EyeFullR = newEyeFullR;
            TargetFrames = target;
            // Loaded data is a complete baseline: make it active immediately.
            IsCalibrating = false;
            IsReady = true;
            return true;
        }

        static int ParseIndex(string key, int prefixLength) {
            int idx;
            if (int.TryParse(key.Substring(prefixLength), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out idx)) {
                return idx;
            }
            return -1;
        }
    }
}
