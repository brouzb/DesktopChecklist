using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopChecklist
{
    public partial class App : Application
    {
        private const long MaxLogBytes = 512 * 1024;
        private static readonly object _logLock = new();
        private static Mutex _mutex;
        private static int _unhandledCount;
        private static DateTime _lastErrorTime = DateTime.MinValue;
        private static DispatcherTimer _trimTimer;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        public static void Log(string msg)
        {
            try
            {
                lock (_logLock)
                {
                    string logDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "DesktopChecklist");
                    Directory.CreateDirectory(logDir);
                    string logPath = Path.Combine(logDir, "app.log");

                    if (File.Exists(logPath) && new FileInfo(logPath).Length >= MaxLogBytes)
                    {
                        try { DesktopChecklist.Core.Helpers.Compat.MoveOverwrite(logPath, logPath + ".1"); } catch { }
                    }

                    File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}\r\n");
                }
            }
            catch { }
        }

        public static void TrimMemoryNow()
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch { }
        }

        public static void ScheduleMemoryTrim(int delayMs = 4500)
        {
            var disp = Current?.Dispatcher;
            if (disp == null || disp.HasShutdownStarted) return;

            disp.BeginInvoke(new Action(() =>
            {
                if (_trimTimer == null)
                {
                    _trimTimer = new DispatcherTimer();
                    _trimTimer.Tick += (s, e) =>
                    {
                        _trimTimer.Stop();
                        TrimMemoryNow();
                    };
                }
                _trimTimer.Stop();
                _trimTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(500, delayMs));
                _trimTimer.Start();
            }), DispatcherPriority.Background);
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Keep SoftwareOnly: avoids +70-200 MB D3D9On12 RAM overhead on Intel integrated GPUs
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

            this.DispatcherUnhandledException += (s, args) =>
            {
                var now = DateTime.Now;
                if ((now - _lastErrorTime).TotalSeconds > 5) _unhandledCount = 0;
                _lastErrorTime = now;
                _unhandledCount++;
                if (_unhandledCount <= 3) Log("DispatcherUnhandledException: " + args.Exception);
                args.Handled = _unhandledCount <= 10;
            };

            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                Log("AppDomain UnhandledException: " + args.ExceptionObject);
            };

            _mutex = new Mutex(true, "DesktopChecklist_StableSingleInstance_Mutex", out bool createdNew);
            if (!createdNew)
            {
                Shutdown();
                return;
            }

            base.OnStartup(e);
            Log("Started | RenderMode=SoftwareOnly | RenderTier=" + (RenderCapability.Tier >> 16));
            ScheduleMemoryTrim(4500);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _trimTimer?.Stop(); } catch { }
            try { _mutex?.ReleaseMutex(); } catch { }
            try { _mutex?.Dispose(); } catch { }
            base.OnExit(e);
        }
    }
}