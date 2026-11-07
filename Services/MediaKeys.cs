using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace GoPray.Services
{
    /// <summary>
    /// The keyboard's play/pause, next, previous and stop keys, claimed only while a recitation is
    /// playing or paused, and given back to other players the moment it stops.
    /// </summary>
    public sealed class MediaKeys : IDisposable
    {
        private const int WmHotkey = 0x0312;
        private static readonly (int Id, uint Vk)[] Keys =
        {
            (0x6A01, 0xB3), // play/pause
            (0x6A02, 0xB0), // next
            (0x6A03, 0xB1), // previous
            (0x6A04, 0xB2)  // stop
        };

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private HwndSource? _window;
        private bool _claimed;

        public void SetClaimed(bool claim)
        {
            if (claim == _claimed) return;
            _claimed = claim;

            if (claim)
            {
                _window ??= CreateWindow();
                foreach (var (id, vk) in Keys) RegisterHotKey(_window.Handle, id, 0, vk);
            }
            else if (_window != null)
            {
                foreach (var (id, _) in Keys) UnregisterHotKey(_window.Handle, id);
            }
        }

        private HwndSource CreateWindow()
        {
            var window = new HwndSource(new HwndSourceParameters("GoPray.MediaKeys")
            {
                Width = 0, Height = 0, WindowStyle = 0, ParentWindow = new IntPtr(-3)
            });
            window.AddHook(WndProc);
            return window;
        }

        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WmHotkey) return IntPtr.Zero;

            switch ((int)wParam)
            {
                case 0x6A01: QuranPlayer.Toggle(); break;
                case 0x6A02: QuranPlayer.Next(); break;
                case 0x6A03: QuranPlayer.Previous(); break;
                case 0x6A04: QuranPlayer.Stop(); break;
                default: return IntPtr.Zero;
            }
            handled = true;
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            SetClaimed(false);
            _window?.Dispose();
            _window = null;
        }
    }
}
