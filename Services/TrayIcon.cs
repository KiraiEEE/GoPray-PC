using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace GoPray.Services
{
    /// <summary>
    /// Notification-area icon on Shell_NotifyIcon directly. WinForms' NotifyIcon did the same job
    /// but dragged the whole WinForms assembly into memory for one icon.
    /// </summary>
    public sealed class TrayIcon : IDisposable
    {
        private const int WmApp = 0x8000;
        private const int CallbackMessage = WmApp + 1;
        private const int WmLButtonUp = 0x0202;
        private const int WmRButtonUp = 0x0205;

        private const int NimAdd = 0, NimModify = 1, NimDelete = 2;
        private const int NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10;
        private const int NiifInfo = 0x1;

        private static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

        private readonly HwndSource _window;
        private readonly IntPtr _icon;
        private string _tip;
        private bool _added;

        public event Action? LeftClick;
        public event Action? RightClick;

        public TrayIcon(string tip)
        {
            _tip = tip;
            // A hidden top-level window rather than a message-only one: only top-level windows
            // hear the TaskbarCreated broadcast.
            _window = new HwndSource(new HwndSourceParameters("GoPray.Tray")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            });
            _window.AddHook(WndProc);

            _icon = LoadAppIcon();
            Add();
        }

        public string Tip
        {
            get => _tip;
            set
            {
                if (value.Length > 127) value = value[..127];
                if (value == _tip) return;
                _tip = value;
                var data = NewData(NifTip);
                Notify(NimModify, ref data);
            }
        }

        public void ShowBalloon(string title, string message)
        {
            var data = NewData(NifInfo);
            data.szInfoTitle = Truncate(title, 63);
            data.szInfo = Truncate(message, 255);
            data.dwInfoFlags = NiifInfo;
            Notify(NimModify, ref data);
        }

        private void Add()
        {
            var data = NewData(NifMessage | NifIcon | NifTip);
            _added = Notify(NimAdd, ref data);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == CallbackMessage)
            {
                switch ((int)lParam & 0xFFFF)
                {
                    case WmLButtonUp: LeftClick?.Invoke(); break;
                    case WmRButtonUp: RightClick?.Invoke(); break;
                }
                handled = true;
            }
            else if (msg == TaskbarCreated)
            {
                // Explorer restarted and forgot every icon.
                Add();
            }
            return IntPtr.Zero;
        }

        private NOTIFYICONDATA NewData(int flags) => new()
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _window.Handle,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = CallbackMessage,
            hIcon = _icon,
            szTip = _tip,
            szInfo = "",
            szInfoTitle = ""
        };

        private static bool Notify(int message, ref NOTIFYICONDATA data)
        {
            try { return Shell_NotifyIcon(message, ref data); }
            catch (Exception ex) { App.LogError(ex); return false; }
        }

        private static IntPtr LoadAppIcon()
        {
            try
            {
                var path = Environment.ProcessPath;
                if (path == null) return IntPtr.Zero;
                var small = new IntPtr[1];
                ExtractIconEx(path, 0, null, small, 1);
                return small[0];
            }
            catch { return IntPtr.Zero; }
        }

        private static string Truncate(string value, int max) => value.Length > max ? value[..max] : value;

        public void Dispose()
        {
            if (_added)
            {
                var data = NewData(0);
                Notify(NimDelete, ref data);
                _added = false;
            }
            if (_icon != IntPtr.Zero) DestroyIcon(_icon);
            _window.Dispose();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public int uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public int dwState;
            public int dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public int uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public int dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[] small, uint count);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string name);
    }
}
