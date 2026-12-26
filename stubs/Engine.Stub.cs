// Engine.Stub.cs — compile-time contract stub; never deploy this build.
using System;
using KinectVTuber.Capture;

namespace KinectVTuber.Engine
{
    public struct FaceChannels
    {
        public double HeadYawDeg, HeadPitchDeg, HeadRollDeg;
        public double EyeLOpen, EyeROpen;
        public double MouthOpen, MouthSmile, MouthPucker, MouthStretchL, MouthStretchR;
        public double JawSlide;
        public double CheekPuffL, CheekPuffR;
        public double LowerLipDepressorL, LowerLipDepressorR;
        public double LipCornerDepressorL, LipCornerDepressorR;
        public double BrowLowerL, BrowLowerR;
        public double GazeX, GazeY;
        public double HeadX, HeadY, HeadZ;
        public bool HeadPositionValid;
        public static FaceChannels Neutral()
        {
            FaceChannels c = new FaceChannels();
            c.EyeLOpen = 1.0; c.EyeROpen = 1.0;
            c.HeadPositionValid = true;
            return c;
        }
    }

    public class Calibration
    {
        public const int ChannelCount = 20;
        public const int WeightChannelCount = 17;
        public const int YawIndex = 17, PitchIndex = 18, RollIndex = 19;
        public bool IsReady { get; private set; }
        public bool IsCalibrating { get; private set; }
        public int CollectedFrames { get; private set; }
        public int TargetFrames { get; private set; }
        public bool UseGains { get; set; }
        public Calibration() { TargetFrames = 90; }
        public void BeginBaseline(int frames) { TargetFrames = frames; CollectedFrames = 0; IsCalibrating = true; }
        public void CancelBaseline() { IsCalibrating = false; CollectedFrames = 0; }
        public void Update(FaceInput input)
        {
            if (!IsCalibrating || input == null || !input.FaceTracked) return;
            CollectedFrames++;
            if (CollectedFrames >= TargetFrames) { IsCalibrating = false; IsReady = true; }
        }
        public void Save(string path) { }
        public bool Load(string path) { return false; }
        public void Reset() { IsReady = false; IsCalibrating = false; CollectedFrames = 0; }
        public double GetOffset(int channel) { return 0.0; }
        public double GetGain(int channel) { return 1.0; }
    }

    public class EmotionDetector
    {
        public string ResetHotkey = "Remove Expressions";
        public string Update(FaceChannels ch, long now) { return null; }
        public void Reset() { }
    }

    public class BlendshapeEngine
    {
        private readonly Calibration _calib = new Calibration();
        public Calibration Calib { get { return _calib; } }
        public bool MirrorLR;
        public double SmoothingReleaseAlpha = 0.12;
        public void SetSmoothing(double alpha, double releaseAlpha, double deadZone) { }
        public FaceChannels Process(FaceInput input)
        {
            FaceChannels c = FaceChannels.Neutral();
            if (input != null)
            {
                c.HeadYawDeg = input.YawDeg;
                c.HeadPitchDeg = input.PitchDeg;
                c.HeadRollDeg = input.RollDeg;
                c.HeadX = input.HeadX; c.HeadY = input.HeadY; c.HeadZ = input.HeadZ;
                _calib.Update(input);
            }
            return c;
        }
    }
}
