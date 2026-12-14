using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RadarTray
{
    internal sealed class RadarPopup : Form
    {
        public event Action<Family> FamilyChanged;
        public event Action<string[]> ModelsChanged;
        public event Action RefreshRequested;
        public event Action SourceRequested;
        public event Action<bool> PinChanged;
        public event Action DismissRequested;

        private static readonly Color Background = Color.FromArgb(248, 251, 249);
        private static readonly Color Ink = Color.FromArgb(19, 48, 38);
        private static readonly Color Muted = Color.FromArgb(68, 94, 85);
        private static readonly Color Border = Color.FromArgb(210, 225, 217);
        private static readonly Color Accent = Color.FromArgb(23, 99, 72);
        private static readonly Color SoftGreen = Color.FromArgb(222, 240, 230);
        private static readonly Color SectionFill = Color.FromArgb(235, 243, 239);
        private static readonly Color ScoreInk = Color.FromArgb(0, 5, 2);
        private static readonly string[] EmptyLevels = new string[0];
        private static readonly BenchmarkModel[] EmptyModels = new BenchmarkModel[0];
        private const int ViewportTop = 88;
        private const int FooterHeight = 32;
        private const int SidePadding = 12;

        private readonly Label title;
        private readonly Label units;
        private readonly Label footer;
        private readonly Label emptyLabel;
        private readonly BrandMark mark;
        private readonly Button gemini;
        private readonly Button gpt;
        private readonly Button models;
        private readonly ChromeButton refresh;
        private readonly ChromeButton source;
        private readonly ChromeButton pin;
        private readonly ChromeButton close;
        private readonly Panel switchBackground;
        private readonly Panel viewport;
        private readonly Heatmap chart;
        private readonly Legend legend;
        private readonly ToolTip tips;
        private readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();

        private ToolStripDropDown dropdown;
        private Family family = Family.Gemini;
        private BenchmarkSnapshot snapshot;
        private HashSet<string> selected = new HashSet<string>(StringComparer.Ordinal);
        private IList<BenchmarkModel> displayed = EmptyModels;
        private Rectangle area;
        private bool hasAnchor;
        private bool activateOnShow;
        private bool pinned;
        private int dpi = 96;

        public RadarPopup()
        {
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Background;
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "模型智商";
            AccessibleName = Text;
            TopMost = true;

            title = MakeLabel("模型智商", Ink);
            units = MakeLabel("总分 / 150     费用 USD     耗时 分钟", Muted);
            footer = MakeLabel("", Muted);
            mark = new BrandMark();
            tips = new ToolTip { InitialDelay = 450 };

            switchBackground = new Panel { BackColor = SectionFill, TabIndex = 0 };
            gemini = MakeButton("Gemini", SectionFill, Ink);
            gpt = MakeButton("GPT", SectionFill, Ink);
            gemini.TabIndex = 0;
            gpt.TabIndex = 1;
            gemini.Click += delegate { ChangeFamily(Family.Gemini); };
            gpt.Click += delegate { ChangeFamily(Family.Gpt); };
            switchBackground.Controls.Add(gemini);
            switchBackground.Controls.Add(gpt);

            models = MakeButton("显示模型  ▾", Color.White, Ink);
            models.TabIndex = 1;
            models.FlatAppearance.BorderSize = 1;
            models.FlatAppearance.BorderColor = Border;
            models.Click += delegate { OpenModels(); };
            refresh = MakeAction(Glyph.Refresh, "刷新数据", 2, delegate { if (RefreshRequested != null) RefreshRequested(); });
            source = MakeAction(Glyph.Source, "打开榜单网页", 3, delegate { if (SourceRequested != null) SourceRequested(); });
            pin = MakeAction(Glyph.Pin, "固定浮窗", 4, delegate
            {
                Pinned = !Pinned;
                if (PinChanged != null) PinChanged(Pinned);
            });
            close = MakeAction(Glyph.Close, "关闭浮窗", 5, Dismiss);

            viewport = new Panel { AutoScroll = true, TabStop = false, BackColor = Background };
            chart = new Heatmap(this);
            chart.MouseWheel += delegate(object sender, MouseEventArgs args)
            {
                if (!viewport.VerticalScroll.Visible) return;
                HandledMouseEventArgs handled = args as HandledMouseEventArgs;
                if (handled != null) handled.Handled = true;
                int increments = Math.Max(1, SystemInformation.MouseWheelScrollLines);
                int distance = (int)((double)args.Delta / SystemInformation.MouseWheelScrollDelta * S(19) * increments);
                int next = Math.Max(0, -viewport.AutoScrollPosition.Y - distance);
                viewport.AutoScrollPosition = new Point(-viewport.AutoScrollPosition.X, next);
            };
            emptyLabel = MakeLabel("正在读取榜单…", Muted);
            emptyLabel.TextAlign = ContentAlignment.MiddleCenter;
            viewport.Controls.Add(chart);
            viewport.Controls.Add(emptyLabel);
            legend = new Legend(this);
            Controls.AddRange(new Control[] { mark, title, units, switchBackground, models, refresh, source, pin, close, viewport, footer, legend });

            SetView(Family.Gemini, null, null, "", true);
        }

        public bool InteractionOpen
        {
            get { return dropdown != null && dropdown.Visible; }
        }

        public bool Pinned
        {
            get { return pinned; }
            set
            {
                pinned = value;
                pin.Latched = value;
                pin.AccessibleName = value ? "取消固定浮窗" : "固定浮窗";
                tips.SetToolTip(pin, pin.AccessibleName);
                pin.Invalidate();
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= 0x00000080;
                return parameters;
            }
        }

        protected override bool ShowWithoutActivation
        {
            get { return !activateOnShow; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int roundCorners = 2;
            DwmSetWindowAttribute(Handle, 33, ref roundCorners, sizeof(int));
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible && InteractionOpen) dropdown.Close();
            base.OnVisibleChanged(e);
        }

        public void Present(Rectangle icon, Rectangle workArea, bool activate = false)
        {
            area = workArea;
            hasAnchor = true;
            dpi = DpiAt(icon);
            activateOnShow = activate;
            ApplyLayout(false);
            if (!Visible) Show();
            if (activate)
            {
                Activate();
                if (!ContainsFocus) models.Focus();
            }
        }

        public void SetView(Family newFamily, BenchmarkSnapshot newSnapshot, IEnumerable<string> selectedModelNames, string status, bool loading)
        {
            bool familyChanged = family != newFamily;
            if (familyChanged && InteractionOpen) dropdown.Close();
            family = newFamily;
            snapshot = newSnapshot;
            IList<BenchmarkModel> available = snapshot == null ? EmptyModels : snapshot.Models;
            selected = new HashSet<string>(selectedModelNames ?? Defaults(available), StringComparer.Ordinal);
            displayed = available.Where(model => selected.Contains(model.Name)).ToArray();

            gemini.BackColor = family == Family.Gemini ? SoftGreen : SectionFill;
            gpt.BackColor = family == Family.Gpt ? SoftGreen : SectionFill;
            gemini.ForeColor = family == Family.Gemini ? Accent : Ink;
            gpt.ForeColor = family == Family.Gpt ? Accent : Ink;
            gemini.AccessibleDescription = family == Family.Gemini ? "当前榜单" : "";
            gpt.AccessibleDescription = family == Family.Gpt ? "当前榜单" : "";
            models.Text = String.Format(CultureInfo.InvariantCulture, "显示模型 {0}/{1}   ▾", displayed.Count, available.Count);
            models.AccessibleName = String.Format(CultureInfo.InvariantCulture, "显示模型，已选 {0} 个，共 {1} 个", displayed.Count, available.Count);
            models.Enabled = available.Count > 0;
            refresh.Enabled = !loading;
            emptyLabel.Text = newSnapshot == null
                ? (loading ? "正在读取榜单…" : "暂无评分，可点击刷新重试")
                : "从「显示模型」下拉菜单中勾选要查看的模型";

            footer.Text = FooterText(status, loading);
            tips.SetToolTip(footer, footer.Text);
            chart.SetContent(displayed, snapshot == null ? EmptyLevels : snapshot.Levels);
            ApplyLayout(familyChanged);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && !InteractionOpen)
            {
                Dismiss();
                return true;
            }
            if (keyData == Keys.PageDown || keyData == Keys.PageUp)
            {
                int next = -viewport.AutoScrollPosition.Y + (keyData == Keys.PageDown ? viewport.ClientSize.Height : -viewport.ClientSize.Height);
                viewport.AutoScrollPosition = new Point(-viewport.AutoScrollPosition.X, Math.Max(0, next));
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen border = new Pen(Border))
            {
                e.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
                e.Graphics.DrawLine(border, S(SidePadding), footer.Top - S(2), ClientSize.Width - S(SidePadding), footer.Top - S(2));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (dropdown != null)
                {
                    ToolStripDropDown closing = dropdown;
                    dropdown = null;
                    closing.Dispose();
                }
                tips.Dispose();
            }
            base.Dispose(disposing);
            if (disposing)
            {
                foreach (Font font in fonts.Values) font.Dispose();
                fonts.Clear();
            }
        }

        private void Dismiss()
        {
            if (DismissRequested != null) DismissRequested();
            else Hide();
        }

        private void ChangeFamily(Family value)
        {
            if (value != family && FamilyChanged != null) FamilyChanged(value);
        }

        private IEnumerable<string> Defaults(IList<BenchmarkModel> available)
        {
            return available.Take(family == Family.Gpt ? 4 : available.Count).Select(model => model.Name);
        }

        private string FooterText(string status, bool loading)
        {
            if (snapshot == null) return String.IsNullOrWhiteSpace(status) ? "等待同步榜单" : status;
            string name = snapshot.TaskCount == 5 ? "五题榜" : snapshot.TaskCount == 4 ? "四题榜" : "榜单";
            string round = name + " " + snapshot.RoundAtUtc.AddHours(8).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            string check = snapshot.IsBundled ? "内置快照" :
                "上次核对 " + snapshot.FetchedAtUtc.AddHours(8).ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            if (loading) check = snapshot.IsBundled ? "正在核对官网 · 内置快照" : "正在核对官网 · 暂显上次数据";
            else if (!String.IsNullOrWhiteSpace(status)) check = status + " · " + check;
            return round + "  ·  " + check + "（北京时间）";
        }

        private void ApplyLayout(bool resetScroll)
        {
            Rectangle workArea = hasAnchor ? area : Screen.PrimaryScreen.WorkingArea;
            int levels = snapshot == null ? 0 : snapshot.Levels.Count;
            int width = Math.Min(workArea.Width, S(Math.Max(470, 338 + levels * 64)));
            int minimumHeight = S(72);
            int chartHeight = Math.Max(minimumHeight, chart.ContentHeight);
            int horizontalAllowance = chart.MinimumWidth > width - 2 * S(SidePadding) ? S(19) : 0;
            int chromeHeight = S(ViewportTop) + S(FooterHeight);
            int height = Math.Min(workArea.Height, Math.Min(S(520), chromeHeight + chartHeight + horizontalAllowance));
            if (InteractionOpen)
            {
                width = ClientSize.Width;
                height = ClientSize.Height;
            }

            SuspendLayout();
            if (hasAnchor) Bounds = new Rectangle(workArea.Right - width, workArea.Bottom - height, width, height);
            else ClientSize = new Size(width, height);

            title.Font = UiFont(19, FontStyle.Bold);
            units.Font = UiFont(11);
            footer.Font = UiFont(11);
            emptyLabel.Font = UiFont(12);
            gemini.Font = UiFont(13, FontStyle.Bold);
            gpt.Font = gemini.Font;
            models.Font = UiFont(12);

            mark.SetBounds(S(SidePadding), S(10), S(34), S(34));
            title.SetBounds(S(54), S(7), Math.Max(S(96), width - S(188)), S(26));
            units.SetBounds(S(54), S(30), Math.Max(1, width - S(67)), S(17));
            int chromeSize = S(25);
            int chromeSpacing = S(28);
            close.SetBounds(width - S(SidePadding) - chromeSize, S(9), chromeSize, chromeSize);
            pin.Bounds = new Rectangle(close.Left - chromeSpacing, close.Top, chromeSize, chromeSize);
            source.Bounds = new Rectangle(pin.Left - chromeSpacing, close.Top, chromeSize, chromeSize);
            refresh.Bounds = new Rectangle(source.Left - chromeSpacing, close.Top, chromeSize, chromeSize);
            switchBackground.SetBounds(S(SidePadding), S(51), S(140), S(29));
            gemini.SetBounds(S(3), S(3), S(66), S(23));
            gpt.SetBounds(S(71), S(3), S(66), S(23));
            int modelWidth = Math.Max(S(111), Math.Min(S(134), width - S(170)));
            models.SetBounds(width - S(SidePadding) - modelWidth, S(51), modelWidth, S(29));
            viewport.SetBounds(S(SidePadding), S(ViewportTop), Math.Max(1, width - 2 * S(SidePadding)), Math.Max(1, height - chromeHeight));
            emptyLabel.Bounds = new Rectangle(Point.Empty, viewport.ClientSize);
            bool showChart = displayed.Count > 0;
            chart.Visible = showChart;
            emptyLabel.Visible = !showChart;
            if (showChart)
            {
                int oldY = resetScroll ? 0 : -viewport.AutoScrollPosition.Y;
                int oldX = resetScroll ? 0 : -viewport.AutoScrollPosition.X;
                viewport.AutoScrollPosition = Point.Empty;
                bool needsHorizontal = chart.MinimumWidth > viewport.Width;
                bool needsVertical = chart.ContentHeight + (needsHorizontal ? S(18) : 0) > viewport.Height;
                int chartWidth = Math.Max(chart.MinimumWidth, viewport.Width - (needsVertical ? S(18) : 0));
                chart.SetBounds(0, 0, chartWidth, chart.ContentHeight);
                viewport.AutoScrollMinSize = chart.Size;
                viewport.AutoScrollPosition = new Point(oldX, oldY);
            }
            else
            {
                viewport.AutoScrollMinSize = Size.Empty;
            }

            footer.SetBounds(S(13), height - S(28), Math.Max(1, width - S(142)), S(22));
            legend.SetBounds(width - S(119), height - S(28), S(107), S(22));
            legend.Visible = showChart;
            if (!showChart) footer.Width = Math.Max(1, width - S(26));
            ResumeLayout(false);
            Invalidate(true);
        }

        private void OpenModels()
        {
            if (snapshot == null || snapshot.Models.Count == 0) return;
            if (InteractionOpen)
            {
                dropdown.Close();
                return;
            }
            if (dropdown != null) dropdown.Dispose();

            IList<BenchmarkModel> options = snapshot.Models;
            string[] names = options.Select(model => model.Name).ToArray();
            Point below = models.PointToScreen(new Point(0, models.Height + S(4)));
            int above = below.Y - models.Height - S(8);
            int menuWidth = Math.Min(S(240), Math.Max(S(188), ClientSize.Width - 2 * S(SidePadding)));
            int menuControlsHeight = S(42);
            int availableListHeight = Math.Max(area.Bottom - below.Y, above - area.Top) - menuControlsHeight - S(2);
            int listHeight = Math.Min(Math.Max(S(42), availableListHeight), Math.Min(S(216), Math.Max(S(58), names.Length * S(19) + S(9))));
            Panel content = new Panel { BackColor = Color.White, Size = new Size(menuWidth, listHeight + menuControlsHeight) };
            CheckedListBox checklist = new CheckedListBox
            {
                AccessibleName = family == Family.Gemini ? "选择 Gemini 模型" : "选择 GPT 模型",
                BackColor = Color.White,
                ForeColor = Ink,
                BorderStyle = BorderStyle.None,
                CheckOnClick = true,
                Font = UiFont(13),
                HorizontalScrollbar = true,
                IntegralHeight = false,
                TabIndex = 0
            };
            checklist.SetBounds(S(9), S(8), menuWidth - S(18), listHeight - S(3));
            foreach (string name in names) checklist.Items.Add(name, selected.Contains(name));
            bool bulkChange = false;
            checklist.ItemCheck += delegate(object sender, ItemCheckEventArgs e)
            {
                if (bulkChange) return;
                if (e.NewValue == CheckState.Checked) selected.Add(names[e.Index]);
                else selected.Remove(names[e.Index]);
                SendSelection();
            };

            Button all = MakeButton("全选", SectionFill, Ink);
            Button reset = MakeButton("恢复默认", SectionFill, Ink);
            Button done = MakeButton("完成", SoftGreen, Accent);
            all.Font = reset.Font = done.Font = UiFont(12);
            all.TabIndex = 1;
            reset.TabIndex = 2;
            done.TabIndex = 3;
            int buttonsTop = listHeight + S(10);
            all.SetBounds(S(9), buttonsTop, S(49), S(26));
            reset.SetBounds(S(64), buttonsTop, S(74), S(26));
            done.SetBounds(menuWidth - S(65), buttonsTop, S(56), S(26));
            Action<IEnumerable<string>> selectMany = delegate(IEnumerable<string> subset)
            {
                selected = new HashSet<string>(subset, StringComparer.Ordinal);
                bulkChange = true;
                for (int i = 0; i < names.Length; i++) checklist.SetItemChecked(i, selected.Contains(names[i]));
                bulkChange = false;
                SendSelection();
            };
            all.Click += delegate { selectMany(names); };
            reset.Click += delegate { selectMany(Defaults(options)); };
            done.Click += delegate { dropdown.Close(); };
            content.Controls.AddRange(new Control[] { checklist, all, reset, done });
            ToolStripControlHost host = new ToolStripControlHost(content)
            {
                AutoSize = false,
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                Size = content.Size
            };
            dropdown = new ToolStripDropDown { AutoClose = true, Padding = Padding.Empty };
            dropdown.Items.Add(host);
            dropdown.Closed += delegate { if (dropdown != null && !IsDisposed && !Disposing) ApplyLayout(false); };
            int top = below.Y + content.Height + S(2) > area.Bottom ? above - content.Height : below.Y;
            int left = Math.Max(area.Left, Math.Min(area.Right - menuWidth - S(2), below.X + models.Width - menuWidth));
            dropdown.Show(new Point(left, Math.Max(area.Top, top)));
            checklist.Focus();
        }

        private void SendSelection()
        {
            string[] selectedNames = selected.OrderBy(name => name, StringComparer.Ordinal).ToArray();
            if (ModelsChanged != null) ModelsChanged(selectedNames);
            else SetView(family, snapshot, selectedNames, "", false);
        }

        private ChromeButton MakeAction(Glyph glyph, string caption, int order, Action action)
        {
            ChromeButton button = new ChromeButton(glyph) { AccessibleName = caption, TabIndex = order };
            button.Click += delegate { action(); };
            tips.SetToolTip(button, caption);
            return button;
        }

        private static Label MakeLabel(string text, Color color)
        {
            return new Label
            {
                Text = text,
                ForeColor = color,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                UseMnemonic = false
            };
        }

        private static Button MakeButton(string text, Color background, Color color)
        {
            Button button = new Button
            {
                Text = text,
                ForeColor = color,
                BackColor = background,
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                UseMnemonic = false,
                Margin = Padding.Empty
            };
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = SoftGreen;
            button.FlatAppearance.MouseDownBackColor = Border;
            return button;
        }

        private int S(int value)
        {
            return (value * dpi + 48) / 96;
        }

        private Font UiFont(int pixels, FontStyle style = FontStyle.Regular, string name = "Microsoft YaHei UI")
        {
            string key = name + "|" + S(pixels) + "|" + (int)style;
            Font font;
            if (!fonts.TryGetValue(key, out font))
            {
                font = new Font(name, S(pixels), style, GraphicsUnit.Pixel);
                fonts.Add(key, font);
            }
            return font;
        }

        private static int DpiAt(Rectangle icon)
        {
            IntPtr monitor = MonitorFromPoint(new Point(icon.Left + icon.Width / 2, icon.Top + icon.Height / 2), 2);
            uint x;
            uint y;
            return GetDpiForMonitor(monitor, 0, out x, out y) == 0 ? Math.Max(96, (int)x) : 96;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Point point, uint flags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private enum Glyph { Refresh, Source, Pin, Close }

        private sealed class ChromeButton : Button
        {
            private readonly Glyph glyph;
            public bool Latched;

            public ChromeButton(Glyph glyph)
            {
                this.glyph = glyph;
                BackColor = Background;
                FlatStyle = FlatStyle.Flat;
                FlatAppearance.BorderSize = 0;
                FlatAppearance.MouseOverBackColor = SoftGreen;
                FlatAppearance.MouseDownBackColor = Border;
                UseVisualStyleBackColor = false;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Graphics graphics = e.Graphics;
                GraphicsState state = graphics.Save();
                try
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.TranslateTransform(Width / 2f, Height / 2f);
                    graphics.ScaleTransform(Width / 28f, Height / 28f);
                    if (Latched)
                    {
                        using (Brush fill = new SolidBrush(SoftGreen)) graphics.FillEllipse(fill, -12, -12, 24, 24);
                    }
                    Color color = Latched ? Accent : (Enabled ? Muted : Color.FromArgb(144, 160, 152));
                    using (Pen pen = new Pen(color, Latched ? 1.9f : 1.45f))
                    {
                        pen.StartCap = LineCap.Round;
                        pen.EndCap = LineCap.Round;
                        pen.LineJoin = LineJoin.Round;
                        switch (glyph)
                        {
                            case Glyph.Refresh:
                                graphics.DrawArc(pen, -5, -5, 10, 10, -27, 305);
                                graphics.DrawLines(pen, new[] { new PointF(0, -2), new PointF(1, -5), new PointF(-2, -6) });
                                break;
                            case Glyph.Source:
                                graphics.DrawLines(pen, new[] { new PointF(-1, -5), new PointF(-5, -5), new PointF(-5, 5), new PointF(5, 5), new PointF(5, 1) });
                                graphics.DrawLines(pen, new[] { new PointF(1, -6), new PointF(6, -6), new PointF(6, -1) });
                                graphics.DrawLine(pen, 6, -6, 0, 0);
                                break;
                            case Glyph.Pin:
                                graphics.RotateTransform(38);
                                graphics.DrawLines(pen, new[] { new PointF(-4, -5), new PointF(4, -5), new PointF(2, -2), new PointF(4, 2), new PointF(-4, 2), new PointF(-2, -2), new PointF(-4, -5) });
                                graphics.DrawLine(pen, 0, 2, 0, 7);
                                break;
                            case Glyph.Close:
                                graphics.DrawLine(pen, -4, -4, 4, 4);
                                graphics.DrawLine(pen, 4, -4, -4, 4);
                                break;
                        }
                    }
                }
                finally { graphics.Restore(state); }
            }
        }

        private sealed class BrandMark : Control
        {
            public BrandMark()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
                TabStop = false;
                BackColor = Background;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics graphics = e.Graphics;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.ScaleTransform(Width / 39f, Height / 39f);
                using (Brush pale = new SolidBrush(SoftGreen))
                using (Brush light = new SolidBrush(Color.FromArgb(143, 193, 178)))
                using (Brush medium = new SolidBrush(Color.FromArgb(71, 148, 113)))
                using (Brush dark = new SolidBrush(Accent))
                {
                    RoundFill(graphics, pale, new Rectangle(0, 0, 39, 39), 10);
                    RoundFill(graphics, light, new Rectangle(10, 20, 5, 9), 2);
                    RoundFill(graphics, medium, new Rectangle(17, 15, 5, 14), 2);
                    RoundFill(graphics, dark, new Rectangle(24, 10, 5, 19), 2);
                }
            }
        }

        private sealed class Legend : Control
        {
            private readonly RadarPopup popup;

            public Legend(RadarPopup popup)
            {
                this.popup = popup;
                BackColor = Background;
                AccessibleName = "颜色由浅至深对应总分由低至高";
                TabStop = false;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Font font = popup.UiFont(10);
                TextRenderer.DrawText(e.Graphics, "低", font, new Rectangle(0, 0, popup.S(14), Height), Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                int[] scores = { 76, 91, 106, 121, 137 };
                for (int i = 0; i < scores.Length; i++)
                {
                    using (Brush brush = new SolidBrush(ScoreColor(scores[i])))
                        e.Graphics.FillRectangle(brush, popup.S(17 + i * 12), (Height - popup.S(7)) / 2, popup.S(10), popup.S(7));
                }
                TextRenderer.DrawText(e.Graphics, "高分", font, new Rectangle(popup.S(80), 0, popup.S(27), Height), Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }

        private sealed class Heatmap : Control
        {
            private const int HeadingHeight = 22;
            private const int RowStep = 51;
            private const int ModelWidth = 145;
            private readonly RadarPopup popup;
            private IList<BenchmarkModel> rows = EmptyModels;
            private IList<string> levels = EmptyLevels;

            public Heatmap(RadarPopup popup)
            {
                this.popup = popup;
                BackColor = Background;
                TabStop = false;
                AccessibleName = "所选模型各档位评分表";
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            public int ContentHeight { get { return popup.S(HeadingHeight) + rows.Count * popup.S(RowStep); } }
            public int MinimumWidth { get { return popup.S(ModelWidth + levels.Count * 85); } }

            public void SetContent(IList<BenchmarkModel> models, IList<string> effort)
            {
                rows = models;
                levels = effort;
                AccessibleDescription = String.Join("。", rows.Select(model => model.Name + "，均分 " + Number(model.Mean) + "，" +
                    String.Join("，", levels.Where(model.Cells.ContainsKey).Select(level => level + " " + Number(model.Cells[level].DisplayScore)))));
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Graphics graphics = e.Graphics;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int head = popup.S(HeadingHeight);
                int step = popup.S(RowStep);
                int gap = popup.S(5);
                int rowHeight = step - gap;
                int nameWidth = popup.S(ModelWidth);
                int available = Math.Max(1, Width - nameWidth);
                Font headerFont = popup.UiFont(10, FontStyle.Bold, "Segoe UI");
                DrawText(graphics, "模型 / 档位", popup.UiFont(11), new Rectangle(popup.S(9), 0, nameWidth - popup.S(9), head), Muted);
                for (int col = 0; col < levels.Count; col++)
                {
                    int left = nameWidth + available * col / levels.Count;
                    int right = nameWidth + available * (col + 1) / levels.Count;
                    DrawText(graphics, levels[col].ToUpperInvariant(), headerFont, new Rectangle(left, 0, right - left, head), Muted, true);
                }
                int first = Math.Max(0, (e.ClipRectangle.Top - head) / step);
                int last = Math.Min(rows.Count, (e.ClipRectangle.Bottom - head) / step + 1);
                for (int row = first; row < last; row++)
                {
                    BenchmarkModel model = rows[row];
                    int top = head + row * step;
                    Rectangle titleRect = new Rectangle(0, top, nameWidth - gap, rowHeight);
                    using (Brush panel = new SolidBrush(SectionFill)) RoundFill(graphics, panel, titleRect, popup.S(7));
                    DrawText(graphics, model.Name, popup.UiFont(12, FontStyle.Bold, "Segoe UI"),
                        new Rectangle(popup.S(8), top + popup.S(4), titleRect.Width - popup.S(14), popup.S(19)), Ink);
                    DrawText(graphics, "均分 " + Number(model.Mean), popup.UiFont(11),
                        new Rectangle(popup.S(8), top + popup.S(24), titleRect.Width - popup.S(14), popup.S(16)), Accent);

                    for (int col = 0; col < levels.Count; col++)
                    {
                        int left = nameWidth + available * col / levels.Count;
                        int right = nameWidth + available * (col + 1) / levels.Count;
                        Rectangle card = new Rectangle(left, top, Math.Max(1, right - left - (col == levels.Count - 1 ? 0 : gap)), rowHeight);
                        BenchmarkCell cell;
                        if (model.Cells.TryGetValue(levels[col], out cell)) DrawScore(graphics, card, cell);
                        else DrawMissing(graphics, card);
                    }
                }
            }

            private void DrawScore(Graphics graphics, Rectangle card, BenchmarkCell cell)
            {
                Color background = ScoreColor(cell.Score);
                Color foreground = Luminance(background) < 0.183 ? Color.White : ScoreInk;
                using (Brush fill = new SolidBrush(background)) RoundFill(graphics, fill, card, popup.S(7));
                DrawText(graphics, Number(cell.DisplayScore), popup.UiFont(18, FontStyle.Bold, "Segoe UI"),
                    new Rectangle(card.Left, card.Top + popup.S(1), card.Width, popup.S(25)), foreground, true);
                using (Pen rule = new Pen(Color.FromArgb(46, foreground)))
                    graphics.DrawLine(rule, card.Left + popup.S(7), card.Top + popup.S(26), card.Right - popup.S(7), card.Top + popup.S(26));
                string cost = cell.CostUsd.HasValue ? "$" + Number(cell.CostUsd.Value) : "—";
                string duration = cell.Minutes.HasValue ? Number(cell.Minutes.Value) + "m" : "—";
                string details = cost + " · " + duration;
                var bounds = new Rectangle(card.Left + popup.S(2), card.Top + popup.S(28), card.Width - popup.S(4), popup.S(15));
                var detailFont = popup.UiFont(10, FontStyle.Bold, "Segoe UI");
                if (TextRenderer.MeasureText(graphics, details, detailFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width > bounds.Width)
                {
                    details = cost + "·" + duration;
                    detailFont = popup.UiFont(9, FontStyle.Bold, "Segoe UI");
                }
                DrawText(graphics, details, detailFont, bounds, foreground, true);
            }

            private void DrawMissing(Graphics graphics, Rectangle card)
            {
                using (GraphicsPath path = RoundPath(Rectangle.Inflate(card, -1, -1), popup.S(7)))
                using (Pen outline = new Pen(Border) { DashStyle = DashStyle.Dash })
                    graphics.DrawPath(outline, path);
                DrawText(graphics, "—", popup.UiFont(15), card, Muted, true);
            }

            private static void DrawText(Graphics graphics, string value, Font font, Rectangle bounds, Color color, bool center = false)
            {
                TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
                if (center) flags |= TextFormatFlags.HorizontalCenter;
                TextRenderer.DrawText(graphics, value, font, bounds, color, flags);
            }
        }

        private static string Number(double value)
        {
            return Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
        }

        private static Color ScoreColor(double score)
        {
            Color glacial = Color.FromArgb(196, 229, 233);
            Color green = Color.FromArgb(105, 183, 152);
            Color pine = Color.FromArgb(28, 106, 66);
            if (score <= 108) return Mix(glacial, green, (score - 72) / 36);
            return Mix(green, pine, (score - 108) / 30);
        }

        private static Color Mix(Color from, Color to, double weight)
        {
            double ratio = Math.Max(0, Math.Min(1, weight));
            return Color.FromArgb(
                (int)Math.Round(from.R + (to.R - from.R) * ratio),
                (int)Math.Round(from.G + (to.G - from.G) * ratio),
                (int)Math.Round(from.B + (to.B - from.B) * ratio));
        }

        private static double Luminance(Color color)
        {
            return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        }

        private static double Linear(int component)
        {
            double value = component / 255d;
            return value < 0.04045d ? value / 12.92d : Math.Pow((value + 0.055d) / 1.055d, 2.4d);
        }

        private static void RoundFill(Graphics graphics, Brush brush, Rectangle bounds, int radius)
        {
            using (GraphicsPath path = RoundPath(bounds, radius)) graphics.FillPath(brush, path);
        }

        private static GraphicsPath RoundPath(Rectangle bounds, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            if (diameter < 2)
            {
                path.AddRectangle(bounds);
                return path;
            }
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
