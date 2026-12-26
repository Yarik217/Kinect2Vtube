// Synthetic engine test: no Kinect required.
// Scenario: neutral baseline -> calibration -> smile -> open mouth -> blink -> head turn,
// plus EMA stability, dead zone, gaze override and calibration save/load round-trip.
// Build (C# 5, x64):
//   csc.exe /nologo /platform:x64 /out:tools\EngineTest.exe
//         src\engine\FaceChannels.cs src\engine\Smoothing.cs src\engine\Calibration.cs
//         src\engine\BlendshapeEngine.cs tools\EngineTest\FaceInput.cs tools\EngineTest.cs
using System;
using System.IO;
using System.Text;
using KinectVTuber.Capture;
using KinectVTuber.Engine;

namespace KinectVTuber.Tools {
    static class EngineTest {
        static int _failures;
        static int _checks;
        static long _clock = 1000;

        static FaceInput Input(float[] w, float yaw, float pitch, float roll) {
            FaceInput f = new FaceInput();
            f.TimestampMs = _clock;
            _clock += 33; // ~30 fps
            f.FaceTracked = true;
            f.AnimWeights = w;
            f.YawDeg = yaw;
            f.PitchDeg = pitch;
            f.RollDeg = roll;
            f.HeadX = 0.0; f.HeadY = 0.0; f.HeadZ = 0.0;
            f.AlignmentQuality = 1.0f;
            return f;
        }

        static FaceInput InputAt(long timestamp, bool tracked, float[] w,
            float yaw, float pitch, float roll) {
            FaceInput f = new FaceInput();
            f.TimestampMs = timestamp;
            f.FaceTracked = tracked;
            f.AnimWeights = w;
            f.YawDeg = yaw;
            f.PitchDeg = pitch;
            f.RollDeg = roll;
            f.AlignmentQuality = 1.0f;
            return f;
        }

        static float[] Neutral() { return new float[17]; }

        static bool IsNeutralOpen(FaceChannels c) {
            return c.EyeLOpen == 1.0 && c.EyeROpen == 1.0 &&
                c.HeadYawDeg == 0.0 && c.HeadPitchDeg == 0.0 && c.HeadRollDeg == 0.0 &&
                c.MouthOpen == 0.0 && c.MouthSmile == 0.0 && c.MouthPucker == 0.0 &&
                c.GazeX == 0.0 && c.GazeY == 0.0 &&
                c.HeadX == 0.0 && c.HeadY == 0.0 && c.HeadZ == 0.0;
        }

        static BlendshapeEngine CalibratedEngine() {
            BlendshapeEngine e = new BlendshapeEngine();
            e.Calib.BeginBaseline(1);
            e.Process(InputAt(0, true, Neutral(), 0f, 0f, 0f));
            e.ResetSmoothing();
            return e;
        }

        static FaceChannels RunMovingEyes(int stepMs, int frames, float yawStep) {
            BlendshapeEngine e = CalibratedEngine();
            FaceChannels c = default(FaceChannels);
            for (int i = 0; i < frames; i++) {
                c = e.Process(InputAt(2000 + i * stepMs, true,
                    Weights(11, 0.2f, -1, 0f), yawStep * i, 0f, 0f));
            }
            return c;
        }

        static void WriteCalibrationFile(string path, bool ready, bool useGains,
            bool omitLast, string firstOffset, string firstGain) {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("TargetFrames=90");
            sb.AppendLine("IsReady=" + (ready ? "1" : "0"));
            sb.AppendLine("UseGains=" + (useGains ? "1" : "0"));
            for (int i = 0; i < Calibration.ChannelCount; i++) {
                if (omitLast && i == Calibration.ChannelCount - 1) continue;
                string value = i == 0 ? firstOffset : "0";
                sb.AppendLine("offset." + i.ToString() + "=" + value);
            }
            for (int i = 0; i < Calibration.ChannelCount; i++) {
                if (omitLast && i == Calibration.ChannelCount - 1) continue;
                string value = i == 0 ? firstGain : "1";
                sb.AppendLine("gain." + i.ToString() + "=" + value);
            }
            File.WriteAllText(path, sb.ToString());
        }

        static void WriteHeadCalibrationFile(string path, bool headReady,
            bool omitLast, string firstOffset) {
            WriteCalibrationFile(path, true, false, false, "0", "1");
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("HeadTargetFrames=90");
            sb.AppendLine("HeadCalibrationReady=" + (headReady ? "1" : "0"));
            for (int i = 0; i < Calibration.HeadChannelCount; i++) {
                if (omitLast && i == Calibration.HeadChannelCount - 1) continue;
                string offset = i == 0 ? firstOffset : "0";
                sb.AppendLine("headOffset." + i.ToString() + "=" + offset);
                sb.AppendLine("headGain." + i.ToString() + "=1");
            }
            File.AppendAllText(path, sb.ToString());
        }

