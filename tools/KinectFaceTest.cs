// ============================================================================
// KinectFaceTest — консольный харнесс живого теста слоя захвата лица.
// Запуск: tools\KinectFaceTest.exe (сенсор должен быть свободен от других
// приложений; тест работает ≤ 15 секунд и корректно освобождает сенсор).
//
// Build (единая команда csc, C# 5, x64; запускать из папки kinect-vtuber):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /platform:x64 /out:tools\KinectFaceTest.exe /r:"C:\Windows\Microsoft.NET\assembly\GAC_64\Microsoft.Kinect\v4.0_2.0.0.0__31bf3856ad364e35\Microsoft.Kinect.dll" /r:"C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409\bin\Microsoft.Kinect.Face.dll" src\capture\FaceInput.cs src\capture\KinectFaceTracker.cs tools\KinectFaceTest.cs
// ============================================================================

using System;
using System.Globalization;
using System.Threading;
using KinectVTuber.Capture;

namespace KinectVTuber.Tools
{
    internal static class Program
    {
        private const int MaxFrames = 300;
        private const int MaxMs = 15000;

        private const int ExitSuccess = 0;
        private const int ExitFailure = 1;
        private const int ExitStartFailed = 2;
        private const int ExitSensorUnavailable = 3;
        private const int ExitNoFaceFrames = 4;
        private const int ExitNoTrackedFace = 5;

        private static int _printed;
        private static long _lastYaw, _lastPitch, _lastRoll; // для финального сводного кадра (×1000)
        private static bool _lastTracked;

        private static int Main()
        {
            int exitCode = ExitSuccess;
            KinectFaceTracker tracker = null;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                Console.WriteLine("KinectFaceTest: start");

                tracker = new KinectFaceTracker();
                tracker.FaceFrame += OnFaceFrame;

                try
                {
                    tracker.Start();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Start FAILED: " + ex.GetType().Name + ": " + ex.Message);
                    Console.WriteLine("Проверь, не держит ли сенсор другое приложение (HDFaceBasics-WPF, FaceBasics-D2D, «Камера»).");
                    exitCode = ExitStartFailed;
                }

                if (exitCode == ExitSuccess)
                {
                    Console.WriteLine("SensorAvailable={0}", tracker.SensorAvailable);
                    if (!tracker.SensorAvailable)
                    {
                        Console.WriteLine("ВНИМАНИЕ: сенсор недоступен — проверь занимающие приложения и USB-хаб.");
                        exitCode = ExitSensorUnavailable;
                    }
                    else
                    {
                        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < MaxMs && _printed < MaxFrames)
                        {
                            Thread.Sleep(100);
                        }

                        Console.WriteLine("--- summary ---");
                        Console.WriteLine("elapsedMs={0}", sw.ElapsedMilliseconds);
                        Console.WriteLine("sensorAvailable={0}", tracker.SensorAvailable);
                        Console.WriteLine("bodyFrames={0} faceFrames={1} faceTrackedFrames={2} printed={3}",
                            tracker.BodyFrameCount, tracker.FaceFrameCount, tracker.FaceTrackedCount, _printed);
                        if (_lastTracked)
                        {
                            Console.WriteLine("lastYaw={0:F2} lastPitch={1:F2} lastRoll={2:F2} (x1000: {3} {4} {5})",
                                _lastYaw / 1000.0, _lastPitch / 1000.0, _lastRoll / 1000.0, _lastYaw, _lastPitch, _lastRoll);
                        }
                        else
                        {
                            Console.WriteLine("Ни одного кадра с IsFaceTracked=true — лицо не отслеживалось.");
                        }

                        if (tracker.FaceFrameCount == 0) exitCode = ExitNoFaceFrames;
                        else if (tracker.FaceTrackedCount == 0 || !_lastTracked) exitCode = ExitNoTrackedFace;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("FATAL: " + ex.GetType().Name + ": " + ex.Message);
                exitCode = ExitFailure;
            }
            finally
            {
                // Stop must run on every path, including Start failure and handler errors.
                if (tracker != null)
                {
                    try { tracker.FaceFrame -= OnFaceFrame; } catch { }
                    try { tracker.Stop(); }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Stop FAILED: " + ex.GetType().Name + ": " + ex.Message);
                        if (exitCode == ExitSuccess) exitCode = ExitFailure;
                    }
                }
            }
            Console.WriteLine("Sensor released, done. exit=" + exitCode);
            return exitCode;
        }

        private static void OnFaceFrame(FaceInput f)
        {
            if (f == null || f.AnimWeights == null || f.AnimWeights.Length < 17) return;
            int n = Interlocked.Increment(ref _printed);
            if (f.FaceTracked)
            {
                _lastTracked = true;
                _lastYaw = (long)(f.YawDeg * 1000);
                _lastPitch = (long)(f.PitchDeg * 1000);
                _lastRoll = (long)(f.RollDeg * 1000);
            }

            // Печатаем каждый кадр, но не чаще ~10 строк/сек, чтобы консоль не захлебнулась:
            // первые 30 кадров — все, дальше каждый 3-й.
            if (n > 30 && (n % 3) != 0) return;

            float[] w = f.AnimWeights;
            Console.WriteLine("[{0,6} ms] #{1} tracked={2} jawOpen={3:F2} eyeL={4:F2} eyeR={5:F2} " +
                "smileL={6:F2} smileR={7:F2} puffL={8:F2} puffR={9:F2} browL={10:F2} browR={11:F2} " +
                "yaw={12:F1} pitch={13:F1} roll={14:F1} q={15:F1} head=({16:F2},{17:F2},{18:F2})",
                f.TimestampMs, n, f.FaceTracked,
                w[0],  // JawOpen
                w[11], // LefteyeClosed
                w[12], // RighteyeClosed
                w[5],  // LipCornerPullerLeft  (улыбка L)
                w[6],  // LipCornerPullerRight (улыбка R)
                w[9],  // LeftcheekPuff
                w[10], // RightcheekPuff
                w[14], // LefteyebrowLowerer
                w[13], // RighteyebrowLowerer
                f.YawDeg, f.PitchDeg, f.RollDeg, f.AlignmentQuality,
                f.HeadX, f.HeadY, f.HeadZ);
        }
    }
}
