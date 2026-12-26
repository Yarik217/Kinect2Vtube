using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using KinectVTuber.Engine;

namespace KinectVTuber.Capture
{
    // Processed RGB values are kept separate from the raw wire result.  The
    // eye latch in RgbFaceClient still consumes the raw blink scores, while
    // this object supplies smooth values for the renderer and custom mappings.
    public sealed class RgbTrackingSample
    {
        public bool ExpressionValid;
        public double BlinkL, BlinkR;
        public double BrowL, BrowR;
        public double BrowAngleL, BrowAngleR, BrowFormL, BrowFormR;
        public double GazeX, GazeY;
        public double MouthOpen, MouthSmile;
        public double MouthPress, MouthShrug, MouthUpperUp, MouthLowerDown;

        public bool HeadValid;
        public double HeadYawDeg, HeadPitchDeg, HeadRollDeg;

        // Normalized body-position channels in [-1, 1].  They are deliberately
        // separate from metric Kinect HeadX/Y/Z positions.
        public bool BodyPositionValid;
        public double BodyPosX, BodyPosY, BodyPosZ;

        public static RgbTrackingSample Interpolate(
            RgbTrackingSample a, RgbTrackingSample b, double fraction)
        {
            if (a == null) return b;
            if (b == null) return a;
            fraction = Clamp(fraction, 0.0, 1.0);
            RgbTrackingSample result = new RgbTrackingSample();
            result.ExpressionValid = a.ExpressionValid && b.ExpressionValid;
            result.BlinkL = Lerp(a.BlinkL, b.BlinkL, fraction);
            result.BlinkR = Lerp(a.BlinkR, b.BlinkR, fraction);
            result.BrowL = Lerp(a.BrowL, b.BrowL, fraction);
            result.BrowR = Lerp(a.BrowR, b.BrowR, fraction);
            result.BrowAngleL = Lerp(a.BrowAngleL, b.BrowAngleL, fraction);
            result.BrowAngleR = Lerp(a.BrowAngleR, b.BrowAngleR, fraction);
            result.BrowFormL = Lerp(a.BrowFormL, b.BrowFormL, fraction);
            result.BrowFormR = Lerp(a.BrowFormR, b.BrowFormR, fraction);
            result.GazeX = Lerp(a.GazeX, b.GazeX, fraction);
            result.GazeY = Lerp(a.GazeY, b.GazeY, fraction);
            result.MouthOpen = Lerp(a.MouthOpen, b.MouthOpen, fraction);
            result.MouthSmile = Lerp(a.MouthSmile, b.MouthSmile, fraction);
            result.MouthPress = Lerp(a.MouthPress, b.MouthPress, fraction);
            result.MouthShrug = Lerp(a.MouthShrug, b.MouthShrug, fraction);
            result.MouthUpperUp = Lerp(a.MouthUpperUp, b.MouthUpperUp, fraction);
            result.MouthLowerDown = Lerp(a.MouthLowerDown, b.MouthLowerDown, fraction);
            result.HeadValid = a.HeadValid && b.HeadValid;
            result.HeadYawDeg = Lerp(a.HeadYawDeg, b.HeadYawDeg, fraction);
            result.HeadPitchDeg = Lerp(a.HeadPitchDeg, b.HeadPitchDeg, fraction);
            result.HeadRollDeg = Lerp(a.HeadRollDeg, b.HeadRollDeg, fraction);
            result.BodyPositionValid = a.BodyPositionValid && b.BodyPositionValid;
            result.BodyPosX = Lerp(a.BodyPosX, b.BodyPosX, fraction);
            result.BodyPosY = Lerp(a.BodyPosY, b.BodyPosY, fraction);
            result.BodyPosZ = Lerp(a.BodyPosZ, b.BodyPosZ, fraction);
            return result;
        }

        static double Lerp(double a, double b, double t)
        {
            return a + (b - a) * t;
        }

        static double Clamp(double value, double min, double max)
        {
            if (double.IsNaN(value)) return min;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }

