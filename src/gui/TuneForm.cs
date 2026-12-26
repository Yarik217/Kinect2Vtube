// TuneForm.cs — GUI живой настройки (режим --gui): grid-раскладка, ползунки
// применяются на лету (Scroll -> Apply), калибровка (бейслайн + этап 2 глаз)
// через Timer поверх работающего пайплайна, сохранение в config.json.
// Раскладка вычисляется из констант ниже: высоты групп — от числа строк,
// итоговый ClientSize — из фактически занятой высоты. Никаких SetBounds-магии.
// Только C# 5 (csc v4.0.30319), WinForms.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using KinectVTuber.Engine;
using KinectVTuber.Vts;

namespace KinectVTuber
{
    internal class TuneForm : Form
    {
        // ===== константы grid-раскладки =====
        const int FormMargin = 12;          // внешний отступ формы до групп/кнопок
        const int GroupWidth = 560;     // все GroupBox одинаковой ширины, по левому краю
        const int InnerPad = 12;        // внутренний отступ группы
        const int LabelW = 170;         // метка слева — фиксированная ширина
        const int ValueW = 62;          // значение справа — выровнено по правому краю
        const int Gap = 8;              // зазор между ячейками строки
        const int RowH = 34;            // высота строки ползунка
        const int CheckRowH = 28;       // высота строки чекбокса
        const int GroupHeaderH = 26;    // зона заголовка GroupBox
        const int GroupBottomPad = 10;  // нижний отступ группы
        const int GroupGap = 10;        // зазор между группами
        const int BtnH = 30;            // высота кнопок
        const int BtnGap = 8;           // зазор между кнопками
        const int StatusH = 44;         // высота многострочной статус-метки

        // ширины трёх кнопок в ряд (сумма + 2*BtnGap = GroupWidth - 2*InnerPad)
        const int CalibBtnW = 240;
        const int SaveBtnW = 190;
        const int ResetBtnW = 90;

        readonly AppConfig cfg;
        readonly Program.Session session;
        // Исходный scale для каждой записи mapping; ключ — сама запись, не channel.
        readonly Dictionary<ParameterMapping.Entry, double> baseScale = new Dictionary<ParameterMapping.Entry, double>();

        TrackBar browMul, cheekMul, mouthOpenMul, mouthSmileMul;
        CheckBox mirrorCb;
        Label browVal, cheekVal, mouthOpenVal, mouthSmileVal;
        Label status;
        Button btnCalib, btnSave, btnReset;
        Timer calibTimer;
        int calibStage; // 0 — idle, 1 — бейслайн
        DateTime calibStarted;

