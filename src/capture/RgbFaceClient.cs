using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using KinectVTuber.Vts;
using KinectVTuber.Engine;

namespace KinectVTuber.Capture
{
    public sealed class RgbFrame
    {
        public long Sequence;
        public long RelativeTicks;
        public byte[] Jpeg;
    }

    public sealed class RgbFrameResult
    {
        public long Sequence;
        public long RelativeTicks;
        public bool FaceFound;
        public double BlinkL, BlinkR, BrowL, BrowR, GazeX, GazeY, Jaw, Smile;
        public double MouthPress, MouthShrug, MouthUpperUp, MouthLowerDown;
        public bool HasPoseData, HasHandData;
        public bool PoseFound, HandFoundL, HandFoundR, BothHandsFound;
        public double HandDistance, HandLeftOpen, HandRightOpen;
        public double HandLeftAngleX, HandLeftAngleZ, HandRightAngleX, HandRightAngleZ;
        public double ArmUpperLeftY, ArmLowerLeftX, ArmUpperRightY, ArmLowerRightX;
        public bool HasHeadData, HeadMatrixValid;
        public double HeadYawDeg, HeadPitchDeg, HeadRollDeg;
        public double HeadX, HeadY, HeadZ;
        public double BrowAngleL, BrowAngleR, BrowFormL, BrowFormR;
        public double BrowOuterUpL, BrowOuterUpR, BrowInnerUp, BrowDownL, BrowDownR;
        public RgbTrackingSample Tracking;
    }

    // Asynchronous JPEG client for the Python MediaPipe sidecar.
    // IR remains the fallback whenever RGB results are absent or stale.
    public sealed class RgbFaceClient : IDisposable
    {
        readonly object _sync = new object();
        readonly Queue<RgbFrame> _queue = new Queue<RgbFrame>();
        readonly Dictionary<long, RgbFrameResult> _results = new Dictionary<long, RgbFrameResult>();
        readonly RgbTrackingProcessor _tracking = new RgbTrackingProcessor();
        Thread _worker;
        TcpClient _client;
        TcpClient _connectingClient;
        NetworkStream _stream;
        volatile bool _stop;
        long _sequence;
        long _nextConnectMs;
        long _resultCount;
        long _applyCount;
        long _duplicateCount;
        long _interpolatedCount;
        double _lastBlinkL, _lastBlinkR;
        bool _lastFaceFound;
        bool _rgbLatchedL, _rgbLatchedR;
        long _rgbBelowMsL, _rgbBelowMsR;
        long _rgbLastResultTicks;
        RgbFrameResult _lastGoodResult;
        RgbTrackingSample _lastAppliedTracking;
        long _lastAppliedInputTicks;
        bool _hasAppliedTracking;
        bool _lastPoseFound, _lastHandFoundL, _lastHandFoundR;
        double _lastArmUpperLeftY, _lastHandLeftOpen;
        public bool LastPoseFound { get { lock (_sync) return _lastPoseFound; } }
        public bool LastHandFoundL { get { lock (_sync) return _lastHandFoundL; } }
        public bool LastHandFoundR { get { lock (_sync) return _lastHandFoundR; } }
        public double LastArmUpperLeftY { get { lock (_sync) return _lastArmUpperLeftY; } }
        public double LastHandLeftOpen { get { lock (_sync) return _lastHandLeftOpen; } }
        public double LastBlinkL { get { lock (_sync) return _lastBlinkL; } }
        public double LastBlinkR { get { lock (_sync) return _lastBlinkR; } }
        public bool LastFaceFound { get { lock (_sync) return _lastFaceFound; } }
        public bool LastLatchedL { get { lock (_sync) return _rgbLatchedL; } }
        public bool LastLatchedR { get { lock (_sync) return _rgbLatchedR; } }
        public long ResultCount { get { return Interlocked.Read(ref _resultCount); } }
        public long ApplyCount { get { return Interlocked.Read(ref _applyCount); } }
        public long DuplicateCount { get { return Interlocked.Read(ref _duplicateCount); } }
        public long InterpolatedCount { get { return Interlocked.Read(ref _interpolatedCount); } }

