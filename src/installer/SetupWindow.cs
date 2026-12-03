using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ModelRadarSetup
{
    internal sealed class SetupWindow : Form
    {
        private static readonly Color Ink = Color.FromArgb(19, 43, 34);
        private static readonly Color Muted = Color.FromArgb(74, 96, 86);
        private static readonly Color Green = Color.FromArgb(22, 105, 76);
        private static readonly Color Background = Color.FromArgb(247, 249, 245);
        private readonly bool uninstalling;
        private readonly string actionText;
        private readonly Label heading;
        private readonly Label description;
        private readonly Label locationHeading;
        private readonly Label location;
        private readonly CheckBox launchApp;
        private readonly Button cancel;
        private readonly Button action;
        private readonly ProgressBar progress;
        private readonly ToolTip pathTip = new ToolTip();
        private readonly Icon setupIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        private bool busy;
        private bool complete;

        internal SetupWindow(bool uninstalling)
        {
            this.uninstalling = uninstalling;
            bool updating = File.Exists(Setup.AppPath);
            actionText = uninstalling ? "卸载" : updating ? "更新" : "安装";
            Text = Setup.ProductName + "  ·  " + actionText;
            Icon = setupIcon ?? SystemIcons.Information;
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Background;
            ForeColor = Ink;
            ClientSize = new Size(480, 304);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            PictureBox logo = new PictureBox
            {
                Location = new Point(26, 25), Size = new Size(40, 40),
                Image = Icon.ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, TabStop = false
            };
            Controls.Add(logo);
            logo.Disposed += delegate { logo.Image.Dispose(); };

            NewLabel(Setup.ProductName, 78, 24, 292, 24, 11F, true, Ink);
            NewLabel("版本 " + Setup.Version, 78, 50, 292, 20, 8.5F, false, Muted);
            heading = NewLabel(actionText + "模型智商雷达", 26, 87, 420, 36, 17F, true, Ink);
            description = NewLabel(uninstalling ? "卸载后，模型选择和本地缓存可供重新安装时使用。" : "从 Windows 托盘查看 Gemini 和 GPT 的模型智商。",
                26, 126, 425, 36, 9.5F, false, Muted);

            locationHeading = NewLabel("安装位置  ·  当前用户", 26, 170, 426, 22, 8.5F, true, Ink);
            location = NewLabel(Setup.InstallDirectory, 26, 193, 426, 21, 8.5F, false, Muted);
            location.AutoEllipsis = true;
            pathTip.SetToolTip(location, Setup.InstallDirectory);
            launchApp = new CheckBox
            {
                Text = actionText + "后启动", Location = new Point(26, 224), Size = new Size(280, 24),
                Checked = true, Visible = !uninstalling, TabIndex = 0
            };
            Controls.Add(launchApp);

            progress = new ProgressBar
            {
                Location = new Point(26, 192), Size = new Size(426, 10),
                Style = ProgressBarStyle.Marquee, Visible = false
            };
            Controls.Add(progress);

            cancel = NewButton("取消", 263, false, 1);
            cancel.Click += delegate { Close(); };
            CancelButton = cancel;
            action = NewButton(actionText, 361, true, 2);
            action.Click += Apply;
            AcceptButton = action;
        }

        private Label NewLabel(string text, int x, int y, int width, int height, float fontSize, bool bold, Color color)
        {
            Font labelFont = new Font(Font.FontFamily, fontSize, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            Label label = new Label
            {
                Text = text, Location = new Point(x, y), Size = new Size(width, height),
                Font = labelFont, ForeColor = color, TextAlign = ContentAlignment.MiddleLeft
            };
            label.Disposed += delegate { labelFont.Dispose(); };
            Controls.Add(label);
            return label;
        }

        private Button NewButton(string text, int x, bool primary, int tabIndex)
        {
            Button button = new Button
            {
                Text = text, Location = new Point(x, 260), Size = new Size(91, 31),
                FlatStyle = FlatStyle.Flat, BackColor = primary ? Green : Background,
                ForeColor = primary ? Color.White : Ink, TabIndex = tabIndex,
                UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = primary ? Green : Color.FromArgb(190, 204, 196);
            Controls.Add(button);
            return button;
        }

        private async void Apply(object sender, EventArgs args)
        {
            if (complete)
            {
                if (!uninstalling && launchApp.Checked)
                {
                    try { Setup.LaunchApp(); }
                    catch (Exception error)
                    {
                        MessageBox.Show(this, "请从开始菜单启动。\n\n" + error.Message, Setup.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                Close();
                return;
            }

            SetBusy(true);
            try
            {
                Action apply = uninstalling ? (Action)Setup.Uninstall : Setup.Install;
                await Task.Run(apply);
                complete = true;
                heading.Text = actionText + "完成";
                description.Text = uninstalling ? "模型智商雷达已卸载。" : "可从开始菜单启动。启动后，将鼠标悬停在托盘图标上查看评分。";
                action.Text = "完成";
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, actionText + "未完成", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false);
                action.Focus();
            }
        }

        private void SetBusy(bool value)
        {
            busy = value;
            UseWaitCursor = value;
            progress.Visible = value;
            locationHeading.Visible = !value && !complete;
            location.Visible = !value && !complete;
            launchApp.Enabled = !value;
            action.Enabled = !value;
            cancel.Visible = !complete;
            cancel.Enabled = !value;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                pathTip.Dispose();
                if (setupIcon != null) { setupIcon.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }
}