    // Clean-room RGB tracking state: neutral calibration, coordinate mapping,
    // and independent adaptive filters for each output channel family.
    public sealed class RgbTrackingProcessor
    {
        enum ChannelKind { Normal, Fast, Slow, Heavy, Moderate }

        readonly Dictionary<string, OneEuroFilter> _filters =
            new Dictionary<string, OneEuroFilter>(StringComparer.Ordinal);

        bool _hasCalibration;
        bool _calibrateRequested;
        int _calibrationTarget = 1;
        int _calibrationCollected;
        double _calSumYaw, _calSumPitch, _calSumRoll;
        double _calSumX, _calSumY, _calSumZ;
        double _calYaw, _calPitch, _calRoll;
        double _calX, _calY, _calZ;

        public bool MirrorLR = true;
        public double HeadSensitivity = 1.0;
        public double Smoothing = 0.35;
        public bool MatrixHeadEnabled = true;
        public bool MatrixPositionEnabled = true;

        public bool CalibrationReady { get { return _hasCalibration; } }
        public bool CalibrationRequested { get { return _calibrateRequested; } }
        public bool CalibrationActive { get { return _calibrateRequested; } }
        public int CalibrationCollected { get { return _calibrationCollected; } }
        public int CalibrationTarget { get { return _calibrationTarget; } }

        public void Calibrate()
        {
            BeginCalibration(1);
        }

        public void BeginCalibration(int frames)
        {
            if (frames < 1) frames = 1;
            _calibrateRequested = true;
            _calibrationTarget = frames;
            _calibrationCollected = 0;
            ClearCalibrationSums();
        }

        public void CancelCalibration()
        {
            _calibrateRequested = false;
            _calibrationCollected = 0;
            ClearCalibrationSums();
        }

        public void SaveCalibration(string path)
        {
            if (path == null) throw new ArgumentNullException("path");
            if (!_hasCalibration) throw new InvalidOperationException("RGB calibration is not ready");
            CultureInfo ci = CultureInfo.InvariantCulture;
            File.WriteAllLines(path, new string[]
            {
                "# KinectVTuber RGB neutral calibration",
                "Yaw=" + _calYaw.ToString("R", ci),
                "Pitch=" + _calPitch.ToString("R", ci),
                "Roll=" + _calRoll.ToString("R", ci),
                "X=" + _calX.ToString("R", ci),
                "Y=" + _calY.ToString("R", ci),
                "Z=" + _calZ.ToString("R", ci)
            });
        }