        public TuneForm(AppConfig cfg, Program.Session session)
        {
            this.cfg = cfg;
            this.session = session;
            Text = "KinectVTuber — настройка";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            ParameterMapping defaults = ParameterMapping.DefaultTable();
            foreach (ParameterMapping.Entry e in session.Mapping.Entries)
            {
                double bs = e.BaseScale;
                if (bs < 0)
                {
                    bs = e.Scale;
                    if (e.UiPercent > 0 && e.UiPercent != 100) bs = e.Scale * 100.0 / e.UiPercent;
                }
                if (bs == 0) bs = DefaultScaleFor(e, defaults);
                if (bs == 0) bs = 1.0;
                e.BaseScale = bs;
                baseScale[e] = bs;
            }
            int browPct = GetInitialPercent("BrowLower");
            int cheekPct = GetInitialPercent("CheekPuff");
            int mouthOpenPct = GetInitialPercent("MouthOpen");
            int mouthSmilePct = GetInitialPercent("MouthSmile");

            // ===== группы: каждая строка = [метка][TrackBar][значение] =====
            int y = FormMargin;

            // --- Брови: сила 0..300% (BrowLowerL/R) ---
            int gy = y;
            GroupBox gbBrow = NewGroup("Брови (сила)", gy);
            int ry = AddRow(gbBrow, GroupHeaderH, "Сила бровей",
                            0, 300, browPct, out browMul, out browVal);
            gbBrow.Height = ry + GroupBottomPad;
            y = gy + gbBrow.Height + GroupGap;

            // --- Щёки: сила 0..300% (CheekPuff) ---
            gy = y;
            GroupBox gbCheek = NewGroup("Щеки (сила)", gy);
            ry = AddRow(gbCheek, GroupHeaderH, "Сила щёк",
                        0, 300, cheekPct, out cheekMul, out cheekVal);
            gbCheek.Height = ry + GroupBottomPad;
            y = gy + gbCheek.Height + GroupGap;

            // --- Рот: open 0..300%, smile 0..300% ---
            gy = y;
            GroupBox gbMouth = NewGroup("Рот (сила)", gy);
            ry = AddRow(gbMouth, GroupHeaderH, "Открытие рта",
                        0, 300, mouthOpenPct, out mouthOpenMul, out mouthOpenVal);
            ry = AddRow(gbMouth, ry, "Улыбка",
                        0, 300, mouthSmilePct, out mouthSmileMul, out mouthSmileVal);
            gbMouth.Height = ry + GroupBottomPad;
            y = gy + gbMouth.Height + GroupGap;

            // --- Зеркало: глаза теперь СЫРЫЕ веса Kinect (ползунков нет,
            // запрос юзера 16.12.2026; старый конвейер в backup\eyes-2026-12-16) ---
            gy = y;
            GroupBox gbEyes = NewGroup("Зеркало", gy);
            mirrorCb = AddCheckRow(gbEyes, GroupHeaderH, "Отзеркалить L/R (полное зеркало)",
                                   session.Engine.MirrorLR);
            gbEyes.Height = GroupHeaderH + CheckRowH + GroupBottomPad;
            y = gy + gbEyes.Height + GroupGap;

            // ===== кнопки в один ряд =====
            btnCalib = new Button();
            btnCalib.Text = "Калибровать (бейслайн)";
            btnCalib.SetBounds(FormMargin + InnerPad, y, CalibBtnW, BtnH);
            btnCalib.Click += delegate { StartCalib(); };
            Controls.Add(btnCalib);

            btnSave = new Button();
            btnSave.Text = "Сохранить в config.json";
            btnSave.SetBounds(FormMargin + InnerPad + CalibBtnW + BtnGap, y, SaveBtnW, BtnH);
            btnSave.Click += delegate { SaveAll(); };
            Controls.Add(btnSave);

            btnReset = new Button();
            btnReset.Text = "Сброс";
            btnReset.SetBounds(FormMargin + InnerPad + CalibBtnW + BtnGap + SaveBtnW + BtnGap, y, ResetBtnW, BtnH);
            btnReset.Click += delegate { ResetAll(); };
            Controls.Add(btnReset);
            y += BtnH + GroupGap;

            // ===== статус-метка: многострочная, во всю ширину =====
            status = new Label();
            status.SetBounds(FormMargin, y, GroupWidth, StatusH);
            status.Text = "Ползунки применяются сразу. Калибровка идёт поверх работающего пайплайна.";
            Controls.Add(status);
            y += StatusH;

            // ClientSize — из фактически занятой высоты (ничего не обрезано).
            ClientSize = new Size(GroupWidth + 2 * FormMargin, y + FormMargin);

            calibTimer = new Timer();
            calibTimer.Interval = 250;
            calibTimer.Tick += delegate { CalibTick(); };

            Apply();
        }

        // ===== построение строк =====

        GroupBox NewGroup(string title, int y)
        {
            GroupBox g = new GroupBox();
            g.Text = title;
            g.SetBounds(FormMargin, y, GroupWidth, GroupHeaderH + RowH + GroupBottomPad);
            Controls.Add(g);
            return g;
        }

        // Строка [метка фикс. ширины][TrackBar][значение справа по правому краю].
        // y — В КООРДИНАТАХ РОДИТЕЛЯ (клиент GroupBox начинается под заголовком:
        // первая строка = GroupHeaderH); возврат — y следующей строки там же.
        int AddRow(Control parent, int y, string caption, int min, int max, int val,
                   out TrackBar slider, out Label valueLabel)
        {
            Label cap = new Label();
            cap.Text = caption;
            cap.SetBounds(InnerPad, y + 6, LabelW, 20);
            parent.Controls.Add(cap);

            int trackW = parent.ClientSize.Width - 2 * InnerPad - LabelW - 2 * Gap - ValueW;
            TrackBar t = new TrackBar();
            t.SetBounds(InnerPad + LabelW + Gap, y, trackW, 28);
            t.Minimum = min;
            t.Maximum = max;
            if (val < min) val = min;
            if (val > max) val = max;
            t.Value = val;
            t.TickStyle = TickStyle.None;
            t.Scroll += delegate { Apply(); };
            parent.Controls.Add(t);

            Label vl = new Label();
            vl.SetBounds(parent.ClientSize.Width - InnerPad - ValueW, y + 6, ValueW, 20);
            vl.TextAlign = ContentAlignment.MiddleRight;
            parent.Controls.Add(vl);

            slider = t;
            valueLabel = vl;
            return y + RowH;
        }

