// MappingTest — офлайн-проверка ParameterMapping.BuildParameterList на синтетических
// данных (без сенсора и VTS): scale/offset/clamp, func=max, blink-override, HeadX/Y/Z из FaceInput.
using System;
using System.Collections.Generic;
using System.IO;
using KinectVTuber;
using KinectVTuber.Capture;
using KinectVTuber.Engine;
using KinectVTuber.Vts;

static class MappingTest
{
    static int fails = 0;

    static void Check(string name, double actual, double expected)
    {
        bool ok = Math.Abs(actual - expected) < 1e-9;
        if (!ok) fails++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + ": actual=" + actual + " expected=" + expected);
    }

    static double Val(List<KeyValuePair<string, double>> list, string param)
    {
        foreach (KeyValuePair<string, double> kv in list)
            if (kv.Key == param) return kv.Value;
        fails++;
        Console.WriteLine("FAIL: параметр " + param + " отсутствует в списке");
        return double.NaN;
    }

    static void Main(string[] args)
    {
        ParameterMapping m = ParameterMapping.DefaultTable();
        Console.WriteLine("entries: " + m.Entries.Count);
        Check("entries count", m.Entries.Count, 17);

        FaceChannels ch = new FaceChannels();
        ch.HeadYawDeg = -20; ch.HeadPitchDeg = 10; ch.HeadRollDeg = 120; // clamp 90
        ch.EyeLOpen = 1; ch.EyeROpen = 0.8;
        ch.MouthOpen = 0.5; ch.MouthSmile = 0.8;
        ch.CheekPuffL = 0.2; ch.CheekPuffR = 0.6;
        ch.BrowLowerL = 0.3; ch.BrowLowerR = 0;
        ch.GazeX = 0.5; ch.GazeY = -0.25;

        FaceInput input = new FaceInput();
        input.FaceTracked = true;
        input.HeadX = 0.4; input.HeadY = 0.3; input.HeadZ = 1.63;
        ch.HeadX = 0.4; ch.HeadY = 0.3; ch.HeadZ = 1.63;

        List<KeyValuePair<string, double>> list = m.BuildParameterList(ch, input);
        Check("entries in list", list.Count, 17);
        Check("FaceAngleX (yaw)", Val(list, "FaceAngleX"), -20);
        Check("FaceAngleY (pitch)", Val(list, "FaceAngleY"), 10);
        Check("FaceAngleZ (roll clamp 90)", Val(list, "FaceAngleZ"), 90);
        Check("FacePositionX (0.4*5)", Val(list, "FacePositionX"), 2);
        Check("FacePositionY (0.3*5)", Val(list, "FacePositionY"), 1.5);
        Check("FacePositionZ (1.63*5 clamp 8.15)", Val(list, "FacePositionZ"), 8.15);
        Check("EyeLeftX (gaze)", Val(list, "EyeLeftX"), 0.5);
        Check("EyeRightX (gaze)", Val(list, "EyeRightX"), 0.5);
        Check("EyeLeftY (gaze)", Val(list, "EyeLeftY"), -0.25);
        Check("EyeRightY (gaze)", Val(list, "EyeRightY"), -0.25);
        Check("EyeOpenLeft (raw channel)", Val(list, "EyeOpenLeft"), 1);
        Check("EyeOpenRight (raw channel)", Val(list, "EyeOpenRight"), 0.8);
        Check("BrowLeftY (clamp 0 of 1-4*0.3)", Val(list, "BrowLeftY"), 0);
        Check("BrowRightY (0.25-0)", Val(list, "BrowRightY"), 0.25);
        Check("MouthOpen (0.5*2.5 clamp 1)", Val(list, "MouthOpen"), 1);
        Check("MouthSmile (0.8*2.5 clamp 1)", Val(list, "MouthSmile"), 1);
        Check("CheekPuff (max 0.6*3 clamp 1)", Val(list, "CheekPuff"), 1);

        // одноаргументная перегрузка (контракт): позиция берётся из каналов;
        // при нулевых каналах FacePosition = 0
        ch.HeadX = 0; ch.HeadY = 0; ch.HeadZ = 0;
        list = m.BuildParameterList(ch);
        Check("FacePositionX (zero channels)", Val(list, "FacePositionX"), 0);

        // Save/Load round-trip без зависит от пользовательского config.json.
        string cfg = Path.Combine(Path.GetTempPath(), "kinect-mapping-test-config.json");
        ParameterMapping.Save(cfg, m, false);
        ParameterMapping cm = ParameterMapping.Load(cfg);
        Console.WriteLine("config entries: " + cm.Entries.Count);
        Check("config entries count", cm.Entries.Count, 17);
        File.Delete(cfg);

        // ---- avg func + per-model миграция бровей (RESEARCH.md 16.12.2026) ----
        ParameterMapping mig = ParameterMapping.DefaultTable();
        ParameterMapping.MigrateBrowsToSingleInput(mig);
        int hasBrows = 0, hasOld = 0;
        foreach (ParameterMapping.Entry e in mig.Entries)
        {
            if (e.Param == "Brows" && e.Func == "avg") hasBrows++;
            if (e.Param == "BrowLeftY" || e.Param == "BrowRightY") hasOld++;
        }
        Check("migrate: single Brows avg entry", hasBrows == 1 && hasOld == 0 ? 1 : 0, 1);

        FaceChannels chB = default(FaceChannels);
        chB.BrowLowerL = 1.0; chB.BrowLowerR = 1.0;
        double bv = double.NaN;
        foreach (KeyValuePair<string, double> kv in mig.BuildParameterList(chB))
            if (kv.Key == "Brows") bv = kv.Value;
        Check("migrate: full frown -> Brows=0", bv, 0.0);
        chB.BrowLowerL = 0.0; chB.BrowLowerR = 0.0;
        bv = double.NaN;
        foreach (KeyValuePair<string, double> kv in mig.BuildParameterList(chB))
            if (kv.Key == "Brows") bv = kv.Value;
        Check("migrate: neutral -> Brows=0.42", bv, 0.42);

        // Input HeadX/Y/Z имеет приоритет над channels.
        FaceChannels empty = default(FaceChannels);
        FaceInput positioned = new FaceInput();
        positioned.HeadX = 0.4; positioned.HeadY = 0.3; positioned.HeadZ = 1.63;
        list = m.BuildParameterList(empty, positioned);
        Check("input HeadX priority", Val(list, "FacePositionX"), 2);
        Check("input HeadY priority", Val(list, "FacePositionY"), 1.5);
        Check("input HeadZ priority", Val(list, "FacePositionZ"), 8.15);

        // Calibrated channels override raw input when HeadPositionValid is set.
        FaceChannels calibrated = default(FaceChannels);
        calibrated.HeadPositionValid = true;
        calibrated.HeadX = 0.1; calibrated.HeadY = 0.2; calibrated.HeadZ = 0.3;
        list = m.BuildParameterList(calibrated, positioned);
        Check("calibrated HeadX priority", Val(list, "FacePositionX"), 0.5);
        Check("calibrated HeadY priority", Val(list, "FacePositionY"), 1.0);
        Check("calibrated HeadZ priority", Val(list, "FacePositionZ"), 1.5);

        // Invalid channel and func are rejected instead of silently becoming zero/linear.
        bool invalidChannel = false, invalidFunc = false;
        try { m.Add("NoSuchChannel", "X", "linear", 1, 0, 0, 1); }
        catch (ArgumentException) { invalidChannel = true; }
        try { m.Add("MouthOpen", "X", "mx", 1, 0, 0, 1); }
        catch (ArgumentException) { invalidFunc = true; }
        Check("invalid channel rejected", invalidChannel ? 1 : 0, 1);
        Check("invalid func rejected", invalidFunc ? 1 : 0, 1);

        // Migration never creates duplicate Brows IDs.
        ParameterMapping dup = ParameterMapping.DefaultTable();
        dup.Add("BrowLowerL", "Brows", "linear", 1, 0, 0, 1);
        ParameterMapping.MigrateBrowsToSingleInput(dup);
        int browsCount = 0;
        foreach (ParameterMapping.Entry e in dup.Entries) if (e.Param == "Brows") browsCount++;
        Check("migration duplicate Brows prevented", browsCount, 1);

        // GUI base scale / percent / mirror persist without cumulative multiplication.
        ParameterMapping persisted = ParameterMapping.DefaultTable();
        persisted.Entries[0].BaseScale = 2.5;
        persisted.Entries[0].UiPercent = 200;
        persisted.Entries[0].Scale = 5.0;
        ParameterMapping.Save(cfg, persisted, false);
        ParameterMapping loaded = ParameterMapping.Load(cfg);
        Check("baseScale round-trip", loaded.Entries[0].BaseScale, 2.5);
        Check("uiPercent round-trip", loaded.Entries[0].UiPercent, 200);
        Check("scale round-trip", loaded.Entries[0].Scale, 5.0);
        JsonValue root = JsonValue.Parse(File.ReadAllText(cfg));
        Check("mirror false round-trip", root["eyes"]["mirror"].AsBool() ? 1 : 0, 0);
        File.Delete(cfg);

        Console.WriteLine(fails == 0 ? "MAPPING TEST: ALL PASS" : ("MAPPING TEST: " + fails + " FAIL"));
        Environment.Exit(fails == 0 ? 0 : 1);
    }

}
