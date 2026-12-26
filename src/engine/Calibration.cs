using System;
using System.Collections.Generic;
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
        public const int HeadChannelCount = 3; // separate HeadX/Y/Z baseline
        public const int DefaultBaselineFrames = 90;

        // Neutral base subtracted from every channel before normalization.
        public readonly double[] Offsets = new double[ChannelCount];
        // Per-channel amplitude normalization coefficients (default 1.0).
        public readonly double[] Gains = new double[ChannelCount];
        // Independent camera-space HeadX/Y/Z baseline.  These fields are
        // optional in persistence so old 20-channel files remain loadable.
        public readonly double[] headOffset = new double[HeadChannelCount];
        public readonly double[] headGain = new double[HeadChannelCount];
        public double[] HeadOffsets { get { return headOffset; } }
        public double[] HeadGains { get { return headGain; } }

        // Аудит W-4: состояние меняется из потока Kinect/пайплайна и читается/мутируется
        // из UI (TuneForm.CalibTick) — сериализуем переходы состояний одним локом.
        readonly object _sync = new object();

        bool _useGains;
        bool _isCalibrating;
        bool _isReady;
        int _collectedFrames;
        int _targetFrames;
        bool _baselineInvalid;
        bool _headCalibrating;
        bool _headReady;
        bool _headBaselineInvalid;
        int _headCollectedFrames;
        int _headTargetFrames;

        double[] _sums = new double[ChannelCount];
        double[] _mins = new double[ChannelCount];
        double[] _maxs = new double[ChannelCount];
        readonly List<double>[] _eyeSamples = new List<double>[ChannelCount];
        double[] _headSums = new double[HeadChannelCount];
        double[] _headMins = new double[HeadChannelCount];
        double[] _headMaxs = new double[HeadChannelCount];

        // UseGains is a property so UI/pipeline writes are serialized with loads,
        // baseline completion, and snapshots taken by BlendshapeEngine.
        public bool UseGains {
            get { lock (_sync) { return _useGains; } }
            set { lock (_sync) { _useGains = value; } }
        }

        public bool IsCalibrating { get { lock (_sync) { return _isCalibrating; } } }
        public bool IsReady { get { lock (_sync) { return _isReady; } } }
        public int CollectedFrames { get { lock (_sync) { return _collectedFrames; } } }
        public int TargetFrames { get { lock (_sync) { return _targetFrames; } } }
        public bool HeadCalibrationReady { get { lock (_sync) { return _headReady; } } }
        public bool IsHeadCalibrating { get { lock (_sync) { return _headCalibrating; } } }
        public int HeadCollectedFrames { get { lock (_sync) { return _headCollectedFrames; } } }
        public int HeadTargetFrames { get { lock (_sync) { return _headTargetFrames; } } }

        public Calibration() {
            _targetFrames = DefaultBaselineFrames;
            _headTargetFrames = DefaultBaselineFrames;
            ResetGainsLocked();
            ResetHeadGainsLocked();
            ClearHeadAccumulatorsLocked();
        }

        // Start collecting a new baseline. Previous calibration stays active
        // (IsReady unchanged) until the new one completes.
        public void BeginBaseline(int frames) {
            lock (_sync) {
                if (frames < 1) frames = 1;
                _targetFrames = frames;
                _collectedFrames = 0;
                _baselineInvalid = false;
                ClearAccumulatorsLocked();
                _isCalibrating = true;
                // A new full calibration collects the independent head
                // baseline as well.  The previous head calibration remains
                // active until this new one finishes.
                BeginHeadBaselineLocked(frames);
            }
        }

        // Start only the HeadX/Y/Z baseline.  Update(FaceInput) feeds both
        // active collection phases; the regular 20-channel baseline is untouched.
        public void BeginHeadBaseline(int frames) {
            lock (_sync) { BeginHeadBaselineLocked(frames); }
        }

        void BeginHeadBaselineLocked(int frames) {
            if (frames < 1) frames = 1;
            _headTargetFrames = frames;
            _headCollectedFrames = 0;
            _headBaselineInvalid = false;
            ClearHeadAccumulatorsLocked();
            _headCalibrating = true;
        }

        // Cancel only the collection phase. Offsets, gains, UseGains and a
        // previously completed IsReady calibration are deliberately retained.
        public void CancelBaseline() {
            lock (_sync) {
                if (_isCalibrating) {
                    _isCalibrating = false;
                    _collectedFrames = 0;
                    _baselineInvalid = false;
                    ClearAccumulatorsLocked();
                }
                if (_headCalibrating) {
                    _headCalibrating = false;
                    _headCollectedFrames = 0;
                    _headBaselineInvalid = false;
                    ClearHeadAccumulatorsLocked();
                }
            }
        }

        // Accumulate one raw frame. Called by BlendshapeEngine.Process every frame.
        public void Update(FaceInput input) {
            if (input == null || !input.FaceTracked) return; // пустые кадры в baseline не считаем
            // GUI-калибровка идёт поверх живого конвейера: Process вызывает Update
            // каждый кадр, поэтому этап 2 глаз обрабатывается здесь же.
            lock (_sync) {
                UpdateLocked(input);
            }
        }

        private void UpdateLocked(FaceInput input) {
            if (_isCalibrating) UpdateRegularLocked(input);
            if (_headCalibrating) UpdateHeadLocked(input);
        }

        private void UpdateRegularLocked(FaceInput input) {

            float[] w = input.AnimWeights;
            for (int i = 0; i < WeightChannelCount; i++) {
                // A missing weight is not a valid baseline sample.  In
                // particular, do not turn a partial frame into a zero baseline.
                if (w == null || i >= w.Length) {
                    _baselineInvalid = true;
                    continue;
                }
                Accumulate(w[i], i);
            }
            Accumulate(input.YawDeg, YawIndex);
            Accumulate(input.PitchDeg, PitchIndex);
            Accumulate(input.RollDeg, RollIndex);

            _collectedFrames++;
            if (_collectedFrames >= _targetFrames) FinishLocked();
        }

        void Accumulate(double v, int index) {
            if (double.IsNaN(v) || double.IsInfinity(v)) {
                _baselineInvalid = true;
                return;
            }
            _sums[index] += v;
            if (index == 11 || index == 12)
            {
                if (_eyeSamples[index] == null) _eyeSamples[index] = new List<double>();
                _eyeSamples[index].Add(v);
            }
            if (v < _mins[index]) _mins[index] = v;
            if (v > _maxs[index]) _maxs[index] = v;
        }

        void FinishLocked() {
            int n = _collectedFrames;
            if (_baselineInvalid || n < 1) {
                // Keep the previous valid calibration intact if this baseline
                // was incomplete or contained non-finite samples.
                _isCalibrating = false;
                _baselineInvalid = false;
                return;
            }

            // Build a complete replacement off to the side.  A failure partway
            // through must not leave a mixture of old and new calibration data.
            double[] newOffsets = new double[ChannelCount];
            double[] newGains = new double[ChannelCount];
            for (int i = 0; i < ChannelCount; i++) {
                double offset;
                if ((i == 11 || i == 12) && _eyeSamples[i] != null && _eyeSamples[i].Count > 0)
                {
                    // Моргания и неполное открытие не должны поднимать нейтральный
                    // offset глаз: используем нижний 20-й перцентиль raw weights.
                    List<double> samples = _eyeSamples[i];
                    samples.Sort();
                    int sampleIndex = (int)((samples.Count - 1) * 0.20);
                    offset = samples[sampleIndex];
                }
                else
                {
                    offset = _sums[i] / n;
                }
                if (!IsFinite(offset)) {
                    _isCalibrating = false;
                    _baselineInvalid = false;
                    return;
                }
                double gain = 1.0;
                if (_useGains) {
                    double range = _maxs[i] - _mins[i];
                    if (!IsFinite(range) || range < 0.0) {
                        _isCalibrating = false;
                        _baselineInvalid = false;
                        return;
                    }
                    if (range > 1e-4) {
                        gain = 1.0 / range;
                        if (!IsFinite(gain) || gain <= 0.0) {
                            _isCalibrating = false;
                            _baselineInvalid = false;
                            return;
                        }
                    }
                }
                newOffsets[i] = offset;
                newGains[i] = gain;
            }

            for (int i = 0; i < ChannelCount; i++) {
                Offsets[i] = newOffsets[i];
                Gains[i] = newGains[i];
            }
            _isCalibrating = false;
            _isReady = true;
            _baselineInvalid = false;
        }

        void UpdateHeadLocked(FaceInput input) {
            if (!_headCalibrating) return;
            AccumulateHead(input.HeadX, 0);
            AccumulateHead(input.HeadY, 1);
            AccumulateHead(input.HeadZ, 2);
            _headCollectedFrames++;
            if (_headCollectedFrames >= _headTargetFrames) FinishHeadLocked();
        }

        void AccumulateHead(double value, int index) {
            if (!IsFinite(value)) {
                _headBaselineInvalid = true;
                return;
            }
            _headSums[index] += value;
            if (value < _headMins[index]) _headMins[index] = value;
            if (value > _headMaxs[index]) _headMaxs[index] = value;
        }

        void FinishHeadLocked() {
            int n = _headCollectedFrames;
            if (_headBaselineInvalid || n < 1) {
                // As with the regular baseline, retain the previous valid
                // head calibration if this collection is not usable.
                _headCalibrating = false;
                _headBaselineInvalid = false;
                return;
            }

            double[] newOffsets = new double[HeadChannelCount];
            double[] newGains = new double[HeadChannelCount];
            for (int i = 0; i < HeadChannelCount; i++) {
                double offset = _headSums[i] / n;
                double range = _headMaxs[i] - _headMins[i];
                if (!IsFinite(offset) || !IsFinite(range) || range < 0.0) {
                    _headCalibrating = false;
                    _headBaselineInvalid = false;
                    return;
                }
                double gain = 1.0;
                if (_useGains && range > 1e-4) gain = 1.0 / range;
                if (!IsFinite(gain) || gain <= 0.0) {
                    _headCalibrating = false;
                    _headBaselineInvalid = false;
                    return;
                }
                newOffsets[i] = offset;
                newGains[i] = gain;
            }
            for (int i = 0; i < HeadChannelCount; i++) {
                headOffset[i] = newOffsets[i];
                headGain[i] = newGains[i];
            }
            _headCalibrating = false;
            _headReady = true;
            _headBaselineInvalid = false;
        }

        public double GetOffset(int channel) {
            if (channel < 0 || channel >= ChannelCount) return 0.0;
            lock (_sync) { return Offsets[channel]; }
        }

        public double GetGain(int channel) {
            if (channel < 0 || channel >= ChannelCount) return 1.0;
            lock (_sync) { return Gains[channel]; }
        }

        // Copy a consistent calibration snapshot into caller-owned arrays.  The
        // engine uses this instead of reading IsReady, Offsets and Gains in
        // separate locks while another thread can finish or load a baseline.
        internal void GetSnapshot(double[] offsets, double[] gains, out bool isReady, out bool useGains,
            double[] headOffsets, double[] headGains, out bool headReady) {
            if (offsets == null) throw new ArgumentNullException("offsets");
            if (gains == null) throw new ArgumentNullException("gains");
            if (headOffsets == null) throw new ArgumentNullException("headOffsets");
            if (headGains == null) throw new ArgumentNullException("headGains");
            if (offsets.Length < ChannelCount || gains.Length < ChannelCount)
                throw new ArgumentException("Calibration snapshot arrays are too small");
            if (headOffsets.Length < HeadChannelCount || headGains.Length < HeadChannelCount)
                throw new ArgumentException("Head calibration snapshot arrays are too small");
            lock (_sync) {
                for (int i = 0; i < ChannelCount; i++) {
                    offsets[i] = Offsets[i];
                    gains[i] = Gains[i];
                }
                for (int i = 0; i < HeadChannelCount; i++) {
                    headOffsets[i] = headOffset[i];
                    headGains[i] = headGain[i];
                }
                isReady = _isReady;
                useGains = _useGains;
                headReady = _headReady;
            }
        }

        // Drop all calibration data (back to "no calibration, offsets = 0").
        public void Reset() {
            lock (_sync) {
                for (int i = 0; i < ChannelCount; i++) {
                    Offsets[i] = 0.0;
                    Gains[i] = 1.0;
                }
                for (int i = 0; i < HeadChannelCount; i++) {
                    headOffset[i] = 0.0;
                    headGain[i] = 1.0;
                }
                _isCalibrating = false;
                _isReady = false;
                _collectedFrames = 0;
                _baselineInvalid = false;
                _headCalibrating = false;
                _headReady = false;
                _headCollectedFrames = 0;
                _headBaselineInvalid = false;
                ClearAccumulatorsLocked();
                ClearHeadAccumulatorsLocked();
            }
        }

        void ResetGainsLocked() {
            for (int i = 0; i < ChannelCount; i++) Gains[i] = 1.0;
        }

        void ClearAccumulatorsLocked() {
            for (int i = 0; i < ChannelCount; i++) {
                _sums[i] = 0.0;
                _mins[i] = double.MaxValue;
                _maxs[i] = double.MinValue;
                if ((i == 11 || i == 12) && _eyeSamples[i] != null) _eyeSamples[i].Clear();
            }
        }

        void ResetHeadGainsLocked() {
            for (int i = 0; i < HeadChannelCount; i++) headGain[i] = 1.0;
        }

        void ClearHeadAccumulatorsLocked() {
            for (int i = 0; i < HeadChannelCount; i++) {
                _headSums[i] = 0.0;
                _headMins[i] = double.MaxValue;
                _headMaxs[i] = double.MinValue;
            }
        }

        static bool IsFinite(double value) {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        // --- persistence: line-based key=value, '#' comments ---

        public void Save(string path) {
            double[] offsets;
            double[] gains;
            double[] headOffsets;
            double[] headGains;
            bool isReady;
            bool useGains;
            bool headReady;
            int target;
            int headTarget;
            lock (_sync) {
                offsets = (double[])Offsets.Clone();
                gains = (double[])Gains.Clone();
                headOffsets = (double[])headOffset.Clone();
                headGains = (double[])headGain.Clone();
                isReady = _isReady;
                useGains = _useGains;
                headReady = _headReady;
                target = _targetFrames;
                headTarget = _headTargetFrames;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# KinectVTuber face calibration");
            sb.AppendLine("TargetFrames=" + target.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("IsReady=" + (isReady ? "1" : "0"));
            sb.AppendLine("UseGains=" + (useGains ? "1" : "0"));
            sb.AppendLine("HeadTargetFrames=" + headTarget.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("HeadCalibrationReady=" + (headReady ? "1" : "0"));
            for (int i = 0; i < ChannelCount; i++) {
                sb.AppendLine("offset." + i.ToString(CultureInfo.InvariantCulture) + "=" +
                    offsets[i].ToString("R", CultureInfo.InvariantCulture));
            }
            for (int i = 0; i < ChannelCount; i++) {
                sb.AppendLine("gain." + i.ToString(CultureInfo.InvariantCulture) + "=" +
                    gains[i].ToString("R", CultureInfo.InvariantCulture));
            }
            for (int i = 0; i < HeadChannelCount; i++) {
                sb.AppendLine("headOffset." + i.ToString(CultureInfo.InvariantCulture) + "=" +
                    headOffsets[i].ToString("R", CultureInfo.InvariantCulture));
                sb.AppendLine("headGain." + i.ToString(CultureInfo.InvariantCulture) + "=" +
                    headGains[i].ToString("R", CultureInfo.InvariantCulture));
            }
            File.WriteAllText(path, sb.ToString());
        }

        // Returns true on success. Missing/invalid/partial/non-finite files ->
        // false with all calibration state (including both flags) untouched.
        // IsReady and UseGains are read from the file; an unready but complete
        // snapshot is loaded as unready and is never implicitly activated.
        public bool Load(string path) {
            string[] lines;
            try {
                lines = File.ReadAllLines(path);
            } catch (Exception) {
                return false;
            }

            double[] newOffsets = new double[ChannelCount];
            double[] newGains = new double[ChannelCount];
            double[] newHeadOffsets = new double[HeadChannelCount];
            double[] newHeadGains = new double[HeadChannelCount];
            bool[] seenOffsets = new bool[ChannelCount];
            bool[] seenGains = new bool[ChannelCount];
            bool[] seenHeadOffsets = new bool[HeadChannelCount];
            bool[] seenHeadGains = new bool[HeadChannelCount];
            bool seenIsReady = false;
            bool seenUseGains = false;
            bool seenTarget = false;
            bool seenHeadReady = false;
            bool seenHeadTarget = false;
            bool newIsReady = false;
            bool newUseGains = false;
            bool newHeadReady = false;
            int target;
            int headTarget;
            lock (_sync) {
                target = _targetFrames;
                headTarget = _headTargetFrames;
            }
            for (int i = 0; i < HeadChannelCount; i++) newHeadGains[i] = 1.0;

            for (int li = 0; li < lines.Length; li++) {
                string line = lines[li].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) return false;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();

                if (key == "TargetFrames") {
                    int t;
                    if (seenTarget || !int.TryParse(val, NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out t) || t < 1) return false;
                    target = t;
                    seenTarget = true;
                } else if (key == "IsReady") {
                    if (seenIsReady || !TryParseFlag(val, out newIsReady)) return false;
                    seenIsReady = true;
                } else if (key == "UseGains") {
                    if (seenUseGains || !TryParseFlag(val, out newUseGains)) return false;
                    seenUseGains = true;
                } else if (key == "HeadTargetFrames") {
                    int t;
                    if (seenHeadTarget || !int.TryParse(val, NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out t) || t < 1) return false;
                    headTarget = t;
                    seenHeadTarget = true;
                } else if (key == "HeadCalibrationReady" || key == "IsHeadReady" || key == "HeadReady") {
                    if (seenHeadReady || !TryParseFlag(val, out newHeadReady)) return false;
                    seenHeadReady = true;
                } else if (key.StartsWith("offset.")) {
                    int idx = ParseIndex(key, 7);
                    double num;
                    if (idx < 0 || idx >= ChannelCount || seenOffsets[idx] ||
                        !double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num) ||
                        !IsFinite(num)) return false;
                    newOffsets[idx] = num;
                    seenOffsets[idx] = true;
                } else if (key.StartsWith("gain.")) {
                    int idx = ParseIndex(key, 5);
                    double num;
                    if (idx < 0 || idx >= ChannelCount || seenGains[idx] ||
                        !double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num) ||
                        !IsFinite(num)) return false;
                    newGains[idx] = num;
                    seenGains[idx] = true;
                } else if (key.StartsWith("headOffset.") || key.StartsWith("HeadOffset.")) {
                    int idx = ParseIndex(key, 11);
                    double num;
                    if (idx < 0 || idx >= HeadChannelCount || seenHeadOffsets[idx] ||
                        !double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num) ||
                        !IsFinite(num)) return false;
                    newHeadOffsets[idx] = num;
                    seenHeadOffsets[idx] = true;
                } else if (key.StartsWith("headGain.") || key.StartsWith("HeadGain.")) {
                    int idx = ParseIndex(key, 9);
                    double num;
                    if (idx < 0 || idx >= HeadChannelCount || seenHeadGains[idx] ||
                        !double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out num) ||
                        !IsFinite(num)) return false;
                    newHeadGains[idx] = num;
                    seenHeadGains[idx] = true;
                }
                // Unknown keys are ignored for forward compatibility (for
                // example eyeNoise/eyeFull keys in older calibration files).
            }

            // A saved calibration is complete only when both flags and every
            // channel value are present.  Never activate a partial file.
            if (!seenIsReady || !seenUseGains) return false;
            for (int i = 0; i < ChannelCount; i++) {
                if (!seenOffsets[i] || !seenGains[i]) return false;
            }

            // Head data is optional only for legacy files with no head keys at
            // all.  If any head key is present, require the readiness flag and
            // all six finite values, including for an explicitly unready snapshot.
            bool anyHeadValues = false;
            int headValueCount = 0;
            for (int i = 0; i < HeadChannelCount; i++) {
                if (seenHeadOffsets[i]) { anyHeadValues = true; headValueCount++; }
                if (seenHeadGains[i]) { anyHeadValues = true; headValueCount++; }
            }
            bool anyHeadMetadata = seenHeadReady || seenHeadTarget || anyHeadValues;
            if (anyHeadMetadata) {
                if (!seenHeadReady || headValueCount != HeadChannelCount * 2) return false;
            } else {
                newHeadReady = false;
            }
            if (!seenHeadTarget) headTarget = target;

            lock (_sync) {
                for (int i = 0; i < ChannelCount; i++) {
                    Offsets[i] = newOffsets[i];
                    Gains[i] = newGains[i];
                }
                for (int i = 0; i < HeadChannelCount; i++) {
                    if (headValueCount == HeadChannelCount * 2) {
                        headOffset[i] = newHeadOffsets[i];
                        headGain[i] = newHeadGains[i];
                    } else {
                        headOffset[i] = 0.0;
                        headGain[i] = 1.0;
                    }
                }
                _targetFrames = target;
                _headTargetFrames = headTarget;
                _useGains = newUseGains;
                _isReady = newIsReady;
                _isCalibrating = false;
                _collectedFrames = 0;
                _baselineInvalid = false;
                _headReady = anyHeadMetadata && newHeadReady &&
                    headValueCount == HeadChannelCount * 2;
                _headCalibrating = false;
                _headCollectedFrames = 0;
                _headBaselineInvalid = false;
                ClearAccumulatorsLocked();
                ClearHeadAccumulatorsLocked();
            }
            return true;
        }

        static bool TryParseFlag(string value, out bool result) {
            if (value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) {
                result = true;
                return true;
            }
            if (value == "0" || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)) {
                result = false;
                return true;
            }
            result = false;
            return false;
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