        public bool LoadCalibration(string path)
        {
            if (path == null) return false;
            try
            {
                Dictionary<string, double> values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int equals = line.IndexOf('=');
                    if (equals <= 0) return false;
                    string key = line.Substring(0, equals).Trim();
                    double value;
                    if (!double.TryParse(line.Substring(equals + 1).Trim(), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out value) ||
                        double.IsNaN(value) || double.IsInfinity(value)) return false;
                    values[key] = value;
                }
                string[] required = { "Yaw", "Pitch", "Roll", "X", "Y", "Z" };
                foreach (string key in required)
                    if (!values.ContainsKey(key)) return false;
                _calYaw = values["Yaw"];
                _calPitch = values["Pitch"];
                _calRoll = values["Roll"];
                _calX = values["X"];
                _calY = values["Y"];
                _calZ = values["Z"];
                if (Math.Abs(_calZ) < 1e-6) _calZ = -40.0;
                _hasCalibration = true;
                CancelCalibration();
                ResetFilters();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void ResetFilters()
        {
            foreach (KeyValuePair<string, OneEuroFilter> pair in _filters)
                pair.Value.Reset();
        }

        public void Reset()
        {
            ResetFilters();
            _hasCalibration = false;
            CancelCalibration();
            _calibrationTarget = 1;
            _calYaw = _calPitch = _calRoll = 0.0;
            _calX = _calY = _calZ = 0.0;
        }

        void ClearCalibrationSums()
        {
            _calSumYaw = _calSumPitch = _calSumRoll = 0.0;
            _calSumX = _calSumY = _calSumZ = 0.0;
        }

        public RgbTrackingSample Process(RgbFrameResult result)
        {
            if (result == null || !result.FaceFound)
            {
                ResetFilters();
                return null;
            }

            long ticks = result.RelativeTicks;
            RgbTrackingSample sample = new RgbTrackingSample();
            sample.ExpressionValid = true;
            sample.BlinkL = Filter("blinkL", result.BlinkL, ChannelKind.Fast, ticks);
            sample.BlinkR = Filter("blinkR", result.BlinkR, ChannelKind.Fast, ticks);
            sample.BrowL = Filter("browL", result.BrowL, ChannelKind.Normal, ticks);
            sample.BrowR = Filter("browR", result.BrowR, ChannelKind.Normal, ticks);
            sample.BrowAngleL = Filter("browAngleL", result.BrowAngleL, ChannelKind.Normal, ticks);
            sample.BrowAngleR = Filter("browAngleR", result.BrowAngleR, ChannelKind.Normal, ticks);
            sample.BrowFormL = Filter("browFormL", result.BrowFormL, ChannelKind.Normal, ticks);
            sample.BrowFormR = Filter("browFormR", result.BrowFormR, ChannelKind.Normal, ticks);
            sample.GazeX = Filter("gazeX", result.GazeX, ChannelKind.Fast, ticks);
            sample.GazeY = Filter("gazeY", result.GazeY, ChannelKind.Fast, ticks);
            sample.MouthOpen = Filter("mouthOpen", result.Jaw, ChannelKind.Fast, ticks);
            sample.MouthSmile = Filter("mouthSmile", result.Smile, ChannelKind.Fast, ticks);
            sample.MouthPress = Filter("mouthPress", result.MouthPress, ChannelKind.Heavy, ticks);
            sample.MouthShrug = Filter("mouthShrug", result.MouthShrug, ChannelKind.Heavy, ticks);
            sample.MouthUpperUp = Filter("mouthUpperUp", result.MouthUpperUp, ChannelKind.Moderate, ticks);
            sample.MouthLowerDown = Filter("mouthLowerDown", result.MouthLowerDown, ChannelKind.Moderate, ticks);

            if (!MatrixHeadEnabled)
            {
                CancelCalibration();
                return sample;
            }
            if (!result.HeadMatrixValid) return sample;

            bool resetForCalibration = false;
            if (_calibrateRequested)
            {
                AccumulateCalibration(result);
                if (_calibrationCollected < _calibrationTarget)
                {
                    // Keep the previous baseline active while a multi-frame
                    // neutral baseline is being collected.
                    if (!_hasCalibration) CaptureCalibration(result);
                }
                else
                {
                    FinishCalibration();
                    resetForCalibration = true;
                }
            }
            else if (!_hasCalibration)
            {
                CaptureCalibration(result);
                resetForCalibration = true;
            }

            if (resetForCalibration)
            {
                ResetFilters();
                // Re-seed expression filters after a calibration so a neutral
                // pose does not inherit a velocity from the previous pose.
                sample.BlinkL = Filter("blinkL", result.BlinkL, ChannelKind.Fast, ticks);
                sample.BlinkR = Filter("blinkR", result.BlinkR, ChannelKind.Fast, ticks);
                sample.BrowL = Filter("browL", result.BrowL, ChannelKind.Normal, ticks);
                sample.BrowR = Filter("browR", result.BrowR, ChannelKind.Normal, ticks);
                sample.BrowAngleL = Filter("browAngleL", result.BrowAngleL, ChannelKind.Normal, ticks);
                sample.BrowAngleR = Filter("browAngleR", result.BrowAngleR, ChannelKind.Normal, ticks);
                sample.BrowFormL = Filter("browFormL", result.BrowFormL, ChannelKind.Normal, ticks);
                sample.BrowFormR = Filter("browFormR", result.BrowFormR, ChannelKind.Normal, ticks);
                sample.GazeX = Filter("gazeX", result.GazeX, ChannelKind.Fast, ticks);
                sample.GazeY = Filter("gazeY", result.GazeY, ChannelKind.Fast, ticks);
                sample.MouthOpen = Filter("mouthOpen", result.Jaw, ChannelKind.Fast, ticks);
                sample.MouthSmile = Filter("mouthSmile", result.Smile, ChannelKind.Fast, ticks);
                sample.MouthPress = Filter("mouthPress", result.MouthPress, ChannelKind.Heavy, ticks);
                sample.MouthShrug = Filter("mouthShrug", result.MouthShrug, ChannelKind.Heavy, ticks);
                sample.MouthUpperUp = Filter("mouthUpperUp", result.MouthUpperUp, ChannelKind.Moderate, ticks);
                sample.MouthLowerDown = Filter("mouthLowerDown", result.MouthLowerDown, ChannelKind.Moderate, ticks);
            }

            double yaw = WrapAngle(result.HeadYawDeg - _calYaw) * 1.18 *
                Sensitivity() * (MirrorLR ? -1.0 : 1.0);
            double pitch = -WrapAngle(result.HeadPitchDeg - _calPitch) * 1.28 * Sensitivity();
            double roll = WrapAngle(result.HeadRollDeg - _calRoll) * 1.08 *
                Sensitivity() * (MirrorLR ? 1.0 : -1.0);
            yaw = Clamp(yaw, -30.0, 30.0);
            pitch = Clamp(pitch, -30.0, 30.0);
            roll = Clamp(roll, -30.0, 30.0);

            sample.HeadValid = true;
            sample.HeadYawDeg = Filter("headYaw", yaw, ChannelKind.Normal, ticks);
            sample.HeadPitchDeg = Filter("headPitch", pitch, ChannelKind.Normal, ticks);
            sample.HeadRollDeg = Filter("headRoll", roll, ChannelKind.Normal, ticks);

            if (MatrixPositionEnabled && !double.IsNaN(result.HeadZ) &&
                !double.IsInfinity(result.HeadZ) && Math.Abs(result.HeadZ) > 1e-6)
            {
                double x, y, z;
                if (TryBodyPosition(result.HeadX, result.HeadY, result.HeadZ,
                    yaw, out x, out y, out z))
                {
                    sample.BodyPositionValid = true;
                    sample.BodyPosX = Filter("bodyX", x, ChannelKind.Slow, ticks);
                    sample.BodyPosY = Filter("bodyY", y, ChannelKind.Slow, ticks);
                    sample.BodyPosZ = Filter("bodyZ", z, ChannelKind.Slow, ticks);
                }
            }
            return sample;
        }

        void AccumulateCalibration(RgbFrameResult result)
        {
            _calSumYaw += FiniteOr(result.HeadYawDeg, 0.0);
            _calSumPitch += FiniteOr(result.HeadPitchDeg, 0.0);
            _calSumRoll += FiniteOr(result.HeadRollDeg, 0.0);
            _calSumX += FiniteOr(result.HeadX, 0.0);
            _calSumY += FiniteOr(result.HeadY, 0.0);
            _calSumZ += FiniteOr(result.HeadZ, -40.0);
            _calibrationCollected++;
        }

        void FinishCalibration()
        {
            int count = _calibrationCollected;
            if (count < 1)
            {
                CancelCalibration();
                return;
            }
            _calYaw = _calSumYaw / count;
            _calPitch = _calSumPitch / count;
            _calRoll = _calSumRoll / count;
            _calX = _calSumX / count;
            _calY = _calSumY / count;
            _calZ = _calSumZ / count;
            if (Math.Abs(_calZ) < 1e-6) _calZ = -40.0;
            _hasCalibration = true;
            _calibrateRequested = false;
            _calibrationCollected = 0;
            ClearCalibrationSums();
        }

        void CaptureCalibration(RgbFrameResult result)
        {
            _calYaw = FiniteOr(result.HeadYawDeg, 0.0);
            _calPitch = FiniteOr(result.HeadPitchDeg, 0.0);
            _calRoll = FiniteOr(result.HeadRollDeg, 0.0);
            _calX = FiniteOr(result.HeadX, 0.0);
            _calY = FiniteOr(result.HeadY, 0.0);
            _calZ = FiniteOr(result.HeadZ, -40.0);
            if (Math.Abs(_calZ) < 1e-6) _calZ = -40.0;
            _hasCalibration = true;
        }

        bool TryBodyPosition(double rawX, double rawY, double rawZ, double yaw,
            out double x, out double y, out double z)
        {
            x = y = z = 0.0;
            if (double.IsNaN(rawX) || double.IsInfinity(rawX) ||
                double.IsNaN(rawY) || double.IsInfinity(rawY)) return false;
            double calibrationDistance = Math.Max(15.0, Math.Abs(_calZ));
            double currentDistance = Math.Abs(FiniteOr(rawZ, _calZ));
            if (currentDistance < 1e-6) currentDistance = calibrationDistance;
            currentDistance = Math.Max(10.0, currentDistance);

            double sensitivity = Clamp(Sensitivity(), 0.25, 2.5);
            double sensitivityGain = 0.55 + 0.45 * sensitivity;
            double relativeX = ((rawX - _calX) / calibrationDistance) * (MirrorLR ? -1.0 : 1.0);
            double relativeY = (rawY - _calY) / calibrationDistance;
            double relativeZ = Math.Log(calibrationDistance / currentDistance);
            relativeX = Deadzone(relativeX, 0.025);
            relativeY = Deadzone(relativeY, 0.035);
            relativeZ = Deadzone(relativeZ, 0.035);

            double yawDamping = 1.0 - Math.Min(0.45,
                Math.Max(0.0, (Math.Abs(yaw) - 12.0) / 18.0) * 0.45);
            x = Clamp(Math.Tanh((relativeX / 0.24) * sensitivityGain), -1.0, 1.0);
            y = Clamp(Math.Tanh((relativeY / 0.20) * sensitivityGain), -1.0, 1.0);
            z = Clamp(Math.Tanh((relativeZ / 0.30) * sensitivityGain * yawDamping), -1.0, 1.0);
            return true;
        }

        double Filter(string name, double value, ChannelKind kind, long ticks)
        {
            OneEuroFilter filter;
            if (!_filters.TryGetValue(name, out filter))
            {
                filter = new OneEuroFilter();
                _filters.Add(name, filter);
            }
            double smoothing = Clamp(Smoothing, 0.0, 1.0);
            double baseCutoff = 0.65 + (1.0 - smoothing) * 3.8;
            double baseBeta = 0.02 + (1.0 - smoothing) * 0.14;
            double cutoff = baseCutoff;
            double beta = baseBeta;
            switch (kind)
            {
                case ChannelKind.Fast:
                    cutoff *= 1.65;
                    beta *= 1.8;
                    break;
                case ChannelKind.Slow:
                    cutoff *= 0.65;
                    beta *= 0.60;
                    break;
                case ChannelKind.Heavy:
                    cutoff *= 0.78;
                    beta *= 0.72;
                    break;
                case ChannelKind.Moderate:
                    cutoff *= 1.35;
                    beta *= 1.40;
                    break;
            }
            filter.SetParameters(cutoff, beta, Math.Max(0.5, cutoff * 0.8));
            return filter.Process(value, ticks);
        }

        double Sensitivity()
        {
            return Clamp(FiniteOr(HeadSensitivity, 1.0), 0.25, 2.5);
        }

        static double WrapAngle(double value)
        {
            value = FiniteOr(value, 0.0);
            while (value > 180.0) value -= 360.0;
            while (value < -180.0) value += 360.0;
            return value;
        }

        static double Deadzone(double value, double zone)
        {
            double magnitude = Math.Abs(value);
            if (magnitude <= zone) return 0.0;
            return (value < 0.0 ? -1.0 : 1.0) * (magnitude - zone);
        }

        static double FiniteOr(double value, double fallback)
        {
            return double.IsNaN(value) || double.IsInfinity(value) ? fallback : value;
        }

        static double Clamp(double value, double min, double max)
        {
            if (double.IsNaN(value)) return min;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
