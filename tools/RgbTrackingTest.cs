using System;
using System.Collections.Generic;
using System.IO;
using KinectVTuber;
using KinectVTuber.Capture;
using KinectVTuber.Engine;

// Synthetic tests for the clean-room RGB matrix/filter/interpolation layer.
// No camera, Kinect, sidecar, or VTube Studio connection is required.
static class RgbTrackingTest
{
    static int _failures;
    static int _checks;

    static void Check(string name, bool condition)
    {
        _checks++;
        if (!condition) _failures++;
        Console.WriteLine((condition ? "PASS " : "FAIL ") + name);
    }

    static RgbFrameResult Result(long ticks, double yaw, double pitch, double roll,
        double x, double y, double z)
    {
        RgbFrameResult result = new RgbFrameResult();
        result.FaceFound = true;
        result.RelativeTicks = ticks;
        result.HeadMatrixValid = true;
        result.HeadYawDeg = yaw;
        result.HeadPitchDeg = pitch;
        result.HeadRollDeg = roll;
        result.HeadX = x;
        result.HeadY = y;
        result.HeadZ = z;
        result.BrowL = 0.25;
        result.BrowR = -0.25;
        result.BrowAngleL = 0.2;
        result.BrowAngleR = -0.2;
        result.BrowFormL = 0.4;
        result.BrowFormR = -0.4;
        result.Jaw = 0.3;
        result.Smile = 0.4;
        result.MouthPress = 0.2;
        result.MouthShrug = 0.3;
        result.MouthUpperUp = 0.4;
        result.MouthLowerDown = 0.5;
        return result;
    }

    static long Ms(int value)
    {
        return TimeSpan.FromMilliseconds(value).Ticks;
    }

    static double Value(List<KeyValuePair<string, double>> list, string name)
    {
        foreach (KeyValuePair<string, double> pair in list)
            if (pair.Key == name) return pair.Value;
        return double.NaN;
    }

    static void TestOneEuro()
    {
        OneEuroFilter filter = new OneEuroFilter(1.0, 0.01, 1.0);
        Check("OneEuro first sample", filter.Process(0.0, 0) == 0.0);
        double filtered = filter.Process(1.0, Ms(33));
        Check("OneEuro smooths a step", filtered > 0.0 && filtered < 1.0);
        Check("OneEuro deduplicates time", filter.Process(1.0, Ms(33)) == filtered);
        double afterGap = filter.Process(0.0, Ms(1000));
        Check("OneEuro resets after a long gap", afterGap == 0.0);
        Check("OneEuro rejects non-finite input", double.IsNaN(filter.Process(double.NaN, Ms(1100))) == false);
    }

    static void TestHeadCalibrationAndMapping()
    {
        RgbTrackingProcessor processor = new RgbTrackingProcessor();
        processor.MirrorLR = false;
        processor.Smoothing = 0.0;
        RgbTrackingSample sample = null;
        for (int i = 0; i < 24; i++)
        {
            double yaw = i == 0 ? 0.0 : 10.0;
            double pitch = i == 0 ? 0.0 : 5.0;
            double roll = i == 0 ? 0.0 : 2.0;
            sample = processor.Process(Result(Ms(i * 33), yaw, pitch, roll, 0.0, 0.0, -40.0));
        }
        Check("matrix auto-neutral calibration", processor.CalibrationReady && sample.HeadValid);
        Check("matrix yaw gain and convergence", Math.Abs(sample.HeadYawDeg - 11.8) < 0.5);
        Check("matrix pitch gain and sign", Math.Abs(sample.HeadPitchDeg + 6.4) < 0.5);
        Check("matrix roll mirror-off sign", Math.Abs(sample.HeadRollDeg + 2.16) < 0.5);
        Check("matrix body position available", sample.BodyPositionValid);
        Check("mouth press/shrug channels filtered", sample.MouthPress >= 0.0 && sample.MouthPress <= 1.0 &&
            sample.MouthShrug >= 0.0 && sample.MouthShrug <= 1.0);

        processor.Calibrate();
        sample = processor.Process(Result(Ms(1000), 20.0, 0.0, 0.0, 0.0, 0.0, -40.0));
        Check("explicit calibration captures neutral", Math.Abs(sample.HeadYawDeg) < 0.001);
        sample = processor.Process(Result(Ms(1033), 30.0, 0.0, 0.0, 0.0, 0.0, -40.0));
        Check("calibration subsequent delta has correct sign", sample.HeadYawDeg > 0.0);
    }

