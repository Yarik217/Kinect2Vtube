using System;
using KinectVTuber.Capture;

namespace KinectVTuber.Engine {
    // Pure-logic conversion of Kinect HD Face API blendshape weights (FaceInput)
    // into VTuber tracking channels (FaceChannels), with:
    //  - neutral-face calibration (Calibration),
    //  - per-channel EMA smoothing with asymmetric attack/release,
    //  - blink event detection with debounce,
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

        // Blink detector
        public double BlinkClosedThreshold = 0.35;   // both eyes below this => closed
        public long BlinkDebounceMs = 300;           // min gap between blink events

        // Усиление закрытия глаз (GUI-ползунок): множитель величины закрытия
        // до мёртвой зоны/ramp.
        public double EyeGain = 1.0;

        // Полное отзеркаливание L/R (запрос юзера 16.12.2026): именование HD Face
        // зеркально относительно субъекта (live-лог: закрытие ЛЕВОГО глаза юзера
        // поднимает вес[12] RighteyeClosed), поэтому ВСЕ парные каналы (глаза,
        // брови, щёки, растяжения/уголки рта, губы) меняются местами целиком.
        // Чекбокс в GUI / config eyes.mirror — один клик на откат.
        public bool MirrorLR = true;

        // Диагностика: окно глаз, фактически применённое на текущем кадре
        // (откалиброванное пространство: raw - offset). Пишется в eye_diag.log.
        public double WinDeadL, WinFullL, WinDeadR, WinFullR;

        // Флаг blink-hold (диагностика): override моргания активен на кадре.
        public bool IsBlinkHold { get { return _blinkHold; } }

        // Форма закрытия глаз (live-пробы 16.12.2026): вес eyeClosed насыщается ниже
        // 1.0 и шумит на лёгком опускании века. Мёртвая зона: закрытие ниже Dead не
        // даёт ничего (модель открыта), к Full — полное закрытие.
        // Окно закрытия подобрано под насыщение весов трекера (~0.5-0.6 на полном
        // закрытии, live-проба 16.12.2026): лёгкое прикрытие -> лёгкое закрытие модели.
        public double EyeCloseDead = 0.15;
        public double EyeCloseFull = 0.55;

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

        bool _eyesClosed;
        bool _blinkHold;
        bool _hasBlinked;
        long _lastBlinkMs;

        bool _gazeOverrideActive;
        double _gazeOverrideX;
        double _gazeOverrideY;

