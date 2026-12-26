// Mapping.cs — таблица соответствия каналов FaceChannels/FaceInput -> ТРЕКИНГ-входы
// VTube Studio (InjectParameterDataRequest принимает ТОЛЬКО имена из
// InputParameterListRequest; Live2D-имена -> errorID 453).
// Хранится в секции "parameters" config.json:
//   {"channel":"...","param":"...","func":"linear|max","scale":1,"offset":0,"clamp":[-1,1]}
//   channel — имя канала FaceChannels (или HeadX/HeadY/HeadZ из FaceInput,
//   или два через запятую при func=max);
//   value = clamp(channel * scale + offset); при func=max — clamp(max(channel1, channel2) * scale + offset).
// Загрузка/сохранение — через собственный Json (src\vts\Json.cs).
using System;
using System.Collections.Generic;
using System.IO;
using KinectVTuber.Capture;
using KinectVTuber.Engine;
using KinectVTuber.Vts;

namespace KinectVTuber
{
    public class ParameterMapping
    {
        // ===== одна запись таблицы =====
        public class Entry
        {
            public string Channel = "";    // одно имя канала; при func=max — два через запятую
            public string Param = "";      // id параметра Live2D (VTS)
            public string Func = "linear"; // linear | max
            public double Scale = 1.0;
            public double Offset = 0.0;
            public double ClampMin = -1.0;
            public double ClampMax = 1.0;
            // ChanList — Channel, разбитый один раз при загрузке (аудит W-13:
            // Split(',') каждый кадр в 30 Гц потоке — лишние аллокации).
            public string[] ChanList;
        }

        public List<Entry> Entries = new List<Entry>();

        // ===== дефолтная разумная таблица (зеркало src\config.json) =====
        // ВАЖНО: InjectParameterDataRequest принимает ТОЛЬКО ТРЕКИНГ-параметры из
        // InputParameterListRequest (defaultParameters/customParameters), НЕ Live2D-имена
        // модели (иначе errorID 453). Имена ниже — трекинг-входы hijiki (живой список
        // 16.12.2026, проверено агентом vts-protocol).
        public static ParameterMapping DefaultTable()
        {
            ParameterMapping m = new ParameterMapping();
            // Углы головы (предложение лида 16.12.2026: Pitch->X, Yaw->Y, Roll->Z;
            // знаки/оси проверяем живьём — при инверсии править scale в config.json):
            // В конвенции VTS FaceAngleX = поворот влево-вправо (yaw), FaceAngleY =
            // подъём-опускание (pitch) — подтверждено akari.vtube.json ("Face Left/Right
            // Rotation" <- FaceAngleX, "Face Up/Down Rotation" <- FaceAngleY).
            m.Add("HeadPitchDeg", "FaceAngleY", "linear", 1.0, 0.0, -20, 20);
            m.Add("HeadYawDeg", "FaceAngleX", "linear", 1.0, 0.0, -30, 30);
            m.Add("HeadRollDeg", "FaceAngleZ", "linear", 1.0, 0.0, -90, 90);
            // Положение головы: FaceInput.HeadX/Y/Z (camera space, метры).
            // TODO(live): scale/знаки и офсет Z (абсолютная дистанция от сенсора) — живьём.
            m.Add("HeadX", "FacePositionX", "linear", 5.0, 0.0, -15, 15);
            m.Add("HeadY", "FacePositionY", "linear", 5.0, 0.0, -15, 15);
            m.Add("HeadZ", "FacePositionZ", "linear", 5.0, 0.0, -10, 10);
            m.Add("GazeX", "EyeLeftX", "linear", 1.0, 0.0, -1, 1);
            m.Add("GazeX", "EyeRightX", "linear", 1.0, 0.0, -1, 1);
            m.Add("GazeY", "EyeLeftY", "linear", 1.0, 0.0, -1, 1);
            m.Add("GazeY", "EyeRightY", "linear", 1.0, 0.0, -1, 1);
            m.Add("EyeLOpen", "EyeOpenLeft", "linear", 1.0, 0.0, 0, 1);
            m.Add("EyeROpen", "EyeOpenRight", "linear", 1.0, 0.0, 0, 1);
            // BrowLower -> BrowLeftY/BrowRightY: семантику направления проверить живьём;
            // если инверсия — поправить scale=1 offset=0 в config.json.
            // Брови: эмпирически (живой тест юзера 16.12.2026) работают стандартные
            // входы BrowLeftY/BrowRightY (VTS дефолтно маппит их); вход "Brows"
            // из akari.vtube.json инъекции не принимает — не использовать.
            m.Add("BrowLowerL", "BrowLeftY", "linear", -1.0, 0.25, 0, 1);
            m.Add("BrowLowerR", "BrowRightY", "linear", -1.0, 0.25, 0, 1);
            m.Add("MouthSmile", "MouthSmile", "linear", 2.5, 0.0, 0, 1);
            m.Add("MouthOpen", "MouthOpen", "linear", 2.5, 0.0, 0, 1);
            m.Add("CheekPuffL,CheekPuffR", "CheekPuff", "max", 3.0, 0.0, 0, 1);
            // Прочие доступные трекинг-входы (живой список 16.12.2026, docs\VTS_PROTOCOL.md):
            // Brows, TongueOut, FaceAngry, MousePositionX/Y, VoiceVolume, VoiceFrequency —
            // добавляйте строки в config.json при необходимости.
            return m;
        }

