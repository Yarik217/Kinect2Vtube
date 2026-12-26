using System;
using KinectVTuber.Capture;

namespace KinectVTuber.Engine {
    // Pure-logic conversion of Kinect HD Face API blendshape weights (FaceInput)
    // into VTuber tracking channels (FaceChannels), with:
    //  - neutral-face calibration (Calibration),
    //  - per-channel EMA smoothing with asymmetric attack/release,
    //  - сырые глаза Kinect без обработки (запрос юзера 16.12.2026),
    //  - phase-1 gaze derived from head angles (iris module can override).
    //
    // No Kinect types, no allocations in Process() beyond the returned struct.
    public sealed class BlendshapeEngine {
        // ---- public tunable settings (orchestrator wires config.json later) ----

        // Smoothing
        public double SmoothingAlpha = 0.35;         // attack / symmetric EMA coefficient
        public double SmoothingReleaseAlpha = 0.12;  // release coefficient (slow decay)
        public double SmoothingDeadZone = 0.02;      // per-channel dead zone, re-normalized

        // Gaze (phase 1): GazeX = clamp(yawRel / GazeYawDivisor), GazeY = clamp(-pitchRel / GazePitchDivisor)
        public double GazeYawDivisor = 30.0;
        public double GazePitchDivisor = 20.0;

        // Глаза: сырые веса Kinect с минимальной нормализацией (запрос юзера
        // 16.12.2026). Ноль «прикрытия» = per-eye offset бейслайна (_cwBuf уже
        // вычел его), насыщение век сенсора (~0.6) — константа. Идея remap'а
        // lid'ов — из MC Skin VTuber Studio (19.12.2026).
        // Общий span для объединённого max(w11,w12) сигнала.  Отдельный
        // span для w11 не нужен: он бы вернул per-eye строб.
        public const double EyeSatSpanW12 = 0.42;

        // Полное отзеркаливание L/R (запрос юзера 16.12.2026): именование HD Face
        // зеркально относительно субъекта (live-лог: закрытие ЛЕВОГО глаза юзера
        // поднимает вес[12] RighteyeClosed), поэтому ВСЕ парные каналы (глаза,
        // брови, щёки, растяжения/уголки рта, губы) меняются местами целиком.
        // Чекбокс в GUI / config eyes.mirror — один клик на откат.
        public bool MirrorLR = true;

        // EMA-сглаживание углов головы (live-проба: тряска модели на критических
        // углах — трекер шумит на экстремумах, сырые углы шли без сглаживания).
        public double AngleSmoothAlpha = 0.3;

        // Smoothed channel slots (fixed order, no per-frame allocation):
        //  0 MouthOpen, 1 EyeLOpen, 2 EyeROpen, 3 MouthSmile, 4 MouthPucker,
        //  5 MouthStretchL, 6 MouthStretchR, 7 JawSlide, 8 CheekPuffL, 9 CheekPuffR,
        // 10 LowerLipDepressorL, 11 LowerLipDepressorR, 12 LipCornerDepressorL,
        // 13 LipCornerDepressorR, 14 BrowLowerL, 15 BrowLowerR
        const int SmoothedChannelCount = 16;

        public Calibration Calib { get; private set; }

        Smoother[] _smooth = new Smoother[SmoothedChannelCount];
        // Углы головы: 0 yaw, 1 pitch, 2 roll (EMA против тряски на экстремумах).
        Smoother[] _smoothAngle = new Smoother[3];
        double[] _cwBuf = new double[Calibration.ChannelCount]; // calibrated raw weights, reused
        double[] _calibOffsets = new double[Calibration.ChannelCount];
        double[] _calibGains = new double[Calibration.ChannelCount];
        double[] _headCalibOffsets = new double[Calibration.HeadChannelCount];
        double[] _headCalibGains = new double[Calibration.HeadChannelCount];

        bool _gazeOverrideActive;

        // Jump-guard углов головы (заимствовано из MC Skin VTuber Studio,
        // 19.12.2026): одиночные скачки на экстремальных углах отклоняются,
        // пока скачок не подтвердится тремя кадрами подряд.
        double _prevYaw, _prevPitch, _prevRoll;
        long _lastAngleMs;
        bool _hasLastAngle;
        int _jumpSuspect;

