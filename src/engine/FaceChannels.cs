using System;

namespace KinectVTuber.Engine {
    // Output channel snapshot for one frame.
    // All channels are 0..1 unless noted otherwise:
    //  - HeadYawDeg/HeadPitchDeg/HeadRollDeg: degrees, relative to the calibration baseline.
    //  - GazeX/GazeY: -1..1.
    //  - EyeLOpen/EyeROpen: 1 = fully open, 0 = fully closed. Сырые веса Kinect
    //    без обработки (запрос юзера 16.12.2026; backup\eyes-2026-12-16).
    // Plain struct: Process() returns it by value, no per-frame allocations.
    public struct FaceChannels {
        // A default struct has zero-valued eye fields (closed eyes).  Engine
        // early-out paths use this factory instead of returning default(FaceChannels).
        public static FaceChannels Neutral() {
            FaceChannels ch = new FaceChannels();
            ch.EyeLOpen = 1.0;
            ch.EyeROpen = 1.0;
            ch.HeadPositionValid = true;
            return ch;
        }

        // Head angles (degrees, relative to calibration base)
        public double HeadYawDeg;
        public double HeadPitchDeg;
        public double HeadRollDeg;

        // Eyes
        public double EyeLOpen;
        public double EyeROpen;

        // Mouth
        public double MouthOpen;
        public double MouthSmile;
        public double MouthPucker;
        public double MouthStretchL;
        public double MouthStretchR;
        public double JawSlide;
        public double MouthPress, MouthShrug, MouthUpperUp, MouthLowerDown;

        // Cheeks
        public double CheekPuffL;
        public double CheekPuffR;

        // Lower lip / lip corners
        public double LowerLipDepressorL;
        public double LowerLipDepressorR;
        public double LipCornerDepressorL;
        public double LipCornerDepressorR;

        // Brows
        public double BrowLowerL;
        public double BrowLowerR;

        // Gaze, -1..1 (phase 1: derived from head angles; iris module can override)
        public double GazeX;
        public double GazeY;

        // Положение головы: relative camera-space values after the separate
        // HeadX/Y/Z baseline; zero while that baseline is not ready.
        public double HeadX, HeadY, HeadZ;
        public bool HeadPositionValid;

        // Optional normalized body position supplied by the RGB facial
        // transformation matrix. These channels do not replace metric Kinect
        // HeadX/Y/Z values; ParameterMapping prefers them only when valid.
        public double BodyPosX, BodyPosY, BodyPosZ;
        public bool BodyPositionValid;

        // Detailed ARKit brow channels. BrowYL/BrowYR are signed Y values in
        // [-1,1]; legacy BrowLowerL/R remain for existing VTS mappings.
        public double BrowYL, BrowYR;
        public double BrowAngleL, BrowAngleR;
        public double BrowFormL, BrowFormR;
    }
}
