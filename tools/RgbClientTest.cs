using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using KinectVTuber;
using KinectVTuber.Capture;
using KinectVTuber.Engine;
using KinectVTuber.Vts;

// End-to-end synthetic TCP tests for RGB result deduplication, stale eye
// latches, brow mapping, and the 100 ms interpolation window.
static class RgbClientTest
{
    sealed class FakeSidecar : IDisposable
    {
        readonly TcpListener _listener;
        readonly Thread _thread;
        volatile bool _stop;
        public int Port;
        public Exception Error;
        public long NoFaceTicks = -1;

        public FakeSidecar()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _thread = new Thread(Run);
            _thread.IsBackground = true;
            _thread.Start();
        }

        void Run()
        {
            try
            {
                using (TcpClient client = _listener.AcceptTcpClient())
                using (NetworkStream stream = client.GetStream())
                {
                    while (!_stop)
                    {
                        string header = ReadLine(stream);
                        if (header == null) break;
                        JsonValue root = JsonValue.Parse(header);
                        long sequence = (long)root["sequence"].AsDouble();
                        long ticks = (long)root["relativeTicks"].AsDouble();
                        int length = (int)root["length"].AsDouble();
                        ReadExact(stream, length);
                        byte[] response = Encoding.UTF8.GetBytes(Response(sequence, ticks) + "\n");
                        stream.Write(response, 0, response.Length);
                        stream.Flush();
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_stop) Error = ex;
            }
        }

        static string ReadLine(NetworkStream stream)
        {
            StringBuilder builder = new StringBuilder();
            while (true)
            {
                int value = stream.ReadByte();
                if (value < 0) return builder.Length == 0 ? null : builder.ToString();
                if (value == '\n') return builder.ToString();
                if (value != '\r') builder.Append((char)value);
                if (builder.Length > 65536) throw new InvalidOperationException("header too long");
            }
        }

        static void ReadExact(NetworkStream stream, int length)
        {
            byte[] buffer = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int read = stream.Read(buffer, offset, length - offset);
                if (read <= 0) throw new InvalidOperationException("truncated payload");
                offset += read;
            }
        }

