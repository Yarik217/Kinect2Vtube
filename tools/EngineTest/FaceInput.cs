namespace KinectVTuber.Capture {
  public sealed class FaceInput {
    public long TimestampMs;
    public bool FaceTracked;
    public float[] AnimWeights;   // 17 весов 0..1
    public float YawDeg, PitchDeg, RollDeg;
    public double HeadX, HeadY, HeadZ;
    public float AlignmentQuality;
  }
}
