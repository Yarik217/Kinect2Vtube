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
            public double BaseScale = -1.0; // исходный scale для GUI; -1 — не сохранён
            public int UiPercent = 100;     // сохранённый процент ползунка GUI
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
            if (func != "linear" && func != "max" && func != "avg")
                throw new ArgumentException("Unknown mapping func: " + func);
            Entry e = new Entry();
            e.Channel = channel;
            e.Param = param;
            e.Func = func;
            e.Scale = scale;
            e.Offset = offset;
            e.ClampMin = clampMin;
            e.ClampMax = clampMax;
            e.ChanList = e.Channel.Split(',');
            foreach (string rawName in e.ChanList)
            {
                string name = rawName.Trim();
                if (!IsKnownChannel(name)) throw new ArgumentException("Unknown channel: " + name);
            }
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
                en.BaseScale = e.GetDouble("baseScale", -1.0);
                en.UiPercent = e.GetInt("uiPercent", 100);
                if (en.UiPercent < 0) en.UiPercent = 0;
                if (en.UiPercent > 300) en.UiPercent = 300;
                if (en.Channel.Length == 0 || en.Param.Length == 0) continue; // битая запись — пропускаем
                if (en.Func != "linear" && en.Func != "max" && en.Func != "avg")
                {
                    Console.Error.WriteLine("WARN: неизвестный func '" + en.Func + "' в mapping, запись пропущена");
                    continue;
                }
                en.ChanList = en.Channel.Split(',');
                bool valid = true;
                foreach (string rawName in en.ChanList)
                {
                    string name = rawName.Trim();
                    if (!IsKnownChannel(name))
                    {
                        Console.Error.WriteLine("WARN: неизвестный channel '" + name + "' в mapping, запись пропущена");
                        valid = false;
                        break;
                    }
                }
                if (!valid) continue;
                m.Entries.Add(en);
            }
            if (m.Entries.Count == 0)
                throw new InvalidDataException("config.json содержит parameters, но нет корректных записей");
            return m;
        }

        // ===== сохранение секции "parameters" в config.json (остальные секции сохраняются) =====
        public static void Save(string configPath, ParameterMapping mapping)
        {
            Save(configPath, mapping, null);
        }

        public static void Save(string configPath, ParameterMapping mapping, bool? mirror)
        {
            if (mapping == null) throw new ArgumentNullException("mapping");
            JsonValue root;
            if (File.Exists(configPath))
            {
                try { root = JsonValue.Parse(File.ReadAllText(configPath)); }
                catch (Exception ex)
                {
                    throw new InvalidDataException("config.json повреждён; исходный файл не перезаписан", ex);
                }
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
                if (e.BaseScale >= 0) je.SetField("baseScale", JsonValue.Of(e.BaseScale));
                je.SetField("uiPercent", JsonValue.Of(e.UiPercent));
                JsonValue cl = JsonValue.NewArray();
                cl.AddItem(JsonValue.Of(e.ClampMin));
                cl.AddItem(JsonValue.Of(e.ClampMax));
                je.SetField("clamp", cl);
                arr.AddItem(je);
            }
            root.SetField("parameters", arr);
            if (mirror.HasValue)
            {
                JsonValue eyes = root["eyes"];
                if (eyes == null || eyes.Kind != JsonValue.ValueKind.Object) eyes = JsonValue.NewObject();
                eyes.SetField("mirror", JsonValue.Of(mirror.Value));
                root.SetField("eyes", eyes);
            }
            string tmp = configPath + ".tmp";
            File.WriteAllText(tmp, JsonValue.Serialize(root));
            try
            {
                if (File.Exists(configPath))
                {
                    try { File.Replace(tmp, configPath, null); }
                    catch { File.Copy(tmp, configPath, true); File.Delete(tmp); }
                }
                else File.Move(tmp, configPath);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        // ===== значение канала по имени =====
        public static bool IsKnownChannel(string name)
        {
            if (name == null) return false;
            switch (name)
            {
                case "HeadX": case "HeadY": case "HeadZ":
                case "HeadYawDeg": case "HeadPitchDeg": case "HeadRollDeg":
                case "BodyPosX": case "BodyPosY": case "BodyPosZ":
                case "EyeLOpen": case "EyeROpen":
                case "MouthOpen": case "MouthSmile": case "MouthPucker":
                case "MouthStretchL": case "MouthStretchR": case "JawSlide":
                case "MouthPress": case "MouthShrug":
                case "MouthUpperUp": case "MouthLowerDown":
                case "CheekPuffL": case "CheekPuffR":
                case "LowerLipDepressorL": case "LowerLipDepressorR":
                case "LipCornerDepressorL": case "LipCornerDepressorR":
                case "BrowLowerL": case "BrowLowerR":
                case "BrowYL": case "BrowYR":
                case "BrowAngleL": case "BrowAngleR":
                case "BrowFormL": case "BrowFormR":
                case "GazeX": case "GazeY":
                    return true;
                default:
                    return false;
            }
        }

        public static double GetChannelValue(FaceChannels ch, FaceInput input, string name)
        {
            // Calibrated channels имеют приоритет; FaceInput — fallback для default channels.
            if (name == "HeadX" || name == "HeadY" || name == "HeadZ")
            {
                if (ch.BodyPositionValid)
                {
                    if (name == "HeadX") return ch.BodyPosX;
                    if (name == "HeadY") return ch.BodyPosY;
                    return ch.BodyPosZ;
                }
                if (name == "HeadX") return ch.HeadPositionValid ? ch.HeadX : (input != null ? input.HeadX : ch.HeadX);
                if (name == "HeadY") return ch.HeadPositionValid ? ch.HeadY : (input != null ? input.HeadY : ch.HeadY);
                return ch.HeadPositionValid ? ch.HeadZ : (input != null ? input.HeadZ : ch.HeadZ);
            }
            if (name == "BodyPosX") return ch.BodyPositionValid ? ch.BodyPosX : 0.0;
            if (name == "BodyPosY") return ch.BodyPositionValid ? ch.BodyPosY : 0.0;
            if (name == "BodyPosZ") return ch.BodyPositionValid ? ch.BodyPosZ : 0.0;
            return GetChannelValue(ch, name);
        }

        public static double GetChannelValue(FaceChannels ch, string name)
        {
            if (name == null) throw new ArgumentException("Channel name is null");
            switch (name)
            {
                case "HeadX": return ch.BodyPositionValid ? ch.BodyPosX : ch.HeadX;
                case "HeadY": return ch.BodyPositionValid ? ch.BodyPosY : ch.HeadY;
                case "HeadZ": return ch.BodyPositionValid ? ch.BodyPosZ : ch.HeadZ;
                case "BodyPosX": return ch.BodyPositionValid ? ch.BodyPosX : 0.0;
                case "BodyPosY": return ch.BodyPositionValid ? ch.BodyPosY : 0.0;
                case "BodyPosZ": return ch.BodyPositionValid ? ch.BodyPosZ : 0.0;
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
                case "MouthPress": return ch.MouthPress;
                case "MouthShrug": return ch.MouthShrug;
                case "MouthUpperUp": return ch.MouthUpperUp;
                case "MouthLowerDown": return ch.MouthLowerDown;
                case "CheekPuffL": return ch.CheekPuffL;
                case "CheekPuffR": return ch.CheekPuffR;
                case "LowerLipDepressorL": return ch.LowerLipDepressorL;
                case "LowerLipDepressorR": return ch.LowerLipDepressorR;
                case "LipCornerDepressorL": return ch.LipCornerDepressorL;
                case "LipCornerDepressorR": return ch.LipCornerDepressorR;
                case "BrowLowerL": return ch.BrowLowerL;
                case "BrowLowerR": return ch.BrowLowerR;
                case "BrowYL": return ch.BrowYL;
                case "BrowYR": return ch.BrowYR;
                case "BrowAngleL": return ch.BrowAngleL;
                case "BrowAngleR": return ch.BrowAngleR;
                case "BrowFormL": return ch.BrowFormL;
                case "BrowFormR": return ch.BrowFormR;
                case "GazeX": return ch.GazeX;
                case "GazeY": return ch.GazeY;
                default: throw new ArgumentException("Unknown channel: " + name);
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
            if (m == null || m.Entries == null) return;
            Entry single = null;
            bool foundOld = false;
            List<Entry> keep = new List<Entry>();
            foreach (Entry e in m.Entries)
            {
                if (e.Param == "Brows")
                {
                    // Не допускаем duplicate parameter IDs.
                    if (single == null) single = e;
                    continue;
                }
                if (e.Param == "BrowLeftY" || e.Param == "BrowRightY")
                {
                    foundOld = true;
                    continue;
                }
                keep.Add(e);
            }
            if (single == null && !foundOld) return;
            if (single == null)
            {
                single = new Entry();
                single.Scale = -0.42;
                single.Offset = 0.42;
                single.ClampMin = 0.0;
                single.ClampMax = 1.0;
            }
            single.Channel = "BrowLowerL,BrowLowerR";
            single.Param = "Brows";
            single.Func = "avg";
            single.ChanList = new string[] { "BrowLowerL", "BrowLowerR" };
            keep.Add(single);
            m.Entries.Clear();
            foreach (Entry e in keep) m.Entries.Add(e);
        }
    }
}