        // Hold позы при потере лица (заимствовано из MC Skin VTuber Studio,
        // 19.12.2026): держим последний кадр HoldOnLostMs, потом нейтраль.
        FaceChannels _heldCh;
        long _lostMs;
        bool _faceLost;
        bool _lostNeutral;
        bool _hasHeldFrame;
        public long HoldOnLostMs = 3000;

        // Интегратор «удержания» века (статический холд, 19.12.2026).
        double _eyeHoldAcc;
        bool _eyeHoldLatched;
        long _eyeBelowMs;
        long _lastEyeMs;
        bool _hasLastEyeMs;
        double _prevYawRaw, _prevPitchRaw, _prevRollRaw;
        bool _hasPrevRawAngles;
        double _gazeOverrideX;
        double _gazeOverrideY;

        // The old per-frame 1 degree test is equivalent to this angular
        // velocity at the reference 33 ms frame interval.
        const double EyeMotionFreezeDegreesPerSecond = 1000.0 / 33.0;

        public BlendshapeEngine() {
            Calib = new Calibration();
            _heldCh = FaceChannels.Neutral();
            for (int i = 0; i < SmoothedChannelCount; i++) {
                _smooth[i] = new Smoother();
                _smooth[i].SetAlpha(SmoothingAlpha);
                _smooth[i].SetReleaseAlpha(SmoothingReleaseAlpha);
                _smooth[i].SetDeadZone(SmoothingDeadZone);
                // Fast attack / slow release для рта ( crisp mouth, no smear).
                _smooth[i].Asymmetric = (i == 0);
            }
            for (int i = 0; i < 3; i++) {
                _smoothAngle[i] = new Smoother();
                _smoothAngle[i].SetAlpha(AngleSmoothAlpha);
                _smoothAngle[i].SetReleaseAlpha(AngleSmoothAlpha);
                _smoothAngle[i].SetDeadZone(0.0);
                // Углы в градусах — дефолтный кламп Smoother [0,1] их бы подрал:
                _smoothAngle[i].SetLimits(-180.0, 180.0);
            }
        }

        // ---- public tuning API ----

        public void SetSmoothing(double alpha, double releaseAlpha, double deadZone) {
            SmoothingAlpha = alpha;
            SmoothingReleaseAlpha = releaseAlpha;
            SmoothingDeadZone = deadZone;
            for (int i = 0; i < SmoothedChannelCount; i++) {
                _smooth[i].SetAlpha(alpha);
                _smooth[i].SetReleaseAlpha(releaseAlpha);
                _smooth[i].SetDeadZone(deadZone);
            }
        }

        public void SetGazeTuning(double yawDivisor, double pitchDivisor) {
            if (yawDivisor > 1e-3) GazeYawDivisor = yawDivisor;
            if (pitchDivisor > 1e-3) GazePitchDivisor = pitchDivisor;
        }

        // Iris-module hook: explicit gaze takes priority over head-derived gaze.
        public void SetGazeOverride(double x, double y) {
            _gazeOverrideX = Clamp(x, -1.0, 1.0);
            _gazeOverrideY = Clamp(y, -1.0, 1.0);
            _gazeOverrideActive = true;
        }

        public void ClearGazeOverride() {
            _gazeOverrideActive = false;
        }

        public bool IsGazeOverrideActive { get { return _gazeOverrideActive; } }

        // Reset smoothing state (e.g. after loading a new calibration or face loss).
        public void ResetSmoothing() {
            ResetSmoothingState();
            _faceLost = false;
            _lostNeutral = false;
            _lostMs = 0;
            _hasHeldFrame = false;
            _heldCh = FaceChannels.Neutral();
        }

        // Internal reset used when a loss episode expires.  It must not clear
        // _faceLost/_lostNeutral, otherwise every lost frame starts a new hold.
        void ResetSmoothingState() {
            for (int i = 0; i < SmoothedChannelCount; i++) _smooth[i].Reset();
            for (int i = 0; i < 3; i++) _smoothAngle[i].Reset();
            _lastAngleMs = 0;
            _hasLastAngle = false;
            _jumpSuspect = 0;
            _prevYaw = _prevPitch = _prevRoll = 0.0;
            _eyeHoldAcc = 0.0;
            _eyeHoldLatched = false;
            _eyeBelowMs = 0;
            _lastEyeMs = 0;
            _hasLastEyeMs = false;
            _hasPrevRawAngles = false;
            _prevYawRaw = _prevPitchRaw = _prevRollRaw = 0.0;
        }

