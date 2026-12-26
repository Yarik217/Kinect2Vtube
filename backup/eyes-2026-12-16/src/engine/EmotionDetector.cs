// EmotionDetector.cs — комбо-детекторы эмоций поверх FaceChannels (RESEARCH.md
// 16.12.2026: у akari готовые выражения + хоткеи модели; триггерятся из внешнего
// приложения HotkeyTriggerRequest по имени). Гистерезис: комбо должно держаться
// HoldMs кадров-времени, иначе дребезг мимики будет дёргать выражения.
// Возврат: null — нет события; "" — комбо закончилось (сброс выражений);
// имя — новое комбо для триггера.
// Только C# 5.
using System;

namespace KinectVTuber.Engine
{
    public class EmotionDetector
    {
        public long HoldMs = 300;          // сколько комбо должно держаться до триггера
        public string AngryHotkey = "Angry Sign";
        public string ShockHotkey = "Shock Sign";
        public string LoveHotkey = "Heart Eyes";
        public string ResetHotkey = "Remove Expressions";

        string _active = "";
        string _pending = null;
        long _pendingSince;

        // Обновить состояние; вернуть имя хоткея для триггера или "" для сброса.
        public string Update(FaceChannels ch, long now)
        {
            string combo = Combo(ch);
            // Pending сбрасывается ДО проверки _active: иначе нейтральные кадры
            // (combo == _active) не чистили pending и дребезг комбо копил HoldMs.
            if (combo != _pending)
            {
                _pending = combo;
                _pendingSince = now;
            }
            if (combo == _active) return null;
            if (now - _pendingSince < HoldMs) return null;
            string edge = _pending;
            _active = combo;
            _pending = null;
            return edge;
        }

        // Текущее комбо по каналам: пороги — эмпирические стартовые, крутятся
        // правкой этого файла до живых проб (ползунки эмоций не добавлены сознательно:
        // сначала собрать статистику проб).
        // Текущее комбо -> имя хоткея модели (или "" = сброс выражений).
        // Пороги эмпирические стартовые; крутятся правкой этого файла до живых проб.
        string Combo(FaceChannels ch)
        {
            double brow = (ch.BrowLowerL + ch.BrowLowerR) * 0.5;
            double corner = (ch.LipCornerDepressorL + ch.LipCornerDepressorR) * 0.5;
            // Хмурь + опущенные уголки рта = злость.
            if (brow > 0.45 && corner > 0.35) return AngryHotkey;
            // Широкая улыбка = любовь (heart eyes).
            if (ch.MouthSmile > 0.85) return LoveHotkey;
            // Рот раскрывается широко и держится = шок (говор/зевок отсекается
            // порогом 0.8 и гистерезисом).
            if (ch.MouthOpen > 0.8) return ShockHotkey;
            return "";
        }

        public void Reset()
        {
            _active = "";
            _pending = null;
        }
    }
}