        CheckBox AddCheckRow(Control parent, int y, string text, bool state)
        {
            CheckBox cb = new CheckBox();
            cb.Text = text;
            cb.SetBounds(InnerPad, y, parent.ClientSize.Width - 2 * InnerPad, CheckRowH);
            cb.Checked = state;
            cb.CheckedChanged += delegate { Apply(); };
            parent.Controls.Add(cb);
            return cb;
        }

        // ===== применение значений на лету =====

        static ParameterMapping.Entry FindDefault(ParameterMapping.Entry e, ParameterMapping defaults)
        {
            foreach (ParameterMapping.Entry d in defaults.Entries)
                if (d.Param == e.Param && d.Channel == e.Channel) return d;
            foreach (ParameterMapping.Entry d in defaults.Entries)
                if (d.Param == e.Param) return d;
            return null;
        }

        static double DefaultScaleFor(ParameterMapping.Entry e, ParameterMapping defaults)
        {
            ParameterMapping.Entry d = FindDefault(e, defaults);
            return d != null ? d.Scale : 1.0;
        }

        static bool ChannelMatches(ParameterMapping.Entry e, string channel)
        {
            if (e.Channel == channel || e.Channel.IndexOf(channel, StringComparison.Ordinal) >= 0) return true;
            string[] targets = channel.Split(',');
            foreach (string target in targets)
            {
                if (e.Channel == target || e.Channel.IndexOf(target, StringComparison.Ordinal) >= 0) return true;
                if (e.ChanList != null)
                {
                    foreach (string name in e.ChanList)
                        if (name.Trim() == target) return true;
                }
            }
            return false;
        }

        int GetInitialPercent(string channel)
        {
            foreach (ParameterMapping.Entry e in session.Mapping.Entries)
                if (baseScale.ContainsKey(e) && ChannelMatches(e, channel)) return e.UiPercent;
            return 100;
        }

        void SetEntryPercent(ParameterMapping.Entry e, int percent)
        {
            double bs;
            if (!baseScale.TryGetValue(e, out bs)) return;
            e.BaseScale = bs;
            e.UiPercent = percent;
            e.Scale = bs * percent / 100.0;
        }

        void ApplyPercent(string channel, int percent)
        {
            lock (session.Mapping)
            {
                foreach (ParameterMapping.Entry e in session.Mapping.Entries)
                    if (ChannelMatches(e, channel)) SetEntryPercent(e, percent);
            }
        }

        void ApplyBrowPercent(int percent)
        {
            lock (session.Mapping)
            {
                foreach (ParameterMapping.Entry e in session.Mapping.Entries)
                    if (e.Channel.IndexOf("Brow", StringComparison.Ordinal) >= 0) SetEntryPercent(e, percent);
            }
        }

        void Apply()
        {
            lock (session.Mapping)
            {
                // Сила мимики -> scale записей mapping.
                ApplyBrowPercent(browMul.Value);
                ApplyPercent("CheekPuffL,CheekPuffR", cheekMul.Value);
                ApplyPercent("MouthOpen", mouthOpenMul.Value);
                ApplyPercent("MouthSmile", mouthSmileMul.Value);
                session.Engine.MirrorLR = mirrorCb.Checked;
                if (session.State.Rgb != null) session.State.Rgb.MirrorLR = mirrorCb.Checked;
            }

            // Значения справа — invariant culture.
            CultureInfo ci = CultureInfo.InvariantCulture;
            browVal.Text = browMul.Value.ToString(ci) + "%";
            cheekVal.Text = cheekMul.Value.ToString(ci) + "%";
            mouthOpenVal.Text = mouthOpenMul.Value.ToString(ci) + "%";
            mouthSmileVal.Text = mouthSmileMul.Value.ToString(ci) + "%";
        }

        // ===== кнопки =====