        public BlendshapeEngine() {
            Calib = new Calibration();
            for (int i = 0; i < SmoothedChannelCount; i++) {
                _smooth[i] = new Smoother();
                _smooth[i].SetAlpha(SmoothingAlpha);
                _smooth[i].SetReleaseAlpha(SmoothingReleaseAlpha);
                _smooth[i].SetDeadZone(SmoothingDeadZone);
                // Fast attack / slow release for mouth opening and eyes (snappy blinks,
                // crisp mouth, no smeared drift).
                _smooth[i].Asymmetric = (i == 0 || i == 1 || i == 2);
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

        public void SetBlinkTuning(double closedThreshold, long debounceMs) {
            if (closedThreshold > 0.0 && closedThreshold < 1.0) BlinkClosedThreshold = closedThreshold;
            if (debounceMs >= 0) BlinkDebounceMs = debounceMs;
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
            for (int i = 0; i < SmoothedChannelCount; i++) _smooth[i].Reset();
            _eyesClosed = false;
            _hasBlinked = false;
            _blinkHold = false;
        }

        // ---- main entry point ----

        public FaceChannels Process(FaceInput input) {
            FaceChannels ch = new FaceChannels();
            if (input == null) return ch;
            if (!input.FaceTracked) {
                // Потеря лица: нулевые веса дали бы фальшивый BlinkFlag и HeadX/Y/Z=0
                // (дёргание модели) — аудит C-3. Возвращаем нейтраль с открытыми
                // глазами и сбрасываем сглаживание.
                ResetSmoothing();
                ch.EyeLOpen = 1.0;
                ch.EyeROpen = 1.0;
                return ch;
            }

            long now = input.TimestampMs;
            Calib.Update(input);

            bool calibReady = Calib.IsReady;
            float[] w = input.AnimWeights;

            // Calibrated raw weights: subtract baseline, apply gain, clamp to 0..1.
            for (int i = 0; i < Calibration.WeightChannelCount; i++) {
                double v = (w != null && i < w.Length) ? w[i] : 0.0;
                if (calibReady) v = (v - Calib.Offsets[i]) * Calib.Gains[i];
                _cwBuf[i] = Clamp(v, 0.0, 1.0);
            }

            // Head angles relative to calibration base (not smoothed: raw, stable signal).
            double yaw = input.YawDeg;
            double pitch = input.PitchDeg;
            double roll = input.RollDeg;
            if (calibReady) {
                yaw -= Calib.Offsets[Calibration.YawIndex];
                pitch -= Calib.Offsets[Calibration.PitchIndex];
                roll -= Calib.Offsets[Calibration.RollIndex];
            }
            double yawS = _smoothAngle[0].Process(yaw, now);
            double pitchS = _smoothAngle[1].Process(pitch, now);
            double rollS = _smoothAngle[2].Process(roll, now);
            ch.HeadYawDeg = yawS;
            ch.HeadPitchDeg = pitchS;
            ch.HeadRollDeg = rollS;

            // Gaze (phase 1): derived from relative head angles; sign of pitch to verify on live data.
            double gx = Clamp(yawS / GazeYawDivisor, -1.0, 1.0);
            double gy = Clamp(-pitchS / GazePitchDivisor, -1.0, 1.0);
            if (_gazeOverrideActive) {
                gx = _gazeOverrideX;
                gy = _gazeOverrideY;
            }
            ch.GazeX = gx;
            ch.GazeY = gy;

            // Глаза: минимальный исходный конвейер (запрос юзера 16.12.2026,
            // «начнём с нуля»): откалиброванный вес -> фиксированная мёртвая
            // зона/ramp с усилением EyeGain -> открытость -> сглаживание.
            // Моргание: порог по сырой открытости + debounce. Никаких EMA,
            // гейтов, адаптивных окон и калибровочных привязок — всё настраивается
            // ползунками в GUI (--gui) и полями ниже.
            // Live-пробы 16.12.2026 (eye_diag.log, controlled steps): на данном
            // юните Kinect v2 одностороннее закрытие ловится ТОЛЬКО весом[12]
            // («любой глаз»): правый глаз закрывается -> вес[11] плоский; вес[11]
            // растёт лишь на кроссоке левого глаза и на парном закрытии.
            // Пер-глазную раздельность из этих весов получить нельзя, поэтому
            // ОБА глаза ведутся объединённым закрытием (max весов): любое
            // закрытие закрывает оба глаза модели (естественное моргание работает;
            // подмигивание станет парным — единственный честный вариант здесь).
            int idxL = MirrorLR ? 12 : 11;
            int idxR = MirrorLR ? 11 : 12;
            double eyeCombined = Math.Max(_cwBuf[idxL], _cwBuf[idxR]);
            double eyeLRaw = eyeCombined;
            double eyeRRaw = eyeCombined;
            double full = EyeCloseFull;
            if (full - EyeCloseDead < 0.05) full = EyeCloseDead + 0.05;
            double cl = Clamp((eyeLRaw - EyeCloseDead) * EyeGain / (full - EyeCloseDead), 0.0, 1.0);
            double cr = Clamp((eyeRRaw - EyeCloseDead) * EyeGain / (full - EyeCloseDead), 0.0, 1.0);
            WinDeadL = EyeCloseDead; WinFullL = full; WinDeadR = EyeCloseDead; WinFullR = full;
            // Перевод закрытия обратно в открытость (downstream ждёт open):
            eyeLRaw = 1.0 - cl;
            eyeRRaw = 1.0 - cr;

            bool closed = eyeLRaw < BlinkClosedThreshold && eyeRRaw < BlinkClosedThreshold;
            if (closed && !_eyesClosed) {
                // Closing edge: emit blink event unless debounced.
                if (!_hasBlinked || now - _lastBlinkMs >= BlinkDebounceMs) {
                    ch.BlinkFlag = true;
                    _hasBlinked = true;
                    _lastBlinkMs = now;
                    _blinkHold = true;
                }
            }
            _eyesClosed = closed;

            // Smoothed output channels.
            ch.MouthOpen = _smooth[0].Process(_cwBuf[0], now);
            ch.EyeLOpen = _smooth[1].Process(eyeLRaw, now);
            ch.EyeROpen = _smooth[2].Process(eyeRRaw, now);
            // Blink-hold: override моргания держится ВСЁ закрытие и снимается только
            // когда глаза снова открылись (аудит C-4: без него медленный release EMA
            // давал стробоскоп «0, затем 0.88, 0.77...» вместо моргания).
            if (_blinkHold) {
                ch.EyeLOpen = 0.0;
                ch.EyeROpen = 0.0;
                if (eyeLRaw > BlinkClosedThreshold + 0.15 &&
                    eyeRRaw > BlinkClosedThreshold + 0.15) _blinkHold = false;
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

            return ch;
        }

        static double Clamp(double v, double lo, double hi) {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
