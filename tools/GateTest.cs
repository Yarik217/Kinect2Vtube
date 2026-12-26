// GateTest — проверка простого конвейера глаз ( BlendshapeEngine, запрос юзера
// 16.12.2026 «начнём с нуля»: без гейтов/адаптивных окон) и цепочки щёк
// engine->mapping (DefaultTable). Синтетика, без сенсора/VTS и локального config.
using System;
using System.Collections.Generic;
using KinectVTuber;
using KinectVTuber.Capture;
using KinectVTuber.Engine;

static class GateTest
{
    static int fails = 0;

    static void Check(string name, bool ok, string detail)
    {
        if (!ok) fails++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + ": " + detail);
    }

    static FaceInput MakeInput(double pitch, double wL, double wR, double puffL, double puffR, long t)
    {
        FaceInput fi = new FaceInput();
        fi.TimestampMs = t;
        fi.FaceTracked = true;
        fi.PitchDeg = (float)pitch;
        fi.YawDeg = 0f;
        fi.RollDeg = 0f;
        fi.AnimWeights = new float[17];
        fi.AnimWeights[11] = (float)wL; // LefteyeClosed
        fi.AnimWeights[12] = (float)wR; // RighteyeClosed
        fi.AnimWeights[9] = (float)puffL;  // LeftcheekPuff
        fi.AnimWeights[10] = (float)puffR; // RightcheekPuff
        fi.HeadX = 0.1f; fi.HeadY = 0.1f; fi.HeadZ = 1.5f;
        return fi;
    }

    static void Calibrate(BlendshapeEngine eng)
    {
        // Eye closure tests must use a valid baseline.  Without one the
        // engine intentionally keeps both eyes open and ignores eye noise.
        eng.Calib.BeginBaseline(2);
        for (int i = 0; i < 2; i++)
            eng.Process(MakeInput(0.0, 0, 0, 0, 0, i * 33));
        eng.ResetSmoothing();
    }

    static void Main()
    {
        // --- A: подъём лица +25° при «закрытых» весах -> глаза ЗАКРЫТЫ (гейт pitch убран)
        BlendshapeEngine engA = new BlendshapeEngine();
        Calibrate(engA);
        FaceChannels chA = default(FaceChannels);
        for (int i = 0; i < 6; i++)
        {
            chA = engA.Process(MakeInput(25.0, 0.9, 0.9, 0, 0, 1000 + i * 33));
        }
        Check("A: pitch=25, глаза закрыты (сырые веса, гейтов нет)", chA.EyeLOpen < 0.25 && chA.EyeROpen < 0.25,
            "eyeL=" + chA.EyeLOpen.ToString("F2") + " eyeR=" + chA.EyeROpen.ToString("F2"));

        // --- B: прямое лицо, те же «закрытые» веса -> глаза закрыты + blink-событие
        BlendshapeEngine engB = new BlendshapeEngine();
        Calibrate(engB);
        FaceChannels chB = default(FaceChannels);
        for (int i = 0; i < 6; i++)
        {
            chB = engB.Process(MakeInput(0.0, 0.9, 0.9, 0, 0, 1000 + i * 33));
        }
        Check("B: pitch=0, глаза закрыты (сырые веса)", chB.EyeLOpen < 0.25 && chB.EyeROpen < 0.25,
            "eyeL=" + chB.EyeLOpen.ToString("F2") + " eyeR=" + chB.EyeROpen.ToString("F2"));

        // --- C: DefaultTable, несaturated cheek value (scale=3, max=0.2 -> 0.6)
        ParameterMapping m = ParameterMapping.DefaultTable();
        FaceChannels chC = new FaceChannels();
        chC.CheekPuffL = 0.1;
        chC.CheekPuffR = 0.2;
        chC.HeadX = 0.1;
        chC.HeadY = 0.1;
        chC.HeadZ = 1.5;
        // Use the channel snapshot, not raw FaceInput positions: the engine's
        // head baseline is intended to supply relative camera-space values.
        List<KeyValuePair<string, double>> list = m.BuildParameterList(chC);
        double puff = double.NaN;
        foreach (KeyValuePair<string, double> kv in list)
            if (kv.Key == "CheekPuff") puff = kv.Value;
        Check("C: DefaultTable CheekPuff scale=3 -> 0.6", Math.Abs(puff - 0.6) < 1e-6, "puff=" + puff);

        // --- D: relative channel positions use scale=5 without clamp saturation
        double px = double.NaN, pz = double.NaN;
        foreach (KeyValuePair<string, double> kv in list)
        {
            if (kv.Key == "FacePositionX") px = kv.Value;
            if (kv.Key == "FacePositionZ") pz = kv.Value;
        }
        Check("D: FacePositionX=0.5 (scale 5)", Math.Abs(px - 0.5) < 1e-6, "x=" + px);
        Check("D: FacePositionZ=7.5 (scale 5)", Math.Abs(pz - 7.5) < 1e-6, "z=" + pz);

        // --- E: едва прикрытый глаз -> модель преимущественно открыта, но пропорционально
        BlendshapeEngine engE = new BlendshapeEngine();
        Calibrate(engE);
        FaceChannels chE = default(FaceChannels);
        for (int i = 0; i < 6; i++)
            chE = engE.Process(MakeInput(0.0, 0.10, 0.10, 0, 0, 1000 + i * 33));
        Check("E: slight closure -> mostly open", chE.EyeLOpen > 0.6 && chE.EyeLOpen < 0.95,
            "eyeL=" + chE.EyeLOpen.ToString("F2") + " eyeR=" + chE.EyeROpen.ToString("F2"));

        // --- F: сильный yaw + «закрытые» веса -> глаз закрыт (yaw-gate убран)
        BlendshapeEngine engF = new BlendshapeEngine();
        Calibrate(engF);
        FaceChannels chF = default(FaceChannels);
        FaceInput inF = MakeInput(0.0, 0.8, 0.8, 0, 0, 1000);
        inF.YawDeg = 25f;
        for (int i = 0; i < 6; i++)
            chF = engF.Process(inF);
        Check("F: yaw=25 + closed weights -> closed", chF.EyeLOpen < 0.25, "eyeL=" + chF.EyeLOpen.ToString("F2"));

        // --- G: without calibration, eye noise must not close either eye
        BlendshapeEngine engG = new BlendshapeEngine();
        FaceChannels chG = default(FaceChannels);
        for (int i = 0; i < 12; i++)
            chG = engG.Process(MakeInput(0.0, 0.9, 0.9, 0, 0, 1000 + i * 33));
        Check("G: no-calibration eye fallback stays open",
            chG.EyeLOpen == 1.0 && chG.EyeROpen == 1.0,
            "eyeL=" + chG.EyeLOpen.ToString("F2") + " eyeR=" + chG.EyeROpen.ToString("F2"));

        // --- H: a timestamp-zero loss expires once and stays neutral/open
        BlendshapeEngine engH = new BlendshapeEngine();
        engH.HoldOnLostMs = 100;
        FaceInput validH = MakeInput(0.0, 0, 0, 0, 0, 0);
        validH.AnimWeights[0] = 0.8f;
        engH.Process(validH);
        FaceInput lostH = MakeInput(0.0, 0, 0, 0, 0, 0);
        lostH.FaceTracked = false;
        engH.Process(lostH); // held frame at timestamp zero
        lostH.TimestampMs = 101;
        FaceChannels expiredH = engH.Process(lostH);
        lostH.TimestampMs = 102;
        FaceChannels laterH = engH.Process(lostH);
        Check("H: face-loss cycle stays expired/neutral/open",
            expiredH.EyeLOpen == 1.0 && expiredH.EyeROpen == 1.0 && expiredH.MouthOpen == 0.0 &&
            laterH.EyeLOpen == 1.0 && laterH.EyeROpen == 1.0 && laterH.MouthOpen == 0.0,
            "expiredL=" + expiredH.EyeLOpen.ToString("F2") + " laterL=" + laterH.EyeLOpen.ToString("F2"));
        FaceChannels nullH = engH.Process(null);
        Check("H: null frame is neutral/open",
            nullH.EyeLOpen == 1.0 && nullH.EyeROpen == 1.0 && nullH.MouthOpen == 0.0,
            "nullL=" + nullH.EyeLOpen.ToString("F2"));

        Console.WriteLine(fails == 0 ? "GATE TEST: ALL PASS" : ("GATE TEST: " + fails + " FAIL"));
        Environment.Exit(fails == 0 ? 0 : 1);
    }
}