        public bool MirrorLR
        {
            get { lock (_sync) return _tracking.MirrorLR; }
            set { lock (_sync) _tracking.MirrorLR = value; }
        }
        public double HeadSensitivity
        {
            get { lock (_sync) return _tracking.HeadSensitivity; }
            set { lock (_sync) _tracking.HeadSensitivity = value; }
        }
        public double RgbSmoothing
        {
            get { lock (_sync) return _tracking.Smoothing; }
            set { lock (_sync) _tracking.Smoothing = value; }
        }
        public bool MatrixHeadEnabled
        {
            get { lock (_sync) return _tracking.MatrixHeadEnabled; }
            set { lock (_sync) _tracking.MatrixHeadEnabled = value; }
        }
        public bool MatrixPositionEnabled
        {
            get { lock (_sync) return _tracking.MatrixPositionEnabled; }
            set { lock (_sync) _tracking.MatrixPositionEnabled = value; }
        }
        public bool CalibrationReady { get { lock (_sync) return _tracking.CalibrationReady; } }
        public bool CalibrationActive { get { lock (_sync) return _tracking.CalibrationActive; } }
        public int CalibrationCollected { get { lock (_sync) return _tracking.CalibrationCollected; } }
        public int CalibrationTarget { get { lock (_sync) return _tracking.CalibrationTarget; } }

        // Calibrate fresh matrix detections as the neutral RGB pose.
        // The existing Kinect baseline is intentionally left untouched.
        public void Calibrate()
        {
            lock (_sync) _tracking.Calibrate();
        }

        public void Calibrate(int frames)
        {
            lock (_sync) _tracking.BeginCalibration(frames);
        }

        public void CancelCalibration()
        {
            lock (_sync) _tracking.CancelCalibration();
        }

        public void SaveCalibration(string path)
        {
            lock (_sync) _tracking.SaveCalibration(path);
        }

        public bool LoadCalibration(string path)
        {
            lock (_sync) return _tracking.LoadCalibration(path);
        }

        public string Host = "127.0.0.1";
        public int Port = 47683;
        public double BlinkThreshold = 0.45;
        public double LidOpen = 0.30;
        // Retained for compatibility with older probes; signed RGB brow
        // channels now use the direct 0.5 +/- browY conversion instead.
        public double BrowGain = 2.5;
        public double HandOpenGain = 2.0;
        public double ArmGain = 1.0;

        public void Start()
        {
            lock (_sync)
            {
                if (_worker != null) return;
                _stop = false;
                _worker = new Thread(Worker);
                _worker.IsBackground = true;
                _worker.Name = "KinectVTuber RGB sidecar";
                _worker.Start();
            }
        }

        public void Enqueue(RgbFrame frame)
        {
            if (frame == null || frame.Jpeg == null || _stop) return;
            lock (_sync)
            {
                if (frame.Sequence == 0) frame.Sequence = ++_sequence;
                // Keep only the newest two frames: RGB is a enhancement, not a second IR pipeline.
                while (_queue.Count >= 2) _queue.Dequeue();
                _queue.Enqueue(frame);
            }
        }

        void Worker()
        {
            while (!_stop)
            {
                RgbFrame frame = null;
                lock (_sync)
                {
                    if (_queue.Count > 0) frame = _queue.Dequeue();
                }
                if (frame == null)
                {
                    Thread.Sleep(20);
                    continue;
                }
                try
                {
                    if (!EnsureConnected()) continue;
                    string header = "{\"sequence\":" + frame.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        ",\"relativeTicks\":" + frame.RelativeTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        ",\"length\":" + frame.Jpeg.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}\n";
                    byte[] headerBytes = Encoding.UTF8.GetBytes(header);
                    _stream.Write(headerBytes, 0, headerBytes.Length);
                    _stream.Write(frame.Jpeg, 0, frame.Jpeg.Length);
                    _stream.Flush();
                    string line = ReadLine(_stream);
                    if (line == null) throw new IOException("RGB sidecar closed the connection");
                    RgbFrameResult result = ParseResult(line);
                    result.Sequence = frame.Sequence;
                    result.RelativeTicks = frame.RelativeTicks;
                    lock (_sync)
                    {
                        // A repeated Kinect timestamp is the same captured frame,
                        // not a new detection.  Do not let it refresh filters or
                        // overwrite a result needed for interpolation.
                        if (frame.RelativeTicks != 0 && _results.ContainsKey(frame.RelativeTicks))
                        {
                            Interlocked.Increment(ref _duplicateCount);
                            continue;
                        }
                        if (result.FaceFound) result.Tracking = _tracking.Process(result);
                        else _tracking.ResetFilters();
                        _lastBlinkL = result.BlinkL;
                        _lastBlinkR = result.BlinkR;
                        _lastFaceFound = result.FaceFound;
                        _lastPoseFound = result.PoseFound;
                        _lastHandFoundL = result.HandFoundL;
                        _lastHandFoundR = result.HandFoundR;
                        _lastArmUpperLeftY = result.ArmUpperLeftY;
                        _lastHandLeftOpen = result.HandLeftOpen;
                        if (result.FaceFound) _lastGoodResult = result;
                        _results[frame.RelativeTicks] = result;
                        PruneLocked(frame.RelativeTicks);
                    }
                    Interlocked.Increment(ref _resultCount);
                }
                catch
                {
                    lock (_sync) { CloseClientLocked(); }
                }
            }
        }