        public void Add(string channel, string param, string func, double scale, double offset,
                        double clampMin, double clampMax)
        {
            Entry e = new Entry();
            e.Channel = channel;
            e.Param = param;
            e.Func = func;
            e.Scale = scale;
            e.Offset = offset;
            e.ClampMin = clampMin;
            e.ClampMax = clampMax;
            e.ChanList = e.Channel.Split(',');
            Entries.Add(e);
        }

        // ===== загрузка из config.json (секция "parameters") =====
        public static ParameterMapping Load(string configPath)
        {
            if (!File.Exists(configPath)) return DefaultTable();
            JsonValue root;
            try { root = JsonValue.Parse(File.ReadAllText(configPath)); }
            catch { return DefaultTable(); }

            JsonValue arr = root["parameters"];
            if (arr == null || arr.Kind != JsonValue.ValueKind.Array) return DefaultTable();

            ParameterMapping m = new ParameterMapping();
            for (int i = 0; i < arr.Count; i++)
            {
                JsonValue e = arr.ItemAt(i);
                if (e == null) continue;
                Entry en = new Entry();
                en.Channel = e.GetString("channel", "");
                en.Param = e.GetString("param", "");
                string f = e.GetString("func", "linear");
                en.Func = f.Length == 0 ? "linear" : f;
                en.Scale = e.GetDouble("scale", 1.0);
                en.Offset = e.GetDouble("offset", 0.0);
                JsonValue cl = e["clamp"];
                if (cl != null && cl.Kind == JsonValue.ValueKind.Array && cl.Count >= 2)
                {
                    en.ClampMin = cl.ItemAt(0).AsDouble();
                    en.ClampMax = cl.ItemAt(1).AsDouble();
                }
                if (en.Channel.Length == 0 || en.Param.Length == 0) continue; // битая запись — пропускаем
                en.ChanList = en.Channel.Split(',');
                m.Entries.Add(en);
            }
            if (m.Entries.Count == 0) return DefaultTable();
            return m;
        }

        // ===== сохранение секции "parameters" в config.json (остальные секции сохраняются) =====
        public static void Save(string configPath, ParameterMapping mapping)
        {
            JsonValue root;
            if (File.Exists(configPath))
            {
                try { root = JsonValue.Parse(File.ReadAllText(configPath)); }
                catch { root = JsonValue.NewObject(); }
            }
            else
            {
                root = JsonValue.NewObject();
            }
            JsonValue arr = JsonValue.NewArray();
            foreach (Entry e in mapping.Entries)
            {
                JsonValue je = JsonValue.NewObject();
                je.SetField("channel", JsonValue.Of(e.Channel));
                je.SetField("param", JsonValue.Of(e.Param));
                if (e.Func != "linear") je.SetField("func", JsonValue.Of(e.Func));
                je.SetField("scale", JsonValue.Of(e.Scale));
                je.SetField("offset", JsonValue.Of(e.Offset));
                JsonValue cl = JsonValue.NewArray();
                cl.AddItem(JsonValue.Of(e.ClampMin));
                cl.AddItem(JsonValue.Of(e.ClampMax));
                je.SetField("clamp", cl);
                arr.AddItem(je);
            }
            root.SetField("parameters", arr);
            File.WriteAllText(configPath, JsonValue.Serialize(root));
        }

        // ===== значение канала по имени =====
        // Имена каналов FaceChannels; HeadX/HeadY/HeadZ берутся из FaceInput
        // (положение головы в camera space), если input передан.
        public static double GetChannelValue(FaceChannels ch, FaceInput input, string name)
        {
            if (name == "HeadX") return input != null ? input.HeadX : 0;
            if (name == "HeadY") return input != null ? input.HeadY : 0;
            if (name == "HeadZ") return input != null ? input.HeadZ : 0;
            return GetChannelValue(ch, name);
        }