        void SaveAll()
        {
            try
            {
                lock (session.Mapping)
                {
                    ParameterMapping.Save(cfg.ConfigPath, session.Mapping, session.Engine.MirrorLR);
                }
                status.Text = "Сохранено в config.json: scale + зеркало.";
            }
            catch (Exception ex)
            {
                status.Text = "Ошибка сохранения: " + ex.Message;
            }
        }

        void ResetAll()
        {
            ParameterMapping defaults = ParameterMapping.DefaultTable();
            lock (session.Mapping)
            {
                foreach (ParameterMapping.Entry e in session.Mapping.Entries)
                {
                    ParameterMapping.Entry d = FindDefault(e, defaults);
                    double bs;
                    if (e.Param == "Brows" && d == null)
                    {
                        bs = -0.42;
                        e.Offset = 0.42;
                    }
                    else bs = d != null ? d.Scale : (e.BaseScale >= 0 ? e.BaseScale : e.Scale);
                    e.BaseScale = bs;
                    baseScale[e] = bs;
                    e.UiPercent = 100;
                    e.Scale = bs;
                }
            }
            browMul.Value = 100;
            cheekMul.Value = 100;
            mouthOpenMul.Value = 100;
            mouthSmileMul.Value = 100;
            mirrorCb.Checked = true;
            Apply();
            status.Text = "Ползунки сброшены к дефолтам (не сохранено).";
        }

        void StartCalib()
        {
            if (calibStage != 0)
            {
                CancelCalib("Калибровка отменена пользователем.");
                return;
            }
            calibStage = 1;
            calibStarted = DateTime.Now;
            session.Engine.Calib.BeginBaseline(cfg.CalibFrames);
            if (session.State.Rgb != null) session.State.Rgb.Calibrate(cfg.CalibFrames);
            btnCalib.Enabled = true;
            btnCalib.Text = "Отменить калибровку";
            calibTimer.Start();
            status.Text = "Калибровка: бейслайн — смотрите прямо в сенсор...";
        }

        void CancelCalib(string reason)
        {
            try { session.Engine.Calib.CancelBaseline(); } catch { }
            if (session.State.Rgb != null)
            {
                try { session.State.Rgb.CancelCalibration(); } catch { }
            }
            calibStage = 0;
            btnCalib.Enabled = true;
            btnCalib.Text = "Калибровать (бейслайн)";
            calibTimer.Stop();
            status.Text = reason;
        }

        void CalibTick()
        {
            if (calibStage != 1) return;
            Calibration c = session.Engine.Calib;
            var rgb = session.State.Rgb;
            CultureInfo ci = CultureInfo.InvariantCulture;
            bool rgbActive = rgb != null && rgb.CalibrationActive;
            if (c.IsCalibrating || rgbActive)
            {
                if (DateTime.Now - calibStarted > TimeSpan.FromSeconds(60))
                {
                    CancelCalib("Калибровка отменена по таймауту (60 с): лицо не отслеживалось или pipeline остановлен.");
                }
                else
                {
                    string text = "Калибровка: Kinect " + c.CollectedFrames.ToString(ci) +
                                  " / " + c.TargetFrames.ToString(ci);
                    if (rgb != null)
                        text += ", RGB " + rgb.CalibrationCollected.ToString(ci) +
                                " / " + rgb.CalibrationTarget.ToString(ci);
                    status.Text = text + " кадров";
                }
                return;
            }
            try
            {
                string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "calibration.json");
                c.Save(p);
                string message = "Калибровка сохранена: " + p;
                if (rgb != null && rgb.CalibrationReady)
                {
                    string rgbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rgb-calibration.txt");
                    rgb.SaveCalibration(rgbPath);
                    message += "; RGB: " + rgbPath;
                }
                status.Text = message;
            }
            catch (Exception ex)
            {
                status.Text = "Ошибка сохранения калибровки: " + ex.Message;
            }
            calibStage = 0;
            btnCalib.Enabled = true;
            btnCalib.Text = "Калибровать (бейслайн)";
            calibTimer.Stop();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            calibTimer.Stop();
            if (calibStage != 0)
            {
                try { session.Engine.Calib.CancelBaseline(); } catch { }
                if (session.State.Rgb != null)
                {
                    try { session.State.Rgb.CancelCalibration(); } catch { }
                }
                calibStage = 0;
            }
            base.OnFormClosing(e);
        }
    }
}