        bool EnsureConnected()
        {
            lock (_sync)
            {
                if (_stop) return false;
                if (_client != null && _client.Connected && _stream != null) return true;
                long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                if (now < _nextConnectMs) return false;
                CloseClientLocked();
            }
            TcpClient client = null;
            IAsyncResult connectResult = null;
            try
            {
                client = new TcpClient();
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;
                lock (_sync)
                {
                    if (_stop)
                    {
                        client.Close();
                        return false;
                    }
                    _connectingClient = client;
                }

                // Do not hold _sync while connecting: UI calibration, HUD and
                // Dispose must remain responsive even if the host is unreachable.
                connectResult = client.BeginConnect(Host, Port, null, null);
                if (!connectResult.AsyncWaitHandle.WaitOne(3000))
                    throw new TimeoutException("RGB sidecar connect timed out");
                client.EndConnect(connectResult);
                NetworkStream stream = client.GetStream();
                stream.ReadTimeout = 3000;
                stream.WriteTimeout = 3000;
                lock (_sync)
                {
                    _connectingClient = null;
                    if (_stop)
                    {
                        client.Close();
                        return false;
                    }
                    _client = client;
                    _stream = stream;
                    _nextConnectMs = 0;
                }
                return true;
            }
            catch
            {
                try { if (client != null) client.Close(); } catch { }
                lock (_sync)
                {
                    if (Object.ReferenceEquals(_connectingClient, client)) _connectingClient = null;
                    _nextConnectMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond + 1000;
                }
                return false;
            }
            finally
            {
                if (connectResult != null)
                {
                    try { connectResult.AsyncWaitHandle.Close(); } catch { }
                }
                lock (_sync)
                {
                    if (Object.ReferenceEquals(_connectingClient, client)) _connectingClient = null;
                }
            }
        }

