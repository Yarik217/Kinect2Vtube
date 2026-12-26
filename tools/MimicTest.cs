// MimicTest — проверка гипотезы «рантайм Kinect доставляет события (IsAvailableChanged,
// FrameArrived) COM-колбэками на поток, вызвавший Open(); консольному приложению нужен
// НАСТОЯЩИЙ message-pump (PM_REMOVE) на этом же потоке (STA).
// Порядок инициализации — как в сэмпле FaceBasics-WPF (источники ДО Open()).
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Kinect;
using Microsoft.Kinect.Face;

class MimicTest
{
    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int x;
        public int y;
    }

    //WIN32 MSG: hwnd, message, wParam, lParam, time, POINT pt.  Do not omit
    // time/pt: PeekMessage writes the complete structure on x64.
    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    const uint PM_REMOVE = 1;

    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG msg);

    static volatile bool _avail;
    static long _faceFrames;

    static void OnIsAvailableChanged(object sender, IsAvailableChangedEventArgs e)
    {
        _avail = e.IsAvailable;
        Console.WriteLine("IsAvailableChanged -> " + e.IsAvailable);
    }

    static void OnFaceFrameArrived(object sender, HighDefinitionFaceFrameArrivedEventArgs e)
    {
        using (HighDefinitionFaceFrame f = e.FrameReference.AcquireFrame())
        {
            if (f != null && f.IsFaceTracked) Interlocked.Increment(ref _faceFrames);
        }
    }

    [STAThread]
    static int Main()
    {
        int exitCode = 0;
        KinectSensor sensor = null;
        BodyFrameReader bodyReader = null;
        HighDefinitionFaceFrameSource faceSource = null;
        HighDefinitionFaceFrameReader faceReader = null;

        Console.WriteLine("MimicTest: STA + real pump (PM_REMOVE) + sample order");
        try
        {
            sensor = KinectSensor.GetDefault();
            if (sensor == null)
            {
                Console.WriteLine("FAIL: no sensor");
                exitCode = 2;
            }
            else
            {
                sensor.IsAvailableChanged += OnIsAvailableChanged;
                try
                {
                    var mapper = sensor.CoordinateMapper;
                    var fd = sensor.ColorFrameSource.FrameDescription;
                    Console.WriteLine("color frame desc: " + fd.Width + "x" + fd.Height);
                    bodyReader = sensor.BodyFrameSource.OpenReader();
                    faceSource = new HighDefinitionFaceFrameSource(sensor);
                    faceReader = faceSource.OpenReader();
                    faceReader.FrameArrived += OnFaceFrameArrived;
                    Console.WriteLine("sources opened BEFORE Open()");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("source setup err: " + ex.GetType().Name + ": " + ex.Message);
                    exitCode = 3;
                }

                if (exitCode == 0)
                {
                    sensor.Open();
                    Console.WriteLine("opened. IsAvailable=" + sensor.IsAvailable + " ID='" + sensor.UniqueKinectId + "'");

                    Stopwatch sw = Stopwatch.StartNew();
                    long nextReport = 0;
                    while (sw.ElapsedMilliseconds < 20000)
                    {
                        MSG m;
                        while (PeekMessage(out m, IntPtr.Zero, 0, 0, PM_REMOVE))
                        {
                            TranslateMessage(ref m);
                            DispatchMessage(ref m);
                        }
                        if (sw.ElapsedMilliseconds >= nextReport)
                        {
                            Console.WriteLine("[" + sw.ElapsedMilliseconds + "ms] evtAvail=" + _avail +
                                " sensor.IsAvailable=" + sensor.IsAvailable +
                                " faceFrames=" + Interlocked.Read(ref _faceFrames));
                            nextReport += 2000;
                        }
                        Thread.Sleep(50);
                    }
                    Console.WriteLine("RESULT avail=" + _avail + " faceFrames=" + Interlocked.Read(ref _faceFrames));
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL: " + ex.GetType().Name + ": " + ex.Message);
            exitCode = 1;
        }
        finally
        {
            // Release SDK objects even when setup, Open(), or the pump failed.
            if (faceReader != null)
            {
                try { faceReader.FrameArrived -= OnFaceFrameArrived; } catch { }
                try { faceReader.Dispose(); } catch { }
            }
            if (bodyReader != null)
            {
                try { bodyReader.Dispose(); } catch { }
            }
            faceSource = null; // HighDefinitionFaceFrameSource has no Dispose in Kinect SDK 2.0.
            if (sensor != null)
            {
                try { sensor.IsAvailableChanged -= OnIsAvailableChanged; } catch { }
                try { sensor.Close(); } catch { }
            }
        }
        Console.WriteLine("DONE exit=" + exitCode);
        return exitCode;
    }
}
