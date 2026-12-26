// GuiShot.cs — визуальная проверка раскладки TuneForm БЕЗ Kinect/VTS:
// форма строится на stub-сессии (Mapping + Engine) и рендерится в PNG через
// DrawToBitmap. Запуск: GuiShot.exe [config.json] [output.png].
// По умолчанию используются config.json рядом с exe и C:\Temp\pv\gui.png.
using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using KinectVTuber;
using KinectVTuber.Engine;

static class GuiShot
{
    [STAThread]
    static int Main(string[] args)
    {
        int exitCode = 0;
        Program.Session s = null;
        try
        {
            string cfgPath = args.Length > 0
                ? args[0]
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
            string outPath = args.Length > 1
                ? args[1]
                : Path.Combine(@"C:\Temp\pv", "gui.png");

            // AppConfig.Load intentionally supplies defaults for a missing file.  This
            // diagnostic tool must not silently render a different configuration.
            if (!File.Exists(cfgPath))
            {
                Console.Error.WriteLine("FAIL: config file does not exist: " + cfgPath);
                return 2;
            }

            s = new Program.Session();
            s.Cfg = AppConfig.Load(cfgPath);
            s.Mapping = ParameterMapping.Load(s.Cfg.ConfigPath);
            s.Engine = new BlendshapeEngine();
            // GuiShot must render the same mirror setting as the configured pipeline.
            s.Engine.MirrorLR = s.Cfg.MirrorLR;

            using (TuneForm f = new TuneForm(s.Cfg, s))
            {
                f.Show();
                for (int i = 0; i < 20; i++) Application.DoEvents();

                string fullOutPath = Path.GetFullPath(outPath);
                string outDirectory = Path.GetDirectoryName(fullOutPath);
                if (!string.IsNullOrEmpty(outDirectory)) Directory.CreateDirectory(outDirectory);

                using (Bitmap bmp = new Bitmap(f.Width, f.Height))
                {
                    f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                    bmp.Save(fullOutPath, System.Drawing.Imaging.ImageFormat.Png);
                }
                Console.WriteLine("saved " + fullOutPath + " " + f.Width + "x" + f.Height +
                    " MirrorLR=" + s.Engine.MirrorLR);
                f.Close();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex.GetType().Name + ": " + ex.Message);
            exitCode = 1;
        }
        finally
        {
            // Session can own resources even though GuiShot does not start them.
            if (s != null)
            {
                try { if (s.Tracker != null) s.Tracker.Stop(); } catch { }
                try { if (s.Client != null) s.Client.Dispose(); } catch { }
                try { if (s.Stopping != null) s.Stopping.Dispose(); } catch { }
            }
        }
        return exitCode;
    }
}
