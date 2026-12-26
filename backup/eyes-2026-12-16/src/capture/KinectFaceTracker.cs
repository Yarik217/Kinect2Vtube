// ============================================================================
// KinectFaceTracker — конвейер захвата HD Face с Kinect v2.
//   KinectSensor → BodyFrameReader (выбор ближайшего body по SpineBase)
//   → HighDefinitionFaceFrameSource.TrackingId → HighDefinitionFaceFrameReader
//   → FaceAlignment (AnimationUnits / FaceOrientation / HeadPivotPoint / Quality)
//   → FaceInput → событие FaceFrame.
//
// Потоки: события Kinect приходят в фоновых потоках SDK; FaceFrame публикуется
// синхронно в том же потоке (потребитель сам решает, куда его переносить).
// UI-поток не блокируется.
//
// Build (единая команда csc, C# 5, x64; запускать из папки kinect-vtuber):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /platform:x64 /out:tools\KinectFaceTest.exe /r:"C:\Windows\Microsoft.NET\assembly\GAC_64\Microsoft.Kinect\v4.0_2.0.0.0__31bf3856ad364e35\Microsoft.Kinect.dll" /r:"C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409\bin\Microsoft.Kinect.Face.dll" src\capture\FaceInput.cs src\capture\KinectFaceTracker.cs tools\KinectFaceTest.cs
// ============================================================================

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Kinect;
using Microsoft.Kinect.Face;

namespace KinectVTuber.Capture
{
    public sealed class KinectFaceTracker : IDisposable
    {
        // Публичный контракт (оркестратор):
        public event Action<FaceInput> FaceFrame;
        public bool SensorAvailable { get; private set; }

        // Диагностические счётчики (интерlocked; читаются харнессом/оркестратором).
        private long _bodyFrames;
        private long _faceFrames;
        private long _faceTrackedFrames;
        public long BodyFrameCount { get { return Interlocked.Read(ref _bodyFrames); } }
        public long FaceFrameCount { get { return Interlocked.Read(ref _faceFrames); } }
        public long FaceTrackedCount { get { return Interlocked.Read(ref _faceTrackedFrames); } }

        private readonly object _gate = new object();
        private KinectSensor _sensor;
        private BodyFrameReader _bodyReader;
        private HighDefinitionFaceFrameSource _faceSource;
        private HighDefinitionFaceFrameReader _faceReader;
        private ulong _assignedBodyId;   // 0 = ни одно body не назначено
        private bool _started;

        private const int BodyCount = 6;

        public void Start()
        {
            lock (_gate)
            {
                if (_started) return;
                _sensor = KinectSensor.GetDefault();
                if (_sensor == null)
                {
                    SensorAvailable = false;
                    throw new InvalidOperationException(
                        "KinectSensor.GetDefault() вернул null — сенсор не обнаружен.");
                }
                SensorAvailable = _sensor.IsAvailable;
                _sensor.IsAvailableChanged += OnIsAvailableChanged;
                _sensor.Open();
                if (_sensor.IsAvailable) OpenSources();
                _started = true;
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                if (!_started) return;
                _started = false;
                CloseSources();
                if (_sensor != null)
                {
                    _sensor.IsAvailableChanged -= OnIsAvailableChanged;
                    _sensor.Close();
                    _sensor = null;
                }
            }
        }

        // Ожидание готовности сенсора: Open() возвращает управление ДО готовности —
        // IsAvailable становится true лишь через ~1-2 с (event IsAvailableChanged).
        // Блокирующий опрос до timeoutMs; true = сенсор доступен (источники открыты).
        public bool WaitForAvailable(int timeoutMs)
        {
            int waited = 0;
            while (!SensorAvailable && waited < timeoutMs)
            {
                System.Threading.Thread.Sleep(100);
                waited += 100;
            }
            return SensorAvailable;
        }

        public void Dispose()
        {
            Stop();
        }

        private void OnIsAvailableChanged(object sender, IsAvailableChangedEventArgs e)
        {
            SensorAvailable = e.IsAvailable;
            lock (_gate)
            {
                if (!_started) return;
                if (e.IsAvailable) OpenSources();
                else CloseSources();
            }
        }

        private void OpenSources()
        {
            if (_bodyReader == null)
            {
                _bodyReader = _sensor.BodyFrameSource.OpenReader();
                _bodyReader.FrameArrived += OnBodyFrameArrived;
            }
            if (_faceSource == null)
            {
                _faceSource = new HighDefinitionFaceFrameSource(_sensor);
                _faceSource.TrackingIdLost += OnTrackingIdLost;
                _faceReader = _faceSource.OpenReader();
                _faceReader.FrameArrived += OnFaceFrameArrived;
            }
        }

        private void CloseSources()
        {
            if (_faceReader != null)
            {
                _faceReader.FrameArrived -= OnFaceFrameArrived;
                _faceReader.Dispose();
                _faceReader = null;
            }
            if (_faceSource != null)
            {
                // HighDefinitionFaceFrameSource не реализует IDisposable в SDK 2.0 —
                // только отписываемся и отпускаем ссылку.
                _faceSource.TrackingIdLost -= OnTrackingIdLost;
                _faceSource = null;
            }
            if (_bodyReader != null)
            {
                _bodyReader.FrameArrived -= OnBodyFrameArrived;
                _bodyReader.Dispose();
                _bodyReader = null;
            }
            _assignedBodyId = 0;
        }

