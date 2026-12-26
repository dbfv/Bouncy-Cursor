using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Application = System.Windows.Application;

namespace BounceCursor
{
    public class Program
    {
        // Import Windows API for DPI Scaling
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiFlag);

        // Constant for PerMonitorV2 mode
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        private static readonly string LogPath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log");

        [STAThread]
        public static void Main()
        {
            // Force high-DPI rendering before any UI or graphics are initialized
            try
            {
                SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            }
            catch
            {
                // Fallback silently if OS does not support this API
            }

            AppDomain.CurrentDomain.ProcessExit += (_, _) => CursorAnimator.RestoreAll();
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                CursorAnimator.RestoreAll();
                LogCrash(e.ExceptionObject as Exception, "AppDomain.UnhandledException");
            };

            try { RunApp(); }
            catch (Exception ex)
            {
                CursorAnimator.RestoreAll();
                LogCrash(ex, "Main try/catch");
                throw;
            }
        }

        private static void RunApp()
        {
            var app = new Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (_, e) =>
            {
                CursorAnimator.RestoreAll();
                LogCrash(e.Exception, "DispatcherUnhandledException");
                e.Handled = true;
            };

            // Nap truoc cursor goc ngay khi UI thread ranh, de lan click dau tien khong bi khung.
            // Neu theme chua san sang (vua khoi dong may), lan click sau se tu nap lai.
            app.Dispatcher.BeginInvoke(CursorAnimator.WarmUp, System.Windows.Threading.DispatcherPriority.Background);

            var bounce = new CursorBounceEffect();
            var hook = new MouseHook();
            hook.LeftButtonDown += (x, y) => app.Dispatcher.Invoke(() => bounce.OnPress());
            hook.LeftButtonUp += (x, y) => app.Dispatcher.Invoke(() => bounce.OnRelease());
            // Vi tri con tro chi duoc cap nhat sau khi hook tra ve, nen phai doi roi moi di chuyen overlay.
            hook.Moved += () => { if (CursorAnimator.OverlayVisible) app.Dispatcher.BeginInvoke(CursorAnimator.FollowPointer, System.Windows.Threading.DispatcherPriority.Send); };
            hook.Start();

            var trayIcon = new NotifyIcon
            {
                Icon = System.Drawing.SystemIcons.Application,
                Visible = true,
                Text = "BounceCursor"
            };
            var menu = new ContextMenuStrip();
            menu.Items.Add("Thoát", null, (_, _) =>
            {
                CursorAnimator.RestoreAll();
                hook.Dispose();
                trayIcon.Visible = false;
                app.Shutdown();
            });
            trayIcon.ContextMenuStrip = menu;

            app.Exit += (_, _) => { hook.Dispose(); CursorAnimator.RestoreAll(); };
            app.Run();
        }

        private static void LogCrash(Exception? ex, string source)
        {
            try { File.AppendAllText(LogPath, $"[{DateTime.Now}] {source}\n{ex}\n\n"); }
            catch { }
        }
    }
}