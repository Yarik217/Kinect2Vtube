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
        // Базовые scale записей mapping — от них считается множитель ползунка.
        readonly Dictionary<string, double> baseScale = new Dictionary<string, double>();

        TrackBar browMul, cheekMul, mouthOpenMul, mouthSmileMul;
        TrackBar eyeDeadT, eyeFullT, blinkT, eyeGainT;
        CheckBox mirrorCb;
        Label browVal, cheekVal, mouthOpenVal, mouthSmileVal;
        Label eyeDeadVal, eyeFullVal, blinkVal, eyeGainVal;
        Label status;
        Button btnCalib, btnSave, btnReset;
        Timer calibTimer;
        int calibStage; // 0 — idle, 1 — бейслайн, 2 — этап 2 глаз

        public TuneForm(AppConfig cfg, Program.Session session)
        {
            this.cfg = cfg;
            this.session = session;
            Text = "KinectVTuber — настройка";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            foreach (ParameterMapping.Entry e in session.Mapping.Entries)
                if (!baseScale.ContainsKey(e.Channel)) baseScale[e.Channel] = e.Scale;

            // ===== группы: каждая строка = [метка][TrackBar][значение] =====
            int y = FormMargin;

            // --- Брови: сила 0..300% (BrowLowerL/R) ---
            int gy = y;
            GroupBox gbBrow = NewGroup("Брови (сила)", gy);
            int ry = AddRow(gbBrow, GroupHeaderH, "Сила бровей",
                            0, 300, 100, out browMul, out browVal);
            gbBrow.Height = ry + GroupBottomPad;
            y = gy + gbBrow.Height + GroupGap;

            // --- Щёки: сила 0..300% (CheekPuff) ---
            gy = y;
            GroupBox gbCheek = NewGroup("Щеки (сила)", gy);
            ry = AddRow(gbCheek, GroupHeaderH, "Сила щёк",
                        0, 300, 100, out cheekMul, out cheekVal);
            gbCheek.Height = ry + GroupBottomPad;
            y = gy + gbCheek.Height + GroupGap;

            // --- Рот: open 0..300%, smile 0..300% ---
            gy = y;
            GroupBox gbMouth = NewGroup("Рот (сила)", gy);
            ry = AddRow(gbMouth, GroupHeaderH, "Открытие рта",
                        0, 300, 100, out mouthOpenMul, out mouthOpenVal);
            ry = AddRow(gbMouth, ry, "Улыбка",
                        0, 300, 100, out mouthSmileMul, out mouthSmileVal);
            gbMouth.Height = ry + GroupBottomPad;
            y = gy + gbMouth.Height + GroupGap;

            // --- Глаза: 4 ползунка + чекбокс зеркалирования ---
            gy = y;
            GroupBox gbEyes = NewGroup("Глаза", gy);
            ry = AddRow(gbEyes, GroupHeaderH, "Мёртвая зона",
                        0, 50, (int)(cfg.EyeDead * 100.0), out eyeDeadT, out eyeDeadVal);
            ry = AddRow(gbEyes, ry, "Полное закрытие",
                        5, 100, (int)(cfg.EyeFull * 100.0), out eyeFullT, out eyeFullVal);
            ry = AddRow(gbEyes, ry, "Порог моргания",
                        5, 60, (int)(cfg.BlinkThresh * 100.0), out blinkT, out blinkVal);
            ry = AddRow(gbEyes, ry, "Усиление закрытия",
                        0, 200, (int)(cfg.EyeGain * 100.0), out eyeGainT, out eyeGainVal);
            mirrorCb = AddCheckRow(gbEyes, ry, "Отзеркалить L/R (полное зеркало)",
                                   session.Engine.MirrorLR);
            ry += CheckRowH;
            gbEyes.Height = ry + GroupBottomPad;
            y = gy + gbEyes.Height + GroupGap;

            // ===== кнопки в один ряд =====
            btnCalib = new Button();
            btnCalib.Text = "Калибровать (бейслайн + глаза)";
            btnCalib.SetBounds(FormMargin, y, CalibBtnW, BtnH);
            btnCalib.Click += delegate { StartCalib(); };
            Controls.Add(btnCalib);

            btnSave = new Button();
            btnSave.Text = "Сохранить в config.json";
            btnSave.SetBounds(FormMargin + CalibBtnW + BtnGap, y, SaveBtnW, BtnH);
            btnSave.Click += delegate { SaveAll(); };
            Controls.Add(btnSave);

            btnReset = new Button();
            btnReset.Text = "Сброс";
            btnReset.SetBounds(FormMargin + CalibBtnW + BtnGap + SaveBtnW + BtnGap, y, ResetBtnW, BtnH);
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

        // Множитель ползунка к базовой scale записи mapping: scale = base * процент.
        void ApplyPercent(string channel, int percent)
        {
            double bs;
            if (!baseScale.TryGetValue(channel, out bs)) return;
            foreach (ParameterMapping.Entry e in session.Mapping.Entries)
                if (e.Channel == channel) e.Scale = bs * percent / 100.0;
        }

        // Ползунок бровей: применяется ко ВСЕМ записям, чей Channel содержит
        // BrowLower — и per-side пара (BrowLowerL/R), и единая avg-запись
        // "BrowLowerL,BrowLowerR" -> Brows после per-model миграции (RESEARCH.md).
        void ApplyBrowPercent(int percent)
        {
            foreach (ParameterMapping.Entry e in session.Mapping.Entries)
            {
                if (e.Channel.IndexOf("BrowLower") < 0) continue;
                double bs;
                if (!baseScale.TryGetValue(e.Channel, out bs)) continue;
                e.Scale = bs * percent / 100.0;
            }
        }

        void Apply()
        {
            // Сила мимики -> scale записей mapping.
            ApplyBrowPercent(browMul.Value);
            ApplyPercent("CheekPuffL,CheekPuffR", cheekMul.Value);
            ApplyPercent("MouthOpen", mouthOpenMul.Value);
            ApplyPercent("MouthSmile", mouthSmileMul.Value);

            // Глаза -> поля движка (зеркало — MirrorLR).
            session.Engine.EyeCloseDead = eyeDeadT.Value / 100.0;
            session.Engine.EyeCloseFull = eyeFullT.Value / 100.0;
            session.Engine.BlinkClosedThreshold = blinkT.Value / 100.0;
            session.Engine.EyeGain = eyeGainT.Value / 100.0;
            session.Engine.MirrorLR = mirrorCb.Checked;

            // Значения справа — invariant culture.
            CultureInfo ci = CultureInfo.InvariantCulture;
            browVal.Text = browMul.Value.ToString(ci) + "%";
            cheekVal.Text = cheekMul.Value.ToString(ci) + "%";
            mouthOpenVal.Text = mouthOpenMul.Value.ToString(ci) + "%";
            mouthSmileVal.Text = mouthSmileMul.Value.ToString(ci) + "%";
            eyeDeadVal.Text = eyeDeadT.Value.ToString(ci) + "%";
            eyeFullVal.Text = eyeFullT.Value.ToString(ci) + "%";
            blinkVal.Text = blinkT.Value.ToString(ci) + "%";
            eyeGainVal.Text = eyeGainT.Value.ToString(ci) + "%";
        }

        // ===== кнопки =====

        void SaveAll()
        {
            try
            {
                ParameterMapping.Save(cfg.ConfigPath, session.Mapping);
                JsonValue root = JsonValue.Parse(File.ReadAllText(cfg.ConfigPath));
                JsonValue eyes = JsonValue.NewObject();
                eyes.SetField("dead", JsonValue.Of(session.Engine.EyeCloseDead));
                eyes.SetField("full", JsonValue.Of(session.Engine.EyeCloseFull));
                eyes.SetField("blinkThreshold", JsonValue.Of(session.Engine.BlinkClosedThreshold));
                eyes.SetField("gain", JsonValue.Of(session.Engine.EyeGain));
                eyes.SetField("mirror", JsonValue.Of(session.Engine.MirrorLR));
                root.SetField("eyes", eyes);
                File.WriteAllText(cfg.ConfigPath, JsonValue.Serialize(root));
                status.Text = "Сохранено в config.json: scale + секция eyes.";
            }
            catch (Exception ex)
            {
                status.Text = "Ошибка сохранения: " + ex.Message;
            }
        }

        void ResetAll()
        {
            browMul.Value = 100;
            cheekMul.Value = 100;
            mouthOpenMul.Value = 100;
            mouthSmileMul.Value = 100;
            eyeDeadT.Value = 15;
            eyeFullT.Value = 55;
            blinkT.Value = 35;
            eyeGainT.Value = 100;
            mirrorCb.Checked = true;
            Apply();
            status.Text = "Ползунки сброшены к дефолтам (не сохранено).";
        }

        void StartCalib()
        {
            if (calibStage != 0) return;
            calibStage = 1;
            session.Engine.Calib.BeginBaseline(cfg.CalibFrames);
            btnCalib.Enabled = false;
            calibTimer.Start();
            status.Text = "Калибровка: бейслайн — смотрите прямо в сенсор...";
        }

        void CalibTick()
        {
            Calibration c = session.Engine.Calib;
            CultureInfo ci = CultureInfo.InvariantCulture;
            if (calibStage == 1)
            {
                if (c.IsCalibrating)
                {
                    status.Text = "Калибровка: бейслайн " + c.CollectedFrames.ToString(ci) +
                                  " / " + c.TargetFrames.ToString(ci) + " кадров";
                }
                else
                {
                    c.BeginEyeCapture(150);
                    calibStage = 2;
                    status.Text = "Калибровка этап 2: плотно закройте оба глаза, подержите, откройте";
                }
            }
            else if (calibStage == 2)
            {
                if (c.EyeCapturing)
                {
                    status.Text = "Этап 2: max L=" + c.EyeMaxL.ToString("0.00", ci) +
                                  "  R=" + c.EyeMaxR.ToString("0.00", ci) + " (записывается)";
                }
                else
                {
                    string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "calibration.json");
                    c.Save(p);
                    status.Text = "Калибровка сохранена: " + p;
                    calibStage = 0;
                    btnCalib.Enabled = true;
                    calibTimer.Stop();
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            calibTimer.Stop();
            base.OnFormClosing(e);
        }
    }
}