        // ------------------------------------------------------------------
        // Body frames: выбираем ближайшую отслеживаемую body (как в сэмпле
        // HDFaceBasics-WPF — по длине вектора SpineBase от начала координат)
        // и назначаем её HD-face source.
        // ------------------------------------------------------------------
        private void OnBodyFrameArrived(object sender, BodyFrameArrivedEventArgs e)
        {
            Interlocked.Increment(ref _bodyFrames);
            using (BodyFrame frame = e.FrameReference.AcquireFrame())
            {
                if (frame == null) return;
                Body[] bodies = new Body[BodyCount];
                frame.GetAndRefreshBodyData(bodies);

                ulong bestId = 0;
                double bestDistSq = double.MaxValue;
                for (int i = 0; i < bodies.Length; i++)
                {
                    Body b = bodies[i];
                    if (b == null || !b.IsTracked) continue;
                    Joint spine = b.Joints[JointType.SpineBase];
                    if (spine.TrackingState == TrackingState.NotTracked) continue;
                    CameraSpacePoint p = spine.Position;
                    double d = p.X * p.X + p.Y * p.Y + p.Z * p.Z;
                    if (d < bestDistSq)
                    {
                        bestDistSq = d;
                        bestId = b.TrackingId;
                    }
                }

                HighDefinitionFaceFrameSource src = _faceSource;
                if (src != null && bestId != 0 && bestId != _assignedBodyId)
                {
                    src.TrackingId = bestId;
                    _assignedBodyId = bestId;
                }
            }
        }

        // ------------------------------------------------------------------
        // HD face потерял body: сбрасываем TrackingId и назначаем заново
        // со следующего body-кадра.
        // ------------------------------------------------------------------
        private void OnTrackingIdLost(object sender, TrackingIdLostEventArgs e)
        {
            _assignedBodyId = 0;
            HighDefinitionFaceFrameSource src = _faceSource;
            if (src != null) src.TrackingId = 0;
        }

        // ------------------------------------------------------------------
        // HD face frames: собираем FaceInput.
        // ------------------------------------------------------------------
        private void OnFaceFrameArrived(object sender, HighDefinitionFaceFrameArrivedEventArgs e)
        {
            using (HighDefinitionFaceFrame frame = e.FrameReference.AcquireFrame())
            {
                if (frame == null) return;
                Interlocked.Increment(ref _faceFrames);

                FaceInput input = new FaceInput();
                input.TimestampMs = Environment.TickCount;
                input.AnimWeights = new float[17];
                input.FaceTracked = frame.IsFaceTracked;

                if (input.FaceTracked)
                {
                    Interlocked.Increment(ref _faceTrackedFrames);
                    FaceAlignment fa = new FaceAlignment();
                    frame.GetAndRefreshFaceAlignmentResult(fa);

                    // Веса 0..1 по индексам FaceShapeAnimations; нет ключа — 0.
                    IReadOnlyDictionary<FaceShapeAnimations, float> units = fa.AnimationUnits;
                    if (units != null)
                    {
                        for (int i = 0; i < 17; i++)
                        {
                            float v;
                            FaceShapeAnimations key = (FaceShapeAnimations)i;
                            if (units.TryGetValue(key, out v)) input.AnimWeights[i] = v;
                        }
                    }

                    // Кватернион → углы Эйлера (формулы из сэмпла FaceBasics-WPF), градусы.
                    // Camera space Kinect: +X — вправо по изображению (= ЛЕВО пользователя,
                    // т.к. он смотрит в сенсор), +Y — вниз, +Z — от сенсора в сцену.
                    // Вывод знака (правая рука, кватернион = вращение вокруг оси):
                    //   yaw   > 0 — голова повёрнута ВЛЕВО пользователя (лицевой вектор → +X);
                    //   pitch > 0 — голова ЗАДЕРНУТА ВВЕРХ (взгляд вверх, подбородок вверх);
                    //   roll  > 0 — наклон головы к ЛЕВОМУ плечу пользователя (левое ухо вниз).
                    // Живьём проверить и при необходимости поменять знак на обратный.
                    Vector4 q = fa.FaceOrientation;
                    double x = q.X, y = q.Y, z = q.Z, w = q.W;
                    const double Rad2Deg = 180.0 / Math.PI;
                    input.YawDeg = (float)(Math.Asin(ClampUnit(2.0 * (w * y - x * z))) * Rad2Deg);
                    input.PitchDeg = (float)(Math.Atan2(2.0 * (y * z + w * x),
                        w * w - x * x - y * y + z * z) * Rad2Deg);
                    input.RollDeg = (float)(Math.Atan2(2.0 * (x * y + w * z),
                        w * w + x * x - y * y - z * z) * Rad2Deg);

                    CameraSpacePoint p = fa.HeadPivotPoint;
                    input.HeadX = p.X;
                    input.HeadY = p.Y;
                    input.HeadZ = p.Z;
                    input.AlignmentQuality = fa.Quality == FaceAlignmentQuality.High ? 1.0f : 0.5f;
                }

                Action<FaceInput> handler = FaceFrame;
                if (handler != null) handler(input);
            }
        }

        private static double ClampUnit(double v)
        {
            if (v > 1.0) return 1.0;
            if (v < -1.0) return -1.0;
            return v;
        }
    }
}