        // ---- main entry point ----

        public FaceChannels Process(FaceInput input) {
            if (input == null) {
                // There is no timestamp with which to continue a hold.  A null
                // frame is therefore an explicit neutral/open snapshot.  Keep
                // the loss episode/timestamp intact so a later lost frame cannot
                // restart it, but invalidate the held pose.
                ResetSmoothingState();
                _heldCh = FaceChannels.Neutral();
                _hasHeldFrame = false;
                return FaceChannels.Neutral();
            }
            if (!input.FaceTracked) {
                return ProcessFaceLost(input.TimestampMs);
            }

            // A tracked frame ends the loss episode.  Reset transient eye and
            // angle state once, rather than using timestamp zero as a sentinel.
            if (_faceLost) ResetSmoothingState();
            _faceLost = false;
            _lostNeutral = false;
            _lostMs = 0;

            long now = input.TimestampMs;
            Calib.Update(input);

            bool calibReady;
            bool useGains;
            bool headReady;
            Calib.GetSnapshot(_calibOffsets, _calibGains, out calibReady, out useGains,
                _headCalibOffsets, _headCalibGains, out headReady);
            float[] w = input.AnimWeights;
            FaceChannels ch = new FaceChannels();

            // Calibrated raw weights: subtract baseline, apply gain, clamp to 0..1.
            for (int i = 0; i < Calibration.WeightChannelCount; i++) {
                double v = (w != null && i < w.Length) ? w[i] : 0.0;
                if (calibReady) {
                    double gain = useGains ? _calibGains[i] : 1.0;
                    v = (v - _calibOffsets[i]) * gain;
                }
                _cwBuf[i] = Clamp(v, 0.0, 1.0);
            }

            // Head angles relative to calibration base (not smoothed: raw, stable signal).
            double yaw = input.YawDeg;
            double pitch = input.PitchDeg;
            double roll = input.RollDeg;
            if (calibReady) {
                // Gains are normalization coefficients for all channels,
                // including head angles when UseGains is enabled.
                yaw = (yaw - _calibOffsets[Calibration.YawIndex]) *
                    (useGains ? _calibGains[Calibration.YawIndex] : 1.0);
                pitch = (pitch - _calibOffsets[Calibration.PitchIndex]) *
                    (useGains ? _calibGains[Calibration.PitchIndex] : 1.0);
                roll = (roll - _calibOffsets[Calibration.RollIndex]) *
                    (useGains ? _calibGains[Calibration.RollIndex] : 1.0);
            }
            // Jump-guard: отклоняем одиночный скачок > 25° за < 400 мс.
            double yawG = yaw, pitchG = pitch, rollG = roll;
            if (_hasLastAngle && now >= _lastAngleMs && now - _lastAngleMs < 400) {
                double jump = Math.Max(Math.Abs(yaw - _prevYaw),
                    Math.Max(Math.Abs(pitch - _prevPitch), Math.Abs(roll - _prevRoll)));
                if (jump > 25.0 && _jumpSuspect < 3) {
                    _jumpSuspect++;
                    yawG = _prevYaw; pitchG = _prevPitch; rollG = _prevRoll;
                } else {
                    _jumpSuspect = 0;
                    _prevYaw = yaw; _prevPitch = pitch; _prevRoll = roll;
                    _lastAngleMs = now;
                    _hasLastAngle = true;
                }
            } else {
                _jumpSuspect = 0;
                _prevYaw = yaw; _prevPitch = pitch; _prevRoll = roll;
                _lastAngleMs = now;
                _hasLastAngle = true;
            }
            double yawS = _smoothAngle[0].Process(yawG, now);
            double pitchS = _smoothAngle[1].Process(pitchG, now);
            double rollS = _smoothAngle[2].Process(rollG, now);
            ch.HeadYawDeg = yawS;
            ch.HeadPitchDeg = pitchS;
            ch.HeadRollDeg = MirrorLR ? -rollS : rollS;
            // Camera-space positions are relative to their own baseline.  An
            // old 20-channel calibration has no head baseline, so positions
            // must be zero instead of leaking absolute sensor coordinates.
            if (headReady) {
                ch.HeadX = (input.HeadX - _headCalibOffsets[0]) * (useGains ? _headCalibGains[0] : 1.0);
                ch.HeadY = (input.HeadY - _headCalibOffsets[1]) * (useGains ? _headCalibGains[1] : 1.0);
                ch.HeadZ = (input.HeadZ - _headCalibOffsets[2]) * (useGains ? _headCalibGains[2] : 1.0);
            } else {
                ch.HeadX = 0.0;
                ch.HeadY = 0.0;
                ch.HeadZ = 0.0;
            }
            ch.HeadPositionValid = true;

            // Gaze (phase 1): derived from relative head angles; sign of pitch to verify on live data.
            double gx = Clamp(yawS / GazeYawDivisor, -1.0, 1.0);
            double gy = Clamp(-pitchS / GazePitchDivisor, -1.0, 1.0);
            if (_gazeOverrideActive) {
                gx = _gazeOverrideX;
                gy = _gazeOverrideY;
            }
            ch.GazeX = gx;
            ch.GazeY = gy;

            // Smoothed output channels.
            ch.MouthOpen = _smooth[0].Process(_cwBuf[0], now);
            // ГЛАЗА — СЫРЫЕ ВЕСЫ KINECT (запрос юзера 16.12.2026), объединённый
            // сигнал (max весов): crosstalk (eye_diag.log 19.12.2026) поднимает
            // оба веса при любом одиночном закрытии и второй вес дрожит вокруг
            // порога => строб второго глаза. Max стабилен: доминанта закрывает
            // оба глаза модели полностью, моргание работает, строба нет.
            // Offset бейслайна = порог шума; насыщение век = EyeSatSpanW12.
            // Статический холд (eye_diag.log 19.12.2026): при неподвижно закрытых
            // веках вес сенсора оседает до ~0.2-0.3, тогда как динамическое
            // моргание даёт всплеск 0.6-0.7. Поэтому фиксированный порог видит
            // холд как «наполовину» и дрожит. Интегратор: вес выше шума gate
            // дольше ~0.5 с => закрытие считается полным; ниже gate — release в
            // 2 раза быстрее. ceInst отвечает за всплеск моргания.
            // Use the actual frame interval for both the integrator and the
            // motion test.  The first sample and timestamp zero are valid; the
            // separate boolean flags avoid treating them as uninitialized data.
            long dtEye = 33;
            bool haveEyeDt = false;
            if (_hasLastEyeMs) {
                long elapsed = now - _lastEyeMs;
                if (elapsed > 0 && elapsed <= 500) {
                    dtEye = elapsed;
                    haveEyeDt = true;
                }
            }

            // Freeze the integrator when angular velocity exceeds the old
            // 1 degree / 33 ms threshold.  This is independent of frame rate;
            // the first raw-angle sample never looks like motion from zero.
            bool moving = false;
            if (calibReady && _hasPrevRawAngles) {
                if (!haveEyeDt) {
                    moving = true; // do not integrate across invalid timing
                } else {
                    double dtSeconds = dtEye / 1000.0;
                    double yawVelocity = Math.Abs(yaw - _prevYawRaw) / dtSeconds;
                    double pitchVelocity = Math.Abs(pitch - _prevPitchRaw) / dtSeconds;
                    double rollVelocity = Math.Abs(roll - _prevRollRaw) / dtSeconds;
                    moving = Math.Max(yawVelocity,
                        Math.Max(pitchVelocity, rollVelocity)) > EyeMotionFreezeDegreesPerSecond;
                }
            }
            _prevYawRaw = yaw; _prevPitchRaw = pitch; _prevRollRaw = roll;
            _hasPrevRawAngles = true;
            _lastEyeMs = now;
            _hasLastEyeMs = true;

            if (!calibReady) {
                // Without a valid baseline, sensor noise must not charge the
                // eye hold integrator.  Keep both eyes safely open.
                _eyeHoldAcc = 0.0;
                ch.EyeLOpen = 1.0;
                ch.EyeROpen = 1.0;
            } else {
                double cwEye = Math.Max(_cwBuf[11], _cwBuf[12]);
                const double gate = 0.12;
                if (_eyeHoldLatched) {
                    // После полной блокировки короткие провалы веса не открывают глаза.
                    // Release только после 300 мс непрерывного lower-than-gate сигнала.
                    if (moving || cwEye > gate) {
                        _eyeBelowMs = 0;
                        _eyeHoldAcc = 1.0;
                    } else {
                        _eyeBelowMs += dtEye;
                        if (_eyeBelowMs >= 300) {
                            _eyeHoldLatched = false;
                            _eyeHoldAcc = 0.0;
                            _eyeBelowMs = 0;
                        } else {
                            _eyeHoldAcc = 1.0;
                        }
                    }
                } else if (!moving) {
                    if (cwEye > gate) {
                        _eyeBelowMs = 0;
                        _eyeHoldAcc += dtEye / 500.0;
                    } else {
                        _eyeHoldAcc -= dtEye / 250.0;
                    }
                }
                if (_eyeHoldAcc > 1.0) _eyeHoldAcc = 1.0;
                if (_eyeHoldAcc < 0.0) _eyeHoldAcc = 0.0;
                if (_eyeHoldAcc >= 1.0) _eyeHoldLatched = true;
                double ceInst = Clamp(cwEye / EyeSatSpanW12, 0.0, 1.0);
                double ce = Math.Max(ceInst, _eyeHoldAcc);
                ch.EyeLOpen = 1.0 - ce;
                ch.EyeROpen = 1.0 - ce;
            }
            ch.MouthSmile = _smooth[3].Process((_cwBuf[5] + _cwBuf[6]) * 0.5, now);
            ch.MouthPucker = _smooth[4].Process(_cwBuf[1], now);
            // Парные каналы: MirrorLR меняет местами левый/правый источник веса.
            int stL = MirrorLR ? 3 : 4, stR = MirrorLR ? 4 : 3;
            int ckL = MirrorLR ? 10 : 9, ckR = MirrorLR ? 9 : 10;
            int lpL = MirrorLR ? 16 : 15, lpR = MirrorLR ? 15 : 16;
            int cdL = MirrorLR ? 8 : 7, cdR = MirrorLR ? 7 : 8;
            int brL = MirrorLR ? 13 : 14, brR = MirrorLR ? 14 : 13;
            ch.MouthStretchL = _smooth[5].Process(_cwBuf[stL], now);
            ch.MouthStretchR = _smooth[6].Process(_cwBuf[stR], now);
            ch.JawSlide = _smooth[7].Process(_cwBuf[2], now);
            ch.CheekPuffL = _smooth[8].Process(_cwBuf[ckL], now);
            ch.CheekPuffR = _smooth[9].Process(_cwBuf[ckR], now);
            ch.LowerLipDepressorL = _smooth[10].Process(_cwBuf[lpL], now);
            ch.LowerLipDepressorR = _smooth[11].Process(_cwBuf[lpR], now);
            ch.LipCornerDepressorL = _smooth[12].Process(_cwBuf[cdL], now);
            ch.LipCornerDepressorR = _smooth[13].Process(_cwBuf[cdR], now);
            ch.BrowLowerL = _smooth[14].Process(_cwBuf[brL], now);
            ch.BrowLowerR = _smooth[15].Process(_cwBuf[brR], now);

            _heldCh = ch;
            _hasHeldFrame = true;
            return ch;
        }

