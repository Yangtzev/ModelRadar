using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RadarTray
{
    internal enum TrayAction { Hover, Click, Menu, Show, Quit }

    internal sealed class TrayIcon : NativeWindow, IDisposable
    {
        private const int IconId = 1;
        private const int CallbackMessage = 0x8001;
        internal const int ShowMessage = 0x8002;
        internal const int QuitMessage = 0x8003;
        private readonly int taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        private readonly Icon icon;
        private bool registered;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private long lastClick = -200;
        private long lastMenu = -200;

        internal event Action<TrayAction> Action;

        internal TrayIcon(Icon icon)
        {
            this.icon = icon;
            CreateHandle(new CreateParams { Caption = "ModelRadar.Tray" });
            RegisterIcon();
        }

        private void RegisterIcon()
        {
            var data = new NotifyIconData
            {
                Size = Marshal.SizeOf(typeof(NotifyIconData)), Window = Handle, Id = IconId,
                Flags = 1 | 2 | 4, Callback = CallbackMessage, Icon = icon.Handle, Tip = "模型智商雷达"
            };
            registered = Shell_NotifyIcon(0, ref data);
            data.Version = 4;
            if (registered) Shell_NotifyIcon(4, ref data);
        }

        internal bool TryGetBounds(out Rectangle bounds)
        {
            var id = new NotifyIconIdentifier
            {
                Size = Marshal.SizeOf(typeof(NotifyIconIdentifier)), Window = Handle, Id = IconId
            };
            NativeRect rect;
            if (registered && Shell_NotifyIconGetRect(ref id, out rect) == 0)
            {
                bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                return bounds.Width > 0 && bounds.Height > 0;
            }
            bounds = Rectangle.Empty;
            return false;
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == taskbarCreated)
            {
                RegisterIcon();
            }
            else if (message.Msg == ShowMessage) Raise(TrayAction.Show);
            else if (message.Msg == QuitMessage) Raise(TrayAction.Quit);
            else if (message.Msg == CallbackMessage)
            {
                switch ((int)(message.LParam.ToInt64() & 0xffff))
                {
                    case 0x0200: // WM_MOUSEMOVE
                    case 0x0406: // NIN_POPUPOPEN
                        Raise(TrayAction.Hover);
                        break;
                    case 0x0400: // NIN_SELECT
                    case 0x0202: // WM_LBUTTONUP
                        if (clock.ElapsedMilliseconds - lastClick >= 140)
                        {
                            lastClick = clock.ElapsedMilliseconds;
                            Raise(TrayAction.Click);
                        }
                        break;
                    case 0x0401: // NIN_KEYSELECT
                        Raise(TrayAction.Click);
                        break;
                    case 0x007b: // WM_CONTEXTMENU
                    case 0x0205: // WM_RBUTTONUP
                        if (clock.ElapsedMilliseconds - lastMenu >= 140)
                        {
                            lastMenu = clock.ElapsedMilliseconds;
                            Raise(TrayAction.Menu);
                        }
                        break;
                }
                return;
            }
            base.WndProc(ref message);
        }

        private void Raise(TrayAction action)
        {
            var handler = Action;
            if (handler != null) handler(action);
        }

        internal void SetForeground()
        {
            SetForegroundWindow(Handle);
        }

        public void Dispose()
        {
            if (registered)
            {
                var data = new NotifyIconData { Size = Marshal.SizeOf(typeof(NotifyIconData)), Window = Handle, Id = IconId };
                Shell_NotifyIcon(2, ref data);
            }
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NotifyIconData
        {
            internal int Size;
            internal IntPtr Window;
            internal int Id;
            internal int Flags;
            internal int Callback;
            internal IntPtr Icon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tip;
            internal int State;
            internal int StateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
            internal int Version;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
            internal int InfoFlags;
            internal Guid Guid;
            internal IntPtr BalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NotifyIconIdentifier
        {
            internal int Size;
            internal IntPtr Window;
            internal int Id;
            internal Guid Guid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { internal int Left, Top, Right, Bottom; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

        [DllImport("shell32.dll")]
        private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier id, out NativeRect rect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string name);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    }
}