        string Response(long sequence, long ticks)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            bool noFace = ticks == NoFaceTicks;
            double yaw = ticks == 10000000L ? 0.0 : ticks == 10500000L ? 20.0 : 40.0;
            double blink = ticks == 10000000L ? 1.0 : 0.0;
            double brow = ticks == 10500000L ? 1.0 : ticks == 12500000L ? -1.0 : 0.0;
            return "{\"sequence\":" + sequence.ToString(ci) +
                ",\"relativeTicks\":" + ticks.ToString(ci) +
                ",\"faceFound\":" + (noFace ? "false" : "true") +
                ",\"blinkL\":" + blink.ToString("R", ci) +
                ",\"blinkR\":" + blink.ToString("R", ci) +
                ",\"browL\":" + brow.ToString("R", ci) +
                ",\"browR\":" + brow.ToString("R", ci) +
                ",\"gazeX\":0,\"gazeY\":0,\"jaw\":0,\"smile\":0" +
                ",\"mouthPress\":0.2,\"mouthShrug\":0.3" +
                ",\"mouthUpperUp\":0.4,\"mouthLowerDown\":0.5" +
                ",\"headMatrixValid\":" + (noFace ? "false" : "true") +
                ",\"headYawDeg\":" + yaw.ToString("R", ci) +
                ",\"headPitchDeg\":0,\"headRollDeg\":0" +
                ",\"headX\":0,\"headY\":0,\"headZ\":-40}";
        }

        public void Dispose()
        {
            _stop = true;
            try { _listener.Stop(); } catch { }
            try { _thread.Join(1000); } catch { }
        }
    }

    static int _failures;
    static int _checks;

    static void Check(string name, bool condition)
    {
        _checks++;
        if (!condition) _failures++;
        Console.WriteLine((condition ? "PASS " : "FAIL ") + name);
    }

    static RgbFrame Frame(long sequence, long ticks)
    {
        return new RgbFrame { Sequence = sequence, RelativeTicks = ticks, Jpeg = new byte[] { 1, 2, 3 } };
    }

    static FaceInput Input(long ticks)
    {
        FaceInput input = new FaceInput();
        input.FaceTracked = true;
        input.RelativeTicks = ticks;
        input.AnimWeights = new float[17];
        return input;
    }

    static RgbFaceClient Client(FakeSidecar server)
    {
        RgbFaceClient client = new RgbFaceClient();
        client.Host = "127.0.0.1";
        client.Port = server.Port;
        client.MirrorLR = false;
        client.RgbSmoothing = 0.0;
        client.Start();
        return client;
    }

    static bool WaitFor(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(20);
        }
        return condition();
    }

    static double Value(List<KeyValuePair<string, double>> list, string name)
    {
        foreach (KeyValuePair<string, double> pair in list)
            if (pair.Key == name) return pair.Value;
        return double.NaN;
    }

    static double BrowValue(RgbFaceClient client, FaceInput input, FaceChannels channels, string name)
    {
        ParameterMapping mapping = ParameterMapping.DefaultTable();
        List<KeyValuePair<string, double>> list = mapping.BuildParameterList(channels, input);
        client.ApplyBrowParameters(mapping, list, input);
        return Value(list, name);
    }

    static void TestDedupInterpolationAndBrow()
    {
        using (FakeSidecar server = new FakeSidecar())
        {
            RgbFaceClient client = Client(server);
            const long first = 10000000L;
            const long second = 10500000L;
            const long third = 12500000L;
            client.Enqueue(Frame(1, first));
            Check("first RGB result arrived", WaitFor(() => client.ResultCount == 1));

            FaceInput input = Input(first);
            FaceChannels channels = FaceChannels.Neutral();
            Check("first RGB frame applied", client.TryApply(input, ref channels));
            Check("raw blink establishes eye latch", client.LastLatchedL);
            Check("legacy brow channel stays neutral", Math.Abs(channels.BrowLowerL - 0.5) < 1e-9);
            double neutralBrow = BrowValue(client, input, channels, "BrowLeftY");
            Check("neutral signed brow maps to 0.5 without double transform",
                Math.Abs(neutralBrow - 0.5) < 1e-9);

            ParameterMapping custom = new ParameterMapping();
            custom.Add("BrowAngleL", "BrowLeftY", "linear", 2.0, 0.1, -1.0, 1.0);
            channels.BrowAngleL = 0.2;
            List<KeyValuePair<string, double>> customList = custom.BuildParameterList(channels, input);
            client.ApplyBrowParameters(custom, customList, input);
            Check("custom brow channel and scale are preserved",
                Math.Abs(Value(customList, "BrowLeftY") - 0.5) < 1e-9);

            ParameterMapping customSingle = new ParameterMapping();
            customSingle.Add("BrowLowerL", "Brows", "avg", 1.0, 0.0, 0.0, 1.0);
            channels.BrowLowerL = 0.2;
            channels.BrowLowerR = 0.8;
            List<KeyValuePair<string, double>> customSingleList = customSingle.BuildParameterList(channels, input);
            client.ApplyBrowParameters(customSingle, customSingleList, input);
            Check("custom single-Brows source is preserved",
                Math.Abs(Value(customSingleList, "Brows") - 0.2) < 1e-9);

            ParameterMapping customAverage = new ParameterMapping();
            customAverage.Add("BrowLowerL", "BrowLeftY", "avg", 1.0, 0.0, 0.0, 1.0);
            List<KeyValuePair<string, double>> customAverageList = customAverage.BuildParameterList(channels, input);
            client.ApplyBrowParameters(customAverage, customAverageList, input);
            Check("custom average brow mapping is preserved",
                Math.Abs(Value(customAverageList, "BrowLeftY") - 0.2) < 1e-9);

            ParameterMapping migrated = ParameterMapping.DefaultTable();
            ParameterMapping.MigrateBrowsToSingleInput(migrated);
            List<KeyValuePair<string, double>> migratedList = migrated.BuildParameterList(channels, input);
            client.ApplyBrowParameters(migrated, migratedList, input);
            Check("exact migrated BrowLower pair remains supported",
                Math.Abs(Value(migratedList, "Brows") - 0.5) < 1e-9);

            client.Enqueue(Frame(2, first));
            Check("duplicate Kinect timestamp rejected", WaitFor(() => client.DuplicateCount == 1));
            Check("duplicate did not create a result", client.ResultCount == 1);
            client.Enqueue(Frame(3, second));
            Check("second RGB result arrived", WaitFor(() => client.ResultCount == 2));

            input = Input(first + 250000L);
            channels = FaceChannels.Neutral();
            Check("RGB frame applied", client.TryApply(input, ref channels));
            Check("50 ms detections interpolated", client.InterpolatedCount == 1);
            Check("matrix head channel applied", channels.HeadYawDeg >= 0.0 && channels.HeadYawDeg <= 23.6);
            Check("matrix body channel applied", channels.BodyPositionValid);
            double raisedBrow = BrowValue(client, input, channels, "BrowLeftY");
            Check("raised signed brow moves upward", raisedBrow >= 0.5 && raisedBrow <= 1.0);

            ParameterMapping inverted = new ParameterMapping();
            inverted.Add("BrowLowerL", "BrowLeftY", "linear", 1.0, 0.25, 0.0, 1.0);
            List<KeyValuePair<string, double>> invertedList = inverted.BuildParameterList(channels, input);
            client.ApplyBrowParameters(inverted, invertedList, input);
            Check("positive scale reverses signed brow direction",
                Value(invertedList, "BrowLeftY") < 0.5);

            // Reuse the low-blink result on many IR frames. It must not release
            // the latch by inventing 33 ms detections.
            input = Input(second);
            client.TryApply(input, ref channels);
            for (int i = 0; i < 6; i++)
            {
                input = Input(second + (i + 1) * 1000L);
                client.TryApply(input, ref channels);
            }
            Check("stale result does not advance eye latch", client.LastLatchedL);

            client.Enqueue(Frame(4, third));
            Check("third RGB result arrived", WaitFor(() => client.ResultCount == 3));
            input = Input(second + 1000000L);
            client.TryApply(input, ref channels);
            Check("200 ms gap is not interpolated", client.InterpolatedCount == 1);
            client.Dispose();
            Check("fake sidecar completed without error", server.Error == null);
        }
    }

    static void TestNoFaceDoesNotInterpolate()
    {
        using (FakeSidecar server = new FakeSidecar())
        {
            const long first = 10000000L;
            const long loss = 10250000L;
            const long second = 10500000L;
            server.NoFaceTicks = loss;
            RgbFaceClient client = Client(server);
            client.Enqueue(Frame(1, first));
            Check("loss scenario first result", WaitFor(() => client.ResultCount == 1));
            client.Enqueue(Frame(2, loss));
            Check("loss scenario no-face result", WaitFor(() => client.ResultCount == 2));
            client.Enqueue(Frame(3, second));
            Check("loss scenario second good result", WaitFor(() => client.ResultCount == 3));
            FaceInput input = Input(loss);
            FaceChannels channels = FaceChannels.Neutral();
            client.TryApply(input, ref channels);
            Check("known no-face sample is not interpolated through", client.InterpolatedCount == 0);
            client.Dispose();
            Check("loss scenario sidecar completed without error", server.Error == null);
        }
    }

    static void TestConnectDoesNotHoldSync()
    {
        RgbFaceClient client = new RgbFaceClient();
        client.Host = "192.0.2.1"; // TEST-NET-1, intended to be unreachable
        client.Port = 47683;
        client.Start();
        Thread.Sleep(100);
        Stopwatch watch = Stopwatch.StartNew();
        bool unused = client.CalibrationReady;
        watch.Stop();
        Check("RGB property remains responsive during connect", watch.ElapsedMilliseconds < 500);
        client.Dispose();
    }

    static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        TestDedupInterpolationAndBrow();
        TestNoFaceDoesNotInterpolate();
        TestConnectDoesNotHoldSync();
        Console.WriteLine("Checks: " + _checks + ", failures: " + _failures);
        Console.WriteLine(_failures == 0 ? "RGB CLIENT TEST: ALL PASS" : "RGB CLIENT TEST: FAILURES");
        Environment.Exit(_failures == 0 ? 0 : 1);
    }
}
