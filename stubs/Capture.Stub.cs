// Capture.Stub.cs — compile-time contract stub; never deploy this build.
using System;

namespace KinectVTuber.Capture
{
    public class FaceInput
    {
        public long TimestampMs;
        public bool FaceTracked;
        public float[] AnimWeights = new float[17];
        public float YawDeg, PitchDeg, RollDeg;
        public double HeadX, HeadY, HeadZ;
        public float AlignmentQuality;
    }

    public class KinectFaceTracker : IDisposable
    {
        public event Action<FaceInput> FaceFrame;
        public bool SensorAvailable { get { return true; } }
        public bool SourcesReady { get { return true; } }
        public void Start() { }
        public void Stop() { }
        public bool WaitForAvailable(int timeoutMs) { return true; }
        public void Dispose() { Stop(); }
    }
}