        static string ReadLine(NetworkStream stream)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                while (true)
                {
                    int value = stream.ReadByte();
                    if (value < 0) return null;
                    if (value == '\n') break;
                    if (value != '\r') ms.WriteByte((byte)value);
                    if (ms.Length > 65536) throw new IOException("RGB sidecar response too large");
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static long GetInt64(JsonValue obj, string name)
        {
            JsonValue value = obj[name];
            return value == null ? 0L : (long)value.AsDouble();
        }

        static RgbFrameResult ParseResult(string line)
        {
            JsonValue root = JsonValue.Parse(line);
            RgbFrameResult result = new RgbFrameResult();
            result.Sequence = GetInt64(root, "sequence");
            result.RelativeTicks = GetInt64(root, "relativeTicks");
            result.FaceFound = root.GetBool("faceFound", false);
            result.BlinkL = root.GetDouble("blinkL", 0.0);
            result.BlinkR = root.GetDouble("blinkR", 0.0);
            result.BrowL = root.GetDouble("browL", 0.0);
            result.BrowR = root.GetDouble("browR", 0.0);
            result.GazeX = root.GetDouble("gazeX", 0.0);
            result.GazeY = root.GetDouble("gazeY", 0.0);
            result.Jaw = root.GetDouble("jaw", 0.0);
            result.Smile = root.GetDouble("smile", 0.0);
            result.MouthPress = root.GetDouble("mouthPress", 0.0);
            result.MouthShrug = root.GetDouble("mouthShrug", 0.0);
            result.MouthUpperUp = root.GetDouble("mouthUpperUp", 0.0);
            result.MouthLowerDown = root.GetDouble("mouthLowerDown", 0.0);
            result.HasPoseData = root["poseFound"] != null || root["poseLandmarks"] != null;
            result.HasHandData = root["handFoundL"] != null || root["handFoundR"] != null || root["handLeftOpen"] != null;
            result.PoseFound = root.GetBool("poseFound", false);
            result.HandFoundL = root.GetBool("handFoundL", false);
            result.HandFoundR = root.GetBool("handFoundR", false);
            result.BothHandsFound = root.GetBool("bothHandsFound", false);
            result.HandDistance = root.GetDouble("handDistance", 0.0);
            result.HandLeftOpen = root.GetDouble("handLeftOpen", 0.0);
            result.HandRightOpen = root.GetDouble("handRightOpen", 0.0);
            result.HandLeftAngleX = root.GetDouble("handLeftAngleX", 0.0);
            result.HandLeftAngleZ = root.GetDouble("handLeftAngleZ", 0.0);
            result.HandRightAngleX = root.GetDouble("handRightAngleX", 0.0);
            result.HandRightAngleZ = root.GetDouble("handRightAngleZ", 0.0);
            result.ArmUpperLeftY = root.GetDouble("armUpperLeftY", 0.0);
            result.ArmLowerLeftX = root.GetDouble("armLowerLeftX", 0.0);
            result.ArmUpperRightY = root.GetDouble("armUpperRightY", 0.0);
            result.ArmLowerRightX = root.GetDouble("armLowerRightX", 0.0);
            result.HasHeadData = root["headMatrixValid"] != null || root["headYawDeg"] != null ||
                root["headPitchDeg"] != null || root["headRollDeg"] != null ||
                root["headX"] != null || root["headY"] != null || root["headZ"] != null;
            result.HeadMatrixValid = root.GetBool("headMatrixValid", false);
            result.HeadYawDeg = root.GetDouble("headYawDeg", 0.0);
            result.HeadPitchDeg = root.GetDouble("headPitchDeg", 0.0);
            result.HeadRollDeg = root.GetDouble("headRollDeg", 0.0);
            result.HeadX = root.GetDouble("headX", 0.0);
            result.HeadY = root.GetDouble("headY", 0.0);
            result.HeadZ = root.GetDouble("headZ", 0.0);
            result.BrowAngleL = root.GetDouble("browAngleL", 0.0);
            result.BrowAngleR = root.GetDouble("browAngleR", 0.0);
            result.BrowFormL = root.GetDouble("browFormL", 0.0);
            result.BrowFormR = root.GetDouble("browFormR", 0.0);
            result.BrowOuterUpL = root.GetDouble("browOuterUpL", 0.0);
            result.BrowOuterUpR = root.GetDouble("browOuterUpR", 0.0);
            result.BrowInnerUp = root.GetDouble("browInnerUp", 0.0);
            result.BrowDownL = root.GetDouble("browDownL", 0.0);
            result.BrowDownR = root.GetDouble("browDownR", 0.0);
            return result;
        }

        void PruneLocked(long newestRelativeTicks)
        {
            long cutoff = newestRelativeTicks - TimeSpan.FromSeconds(5).Ticks;
            List<long> remove = new List<long>();
            foreach (KeyValuePair<long, RgbFrameResult> pair in _results)
                if (pair.Key < cutoff) remove.Add(pair.Key);
            foreach (long key in remove) _results.Remove(key);
        }

        public void ApplyHandParameters(List<KeyValuePair<string, double>> list, FaceInput input)
        {
            if (list == null || input == null || input.RelativeTicks == 0) return;
            RgbFrameResult nearest = null;
            long best = long.MaxValue;
            lock (_sync)
            {
                foreach (KeyValuePair<long, RgbFrameResult> pair in _results)
                {
                    long diff = Math.Abs(pair.Key - input.RelativeTicks);
                    if (diff < best)
                    {
                        best = diff;
                        nearest = pair.Value;
                    }
                }
            }
            if (nearest == null || best > TimeSpan.FromMilliseconds(250).Ticks) return;
            if (nearest.HasHandData)
            {
                SetOrAdd(list, "HandLeftFound", nearest.HandFoundL ? 1.0 : 0.0);
                SetOrAdd(list, "HandRightFound", nearest.HandFoundR ? 1.0 : 0.0);
                SetOrAdd(list, "BothHandsFound", nearest.BothHandsFound ? 1.0 : 0.0);
                SetOrAdd(list, "HandDistance", nearest.HandDistance);
                if (nearest.HandFoundL)
                {
                    SetOrAdd(list, "HandLeftOpen", Clamp01(nearest.HandLeftOpen * HandOpenGain));
                    SetOrAdd(list, "HandLeftAngleX", nearest.HandLeftAngleX);
                    SetOrAdd(list, "HandLeftAngleZ", nearest.HandLeftAngleZ);
                }
                if (nearest.HandFoundR)
                {
                    SetOrAdd(list, "HandRightOpen", Clamp01(nearest.HandRightOpen * HandOpenGain));
                    SetOrAdd(list, "HandRightAngleX", nearest.HandRightAngleX);
                    SetOrAdd(list, "HandRightAngleZ", nearest.HandRightAngleZ);
                }
            }
            if (nearest.HasPoseData)
            {
                SetOrAdd(list, "MocopiUpperArmLeftAngleY", nearest.ArmUpperLeftY * ArmGain);
                SetOrAdd(list, "MocopiLowerArmLeftAngleX", nearest.ArmLowerLeftX * ArmGain);
                SetOrAdd(list, "MocopiUpperArmRightAngleY", nearest.ArmUpperRightY * ArmGain);
                SetOrAdd(list, "MocopiLowerArmRightAngleX", nearest.ArmLowerRightX * ArmGain);
            }
        }

        // The legacy BrowLower channels are useful for Kinect/emotion logic,
        // but their default VTS mapping is not a signed [-1,1] ARKit mapping.
        // Only entries originating from those default BrowLower channels are
        // adjusted. Custom channels and custom scale/offset/clamp stay intact.
        public void ApplyBrowParameters(KinectVTuber.ParameterMapping mapping,
            List<KeyValuePair<string, double>> list, FaceInput input)
        {
            if (mapping == null || mapping.Entries == null || list == null ||
                input == null || input.RelativeTicks == 0) return;
            RgbTrackingSample tracking = null;
            bool haveCached = false;
            lock (_sync)
            {
                if (_hasAppliedTracking && _lastAppliedInputTicks == input.RelativeTicks)
                {
                    tracking = _lastAppliedTracking;
                    haveCached = true;
                }
            }
            if (!haveCached)
            {
                RgbFrameResult nearest = null;
                long best = long.MaxValue;
                lock (_sync)
                {
                    foreach (KeyValuePair<long, RgbFrameResult> pair in _results)
                    {
                        long diff = Math.Abs(pair.Key - input.RelativeTicks);
                        if (diff < best)
                        {
                            best = diff;
                            nearest = pair.Value;
                        }
                    }
                }
                if (nearest == null || !nearest.FaceFound || best > TimeSpan.FromMilliseconds(250).Ticks)
                {
                    nearest = _lastGoodResult;
                    if (nearest == null ||
                        input.RelativeTicks - nearest.RelativeTicks > TimeSpan.FromSeconds(3).Ticks) return;
                }
                tracking = TrackingFor(input, nearest);
            }
            if (tracking == null || !tracking.ExpressionValid) return;

            // BuildParameterList emits one item per mapping entry, in the same
            // order. Update by index so duplicate/custom parameter IDs are not
            // accidentally overwritten by a different entry.
            int count = Math.Min(mapping.Entries.Count, list.Count);
            for (int i = 0; i < count; i++)
            {
                KinectVTuber.ParameterMapping.Entry entry = mapping.Entries[i];
                if (entry == null) continue;
                string channel = entry.Channel ?? "";
                bool defaultLeft = entry.Param == "BrowLeftY" && channel == "BrowLowerL" && entry.Func == "linear";
                bool defaultRight = entry.Param == "BrowRightY" && channel == "BrowLowerR" && entry.Func == "linear";
                bool defaultSingle = entry.Param == "Brows" &&
                    entry.Func == "avg" && channel == "BrowLowerL,BrowLowerR";
                if (!defaultLeft && !defaultRight && !defaultSingle) continue;

                double defaultScale = defaultSingle ? -0.42 : -1.0;
                double defaultOffset = defaultSingle ? 0.42 : 0.25;
                double percent = entry.Scale / defaultScale;
                if (double.IsNaN(percent) || double.IsInfinity(percent)) percent = entry.UiPercent / 100.0;
                if (percent > 3.0) percent = 3.0;
                if (percent < -3.0) percent = -3.0;
                double brow = defaultSingle ? (tracking.BrowL + tracking.BrowR) * 0.5 :
                    (defaultLeft ? tracking.BrowL : tracking.BrowR);
                double value = 0.5 + brow * 0.5 * percent + (entry.Offset - defaultOffset);
                value = Clamp(value, entry.ClampMin, entry.ClampMax);
                list[i] = new KeyValuePair<string, double>(entry.Param, value);
            }
        }

        static void SetOrAdd(List<KeyValuePair<string, double>> list, string key, double value)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Key == key)
                {
                    list[i] = new KeyValuePair<string, double>(key, value);
                    return;
                }
            }
            list.Add(new KeyValuePair<string, double>(key, value));
        }

        // Interpolate only between two real detections.  A gap larger than
        // 100 ms is held at the nearest sample instead of being stretched into
        // a long, laggy animation.
        RgbTrackingSample TrackingFor(FaceInput input, RgbFrameResult nearest)
        {
            if (nearest == null) return null;
            RgbTrackingSample fallback = nearest.Tracking;
            if (input == null) return fallback;
            RgbFrameResult lower = null, upper = null;
            lock (_sync)
            {
                foreach (KeyValuePair<long, RgbFrameResult> pair in _results)
                {
                    RgbFrameResult candidate = pair.Value;
                    if (candidate == null || !candidate.FaceFound || candidate.Tracking == null) continue;
                    long ticks = candidate.RelativeTicks;
                    if (ticks <= input.RelativeTicks &&
                        (lower == null || ticks > lower.RelativeTicks)) lower = candidate;
                    if (ticks >= input.RelativeTicks &&
                        (upper == null || ticks < upper.RelativeTicks)) upper = candidate;
                }
            }
            if (lower == null || upper == null || lower == upper) return fallback;
            // Never interpolate through a known face-loss sample.  Two good
            // endpoints do not make the intervening no-face frame disappear.
            lock (_sync)
            {
                foreach (KeyValuePair<long, RgbFrameResult> pair in _results)
                {
                    RgbFrameResult candidate = pair.Value;
                    if (candidate == null || candidate.FaceFound) continue;
                    long ticks = candidate.RelativeTicks;
                    if (ticks > lower.RelativeTicks && ticks < upper.RelativeTicks)
                        return fallback;
                }
            }
            long gap = upper.RelativeTicks - lower.RelativeTicks;
            if (gap <= 0 || gap > TimeSpan.FromMilliseconds(100).Ticks) return fallback;
            double fraction = (input.RelativeTicks - lower.RelativeTicks) / (double)gap;
            Interlocked.Increment(ref _interpolatedCount);
            return RgbTrackingSample.Interpolate(lower.Tracking, upper.Tracking, fraction);
        }

        void CacheAppliedTracking(FaceInput input, RgbTrackingSample tracking)
        {
            if (input == null) return;
            lock (_sync)
            {
                _lastAppliedTracking = tracking;
                _lastAppliedInputTicks = input.RelativeTicks;
                _hasAppliedTracking = true;
            }
        }

        void ApplyTrackingChannels(RgbFrameResult nearest, RgbTrackingSample tracking,
            ref FaceChannels channels)
        {
            if (tracking == null || !tracking.ExpressionValid)
            {
                // Compatibility with older sidecars that do not emit the new
                // fields: retain the original raw brow/gaze behavior.
                channels.BrowYL = nearest.BrowL;
                channels.BrowYR = nearest.BrowR;
                channels.BrowAngleL = nearest.BrowAngleL;
                channels.BrowAngleR = nearest.BrowAngleR;
                channels.BrowFormL = nearest.BrowFormL;
                channels.BrowFormR = nearest.BrowFormR;
                channels.BrowLowerL = Clamp01(0.5 - nearest.BrowL);
                channels.BrowLowerR = Clamp01(0.5 - nearest.BrowR);
                channels.GazeX = Clamp(nearest.GazeX, -1.0, 1.0);
                channels.GazeY = Clamp(nearest.GazeY, -1.0, 1.0);
                channels.MouthPress = Clamp01(nearest.MouthPress);
                channels.MouthShrug = Clamp01(nearest.MouthShrug);
                channels.MouthUpperUp = Clamp01(nearest.MouthUpperUp);
                channels.MouthLowerDown = Clamp01(nearest.MouthLowerDown);
                channels.BodyPositionValid = false;
                return;
            }

            channels.BrowYL = tracking.BrowL;
            channels.BrowYR = tracking.BrowR;
            channels.BrowAngleL = Clamp(tracking.BrowAngleL, -1.0, 1.0);
            channels.BrowAngleR = Clamp(tracking.BrowAngleR, -1.0, 1.0);
            channels.BrowFormL = Clamp(tracking.BrowFormL, -1.0, 1.0);
            channels.BrowFormR = Clamp(tracking.BrowFormR, -1.0, 1.0);
            // Legacy emotion channels use 0..1 lowerer semantics; convert the
            // signed ARKit brow Y without applying the old VTS transform twice.
            channels.BrowLowerL = Clamp01(0.5 - tracking.BrowL);
            channels.BrowLowerR = Clamp01(0.5 - tracking.BrowR);
            channels.GazeX = Clamp(tracking.GazeX, -1.0, 1.0);
            channels.GazeY = Clamp(tracking.GazeY, -1.0, 1.0);
            channels.MouthOpen = Clamp01(tracking.MouthOpen);
            channels.MouthSmile = Clamp01(tracking.MouthSmile);
            channels.MouthPress = Clamp01(tracking.MouthPress);
            channels.MouthShrug = Clamp01(tracking.MouthShrug);
            channels.MouthUpperUp = Clamp01(tracking.MouthUpperUp);
            channels.MouthLowerDown = Clamp01(tracking.MouthLowerDown);

            if (tracking.HeadValid)
            {
                channels.HeadYawDeg = tracking.HeadYawDeg;
                channels.HeadPitchDeg = tracking.HeadPitchDeg;
                channels.HeadRollDeg = tracking.HeadRollDeg;
            }
            channels.BodyPositionValid = tracking.BodyPositionValid;
            if (tracking.BodyPositionValid)
            {
                channels.BodyPosX = tracking.BodyPosX;
                channels.BodyPosY = tracking.BodyPosY;
                channels.BodyPosZ = tracking.BodyPosZ;
            }
        }

        void UpdateEyeHold(double blink, ref bool latched, ref long belowMs, long dt)
        {
            const double releaseThreshold = 0.25;
            long releaseMs = TimeSpan.FromMilliseconds(120).Ticks;
            if (latched)
            {
                if (blink >= releaseThreshold)
                {
                    belowMs = 0;
                }
                else
                {
                    belowMs += dt;
                    if (belowMs >= releaseMs)
                    {
                        latched = false;
                        belowMs = 0;
                    }
                }
            }
            else if (blink >= BlinkThreshold)
            {
                latched = true;
                belowMs = 0;
            }
        }

        public bool TryApply(FaceInput input, ref FaceChannels channels)
        {
            if (input == null || input.RelativeTicks == 0) return false;
            RgbFrameResult nearest = null;
            long best = long.MaxValue;
            lock (_sync)
            {
                foreach (KeyValuePair<long, RgbFrameResult> pair in _results)
                {
                    long diff = Math.Abs(pair.Key - input.RelativeTicks);
                    if (diff < best)
                    {
                        best = diff;
                        nearest = pair.Value;
                    }
                }
            }
            if (nearest == null || !nearest.FaceFound || best > TimeSpan.FromMilliseconds(250).Ticks)
            {
                if (_lastGoodResult == null) return false;
                if (input.RelativeTicks - _lastGoodResult.RelativeTicks > TimeSpan.FromSeconds(3).Ticks)
                {
                    _rgbLatchedL = _rgbLatchedR = false;
                    _rgbBelowMsL = _rgbBelowMsR = 0;
                    channels.EyeLOpen = 1.0;
                    channels.EyeROpen = 1.0;
                    CacheAppliedTracking(input, null);
                    return true;
                }
                // RGB result gaps must not fall back to the IR combined-eye pipeline.
                nearest = _lastGoodResult;
                RgbTrackingSample fallbackTracking = TrackingFor(input, nearest);
                double fallbackBlinkL = fallbackTracking != null ? fallbackTracking.BlinkL : nearest.BlinkL;
                double fallbackBlinkR = fallbackTracking != null ? fallbackTracking.BlinkR : nearest.BlinkR;
                channels.EyeLOpen = 1.0 - (_rgbLatchedL ? 1.0 : Lid(fallbackBlinkL));
                channels.EyeROpen = 1.0 - (_rgbLatchedR ? 1.0 : Lid(fallbackBlinkR));
                ApplyTrackingChannels(nearest, fallbackTracking, ref channels);
                CacheAppliedTracking(input, fallbackTracking);
                Interlocked.Increment(ref _applyCount);
                return true;
            }
            long resultTicks = nearest.RelativeTicks != 0 ? nearest.RelativeTicks : input.RelativeTicks;
            // A stale result must not be counted as a new detection on every
            // IR frame.  Advance the latch only for a strictly newer RGB
            // timestamp; otherwise reuse the current latch state.
            bool advanceEyeSample = _rgbLastResultTicks == 0
                ? resultTicks != 0
                : resultTicks > _rgbLastResultTicks;
            if (advanceEyeSample)
            {
                long dt = TimeSpan.FromMilliseconds(33).Ticks;
                if (_rgbLastResultTicks != 0)
                {
                    long elapsed = resultTicks - _rgbLastResultTicks;
                    if (elapsed > 0 && elapsed <= TimeSpan.FromMilliseconds(500).Ticks)
                        dt = elapsed;
                }
                UpdateEyeHold(nearest.BlinkL, ref _rgbLatchedL, ref _rgbBelowMsL, dt);
                UpdateEyeHold(nearest.BlinkR, ref _rgbLatchedR, ref _rgbBelowMsR, dt);
                _rgbLastResultTicks = resultTicks;
            }
            RgbTrackingSample tracking = TrackingFor(input, nearest);
            double blinkL = tracking != null ? tracking.BlinkL : nearest.BlinkL;
            double blinkR = tracking != null ? tracking.BlinkR : nearest.BlinkR;
            double lidL = _rgbLatchedL ? 1.0 : Lid(blinkL);
            double lidR = _rgbLatchedR ? 1.0 : Lid(blinkR);
            channels.EyeLOpen = 1.0 - lidL;
            channels.EyeROpen = 1.0 - lidR;
            ApplyTrackingChannels(nearest, tracking, ref channels);
            CacheAppliedTracking(input, tracking);
            Interlocked.Increment(ref _applyCount);
            return true;
        }

        double Lid(double value)
        {
            double span = BlinkThreshold - LidOpen;
            if (span <= 0.0) return Clamp01(1.0 - value);
            return Clamp01((value - LidOpen) / span);
        }

        static double Clamp01(double value) { return Clamp(value, 0.0, 1.0); }
        static double Clamp(double value, double min, double max)
        {
            if (double.IsNaN(value)) return min;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        void CloseClientLocked()
        {
            try { if (_stream != null) _stream.Close(); } catch { }
            try { if (_client != null) _client.Close(); } catch { }
            try { if (_connectingClient != null) _connectingClient.Close(); } catch { }
            _stream = null;
            _client = null;
            _connectingClient = null;
        }

        public void Dispose()
        {
            _stop = true;
            lock (_sync) { CloseClientLocked(); }
            if (_worker != null && _worker != Thread.CurrentThread)
            {
                try { _worker.Join(1000); } catch { }
            }
            _worker = null;
        }
    }
}
