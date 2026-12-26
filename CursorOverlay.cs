using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BounceCursor
{
    /// <summary>
    /// A click-through, per-pixel transparent window that shows a cursor image next to the pointer.
    /// Unlike a system cursor, Windows never stretches it, so it stays sharp on every monitor.
    /// </summary>
    internal sealed class CursorOverlay
    {
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80;
        private const int WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
        private const uint SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
        private const uint ULW_ALPHA = 2;
        private static readonly IntPtr HWND_TOPMOST = new(-1);

        private readonly NativeWindow _window = new();
        private int _hotX, _hotY;

        public bool Visible { get; private set; }

        /// <summary>Sets the image from a 32bpp premultiplied bitmap handle (still owned by the caller).</summary>
        public bool SetImage(IntPtr hBitmap, int size, int hotX, int hotY)
        {
            if (_window.Handle == IntPtr.Zero)
            {
                _window.CreateHandle(new CreateParams
                {
                    Style = WS_POPUP,
                    ExStyle = WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE
                });
            }

            IntPtr hdc = CreateCompatibleDC(IntPtr.Zero);
            IntPtr previous = SelectObject(hdc, hBitmap);
            try
            {
                // Move by the hotspot difference in the same call, so the image never jumps.
                GetWindowRect(_window.Handle, out RECT rect);
                var position = new Point(rect.Left + _hotX - hotX, rect.Top + _hotY - hotY);
                var windowSize = new Size(size, size);
                var source = Point.Empty;
                var blend = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
                if (!UpdateLayeredWindow(_window.Handle, IntPtr.Zero, ref position, ref windowSize, hdc, ref source, 0, ref blend, ULW_ALPHA))
                    return false;

                (_hotX, _hotY) = (hotX, hotY);
                return true;
            }
            finally
            {
                SelectObject(hdc, previous);
                DeleteDC(hdc);
            }
        }

        /// <summary>Shows the image at the pointer, above menus that were opened in the meantime.</summary>
        public void ShowAt(int x, int y)
        {
            SetWindowPos(_window.Handle, HWND_TOPMOST, x - _hotX, y - _hotY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            Visible = true;
        }

        public void Hide()
        {
            if (!Visible) return;
            ShowWindowAsync(_window.Handle, 0); // async: may be called from another thread on exit
            Visible = false;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hWnd, IntPtr hdcDst, ref Point pptDst, ref Size psize, IntPtr hdcSrc, ref Point pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    }
}
