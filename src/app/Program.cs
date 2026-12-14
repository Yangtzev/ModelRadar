using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("模型智商雷达")]
[assembly: AssemblyProduct("模型智商雷达")]
[assembly: AssemblyDescription("Gemini 和 GPT 模型跑分托盘工具")]
[assembly: AssemblyVersion("1.0.2.0")]
[assembly: AssemblyFileVersion("1.0.2.0")]

namespace RadarTray
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            string prefix;
            using (var identity = WindowsIdentity.GetCurrent())
                prefix = @"Local\ModelRadar." + identity.User.Value;

            if (Array.IndexOf(args, "--quit") >= 0)
            {
                Signal(prefix + ".Quit");
                return;
            }

            bool firstInstance;
            using (var mutex = new Mutex(true, prefix + ".Instance", out firstInstance))
            {
                if (!firstInstance)
                {
                    for (int attempt = 0; attempt < 6 && !Signal(prefix + ".Show"); attempt++)
                        Thread.Sleep(50);
                    return;
                }

                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModelRadar");
                    using (var context = new RadarApplication(directory, prefix)) Application.Run(context);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static bool Signal(string name)
        {
            try
            {
                using (var signal = EventWaitHandle.OpenExisting(name)) return signal.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    internal sealed class RadarApplication : ApplicationContext
    {
        private sealed class FamilyView
        {
            internal bool Loaded;
            internal bool Loading;
            internal bool Failed;
            internal long LastAttemptMs = -5000;
            internal BenchmarkSnapshot Snapshot;
        }

        private const int VisibleIntervalMs = 45000;
        private const int HiddenIntervalMs = 30 * 60 * 1000;
        private readonly RadarSettings settings;
        private readonly BenchmarkStore store;
        private readonly FamilyView[] views = { new FamilyView(), new FamilyView() };
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Icon icon;
        private readonly TrayIcon tray;
        private readonly EventWaitHandle showSignal;
        private readonly EventWaitHandle quitSignal;
        private readonly RegisteredWaitHandle showWait;
        private readonly RegisteredWaitHandle quitWait;
        private readonly Control dispatcher = new Control();
        private readonly System.Windows.Forms.Timer refreshTimer = new System.Windows.Forms.Timer { Interval = HiddenIntervalMs };
        private readonly System.Windows.Forms.Timer pointerTimer = new System.Windows.Forms.Timer { Interval = 85 };

        private RadarPopup popup;
        private ContextMenuStrip menu;
        private Rectangle lastIconBounds;
        private bool clickedOpen;
        private bool ignoreUntilLeave;
        private bool settingsFailed;
        private long hoverSince = -1;
        private long outsideSince = -1;

        internal RadarApplication(string directory, string signalPrefix)
        {
            settings = new RadarSettings(directory);
            store = new BenchmarkStore(directory);
            icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? (Icon)SystemIcons.Application.Clone();
            tray = new TrayIcon(icon);
            tray.Action += OnTrayAction;

            dispatcher.CreateControl();
            IntPtr trayWindow = tray.Handle;
            showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, signalPrefix + ".Show");
            quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, signalPrefix + ".Quit");
            showWait = ThreadPool.RegisterWaitForSingleObject(showSignal,
                (sender, timedOut) => TrayIcon.PostMessage(trayWindow, TrayIcon.ShowMessage, IntPtr.Zero, IntPtr.Zero),
                null, Timeout.Infinite, false);
            quitWait = ThreadPool.RegisterWaitForSingleObject(quitSignal,
                (sender, timedOut) => TrayIcon.PostMessage(trayWindow, TrayIcon.QuitMessage, IntPtr.Zero, IntPtr.Zero),
                null, Timeout.Infinite, true);

            refreshTimer.Tick += (sender, args) => Refresh(settings.Family, false);
            pointerTimer.Tick += (sender, args) => CheckPointer(Cursor.Position);
            refreshTimer.Start();
            dispatcher.BeginInvoke((Action)(() => Refresh(settings.Family, false)));
        }

        private void OnTrayAction(TrayAction action)
        {
            switch (action)
            {
                case TrayAction.Hover:
                    if (!pointerTimer.Enabled || !lastIconBounds.Contains(Cursor.Position)) CaptureIconBounds();
                    if (popup == null || !popup.Pinned) pointerTimer.Start();
                    break;
                case TrayAction.Click:
                    if (popup != null && popup.Visible && (clickedOpen || popup.Pinned)) DismissPopup();
                    else OpenPopup(true);
                    break;
                case TrayAction.Show:
                    OpenPopup(true);
                    break;
                case TrayAction.Menu:
                    OpenMenu();
                    break;
                case TrayAction.Quit:
                    ExitThread();
                    break;
            }
        }

        private void CaptureIconBounds()
        {
            Rectangle actual;
            if (tray.TryGetBounds(out actual)) lastIconBounds = actual;
        }

        private void CheckPointer(Point pointer)
        {
            bool overIcon = lastIconBounds.Contains(pointer);
            bool shown = popup != null && popup.Visible;
            long now = clock.ElapsedMilliseconds;

            if (ignoreUntilLeave)
            {
                if (overIcon) return;
                ignoreUntilLeave = false;
            }

            if (!shown)
            {
                if (!overIcon || (menu != null && menu.Visible))
                {
                    hoverSince = -1;
                    pointerTimer.Stop();
                    return;
                }
                if (hoverSince < 0) hoverSince = now;
                if (now - hoverSince >= 340) OpenPopup(false);
                return;
            }

            if (popup.Pinned)
            {
                pointerTimer.Stop();
                return;
            }

            if (overIcon || popup.Bounds.Contains(pointer) || Bridge(lastIconBounds, popup.Bounds).Contains(pointer)
                || popup.InteractionOpen || (clickedOpen && popup.ContainsFocus))
            {
                outsideSince = -1;
                return;
            }
            if (outsideSince < 0) outsideSince = now;
            if (now - outsideSince >= 300) DismissPopup();
        }

        private static Rectangle Bridge(Rectangle iconBounds, Rectangle windowBounds)
        {
            if (iconBounds.IsEmpty) return Rectangle.Empty;
            const int padding = 12;
            if (windowBounds.Bottom <= iconBounds.Top || windowBounds.Top >= iconBounds.Bottom)
            {
                int nearestX = Math.Max(windowBounds.Left, Math.Min(windowBounds.Right - 1, iconBounds.Left + iconBounds.Width / 2));
                return Rectangle.FromLTRB(Math.Min(iconBounds.Left, nearestX) - padding, Math.Min(windowBounds.Bottom, iconBounds.Bottom),
                    Math.Max(iconBounds.Right, nearestX + 1) + padding, Math.Max(windowBounds.Top, iconBounds.Top));
            }
            if (windowBounds.Right <= iconBounds.Left || windowBounds.Left >= iconBounds.Right)
            {
                int nearestY = Math.Max(windowBounds.Top, Math.Min(windowBounds.Bottom - 1, iconBounds.Top + iconBounds.Height / 2));
                return Rectangle.FromLTRB(Math.Min(windowBounds.Right, iconBounds.Right), Math.Min(iconBounds.Top, nearestY) - padding,
                    Math.Max(windowBounds.Left, iconBounds.Left), Math.Max(iconBounds.Bottom, nearestY + 1) + padding);
            }
            return Rectangle.Empty;
        }

        private void OpenPopup(bool activate)
        {
            CaptureIconBounds();
            hoverSince = -1;
            outsideSince = -1;
            ignoreUntilLeave = false;
            if (popup == null)
            {
                popup = new RadarPopup { Icon = icon };
                popup.FamilyChanged += SelectFamily;
                popup.ModelsChanged += selected =>
                {
                    settings.SetSelection(settings.Family, selected);
                    settingsFailed = !settings.Save();
                    Render();
                };
                popup.RefreshRequested += () => Refresh(settings.Family, true);
                popup.SourceRequested += OpenSource;
                popup.PinChanged += pinned =>
                {
                    if (pinned) pointerTimer.Stop();
                    else pointerTimer.Start();
                };
                popup.DismissRequested += DismissPopup;
            }

            var screen = lastIconBounds.IsEmpty ? Screen.FromPoint(Cursor.Position) : Screen.FromRectangle(lastIconBounds);
            Rectangle workArea = screen.WorkingArea;
            Rectangle anchor = lastIconBounds.IsEmpty
                ? new Rectangle(workArea.Right - 25, workArea.Bottom, 18, 18) : lastIconBounds;
            Refresh(settings.Family, false);
            Render();
            clickedOpen = clickedOpen || activate;
            popup.Present(anchor, workArea, activate);
            if (!popup.Pinned) pointerTimer.Start();
            refreshTimer.Interval = VisibleIntervalMs;
        }

        private void DismissPopup()
        {
            if (popup != null)
            {
                popup.Pinned = false;
                popup.Hide();
            }
            clickedOpen = false;
            refreshTimer.Interval = HiddenIntervalMs;
            outsideSince = -1;
            hoverSince = -1;
            ignoreUntilLeave = lastIconBounds.Contains(Cursor.Position);
            if (ignoreUntilLeave) pointerTimer.Start();
            else pointerTimer.Stop();
        }

        private void OpenMenu()
        {
            DismissPopup();
            if (menu == null)
            {
                menu = new ContextMenuStrip();
                menu.Items.Add("打开模型智商雷达", null, (sender, args) => OpenPopup(true));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("Gemini", null, (sender, args) => { SelectFamily(Family.Gemini); OpenPopup(true); });
                menu.Items.Add("GPT", null, (sender, args) => { SelectFamily(Family.Gpt); OpenPopup(true); });
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出", null, (sender, args) => ExitThread());
            }
            ((ToolStripMenuItem)menu.Items[2]).Checked = settings.Family == Family.Gemini;
            ((ToolStripMenuItem)menu.Items[3]).Checked = settings.Family == Family.Gpt;
            CaptureIconBounds();
            var point = Cursor.Position;
            if (!lastIconBounds.IsEmpty && !lastIconBounds.Contains(point))
                point = new Point(lastIconBounds.Left, lastIconBounds.Top);
            tray.SetForeground();
            menu.Show(point);
        }

        private void SelectFamily(Family family)
        {
            if (settings.Family == family) return;
            settings.Family = family;
            settingsFailed = !settings.Save();
            Refresh(family, false);
            Render();
        }

        private void OpenSource()
        {
            try { Process.Start(new ProcessStartInfo(BenchmarkStore.SourceUrl(settings.Family)) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show("无法打开浏览器。", "模型智商雷达"); }
        }

        private FamilyView Load(Family family)
        {
            var view = views[(int)family];
            if (!view.Loaded)
            {
                view.Snapshot = store.Load(family);
                view.Loaded = true;
            }
            return view;
        }

        private void Render()
        {
            if (popup == null) return;
            Family family = settings.Family;
            var view = Load(family);
            string status = String.Empty;
            if (settingsFailed) status = "无法保存显示偏好";
            else if (view.Snapshot == null) status = "暂时无法获取评分";
            else if (view.Failed) status = view.Snapshot.IsBundled ? "更新失败" : "更新失败 · 上次缓存";
            popup.SetView(family, view.Snapshot, settings.GetSelection(family), status, view.Loading);
        }

        private void Refresh(Family family, bool force)
        {
            var view = Load(family);
            if (view.Loading) return;
            // Coalesce repeated tray and menu events only. A recently fetched disk
            // snapshot should never suppress the first online check of a session.
            if (!force && clock.ElapsedMilliseconds - view.LastAttemptMs < 5000) return;
            view.LastAttemptMs = clock.ElapsedMilliseconds;
            view.Loading = true;
            if (settings.Family == family) Render();
            store.RefreshAsync(family, view.Snapshot).ContinueWith(task =>
            {
                BenchmarkSnapshot snapshot = null;
                try { snapshot = task.GetAwaiter().GetResult(); }
                catch (Exception error) { Trace.WriteLine(error.Message); }
                try
                {
                    dispatcher.BeginInvoke((Action)(() =>
                    {
                        view.Loading = false;
                        view.Failed = snapshot == null;
                        if (snapshot != null) view.Snapshot = snapshot;
                        if (settings.Family == family) Render();
                    }));
                }
                catch (InvalidOperationException) { }
            }, System.Threading.Tasks.TaskScheduler.Default);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                showWait.Unregister(null);
                quitWait.Unregister(null);
                showSignal.Dispose();
                quitSignal.Dispose();
                pointerTimer.Dispose();
                refreshTimer.Dispose();
                if (menu != null) menu.Dispose();
                if (popup != null) popup.Dispose();
                tray.Dispose();
                icon.Dispose();
                dispatcher.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