        public static double GetChannelValue(FaceChannels ch, string name)
        {
            if (name == null) return 0;
            switch (name)
            {
                case "HeadYawDeg": return ch.HeadYawDeg;
                case "HeadPitchDeg": return ch.HeadPitchDeg;
                case "HeadRollDeg": return ch.HeadRollDeg;
                case "EyeLOpen": return ch.EyeLOpen;
                case "EyeROpen": return ch.EyeROpen;
                case "MouthOpen": return ch.MouthOpen;
                case "MouthSmile": return ch.MouthSmile;
                case "MouthPucker": return ch.MouthPucker;
                case "MouthStretchL": return ch.MouthStretchL;
                case "MouthStretchR": return ch.MouthStretchR;
                case "JawSlide": return ch.JawSlide;
                case "CheekPuffL": return ch.CheekPuffL;
                case "CheekPuffR": return ch.CheekPuffR;
                case "LowerLipDepressorL": return ch.LowerLipDepressorL;
                case "LowerLipDepressorR": return ch.LowerLipDepressorR;
                case "LipCornerDepressorL": return ch.LipCornerDepressorL;
                case "LipCornerDepressorR": return ch.LipCornerDepressorR;
                case "BrowLowerL": return ch.BrowLowerL;
                case "BrowLowerR": return ch.BrowLowerR;
                case "GazeX": return ch.GazeX;
                case "GazeY": return ch.GazeY;
                default: return 0; // неизвестный канал -> нейль (0)
            }
        }

        // ===== сборка списка пар (id параметра, значение) для отправки в VTS =====
        public List<KeyValuePair<string, double>> BuildParameterList(FaceChannels ch)
        {
            return BuildParameterList(ch, null);
        }

        public List<KeyValuePair<string, double>> BuildParameterList(FaceChannels ch, FaceInput input)
        {
            List<KeyValuePair<string, double>> result = new List<KeyValuePair<string, double>>();
            if (Entries == null) return result;
            foreach (Entry e in Entries)
            {
                double v;
                if (e.Func == "max")
                {
                    string[] names = e.ChanList ?? e.Channel.Split(',');
                    v = double.NegativeInfinity;
                    foreach (string n in names)
                    {
                        double cv = GetChannelValue(ch, input, n.Trim());
                        if (cv > v) v = cv;
                    }
                    if (v == double.NegativeInfinity) v = 0;
                    // scale/offset применяются и к результату max (баг найден GateTest'ом):
                    v = v * e.Scale + e.Offset;
                }
                else if (e.Func == "avg")
                {
                    string[] names = e.ChanList ?? e.Channel.Split(',');
                    v = 0.0;
                    int cnt = 0;
                    foreach (string n in names)
                    {
                        v += GetChannelValue(ch, input, n.Trim());
                        cnt++;
                    }
                    v = cnt > 0 ? v / cnt : 0.0;
                    v = v * e.Scale + e.Offset;
                }
                else
                {
                    v = GetChannelValue(ch, input, e.Channel) * e.Scale + e.Offset;
                }
                // моргание: глаза закрываются независимо от каналов
                // (имена трекинг-входов EyeOpenLeft/EyeOpenRight)
                if (ch.BlinkFlag && (e.Param == "EyeOpenLeft" || e.Param == "EyeOpenRight"))
                    v = 0;
                if (v < e.ClampMin) v = e.ClampMin;
                if (v > e.ClampMax) v = e.ClampMax;
                result.Add(new KeyValuePair<string, double>(e.Param, v));
            }
            return result;
        }

        // ===== per-model миграция бровей (RESEARCH.md 16.12.2026) =====
        // akari.vtube.json маппит ВСЕ бровные параметры модели с одного входа
        // "Brows" (0..1 -> height -0.5..0.7, form -0.8..1.0): BrowLeftY/BrowRightY
        // модель не слушает, injections в них — пустая трата кадра. Если среди
        // живых трекинг-входов есть "Brows" и НЕТ BrowLeftY — заменяем per-side
        // записи одной avg-записью: нейтральное лицо -> Brows=0.42 (form ~0),
        // полное хмурь (browLowerer=1) -> Brows=0 (form -0.8, height -0.5:
        // брови опущены и сведены).
        public static void MigrateBrowsToSingleInput(ParameterMapping m)
        {
            List<Entry> keep = new List<Entry>();
            bool found = false;
            foreach (Entry e in m.Entries)
            {
                if (e.Param == "BrowLeftY" || e.Param == "BrowRightY") found = true;
                else keep.Add(e);
            }
            if (!found) return;
            Entry br = new Entry();
            br.Channel = "BrowLowerL,BrowLowerR";
            br.Param = "Brows";
            br.Func = "avg";
            br.Scale = -0.42;
            br.Offset = 0.42;
            br.ClampMin = 0.0;
            br.ClampMax = 1.0;
            br.ChanList = new string[] { "BrowLowerL", "BrowLowerR" };
            keep.Add(br);
            m.Entries.Clear();
            foreach (Entry e in keep) m.Entries.Add(e);
        }
    }
}
