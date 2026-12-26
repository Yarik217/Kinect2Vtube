// EmotionTest — комбо-детектор эмоций (EmotionDetector): гистерезис HoldMs,
// триггер хоткеев, сброс выражений. Синтетика, без сенсора/VTS. C# 5.
using System;
using KinectVTuber.Engine;

static class EmotionTest
{
    static int fails = 0;

    static void Check(string name, bool ok, string detail)
    {
        if (!ok) fails++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + ": " + detail);
    }

    static FaceChannels Ch(double browL, double browR, double cornerL, double cornerR,
                           double smile, double open)
    {
        FaceChannels c = default(FaceChannels);
        c.BrowLowerL = browL; c.BrowLowerR = browR;
        c.LipCornerDepressorL = cornerL; c.LipCornerDepressorR = cornerR;
        c.MouthSmile = smile; c.MouthOpen = open;
        return c;
    }

    static void Main()
    {
        EmotionDetector d = new EmotionDetector();
        long t = 1000;

        // нейтраль: событий нет вообще
        bool neutralQuiet = true;
        for (int i = 0; i < 20; i++)
        {
            string r = d.Update(Ch(0, 0, 0, 0, 0, 0), t);
            if (r != null) neutralQuiet = false;
            t += 33;
        }
        Check("neutral: no events", neutralQuiet, "");

        // злость: комбо должно продержаться HoldMs (300 мс = ~10 кадров)
        string r1 = null;
        for (int i = 0; i < 12; i++)
        {
            r1 = d.Update(Ch(0.6, 0.6, 0.5, 0.5, 0, 0), t);
            t += 33;
            if (r1 != null) break;
        }
        Check("angry combo triggers after hold", r1 == "Angry Sign", "got=" + r1);
        r1 = d.Update(Ch(0.6, 0.6, 0.5, 0.5, 0, 0), t);
        Check("no repeat while combo held", r1 == null, "got=" + r1);

        // короткое выпадение комбо — сброса ещё нет (гистерезис)
        r1 = d.Update(Ch(0, 0, 0, 0, 0, 0), t);
        Check("no reset immediately on combo end", r1 == null, "got=" + r1);
        string r2 = null;
        for (int i = 0; i < 12; i++)
        {
            r2 = d.Update(Ch(0, 0, 0, 0, 0, 0), t);
            t += 33;
            if (r2 != null) break;
        }
        Check("reset event after neutral hold", r2 == "", "got='" + r2 + "'");

        // улыбка -> Heart Eyes
        r2 = null;
        for (int i = 0; i < 12; i++)
        {
            r2 = d.Update(Ch(0, 0, 0, 0, 0.9, 0), t);
            t += 33;
            if (r2 != null) break;
        }
        Check("smile triggers Heart Eyes", r2 == "Heart Eyes", "got=" + r2);

        // широкий рот -> сначала reset предыдущего toggle, затем Shock Sign
        r2 = null;
        bool resetBeforeShock = false;
        for (int i = 0; i < 20; i++)
        {
            r2 = d.Update(Ch(0, 0, 0, 0, 0, 0.9), t);
            t += 33;
            if (r2 == "" || r2 == "Remove Expressions")
            {
                resetBeforeShock = true;
                continue;
            }
            if (r2 != null) break;
        }
        Check("open mouth triggers Shock Sign after reset", resetBeforeShock && r2 == "Shock Sign",
            "reset=" + resetBeforeShock + " got=" + r2);

        // дребезг: однокадровые всплески комбо не триггерятся
        EmotionDetector d2 = new EmotionDetector();
        bool jitterQuiet = true;
        for (int i = 0; i < 30; i++)
        {
            FaceChannels c = (i % 3 == 0) ? Ch(0.9, 0.9, 0.9, 0.9, 0, 0) : Ch(0, 0, 0, 0, 0, 0);
            string r = d2.Update(c, 1000 + i * 33);
            if (r != null) jitterQuiet = false;
        }
        Check("single-frame combo spikes never trigger", jitterQuiet, "");

        // Direct A -> B without neutral: previous toggle expression must be reset first.
        EmotionDetector d3 = new EmotionDetector();
        t = 1000;
        for (int i = 0; i < 12; i++)
        {
            d3.Update(Ch(0.6, 0.6, 0.5, 0.5, 0, 0), t);
            t += 33;
        }
        bool resetSeen = false, loveSeen = false;
        for (int i = 0; i < 20; i++)
        {
            string r = d3.Update(Ch(0, 0, 0, 0, 0.9, 0), t);
            t += 33;
            if (r == "" || r == "Remove Expressions") resetSeen = true;
            if (r == "Heart Eyes") loveSeen = true;
        }
        Check("direct A->B resets previous expression", resetSeen && loveSeen,
            "reset=" + resetSeen + " love=" + loveSeen);

        Console.WriteLine(fails == 0 ? "EMOTION TEST: ALL PASS" : ("EMOTION TEST: " + fails + " FAIL"));
        Environment.Exit(fails == 0 ? 0 : 1);
    }
}