        static float[] Weights(int i0, float v0, int i1, float v1) {
            float[] a = new float[17];
            if (i0 >= 0) a[i0] = v0;
            if (i1 >= 0) a[i1] = v1;
            return a;
        }

        static void Check(bool cond, string name) {
            _checks++;
            if (!cond) _failures++;
            Console.WriteLine((cond ? "PASS" : "FAIL") + "  " + name);
        }

        static void Main() {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("=== KinectVTuber EngineTest (synthetic, no Kinect) ===");

            BlendshapeEngine engine = new BlendshapeEngine();

            // ---- 1. Neutral baseline + calibration ----
            engine.Calib.BeginBaseline(60);
            for (int i = 0; i < 60; i++) engine.Process(Input(Neutral(), 0f, 0f, 0f));
            Check(engine.Calib.IsReady, "calibration ready after 60 neutral frames");
            Check(engine.Calib.CollectedFrames == 60, "collected exactly 60 frames");

            FaceChannels n = engine.Process(Input(Neutral(), 0f, 0f, 0f));
            Check(n.MouthOpen < 0.02 && n.MouthSmile < 0.02 && n.MouthPucker < 0.02 &&
                  n.MouthStretchL < 0.02 && n.MouthStretchR < 0.02 && n.JawSlide < 0.02,
                  "neutral mouth channels ~ 0 after calibration");
            Check(n.CheekPuffL < 0.02 && n.CheekPuffR < 0.02 && n.BrowLowerL < 0.02 && n.BrowLowerR < 0.02,
                  "neutral cheek/brow channels ~ 0");
            Check(Math.Abs(n.HeadYawDeg) < 1e-6 && Math.Abs(n.HeadPitchDeg) < 1e-6 &&
                  Math.Abs(n.HeadRollDeg) < 1e-6,
                  "head angles ~ 0 relative to calibration base");
            Check(n.EyeLOpen > 0.98 && n.EyeROpen > 0.98, "eyes open on neutral");
            Check(Math.Abs(n.GazeX) < 1e-6 && Math.Abs(n.GazeY) < 1e-6, "gaze centered on neutral");

            // ---- 2. Smile ----
            float[] smile = Weights(5, 0.9f, 6, 0.9f); // LipCornerPuller L+R
            FaceChannels s = n;
            for (int i = 0; i < 40; i++) s = engine.Process(Input(smile, 0f, 0f, 0f));
            Check(s.MouthSmile > 0.8, "smile > 0.8 with LipCornerPuller = 0.9 (got " + F(s.MouthSmile) + ")");
            Check(s.MouthOpen < 0.05, "smile does not leak into MouthOpen");

            // ---- 3. Open mouth: fast attack, slow release ----
            float[] jaw = Weights(0, 0.8f, -1, 0f); // JawOpen
            for (int i = 0; i < 5; i++) engine.Process(Input(jaw, 0f, 0f, 0f));
            FaceChannels mo = engine.Process(Input(jaw, 0f, 0f, 0f));
            Check(mo.MouthOpen > 0.5, "MouthOpen rises fast (attack) toward 0.8 (got " + F(mo.MouthOpen) + " after 6 frames)");
            for (int i = 0; i < 5; i++) engine.Process(Input(Neutral(), 0f, 0f, 0f));
            FaceChannels mr = engine.Process(Input(Neutral(), 0f, 0f, 0f));
            Check(mr.MouthOpen > 0.2 && mr.MouthOpen < mo.MouthOpen,
                  "MouthOpen releases slower than it attacks (got " + F(mr.MouthOpen) + " after 5 idle frames)");

            // ---- 4. Dead zone ----
            for (int i = 0; i < 20; i++) engine.Process(Input(Neutral(), 0f, 0f, 0f));
            FaceChannels dz = engine.Process(Input(Weights(0, 0.01f, -1, 0f), 0f, 0f, 0f));
            for (int i = 0; i < 20; i++) dz = engine.Process(Input(Weights(0, 0.01f, -1, 0f), 0f, 0f, 0f));
            Check(dz.MouthOpen == 0.0, "dead zone: JawOpen=0.01 maps to MouthOpen=0 (got " + F(dz.MouthOpen) + ")");

            // ---- 5. Глаза: сырые веса Kinect как есть (запрос юзера 16.12.2026;
            // старый конвейер глаз в backup\eyes-2026-12-16) ----
            for (int i = 0; i < 3; i++) engine.Process(Input(Neutral(), 0f, 0f, 0f));
            FaceChannels r0 = engine.Process(Input(Neutral(), 0f, 0f, 0f));
            Check(r0.EyeLOpen == 1.0 && r0.EyeROpen == 1.0,
                "raw eyes: neutral = 1.0/1.0, got " + F(r0.EyeLOpen) + "/" + F(r0.EyeROpen));
            FaceChannels r1 = engine.Process(Input(Weights(12, 0.9f, -1, 0f), 0f, 0f, 0f));
            Check(r1.EyeLOpen < 0.2 && r1.EyeROpen < 0.2,
                "combined eyes: w12 closes both (max), L=" + F(r1.EyeLOpen) + " R=" + F(r1.EyeROpen));
            FaceChannels r2 = engine.Process(Input(Weights(11, 0.9f, -1, 0f), 0f, 0f, 0f));
            Check(r2.EyeLOpen < 0.2 && r2.EyeROpen < 0.2,
                "combined eyes: w11 closes both (max), L=" + F(r2.EyeLOpen) + " R=" + F(r2.EyeROpen));
            FaceChannels r3 = engine.Process(Input(Weights(11, 0.3f, 12, 0.5f), 0f, 0f, 0f));
            Check(r3.EyeLOpen < 0.2 && r3.EyeROpen < 0.2,
                "combined eyes: dominant weight drives closure, L=" + F(r3.EyeLOpen) + " R=" + F(r3.EyeROpen));
            engine.MirrorLR = false;
            FaceChannels r4 = engine.Process(Input(Weights(12, 0.9f, -1, 0f), 0f, 0f, 0f));
            Check(r4.EyeLOpen < 0.2 && r4.EyeROpen < 0.2,
                "combined eyes: mirror off does not affect eyes, L=" + F(r4.EyeLOpen) + " R=" + F(r4.EyeROpen));
            engine.MirrorLR = true;

            // ---- 6. Head turn + gaze ----
            // Углы теперь EMA-сглажены (фикс тряски на критических углах, 16.12.2026):
            // даём им сойтись перед проверками.
            for (int i = 0; i < 5; i++) engine.Process(Input(Neutral(), 0f, 0f, 0f));
            FaceChannels h = default(FaceChannels);
            for (int i = 0; i < 12; i++) h = engine.Process(Input(Neutral(), 20f, 10f, 0f));
            Check(Math.Abs(h.HeadYawDeg - 20.0) < 0.5 && Math.Abs(h.HeadPitchDeg - 10.0) < 0.3,
                  "head yaw/pitch reported relative to base (EMA converged)");
            Check(Math.Abs(h.GazeX - 20.0 / 30.0) < 0.02, "GazeX = yaw/30 (got " + F(h.GazeX) + ")");
            Check(Math.Abs(h.GazeY - (-10.0 / 20.0)) < 0.02, "GazeY = -pitch/20 (got " + F(h.GazeY) + ")");

            // gaze clamp
            FaceChannels hc = default(FaceChannels);
            for (int i = 0; i < 12; i++) hc = engine.Process(Input(Neutral(), 90f, -60f, 0f));
            Check(hc.GazeX == 1.0 && hc.GazeY == 1.0, "gaze clamped to [-1, 1]");

            // gaze override (future iris module)
            engine.SetGazeOverride(0.5, -0.5);
            FaceChannels ho = engine.Process(Input(Neutral(), 20f, 10f, 0f));
            Check(ho.GazeX == 0.5 && ho.GazeY == -0.5 && engine.IsGazeOverrideActive,
                  "SetGazeOverride takes priority");
            engine.ClearGazeOverride();
            FaceChannels h2 = default(FaceChannels);
            for (int i = 0; i < 16; i++) h2 = engine.Process(Input(Neutral(), 20f, 10f, 0f));
            Check(Math.Abs(h2.GazeX - 20.0 / 30.0) < 0.02, "ClearGazeOverride restores head-derived gaze");

            // ---- 7. EMA stability under noise (300 deterministic noisy frames) ----
            int seed = 12345;
            bool bounded = true;
            double worst = 0.0;
            for (int i = 0; i < 300; i++) {
                seed = (seed * 1103515245 + 12345) & 0x7fffffff;
                float[] a = new float[17];
                for (int k = 0; k < 17; k++) {
                    seed = (seed * 1103515245 + 12345) & 0x7fffffff;
                    a[k] = (float)((seed % 1000) / 1000.0);
                }
                FaceChannels c = engine.Process(Input(a, 0f, 0f, 0f));
                bounded &= InRange(c.MouthOpen, 0, 1) && InRange(c.EyeLOpen, 0, 1) && InRange(c.EyeROpen, 0, 1) &&
                           InRange(c.MouthSmile, 0, 1) && InRange(c.GazeX, -1, 1) && InRange(c.GazeY, -1, 1) &&
                           !double.IsNaN(c.MouthOpen) && !double.IsNaN(c.EyeLOpen);
                if (c.MouthOpen > worst) worst = c.MouthOpen;
            }
            Check(bounded, "EMA stays bounded/finite over 300 noisy frames (max MouthOpen seen: " + F(worst) + ")");

            // ---- 8. Calibration save/load round-trip ----
            string exeDir = Path.GetDirectoryName(typeof(EngineTest).Assembly.Location);
            string path = Path.Combine(exeDir, "calib_roundtrip_test.txt");
            engine.Calib.Save(path);
            Calibration calib2 = new Calibration();
            bool loaded = calib2.Load(path);
            Check(loaded && calib2.IsReady, "loaded calibration is immediately ready");
            bool offsetsMatch = true;
            if (loaded) {
                for (int i = 0; i < Calibration.ChannelCount; i++) {
                    if (Math.Abs(calib2.GetOffset(i) - engine.Calib.GetOffset(i)) > 1e-9) offsetsMatch = false;
                    if (Math.Abs(calib2.GetGain(i) - engine.Calib.GetGain(i)) > 1e-9) offsetsMatch = false;
                }
            }
            Check(loaded && offsetsMatch, "Save/Load round-trip preserves offsets and gains");
            File.Delete(path);

            // ---- 9. Audited state, eye, motion, smoother and calibration regressions ----
            RunAuditedRegressions();
            RunHeadCalibrationRegressions();

            // Eye baseline uses a lower percentile so blinks do not inflate neutral offset.
            BlendshapeEngine eyeBaseline = new BlendshapeEngine();
            eyeBaseline.Calib.BeginBaseline(5);
            for (int i = 0; i < 5; i++)
            {
                float value = i % 2 == 0 ? 0.1f : 0.9f;
                eyeBaseline.Process(InputAt(i * 33, true, Weights(11, value, 12, value), 0f, 0f, 0f));
            }
            Check(eyeBaseline.Calib.Offsets[11] <= 0.2 && eyeBaseline.Calib.Offsets[12] <= 0.2,
                "eye baseline rejects blink outliers");

            // A short below-gate dip must not release a latched eye closure.
            BlendshapeEngine latchEngine = CalibratedEngine();
            long latchTime = 20000;
            for (int i = 0; i < 20; i++)
            {
                latchEngine.Process(InputAt(latchTime, true, Weights(11, 0.8f, 12, 0.8f), 0f, 0f, 0f));
                latchTime += 33;
            }
            for (int i = 0; i < 3; i++)
            {
                latchEngine.Process(InputAt(latchTime, true, Weights(11, 0.05f, 12, 0.05f), 0f, 0f, 0f));
                latchTime += 33;
            }
            for (int i = 0; i < 6; i++)
            {
                latchEngine.Process(InputAt(latchTime, true, Weights(11, 0.8f, 12, 0.8f), 0f, 0f, 0f));
                latchTime += 33;
            }
            FaceChannels latched = latchEngine.Process(InputAt(latchTime, true, Weights(11, 0.8f, 12, 0.8f), 0f, 0f, 0f));
            Check(latched.EyeLOpen < 0.1 && latched.EyeROpen < 0.1,
                "short below-gate dip does not release eye hold");
            for (int i = 0; i < 12; i++)
            {
                latched = latchEngine.Process(InputAt(latchTime, true, Weights(11, 0.05f, 12, 0.05f), 0f, 0f, 0f));
                latchTime += 33;
            }
            Check(latched.EyeLOpen > 0.5 && latched.EyeROpen > 0.5,
                "sustained low signal releases eye hold");

            // ---- summary ----
            Console.WriteLine("----");
            Console.WriteLine("Checks: " + _checks.ToString() + ", failures: " + _failures.ToString());
            Console.WriteLine(_failures == 0 ? "RESULT: ALL PASS" : "RESULT: FAILURES PRESENT");
            Environment.Exit(_failures == 0 ? 0 : 1);
        }

