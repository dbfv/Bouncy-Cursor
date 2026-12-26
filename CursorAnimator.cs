using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BounceCursor
{
    public enum CursorKind { None, Arrow, Hand, IBeam }

    public static class CursorAnimator
    {
        private const uint OCR_NORMAL = 32512;
        private const uint OCR_HAND = 32649;
        private const uint OCR_IBEAM = 32513;

        private const uint IDC_ARROW = 32512;
        private const uint IDC_HAND = 32649;
        private const uint IDC_IBEAM = 32513;

        private const uint SPI_SETCURSORS = 0x0057;
        private const uint IMAGE_CURSOR = 2;
        private const uint LR_LOADFROMFILE = 0x0010;
        private const uint LR_COPYFROMRESOURCE = 0x4000;
        private const int SM_CXCURSOR = 13;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;
        private const uint GA_ROOT = 2;
        private const uint ZBID_DESKTOP = 1;
        private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
        private const int OverlayDelayMs = 25;
        private const int MaxImageSize = 1024;

        /// <summary>Identifies a loaded image; any change (theme, pointer size, monitor) forces a reload.</summary>
        private readonly record struct SourceKey(string Path, DateTime Modified, int Size, int DisplaySize)
        {
            public int RenderSize => Math.Max(Size, DisplaySize);
        }
        private sealed record CursorSource(SourceKey Key, Bitmap Image, double HotspotX, double HotspotY);
        private sealed record ThemeEntry(string Path, DateTime Modified);

        // Everything below is only touched from the UI thread.
        private static readonly Dictionary<CursorKind, CursorSource> _sources = new();
        private static readonly Dictionary<CursorKind, ThemeEntry> _theme = new();
        private static int _baseSize = CursorSizing.DefaultBaseSize;
        private static (CursorKind Kind, double Scale, SourceKey Key)? _applied;

        // On monitors where Windows would stretch the system cursor, it is made invisible and an
        // overlay window shows the animation instead.
        private static readonly CursorOverlay _overlay = new();
        private static (CursorKind Kind, double Scale, SourceKey Key)? _overlayImage;
        private static CursorKind _hiddenCursor = CursorKind.None;
        private static long _overlayShownAt;
        private static bool _exclusiveFullscreen;
        private static uint? _lastBand;

        private static readonly string LogPath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cursor-debug.log");

        public static CursorKind GetActiveCursorKind()
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (!GetCursorInfo(out ci) || ci.hCursor == IntPtr.Zero) return CursorKind.None;

            // Load cursor handles on every call (very cheap for standard system cursors).
            // Comparing with fixed startup handles is unreliable because Per-Monitor DPI
            // aware apps might get different underlying system handles dynamically.
            IntPtr arrow = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW);
            IntPtr hand = LoadCursor(IntPtr.Zero, (IntPtr)IDC_HAND);
            IntPtr ibeam = LoadCursor(IntPtr.Zero, (IntPtr)IDC_IBEAM);

            if (ci.hCursor == arrow) return CursorKind.Arrow;
            if (ci.hCursor == hand) return CursorKind.Hand;
            if (ci.hCursor == ibeam) return CursorKind.IBeam;
            return CursorKind.None;
        }

        /// <summary>
        /// Shows the cursor at the given animation scale, prepared for the monitor the pointer is on.
        /// Cheap when nothing changed, so it can be polled while the button is held.
        /// </summary>
        public static void ApplyScale(CursorKind kind, double scale)
        {
            if (kind == CursorKind.None) return;

            CursorSource? source = GetSource(kind);
            if (source == null) return;

            if (CanUseOverlay(source.Key) && ApplyOverlay(kind, source, scale)) return;

            ApplySystemCursor(kind, source, scale);
            _overlay.Hide();
        }

        public static bool OverlayVisible => _overlay.Visible;

        /// <summary>Keeps the overlay under the pointer between animation frames.</summary>
        public static void FollowPointer()
        {
            if (_overlay.Visible && GetCursorPos(out POINT pt)) _overlay.ShowAt(pt.x, pt.y);
        }

        private static void ApplySystemCursor(CursorKind kind, CursorSource source, double scale)
        {
            var state = (kind, scale, source.Key);
            if (_applied == state) return;

            if (ReplaceSystemCursor(kind, BuildCursor(source, scale)))
            {
                _applied = state;
                _hiddenCursor = CursorKind.None;
            }
            else Log($"ApplySystemCursor: failed (kind={kind}, scale={scale:0.00}).");
        }

        private static bool ReplaceSystemCursor(CursorKind kind, IntPtr cursor)
        {
            if (cursor == IntPtr.Zero) return false;
            // SetSystemCursor takes ownership of the handle on success.
            if (SetSystemCursor(cursor, GetCursorId(kind))) return true;
            DestroyIcon(cursor);
            return false;
        }

        private static bool CanUseOverlay(SourceKey key)
        {
            if (key.Size == key.DisplaySize || _exclusiveFullscreen) return false; // no stretching, or not visible

            // Start menu, notification center etc. live in a higher band than any normal topmost
            // window and would cover the overlay. If the band is unknown, assume a normal window.
            uint band = ZBID_DESKTOP;
            try
            {
                if (GetCursorPos(out POINT pt) && !GetWindowBand(GetAncestor(WindowFromPoint(pt), GA_ROOT), out band)) band = ZBID_DESKTOP;
            }
            catch (EntryPointNotFoundException) { }

            if (band != _lastBand) Log($"CanUseOverlay: window band {band} -> {(band <= ZBID_DESKTOP ? "overlay" : "system cursor")}.");
            _lastBand = band;
            return band <= ZBID_DESKTOP;
        }

        private static bool ApplyOverlay(CursorKind kind, CursorSource source, double scale)
        {
            // The app under the pointer switched to another cursor (or hid it): show just that one.
            if (GetActiveCursorKind() != kind)
            {
                _overlay.Hide();
                return true;
            }

            var state = (kind, scale, source.Key);
            if (_overlayImage != state)
            {
                if (!DrawOverlay(source, scale))
                {
                    Log($"ApplyOverlay: failed (kind={kind}, scale={scale:0.00}).");
                    return false;
                }
                _overlayImage = state;
            }

            if (!_overlay.Visible) _overlayShownAt = Environment.TickCount64;
            GetCursorPos(out POINT pt);
            _overlay.ShowAt(pt.x, pt.y);

            // The window appears a frame later than a cursor change, so hide the real cursor only
            // once the overlay is on screen. Otherwise the pointer would flicker.
            if (_hiddenCursor != kind && Environment.TickCount64 - _overlayShownAt >= OverlayDelayMs
                && ReplaceSystemCursor(kind, BuildInvisibleCursor()))
            {
                _hiddenCursor = kind;
                _applied = null;
            }
            return true;
        }

        private static bool DrawOverlay(CursorSource source, double scale)
        {
            int size = source.Key.DisplaySize, margin = size / 4; // room for the bounce past 100%
            int hotX = ScaleHotspot(source.HotspotX, source.Image.Width, size);
            int hotY = ScaleHotspot(source.HotspotY, source.Image.Height, size);

            using Bitmap frame = RenderFrame(source.Image, size + 2 * margin, size, hotX + margin, hotY + margin, hotX, hotY, scale);
            IntPtr hBitmap = CreateColorBitmap(frame, PixelFormat.Format32bppPArgb);
            if (hBitmap == IntPtr.Zero) return false;
            try { return _overlay.SetImage(hBitmap, frame.Width, hotX + margin, hotY + margin); }
            finally { DeleteObject(hBitmap); }
        }

        private static IntPtr BuildInvisibleCursor()
        {
            const int size = 32;
            using var empty = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            return CreateCursorHandle(empty, 0, 0, 0xFF);
        }

        public static void RestoreAll()
        {
            SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
            _applied = null;
            _hiddenCursor = CursorKind.None;
            _overlay.Hide();
        }

        /// <summary>
        /// Re-reads the user's cursor theme and pointer size. Called on every press, so changes made
        /// in Windows Settings (or a theme that was not ready at boot) are always picked up.
        /// </summary>
        public static void RefreshSettings()
        {
            _baseSize = CursorSizing.DefaultBaseSize;
            _theme.Clear();
            _exclusiveFullscreen = SHQueryUserNotificationState(out int state) == 0 && state == QUNS_RUNNING_D3D_FULL_SCREEN;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
                if (key == null) return;

                if (key.GetValue("CursorBaseSize") is int size && size > 0) _baseSize = size;

                foreach (CursorKind kind in new[] { CursorKind.Arrow, CursorKind.Hand, CursorKind.IBeam })
                {
                    string path = Environment.ExpandEnvironmentVariables(key.GetValue(kind.ToString()) as string ?? "").Trim('"');
                    // Windows rewrites the same file when the pointer color/size changes, hence the timestamp.
                    if (File.Exists(path)) _theme[kind] = new ThemeEntry(path, File.GetLastWriteTimeUtc(path));
                }
            }
            catch (Exception ex)
            {
                Log($"RefreshSettings: {ex.Message}");
            }
        }

        /// <summary>Loads all cursors up front so the first click does not hitch.</summary>
        public static void WarmUp()
        {
            RefreshSettings();
            GetSource(CursorKind.Arrow);
            GetSource(CursorKind.Hand);
            GetSource(CursorKind.IBeam);
        }

        private static uint GetCursorId(CursorKind kind) => kind switch
        {
            CursorKind.Hand => OCR_HAND,
            CursorKind.IBeam => OCR_IBEAM,
            _ => OCR_NORMAL
        };

        private static CursorSource? GetSource(CursorKind kind)
        {
            // Windows treats a cursor passed to SetSystemCursor as made for the system DPI and stretches
            // it itself on other monitors. So the bitmap must have the system-DPI size, while its
            // content is prepared for the size it will be displayed at.
            int systemDpi = (int)GetDpiForSystem(), monitorDpi = GetPointerMonitorDpi(systemDpi);
            int size = GetCursorSize(systemDpi), displaySize = GetCursorSize(monitorDpi);
            _theme.TryGetValue(kind, out ThemeEntry? theme);
            var key = new SourceKey(theme?.Path ?? "", theme?.Modified ?? default, size, displaySize);

            _sources.TryGetValue(kind, out CursorSource? cached);
            if (cached?.Key == key) return cached;

            CursorSource? loaded = null;
            if (theme != null) loaded = ReadSource(LoadThemeCursor(theme.Path, key.RenderSize), key);
            loaded ??= ReadSource(CopyLiveCursor(kind, key.RenderSize), key);

            // On failure keep using the previous image; the next call retries.
            if (loaded == null)
            {
                Log($"GetSource: could not load {kind} at {key.RenderSize}px (system dpi={systemDpi}, monitor dpi={monitorDpi}, base={_baseSize}, file='{key.Path}').");
                return cached;
            }

            Log($"GetSource: {kind} {loaded.Image.Width}px image for {size}px cursor shown at {displaySize}px (system dpi={systemDpi}, monitor dpi={monitorDpi}, base={_baseSize}, file='{key.Path}').");
            cached?.Image.Dispose();
            _sources[kind] = loaded;
            return loaded;
        }

        private static int GetCursorSize(int dpi) =>
            CursorSizing.GetTargetSize(_baseSize, dpi, GetSystemMetricsForDpi(SM_CXCURSOR, (uint)dpi));

        private static int GetPointerMonitorDpi(int fallback) =>
            GetCursorPos(out POINT pt)
            && GetDpiForMonitor(MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST), MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0
            && dpi > 0 ? (int)dpi : fallback;

        /// <summary>Loads the best frame of a theme file at its native size, so it is resampled only once.</summary>
        private static IntPtr LoadThemeCursor(string path, int target)
        {
            int size = 0;
            try { size = CursorSizing.PickFrameSize(CursorSizing.ReadCurFrameSizes(File.ReadAllBytes(path)), target); }
            catch (Exception ex) { Log($"LoadThemeCursor: {path}: {ex.Message}"); }

            if (size == 0) size = target; // .ani: let Windows choose the frame
            return LoadImage(IntPtr.Zero, path, IMAGE_CURSOR, size, size, LR_LOADFROMFILE);
        }

        /// <summary>Used when the theme has no file for this cursor (the built-in Windows cursors).</summary>
        private static IntPtr CopyLiveCursor(CursorKind kind, int target)
        {
            // Never use one of our own shrunken frames as the source.
            if (_applied != null || _hiddenCursor != CursorKind.None) RestoreAll();

            IntPtr live = LoadCursor(IntPtr.Zero, (IntPtr)GetCursorId(kind));
            if (live == IntPtr.Zero) return IntPtr.Zero;

            IntPtr copy = CopyImage(live, IMAGE_CURSOR, target, target, LR_COPYFROMRESOURCE);
            return copy != IntPtr.Zero ? copy : CopyIcon(live);
        }

        /// <summary>Extracts the image and hotspot, and destroys the handle.</summary>
        private static CursorSource? ReadSource(IntPtr hCursor, SourceKey key)
        {
            if (hCursor == IntPtr.Zero) return null;
            try
            {
                if (!GetIconInfo(hCursor, out ICONINFO info)) return null;
                try
                {
                    Bitmap? image = ExtractBitmap(info);
                    return image == null ? null : new CursorSource(key, image, info.xHotspot, info.yHotspot);
                }
                finally
                {
                    if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                    if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
                }
            }
            finally
            {
                DestroyIcon(hCursor);
            }
        }

        private static IntPtr BuildCursor(CursorSource source, double scale)
        {
            int size = source.Key.Size, renderSize = source.Key.RenderSize;
            int hotX = ScaleHotspot(source.HotspotX, source.Image.Width, size);
            int hotY = ScaleHotspot(source.HotspotY, source.Image.Height, size);

            // Where the hotspot ends up once Windows has stretched the bitmap to the display size.
            int renderHotX = ScaleHotspot(hotX, size, renderSize), renderHotY = ScaleHotspot(hotY, size, renderSize);
            double contentHotX = source.HotspotX * renderSize / source.Image.Width;
            double contentHotY = source.HotspotY * renderSize / source.Image.Height;
            // Shift by whole pixels only, so the image is not blurred.
            contentHotX = renderHotX - Math.Round(renderHotX - contentHotX);
            contentHotY = renderHotY - Math.Round(renderHotY - contentHotY);

            using Bitmap rendered = RenderFrame(source.Image, renderSize, renderSize, renderHotX, renderHotY, contentHotX, contentHotY, scale);
            using Bitmap? shrunk = renderSize > size ? ShrinkForStretch(rendered, size) : null;
            return CreateCursorHandle(shrunk ?? rendered, hotX, hotY, 0);
        }

        private static IntPtr CreateCursorHandle(Bitmap image, int hotX, int hotY, byte maskFill)
        {
            IntPtr hColor = CreateColorBitmap(image, PixelFormat.Format32bppArgb); // cursors use straight alpha
            IntPtr hMask = CreateMask(image.Width, image.Height, maskFill);
            try
            {
                if (hColor == IntPtr.Zero || hMask == IntPtr.Zero) return IntPtr.Zero;

                var info = new ICONINFO { fIcon = false, xHotspot = hotX, yHotspot = hotY, hbmColor = hColor, hbmMask = hMask };
                return CreateIconIndirect(ref info);
            }
            finally
            {
                if (hColor != IntPtr.Zero) DeleteObject(hColor);
                if (hMask != IntPtr.Zero) DeleteObject(hMask);
            }
        }

        private static int ScaleHotspot(double hotspot, int from, int to) =>
            Math.Min(to - 1, (int)Math.Round(hotspot * to / from));

        private static Bitmap ShrinkForStretch(Bitmap image, int size)
        {
            byte[] pixels = new byte[image.Width * image.Height * 4];
            var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            image.UnlockBits(data);

            pixels = CursorResampler.ShrinkForStretch(pixels, image.Width, size);

            var result = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
            data = result.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            result.UnlockBits(data);
            return result;
        }

        /// <summary>
        /// Draws the image at size * scale into a square canvas, with the image's own hotspot
        /// (contentHot, at 100%) placed on the canvas hotspot.
        /// </summary>
        private static Bitmap RenderFrame(Bitmap image, int canvasSize, int size, int hotX, int hotY, double contentHotX, double contentHotY, double scale)
        {
            // The straight-alpha source is blended into a premultiplied canvas, so transparent
            // pixels do not bleed their color into the edges.
            var canvas = new Bitmap(canvasSize, canvasSize, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(canvas);
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            using var attributes = new ImageAttributes();
            attributes.SetWrapMode(WrapMode.TileFlipXY);

            // Fractional coordinates keep the motion smooth on small cursors.
            float x = (float)(hotX - contentHotX * scale), y = (float)(hotY - contentHotY * scale), length = (float)(size * scale);
            PointF[] dest = { new(x, y), new(x + length, y), new(x, y + length) };
            g.DrawImage(image, dest, new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel, attributes);
            return canvas;
        }

        private static Bitmap? ExtractBitmap(ICONINFO info)
        {
            bool isColor = info.hbmColor != IntPtr.Zero;
            var bmpInfo = new BITMAP();
            if (GetObject(isColor ? info.hbmColor : info.hbmMask, Marshal.SizeOf<BITMAP>(), ref bmpInfo) == 0) return null;

            int width = bmpInfo.bmWidth;
            int height = isColor ? bmpInfo.bmHeight : bmpInfo.bmHeight / 2;
            if (width <= 0 || height <= 0 || width > MaxImageSize || height > MaxImageSize) return null;

            // Color cursor: mask is AND only. Monochrome: AND mask on top, XOR mask below.
            byte[]? mask = ReadPixels(info.hbmMask, width, isColor ? height : height * 2);
            byte[]? pixels = isColor ? ReadPixels(info.hbmColor, width, height) : new byte[width * height * 4];
            if (mask == null || pixels == null) return null;

            if (!isColor) FillFromMonochrome(pixels, mask);
            else if (!HasAlpha(pixels)) FillAlphaFromMask(pixels, mask); // old cursors without an alpha channel

            if (!HasAlpha(pixels)) return null; // fully transparent: theme or driver not ready

            // GetIconInfo returns straight (not premultiplied) alpha.
            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            bmp.UnlockBits(data);
            return bmp;
        }

        private static bool HasAlpha(byte[] pixels)
        {
            for (int i = 3; i < pixels.Length; i += 4)
                if (pixels[i] != 0) return true;
            return false;
        }

        private static void FillAlphaFromMask(byte[] pixels, byte[] mask)
        {
            for (int i = 0; i < pixels.Length; i += 4)
                pixels[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
        }

        private static void FillFromMonochrome(byte[] pixels, byte[] mask)
        {
            for (int i = 0; i < pixels.Length; i += 4)
            {
                bool and = mask[i] != 0, xor = mask[pixels.Length + i] != 0;
                // Inverted pixels (and + xor) cannot be expressed with alpha -> gray.
                byte color = !xor ? (byte)0 : and ? (byte)128 : (byte)255;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = color;
                pixels[i + 3] = and && !xor ? (byte)0 : (byte)255;
            }
        }

        private static BITMAPINFO CreateBitmapInfo(int width, int height)
        {
            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height; // top-down
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            return bmi;
        }

        /// <summary>Reads a bitmap of any depth as 32bpp top-down BGRA.</summary>
        private static byte[]? ReadPixels(IntPtr hbm, int width, int height)
        {
            BITMAPINFO bmi = CreateBitmapInfo(width, height);
            byte[] buffer = new byte[width * height * 4];
            IntPtr hdc = GetDC(IntPtr.Zero);
            GCHandle handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                return GetDIBits(hdc, hbm, 0, (uint)height, handle.AddrOfPinnedObject(), ref bmi, 0) == 0 ? null : buffer;
            }
            finally
            {
                handle.Free();
                ReleaseDC(IntPtr.Zero, hdc);
            }
        }

        private static IntPtr CreateColorBitmap(Bitmap bmp, PixelFormat format)
        {
            int w = bmp.Width, h = bmp.Height;
            BITMAPINFO bmi = CreateBitmapInfo(w, h);
            IntPtr hBitmap = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero) return IntPtr.Zero;

            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, format);
            try
            {
                byte[] buffer = new byte[w * h * 4];
                Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
                Marshal.Copy(buffer, 0, bits, buffer.Length);
            }
            finally { bmp.UnlockBits(data); }

            return hBitmap;
        }

        private static IntPtr CreateMask(int width, int height, byte fill)
        {
            int stride = ((width + 15) / 16) * 2;
            byte[] bits = new byte[stride * height];
            Array.Fill(bits, fill);
            GCHandle handle = GCHandle.Alloc(bits, GCHandleType.Pinned);
            try
            {
                return CreateBitmap(width, height, 1, 1, handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }

        private static void Log(string message)
        {
            try
            {
                File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
            }
            catch
            {
                // Silent catch for logger
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT ptScreenPos; }
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter;
            public int biClrUsed, biClrImportant;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public int bmiColors; }

        [DllImport("user32.dll")] private static extern bool GetCursorInfo(out CURSORINFO pci);
        [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);
        [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
        [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool SetSystemCursor(IntPtr hcur, uint id);
        [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
        [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
        [DllImport("user32.dll")] private static extern bool GetWindowBand(IntPtr hWnd, out uint pdwBand); // undocumented
        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int pquns);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);
        [DllImport("user32.dll")] private static extern IntPtr CopyImage(IntPtr h, uint type, int cx, int cy, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAP
        {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public short bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
        }

        [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr hObject, int nCount, ref BITMAP lpObject);
        [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, IntPtr lpvBits, ref BITMAPINFO lpbmi, uint usage);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpvBits);
    }
}