        FaceChannels ProcessFaceLost(long now) {
            bool firstLossFrame = !_faceLost;
            if (firstLossFrame) {
                _faceLost = true;
                _lostNeutral = false;
                _lostMs = now;
                if (!_hasHeldFrame) _heldCh = FaceChannels.Neutral();
            }

            // Once expired, remain neutral for the rest of this loss episode.
            // In particular, do not call the public ResetSmoothing() here: it
            // clears the episode and would restart the hold on the next frame.
            if (_lostNeutral) return FaceChannels.Neutral();

            bool expired = HoldOnLostMs <= 0;
            if (!expired) {
                if (!firstLossFrame && now <= _lostMs) {
                    // Repeated/backwards timestamps cannot provide a hold
                    // duration (notably the synthetic timestamp 0 case).
                    expired = true;
                } else {
                    long elapsed = now - _lostMs;
                    if (elapsed < 0 || elapsed > HoldOnLostMs) expired = true;
                }
            }

            if (expired) {
                ResetSmoothingState();
                _heldCh = FaceChannels.Neutral();
                _hasHeldFrame = false;
                _lostNeutral = true;
                return FaceChannels.Neutral();
            }

            return _hasHeldFrame ? _heldCh : FaceChannels.Neutral();
        }

        static double Clamp(double v, double lo, double hi) {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