        static void RunAuditedRegressions() {
            // Null and face-loss paths must never expose the zero/closed eye
            // fields of a default FaceChannels struct.
            BlendshapeEngine nullEngine = new BlendshapeEngine();
            nullEngine.Process(InputAt(0, true, Weights(0, 0.8f, -1, 0f), 0f, 0f, 0f));
            FaceChannels nullCh = nullEngine.Process(null);
            Check(IsNeutralOpen(nullCh), "Process(null) returns a neutral/open snapshot");

            BlendshapeEngine nullLossEngine = new BlendshapeEngine();
            nullLossEngine.HoldOnLostMs = 100;
            nullLossEngine.Process(InputAt(0, true, Weights(0, 0.8f, -1, 0f), 0f, 0f, 0f));
            FaceInput nullLoss = InputAt(0, false, Neutral(), 0f, 0f, 0f);
            nullLossEngine.Process(nullLoss);
            nullLossEngine.Process(null);
            nullLoss.TimestampMs = 1;
            FaceChannels afterNull = nullLossEngine.Process(nullLoss);
            Check(IsNeutralOpen(afterNull), "null frame does not restart an active loss episode");
            nullLoss.TimestampMs = 101;
            afterNull = nullLossEngine.Process(nullLoss);
            Check(IsNeutralOpen(afterNull), "loss episode still expires after a null frame");

            BlendshapeEngine lostEngine = new BlendshapeEngine();
            FaceInput lost0 = InputAt(0, false, Neutral(), 0f, 0f, 0f);
            FaceChannels lostCh = lostEngine.Process(lost0);
            Check(IsNeutralOpen(lostCh), "timestamp-zero loss without a held frame is neutral/open");
            lost0.TimestampMs = lostEngine.HoldOnLostMs + 1;
            lostCh = lostEngine.Process(lost0);
            Check(IsNeutralOpen(lostCh), "loss after HoldOnLostMs is neutral/open");
            lost0.TimestampMs = lostEngine.HoldOnLostMs + 2;
            lostCh = lostEngine.Process(lost0);
            Check(IsNeutralOpen(lostCh), "expired loss does not restart the hold cycle");

            BlendshapeEngine heldEngine = new BlendshapeEngine();
            heldEngine.Process(InputAt(0, true, Weights(0, 0.8f, -1, 0f), 0f, 0f, 0f));
            FaceInput heldLost = InputAt(0, false, Neutral(), 0f, 0f, 0f);
            FaceChannels heldCh = heldEngine.Process(heldLost);
            Check(heldCh.MouthOpen > 0.0 && heldCh.EyeLOpen == 1.0 && heldCh.EyeROpen == 1.0,
                "timestamp zero can start a hold without sentinel confusion");
            heldLost.TimestampMs = heldEngine.HoldOnLostMs + 1;
            heldCh = heldEngine.Process(heldLost);
            Check(IsNeutralOpen(heldCh), "held pose expires to neutral/open at timestamp zero origin");
            heldLost.TimestampMs = heldEngine.HoldOnLostMs + 2;
            heldCh = heldEngine.Process(heldLost);
            Check(IsNeutralOpen(heldCh), "held loss remains expired on later frames");

            // Uncalibrated eye noise must not charge the integrator, including
            // when a baseline finishes on the following frames.
            BlendshapeEngine rawEyes = new BlendshapeEngine();
            FaceChannels rawCh = default(FaceChannels);
            for (int i = 0; i < 30; i++)
                rawCh = rawEyes.Process(InputAt(1000 + i * 33, true,
                    Weights(12, 0.9f, -1, 0f), 0f, 0f, 0f));
            Check(rawCh.EyeLOpen == 1.0 && rawCh.EyeROpen == 1.0,
                "uncalibrated eye noise leaves both eyes open");
            rawEyes.Calib.BeginBaseline(2);
            for (int i = 0; i < 2; i++)
                rawCh = rawEyes.Process(InputAt(3000 + i * 33, true,
                    Neutral(), 0f, 0f, 0f));
            Check(rawEyes.Calib.IsReady && rawCh.EyeLOpen == 1.0 && rawCh.EyeROpen == 1.0,
                "uncalibrated integrator does not leak into a new baseline");

            // The first sample goes through the same dead-zone transform as
            // subsequent samples, including re-normalization above the zone.
            Smoother firstDz = new Smoother();
            firstDz.SetDeadZone(0.1);
            firstDz.SetLimits(-1.0, 1.0);
            Check(firstDz.Process(0.05, 0) == 0.0, "Smoother first sample honors dead zone");
            Smoother firstRenorm = new Smoother();
            firstRenorm.SetDeadZone(0.1);
            firstRenorm.SetLimits(-1.0, 1.0);
            double renorm = firstRenorm.Process(0.2, 0);
            Check(Math.Abs(renorm - (0.1 / 0.9)) < 1e-9,
                "Smoother first sample re-normalizes above dead zone");

            // Same angular velocity at 30 and 60 fps must produce the same
            // frozen-integrator eye result.  The old per-frame test failed the
            // 60 fps case because a 1 degree step was not considered motion.
            FaceChannels motion30 = RunMovingEyes(33, 16, 2f);
            FaceChannels motion60 = RunMovingEyes(16, 32, 1f);
            Check(Math.Abs(motion30.EyeLOpen - motion60.EyeLOpen) < 1e-9 &&
                  motion30.EyeLOpen > 0.45 && motion30.EyeLOpen < 0.60,
                "motion freeze uses angular velocity/dt at 30/60 fps");

            // A baseline with yaw range 0..10 has offset 5 and gain 0.1.
            // Thus yaw 15 must produce (15-5)*0.1 = 1 degree.
            BlendshapeEngine gainEngine = new BlendshapeEngine();
            gainEngine.Calib.UseGains = true;
            gainEngine.Calib.BeginBaseline(2);
            gainEngine.Process(InputAt(0, true, Neutral(), 0f, 0f, 0f));
            gainEngine.Process(InputAt(33, true, Neutral(), 10f, 0f, 0f));
            gainEngine.ResetSmoothing();
            FaceChannels gained = gainEngine.Process(InputAt(66, true, Neutral(), 15f, 0f, 0f));
            Check(Math.Abs(gainEngine.Calib.GetGain(Calibration.YawIndex) - 0.1) < 1e-9,
                "UseGains computes head-angle gain");
            Check(Math.Abs(gained.HeadYawDeg - 1.0) < 1e-6,
                "head-angle gain is applied when UseGains is enabled");

            // Load is transactional: invalid files preserve the previous
            // calibration and flags; valid files honor both persisted flags.
            string exeDir = Path.GetDirectoryName(typeof(EngineTest).Assembly.Location);
            string auditPath = Path.Combine(exeDir, "calib_audit_test.txt");
            Calibration loadedCalib = new Calibration();
            loadedCalib.UseGains = true;
            loadedCalib.Offsets[0] = 0.25;
            loadedCalib.Gains[0] = 2.0;
            WriteCalibrationFile(auditPath, true, false, true, "9", "9");
            bool partial = loadedCalib.Load(auditPath);
            Check(!partial && !loadedCalib.IsReady && loadedCalib.UseGains &&
                  loadedCalib.GetOffset(0) == 0.25 && loadedCalib.GetGain(0) == 2.0,
                "partial Load is rejected without changing state or flags");

            WriteCalibrationFile(auditPath, true, false, false, "0.5", "3");
            bool validLoad = loadedCalib.Load(auditPath);
            Check(validLoad && loadedCalib.IsReady && !loadedCalib.UseGains &&
                  loadedCalib.GetOffset(0) == 0.5 && loadedCalib.GetGain(0) == 3.0,
                "Load parses IsReady and UseGains from a complete file");

            WriteCalibrationFile(auditPath, false, true, true, "8", "8");
            bool partialReady = loadedCalib.Load(auditPath);
            Check(!partialReady && loadedCalib.IsReady && !loadedCalib.UseGains &&
                  loadedCalib.GetOffset(0) == 0.5 && loadedCalib.GetGain(0) == 3.0,
                "failed Load preserves a previous valid calibration");

            WriteCalibrationFile(auditPath, true, true, false, "NaN", "1");
            bool nanLoad = loadedCalib.Load(auditPath);
            Check(!nanLoad && loadedCalib.IsReady && !loadedCalib.UseGains &&
                  loadedCalib.GetOffset(0) == 0.5,
                "NaN calibration is rejected without activation");
            WriteCalibrationFile(auditPath, true, true, false, "Infinity", "1");
            bool infinityLoad = loadedCalib.Load(auditPath);
            Check(!infinityLoad && loadedCalib.IsReady && !loadedCalib.UseGains &&
                  loadedCalib.GetOffset(0) == 0.5,
                "infinite calibration is rejected without activation");

            WriteCalibrationFile(auditPath, false, true, false, "0", "1");
            bool unreadyLoad = loadedCalib.Load(auditPath);
            Check(unreadyLoad && !loadedCalib.IsReady && loadedCalib.UseGains,
                "complete unready snapshot preserves IsReady=false and UseGains=true");
            File.Delete(auditPath);

            // Cancelling a replacement baseline retains the last completed
            // calibration, and later updates cannot resume the cancelled phase.
            Calibration cancel = new Calibration();
            cancel.UseGains = true;
            cancel.BeginBaseline(2);
            cancel.Update(InputAt(0, true, Neutral(), 0f, 0f, 0f));
            cancel.Update(InputAt(33, true, Neutral(), 10f, 0f, 0f));
            double oldOffset = cancel.GetOffset(Calibration.YawIndex);
            double oldGain = cancel.GetGain(Calibration.YawIndex);
            cancel.BeginBaseline(4);
            cancel.Update(InputAt(66, true, Neutral(), 20f, 0f, 0f));
            cancel.CancelBaseline();
            Check(!cancel.IsCalibrating && cancel.IsReady && cancel.UseGains &&
                  Math.Abs(cancel.GetOffset(Calibration.YawIndex) - oldOffset) < 1e-9 &&
                  Math.Abs(cancel.GetGain(Calibration.YawIndex) - oldGain) < 1e-9,
                "CancelBaseline preserves the previous valid calibration");
            cancel.Update(InputAt(99, true, Neutral(), 30f, 0f, 0f));
            Check(cancel.CollectedFrames == 0, "CancelBaseline prevents later baseline updates");

            // Active A -> sustained B without neutral must first deactivate A,
            // then trigger B on the next update (without a second hold delay).
            EmotionDetector emotions = new EmotionDetector();
            emotions.HoldMs = 10;
            FaceChannels angry = new FaceChannels();
            angry.BrowLowerL = angry.BrowLowerR = 1.0;
            angry.LipCornerDepressorL = angry.LipCornerDepressorR = 1.0;
            FaceChannels love = new FaceChannels();
            love.MouthSmile = 1.0;
            Check(emotions.Update(angry, 0) == null &&
                  emotions.Update(angry, 10) == emotions.AngryHotkey,
                "emotion A triggers after its hold");
            Check(emotions.Update(love, 11) == null && emotions.Update(love, 20) == null,
                "emotion B does not reset/deactivate before its hold");
            Check(emotions.Update(love, 21) == emotions.ResetHotkey,
                "active A to sustained B first returns ResetHotkey");
            Check(emotions.Update(love, 22) == emotions.LoveHotkey,
                "sustained B triggers after the reset");
            Check(emotions.Update(love, 23) == null, "emotion B does not retrigger while held");
        }