    static void TestBodyPosition()
    {
        RgbTrackingProcessor processor = new RgbTrackingProcessor();
        processor.MirrorLR = false;
        processor.Smoothing = 0.0;
        RgbTrackingSample sample = null;
        for (int i = 0; i < 24; i++)
        {
            sample = processor.Process(Result(Ms(i * 33), 0.0, 0.0, 0.0,
                i == 0 ? 0.0 : 4.0, i == 0 ? 0.0 : 2.0, i == 0 ? -40.0 : -20.0));
        }
        Check("body X perspective mapping", sample.BodyPosX > 0.0 && sample.BodyPosX <= 1.0);
        Check("body Y perspective mapping", sample.BodyPosY > 0.0 && sample.BodyPosY <= 1.0);
        Check("body logarithmic depth mapping", sample.BodyPosZ > 0.0 && sample.BodyPosZ <= 1.0);
    }

    static void TestCalibrationCollectionAndPersistence()
    {
        RgbTrackingProcessor processor = new RgbTrackingProcessor();
        processor.MirrorLR = false;
        processor.BeginCalibration(3);
        processor.Process(Result(Ms(0), 10.0, 0.0, 0.0, 1.0, 0.0, -40.0));
        processor.Process(Result(Ms(33), 20.0, 0.0, 0.0, 2.0, 0.0, -40.0));
        Check("multi-frame calibration remains active", processor.CalibrationActive);
        processor.Process(Result(Ms(66), 30.0, 0.0, 0.0, 3.0, 0.0, -40.0));
        Check("multi-frame calibration completes", !processor.CalibrationActive && processor.CalibrationReady);
        string path = Path.Combine(Path.GetTempPath(), "kinect-rgb-calibration-test.txt");
        processor.SaveCalibration(path);
        string saved = File.ReadAllText(path);
        Check("calibration offsets are averaged", saved.Contains("Yaw=20") && saved.Contains("X=2"));
        RgbTrackingProcessor loaded = new RgbTrackingProcessor();
        Check("RGB calibration save/load", loaded.LoadCalibration(path));
        RgbTrackingSample sample = loaded.Process(Result(Ms(133), 20.0, 0.0, 0.0, 2.0, 0.0, -40.0));
        Check("loaded RGB calibration is neutral", Math.Abs(sample.HeadYawDeg) < 0.001);
        File.Delete(path);
    }

    static void TestInterpolationAndMapping()
    {
        RgbTrackingSample a = new RgbTrackingSample();
        RgbTrackingSample b = new RgbTrackingSample();
        a.ExpressionValid = b.ExpressionValid = true;
        a.HeadValid = b.HeadValid = true;
        a.BodyPositionValid = b.BodyPositionValid = true;
        a.BrowL = 0.0; b.BrowL = 1.0;
        a.HeadYawDeg = 0.0; b.HeadYawDeg = 20.0;
        a.BodyPosX = -1.0; b.BodyPosX = 1.0;
        a.MouthPress = 0.0; b.MouthPress = 1.0;
        RgbTrackingSample middle = RgbTrackingSample.Interpolate(a, b, 0.25);
        Check("detection interpolation value", Math.Abs(middle.BrowL - 0.25) < 1e-9);
        Check("detection interpolation head", Math.Abs(middle.HeadYawDeg - 5.0) < 1e-9);
        Check("detection interpolation body", Math.Abs(middle.BodyPosX + 0.5) < 1e-9);
        Check("detection interpolation mouth press", Math.Abs(middle.MouthPress - 0.25) < 1e-9);

        FaceChannels channels = new FaceChannels();
        channels.HeadPositionValid = true;
        channels.HeadX = 1.0;
        channels.BodyPositionValid = true;
        channels.BodyPosX = 0.5;
        ParameterMapping mapping = ParameterMapping.DefaultTable();
        List<KeyValuePair<string, double>> list = mapping.BuildParameterList(channels);
        Check("RGB body position feeds existing VTS position mapping", Math.Abs(Value(list, "FacePositionX") - 2.5) < 1e-9);

        ParameterMapping custom = new ParameterMapping();
        custom.Add("BrowYL", "BrowLeftY", "linear", 0.5, 0.5, 0.0, 1.0);
        channels.BrowYL = 0.4;
        list = custom.BuildParameterList(channels);
        Check("signed brow channel maps to VTS [0,1] range", Math.Abs(Value(list, "BrowLeftY") - 0.7) < 1e-9);
    }

    static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        TestOneEuro();
        TestHeadCalibrationAndMapping();
        TestBodyPosition();
        TestCalibrationCollectionAndPersistence();
        TestInterpolationAndMapping();
        Console.WriteLine("Checks: " + _checks + ", failures: " + _failures);
        Console.WriteLine(_failures == 0 ? "RGB TRACKING TEST: ALL PASS" : "RGB TRACKING TEST: FAILURES");
        Environment.Exit(_failures == 0 ? 0 : 1);
    }
}
