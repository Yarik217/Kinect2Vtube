// Json.cs — минимальная поддержка JSON для KinectVTuber (C# 5, без внешних зависимостей).
//   Json      — хелперы writers (Quote/Num).
//   JsonValue — распознанный узел JSON: доступ к полям по имени, вложенность, массивы,
//                сериализация обратно в текст (нужно для перезаписи секции config.json).
// Парсер самодельный (recursive descent), чтобы не зависеть от JavaScriptSerializer.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace KinectVTuber.Vts
{
    public static class Json
    {
        // Экранирует строку и оборачивает в кавычки.
        public static string Quote(string s)
        {
            if (s == null) s = "";
            StringBuilder sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ')
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        // Число в инвариантной культуре; целые — без экспоненты и хвостов.
        public static string Num(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return "0";
            if (d == Math.Floor(d) && Math.Abs(d) < 1e15)
                return ((long)d).ToString(CultureInfo.InvariantCulture);
            return d.ToString("R", CultureInfo.InvariantCulture);
        }
    }

    public sealed class JsonValue
    {
        public enum ValueKind { Object, Array, String, Number, Boolean, Null }

        private ValueKind _kind;
        private string _str;
        private double _num;
        private bool _bool;
        private List<KeyValuePair<string, JsonValue>> _fields; // порядок полей сохраняется
        private List<JsonValue> _items;

        public JsonValue(ValueKind kind) { _kind = kind; }

        public static JsonValue NewObject() { return new JsonValue(ValueKind.Object); }
        public static JsonValue NewArray() { return new JsonValue(ValueKind.Array); }
        public static JsonValue Of(string s) { JsonValue v = new JsonValue(ValueKind.String); v._str = s; return v; }
        public static JsonValue Of(double d) { JsonValue v = new JsonValue(ValueKind.Number); v._num = d; return v; }
        public static JsonValue Of(bool b) { JsonValue v = new JsonValue(ValueKind.Boolean); v._bool = b; return v; }

        public ValueKind Kind { get { return _kind; } }

        public int Count
        {
            get
            {
                if (_fields != null) return _fields.Count;
                if (_items != null) return _items.Count;
                return 0;
            }
        }

        // Доступ к полю объекта по имени; null если поля нет / это не объект.
        public JsonValue this[string name]
        {
            get
            {
                if (_fields == null) return null;
                for (int i = 0; i < _fields.Count; i++)
                    if (string.Equals(_fields[i].Key, name, StringComparison.Ordinal))
                        return _fields[i].Value;
                return null;
            }
        }

        public JsonValue ItemAt(int index)
        {
            if (_items == null || index < 0 || index >= _items.Count) return null;
            return _items[index];
        }

        public void SetField(string name, JsonValue value)
        {
            if (_kind != ValueKind.Object) throw new InvalidOperationException("SetField: это не объект");
            if (_fields == null) _fields = new List<KeyValuePair<string, JsonValue>>();
            for (int i = 0; i < _fields.Count; i++)
            {
                if (string.Equals(_fields[i].Key, name, StringComparison.Ordinal))
                {
                    _fields[i] = new KeyValuePair<string, JsonValue>(name, value);
                    return;
                }
            }
            _fields.Add(new KeyValuePair<string, JsonValue>(name, value));
        }

        public void AddItem(JsonValue value)
        {
            if (_kind != ValueKind.Array) throw new InvalidOperationException("AddItem: это не массив");
            if (_items == null) _items = new List<JsonValue>();
            _items.Add(value);
        }

        public string GetString(string name, string def)
        {
            JsonValue v = this[name];
            if (v == null) return def;
            if (v._kind == ValueKind.String) return v._str;
            return def;
        }

        public double GetDouble(string name, double def)
        {
            JsonValue v = this[name];
            if (v == null) return def;
            if (v._kind == ValueKind.Number) return v._num;
            if (v._kind == ValueKind.String)
            {
                double d;
                if (double.TryParse(v._str, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            }
            return def;
        }

        public int GetInt(string name, int def) { return (int)Math.Round(GetDouble(name, (double)def)); }

        public bool GetBool(string name, bool def)
        {
            JsonValue v = this[name];
            if (v == null) return def;
            if (v._kind == ValueKind.Boolean) return v._bool;
            return def;
        }

        // Скаляр как текст (для логирования); для составных — сериализация.
        public string AsString()
        {
            if (_kind == ValueKind.String) return _str;
            if (_kind == ValueKind.Number) return Json.Num(_num);
            if (_kind == ValueKind.Boolean) return _bool ? "true" : "false";
            if (_kind == ValueKind.Null) return "null";
            return Serialize(this);
        }

        public double AsDouble()
        {
            if (_kind == ValueKind.Number) return _num;
            return 0;
        }

        public bool AsBool()
        {
            if (_kind == ValueKind.Boolean) return _bool;
            return false;
        }

        public void WriteTo(StringBuilder sb)
        {
            switch (_kind)
            {
                case ValueKind.Object:
                    sb.Append('{');
                    if (_fields != null)
                    {
                        for (int i = 0; i < _fields.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            sb.Append(Json.Quote(_fields[i].Key)).Append(':');
                            _fields[i].Value.WriteTo(sb);
                        }
                    }
                    sb.Append('}');
                    break;
                case ValueKind.Array:
                    sb.Append('[');
                    if (_items != null)
                    {
                        for (int i = 0; i < _items.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            _items[i].WriteTo(sb);
                        }
                    }
                    sb.Append(']');
                    break;
                case ValueKind.String: sb.Append(Json.Quote(_str)); break;
                case ValueKind.Number: sb.Append(Json.Num(_num)); break;
                case ValueKind.Boolean: sb.Append(_bool ? "true" : "false"); break;
                default: sb.Append("null"); break;
            }
        }

        public static string Serialize(JsonValue v)
        {
            if (v == null) return "null";
            StringBuilder sb = new StringBuilder();
            v.WriteTo(sb);
            return sb.ToString();
        }

        // ================= парсинг =================

        public static JsonValue Parse(string text)
        {
            if (text == null) throw new ArgumentNullException("text");
            int pos = 0;
            SkipWhitespace(text, ref pos);
            JsonValue v = ParseValue(text, ref pos);
            SkipWhitespace(text, ref pos);
            if (pos < text.Length) throw new FormatException("JSON: лишние символы после документа, позиция " + pos);
            return v;
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') pos++;
                else break;
            }
        }

        private static JsonValue ParseValue(string s, ref int pos)
        {
            if (pos >= s.Length) throw new FormatException("JSON: неожиданный конец ввода");
            char c = s[pos];
            if (c == '{') return ParseObject(s, ref pos);
            if (c == '[') return ParseArray(s, ref pos);
            if (c == '"')
            {
                string str = ParseString(s, ref pos);
                JsonValue v = new JsonValue(ValueKind.String);
                v._str = str;
                return v;
            }
            if (c == 't' && Match(s, pos, "true"))
            {
                pos += 4;
                JsonValue v = new JsonValue(ValueKind.Boolean);
                v._bool = true;
                return v;
            }
            if (c == 'f' && Match(s, pos, "false"))
            {
                pos += 5;
                JsonValue v = new JsonValue(ValueKind.Boolean);
                v._bool = false;
                return v;
            }
            if (c == 'n' && Match(s, pos, "null"))
            {
                pos += 4;
                return new JsonValue(ValueKind.Null);
            }
            if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(s, ref pos);
            throw new FormatException("JSON: неожиданный символ '" + c + "' на позиции " + pos);
        }

        private static JsonValue ParseObject(string s, ref int pos)
        {
            pos++; // '{'
            JsonValue obj = NewObject();
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == '}') { pos++; return obj; }
            while (true)
            {
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != '"')
                    throw new FormatException("JSON: ожидалось имя поля на позиции " + pos);
                string name = ParseString(s, ref pos);
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != ':')
                    throw new FormatException("JSON: ожидалось ':' на позиции " + pos);
                pos++;
                SkipWhitespace(s, ref pos);
                JsonValue val = ParseValue(s, ref pos);
                obj.SetField(name, val);
                SkipWhitespace(s, ref pos);
                if (pos < s.Length && s[pos] == ',') { pos++; continue; }
                if (pos < s.Length && s[pos] == '}') { pos++; return obj; }
                throw new FormatException("JSON: ожидалось ',' или '}' на позиции " + pos);
            }
        }

        private static JsonValue ParseArray(string s, ref int pos)
        {
            pos++; // '['
            JsonValue arr = NewArray();
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ']') { pos++; return arr; }
            while (true)
            {
                SkipWhitespace(s, ref pos);
                JsonValue val = ParseValue(s, ref pos);
                arr.AddItem(val);
                SkipWhitespace(s, ref pos);
                if (pos < s.Length && s[pos] == ',') { pos++; continue; }
                if (pos < s.Length && s[pos] == ']') { pos++; return arr; }
                throw new FormatException("JSON: ожидалось ',' или ']' на позиции " + pos);
            }
        }

        private static string ParseString(string s, ref int pos)
        {
            pos++; // открывающая кавычка
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                if (pos >= s.Length) throw new FormatException("JSON: незакрытая строка");
                char c = s[pos++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (pos >= s.Length) throw new FormatException("JSON: обрыв escape-последовательности");
                char e = s[pos++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        int code = ReadHex4(s, ref pos);
                        // склеиваем суррогатную пару, если она полная
                        if (code >= 0xD800 && code <= 0xDBFF && pos + 1 < s.Length && s[pos] == '\\' && s[pos + 1] == 'u')
                        {
                            int save = pos;
                            pos += 2;
                            int low = ReadHex4(s, ref pos);
                            if (low >= 0xDC00 && low <= 0xDFFF)
                            {
                                int combined = 0x10000 + ((code - 0xD800) << 10) + (low - 0xDC00);
                                sb.Append(char.ConvertFromUtf32(combined));
                            }
                            else
                            {
                                pos = save;
                                sb.Append((char)code);
                            }
                        }
                        else
                        {
                            sb.Append((char)code);
                        }
                        break;
                    default:
                        throw new FormatException("JSON: неизвестный escape '\\'" + e + "'");
                    }
            }
        }

        private static int ReadHex4(string s, ref int pos)
        {
            if (pos + 4 > s.Length) throw new FormatException("JSON: обрыв \\u-escape");
            int code = 0;
            for (int i = 0; i < 4; i++)
            {
                char h = s[pos++];
                int d;
                if (h >= '0' && h <= '9') d = h - '0';
                else if (h >= 'a' && h <= 'f') d = h - 'a' + 10;
                else if (h >= 'A' && h <= 'F') d = h - 'A' + 10;
                else throw new FormatException("JSON: неверная hex-цифра в \\u-escape");
                code = code * 16 + d;
            }
            return code;
        }

        private static bool Match(string s, int pos, string word)
        {
            if (pos + word.Length > s.Length) return false;
            for (int i = 0; i < word.Length; i++)
                if (s[pos + i] != word[i]) return false;
            return true;
        }

        private static JsonValue ParseNumber(string s, ref int pos)
        {
            int start = pos;
            if (pos < s.Length && s[pos] == '-') pos++;
            if (pos >= s.Length) throw new FormatException("JSON: обрыв числа");
            // Строгая грамматика JSON: целая часть, необязательная дробная часть
            // и необязательный exponent. Это исключает 01, 1., 1e+ и 1-2,
            // которые double.TryParse мог бы принять как часть более длинного токена.
            if (s[pos] == '0')
            {
                pos++;
                if (pos < s.Length && s[pos] >= '0' && s[pos] <= '9')
                    throw new FormatException("JSON: ведущий ноль в числе на позиции " + start);
            }
            else if (s[pos] >= '1' && s[pos] <= '9')
            {
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            }
            else
            {
                throw new FormatException("JSON: ожидалась цифра на позиции " + pos);
            }
            if (pos < s.Length && s[pos] == '.')
            {
                pos++;
                if (pos >= s.Length || s[pos] < '0' || s[pos] > '9')
                    throw new FormatException("JSON: ожидалась цифра после '.' на позиции " + pos);
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            }
            if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
            {
                pos++;
                if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                if (pos >= s.Length || s[pos] < '0' || s[pos] > '9')
                    throw new FormatException("JSON: ожидалась цифра в exponent на позиции " + pos);
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            }
            string token = s.Substring(start, pos - start);
            double d;
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                throw new FormatException("JSON: некорректное число '" + token + "'");
            JsonValue v = new JsonValue(ValueKind.Number);
            v._num = d;
            return v;
        }
    }
}