        static void RunHeadCalibrationRegressions() {
            string exeDir = Path.GetDirectoryName(typeof(EngineTest).Assembly.Location);
            string legacyPath = Path.Combine(exeDir, "calib_legacy_head_test.txt");
            string headPath = Path.Combine(exeDir, "calib_head_test.txt");

            // A legacy file has the original 20 channels and no head keys.  It
            // remains a valid regular calibration, but positions are zero until
            // a separate head baseline has completed.
            WriteCalibrationFile(legacyPath, true, false, false, "0", "1");
            BlendshapeEngine legacyEngine = new BlendshapeEngine();
            bool legacyLoaded = legacyEngine.Calib.Load(legacyPath);
            Check(legacyLoaded && legacyEngine.Calib.IsReady &&
                  !legacyEngine.Calib.HeadCalibrationReady,
                "legacy 20-channel Load leaves head baseline unready");
            FaceInput legacyInput = InputAt(0, true, Neutral(), 0f, 0f, 0f);
            legacyInput.HeadX = 1.0;
            legacyInput.HeadY = 2.0;
            legacyInput.HeadZ = 3.0;
            FaceChannels legacyPosition = legacyEngine.Process(legacyInput);
            Check(legacyPosition.HeadX == 0.0 && legacyPosition.HeadY == 0.0 &&
                  legacyPosition.HeadZ == 0.0,
                "positions are zero without a head baseline");
            File.Delete(legacyPath);

            // Full new baseline: X/Y/Z ranges are 2/4/2, so offsets are
            // 2/12/3 and gains are 0.5/0.25/0.5 respectively.
            BlendshapeEngine headEngine = new BlendshapeEngine();
            headEngine.Calib.UseGains = true;
            headEngine.Calib.BeginBaseline(2);
            FaceInput head0 = InputAt(0, true, Neutral(), 0f, 0f, 0f);
            head0.HeadX = 1.0; head0.HeadY = 10.0; head0.HeadZ = 2.0;
            FaceInput head1 = InputAt(33, true, Neutral(), 0f, 0f, 0f);
            head1.HeadX = 3.0; head1.HeadY = 14.0; head1.HeadZ = 4.0;
            headEngine.Process(head0);
            headEngine.Process(head1);
            Check(headEngine.Calib.IsReady && headEngine.Calib.HeadCalibrationReady &&
                  Math.Abs(headEngine.Calib.headOffset[0] - 2.0) < 1e-9 &&
                  Math.Abs(headEngine.Calib.headOffset[1] - 12.0) < 1e-9 &&
                  Math.Abs(headEngine.Calib.headOffset[2] - 3.0) < 1e-9 &&
                  Math.Abs(headEngine.Calib.headGain[0] - 0.5) < 1e-9 &&
                  Math.Abs(headEngine.Calib.headGain[1] - 0.25) < 1e-9 &&
                  Math.Abs(headEngine.Calib.headGain[2] - 0.5) < 1e-9,
                "new baseline collects independent head offsets and gains");

            BlendshapeEngine noGainEngine = new BlendshapeEngine();
            noGainEngine.Calib.UseGains = false;
            noGainEngine.Calib.BeginBaseline(2);
            noGainEngine.Process(head0);
            noGainEngine.Process(head1);
            Check(noGainEngine.Calib.headGain[0] == 1.0 && noGainEngine.Calib.headGain[1] == 1.0 &&
                  noGainEngine.Calib.headGain[2] == 1.0,
                "head gains stay disabled when UseGains is false");

            headEngine.Calib.Save(headPath);
            Calibration loadedHead = new Calibration();
            bool headLoaded = loadedHead.Load(headPath);
            Check(headLoaded && loadedHead.HeadCalibrationReady &&
                  Math.Abs(loadedHead.headOffset[0] - 2.0) < 1e-9 &&
                  Math.Abs(loadedHead.headGain[1] - 0.25) < 1e-9,
                "Save/Load preserves head readiness, offsets and gains");

            BlendshapeEngine loadedEngine = new BlendshapeEngine();
            bool engineHeadLoaded = loadedEngine.Calib.Load(headPath);
            loadedEngine.ResetSmoothing();
            FaceInput afterHead = InputAt(66, true, Neutral(), 0f, 0f, 0f);
            afterHead.HeadX = 4.0; afterHead.HeadY = 16.0; afterHead.HeadZ = 5.0;
            FaceChannels relative = loadedEngine.Process(afterHead);
            Check(engineHeadLoaded && Math.Abs(relative.HeadX - 1.0) < 1e-9 &&
                  Math.Abs(relative.HeadY - 1.0) < 1e-9 &&
                  Math.Abs(relative.HeadZ - 1.0) < 1e-9,
                "loaded head baseline produces relative calibrated positions");

            // The head baseline can also be collected independently of the
                // regular 20-channel baseline.
            BlendshapeEngine independent = new BlendshapeEngine();
            independent.Calib.BeginHeadBaseline(2);
            FaceInput independent0 = InputAt(0, true, Neutral(), 0f, 0f, 0f);
            independent0.HeadX = 5.0; independent0.HeadY = 5.0; independent0.HeadZ = 5.0;
            FaceChannels independentPosition = independent.Process(independent0);
            Check(!independent.Calib.IsReady && !independent.Calib.HeadCalibrationReady &&
                  independentPosition.HeadX == 0.0 && independentPosition.HeadY == 0.0 &&
                  independentPosition.HeadZ == 0.0,
                "independent head collection does not activate regular calibration");
            FaceInput independent1 = InputAt(33, true, Neutral(), 0f, 0f, 0f);
            independent1.HeadX = 7.0; independent1.HeadY = 9.0; independent1.HeadZ = 11.0;
            independent.Process(independent1);
            Check(independent.Calib.HeadCalibrationReady && !independent.Calib.IsReady,
                "independent head baseline can finish separately");

            // Partial and non-finite head data are rejected transactionally,
                // leaving the previously loaded valid head calibration intact.
            WriteHeadCalibrationFile(headPath, true, true, "99");
            bool partialHead = loadedHead.Load(headPath);
            Check(!partialHead && loadedHead.HeadCalibrationReady &&
                  Math.Abs(loadedHead.headOffset[0] - 2.0) < 1e-9,
                "partial head Load is rejected without changing state");
            WriteHeadCalibrationFile(headPath, true, false, "NaN");
            bool nanHead = loadedHead.Load(headPath);
            Check(!nanHead && loadedHead.HeadCalibrationReady &&
                  Math.Abs(loadedHead.headOffset[0] - 2.0) < 1e-9,
                "non-finite head Load is rejected without activation");

            double oldHeadOffset = loadedHead.headOffset[0];
            loadedHead.BeginHeadBaseline(2);
            loadedHead.Update(independent0);
            loadedHead.CancelBaseline();
            Check(!loadedHead.IsHeadCalibrating && loadedHead.HeadCalibrationReady &&
                  loadedHead.HeadCollectedFrames == 0 &&
                  Math.Abs(loadedHead.headOffset[0] - oldHeadOffset) < 1e-9,
                "CancelBaseline preserves a previous head calibration");
            File.Delete(headPath);
        }

        static bool InRange(double v, double lo, double hi) {
            return v >= lo && v <= hi;
        }

        static string F(double v) {
            return v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
