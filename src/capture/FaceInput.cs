// ============================================================================
// FaceInput — снапшот одного HD Face кадра Kinect v2.
// Это ОБЩИЙ КОНТРАКТ между слоем захвата (KinectFaceTracker) и движком:
// здесь ЗАПРЕЩЕНО использовать типы Microsoft.Kinect / Microsoft.Kinect.Face.
//
// Build (единая команда csc, C# 5, x64; запускать из папки kinect-vtuber):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /platform:x64 /out:tools\KinectFaceTest.exe /r:"C:\Windows\Microsoft.NET\assembly\GAC_64\Microsoft.Kinect\v4.0_2.0.0.0__31bf3856ad364e35\Microsoft.Kinect.dll" /r:"C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409\bin\Microsoft.Kinect.Face.dll" src\capture\FaceInput.cs src\capture\KinectFaceTracker.cs tools\KinectFaceTest.cs
// ============================================================================

namespace KinectVTuber.Capture
{
    public sealed class FaceInput
    {
        public long TimestampMs;          // монотонный Stopwatch.ElapsedMilliseconds
        public long RelativeTicks;        // Kinect TimeSpan ticks для синхронизации RGB и IR
        public bool FaceTracked;
        public float[] AnimWeights;       // длина 17, индекс = (int)FaceShapeAnimations:
                                         //  0 JawOpen, 1 LipPucker, 2 JawSlideRight, 3 LipStretcherRight,
                                         //  4 LipStretcherLeft, 5 LipCornerPullerLeft, 6 LipCornerPullerRight,
                                         //  7 LipCornerDepressorLeft, 8 LipCornerDepressorRight, 9 LeftcheekPuff,
                                         // 10 RightcheekPuff, 11 LefteyeClosed, 12 RighteyeClosed,
                                         // 13 RighteyebrowLowerer, 14 LefteyebrowLowerer,
                                         // 15 LowerlipDepressorLeft, 16 LowerlipDepressorRight
        public float YawDeg, PitchDeg, RollDeg;  // поворот головы, градусы (см. комментарии знака в KinectFaceTracker)
        public double HeadX, HeadY, HeadZ;       // HeadPivotPoint в camera space (метры)
        public float AlignmentQuality;    // 1.0 = High, 0.5 = Low
    }
}