using System;

namespace KinectVTuber.Engine {
    // Output channel snapshot for one frame.
    // All channels are 0..1 unless noted otherwise:
    //  - HeadYawDeg/HeadPitchDeg/HeadRollDeg: degrees, relative to the calibration baseline.
    //  - GazeX/GazeY: -1..1.
    //  - EyeLOpen/EyeROpen: 1 = fully open, 0 = fully closed.
    //  - BlinkFlag: true only on the frame where a blink event starts (eyes just closed).
    // Plain struct: Process() returns it by value, no per-frame allocations.
    public struct FaceChannels {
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

        // Blink event flag for this frame
        public bool BlinkFlag;
    }
}
