#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopChecklist.Native
{
    /// <summary>
    /// Widgets are ordinary TOP-LEVEL, UNOWNED windows (never children of Explorer).
    /// Normal state:  kept at the bottom of the Z-order, below every app.
    /// Show Desktop:  temporarily lifted into the topmost band, strictly under the taskbar.
    /// The moment any normal app becomes foreground, widgets drop back to HWND_BOTTOM.
    /// </summary>
    public class DesktopWindowManager : IDisposable
    {
        // List order is deck order: the last card is the top card.
        private static readonly List<DesktopWindowManager> _instances = new List<DesktopWindowManager>();

        // Invisible sentinel window parked at HWND_BOTTOM.
        // If Windows raises the desktop host (WorkerW/Progman) above it, Show Desktop is active.
        private static HwndSource _sentinel;
        private static readonly int CurrentProcessId = System.Diagnostics.Process.GetCurrentProcess().Id;
        private static readonly string SentinelTitle = "DesktopChecklist.Sentinel." + CurrentProcessId;

        private static Win32.WinEventDelegate _winEventProc;
        private static readonly List<IntPtr> _hooks = new List<IntPtr>();
        private static DispatcherTimer _burstTimer;   // short burst after shell events, then stops
        private static DispatcherTimer _watchTimer;   // runs ONLY while widgets are lifted during Show Desktop
        private static readonly int[] BurstDelaysMs = { 30, 100, 240, 480 };
        private static int _burstStep;
        private static bool _lifted;
        private static bool _restackQueued;
        private static uint _taskbarCreatedMsg;

        private readonly Window _window;
        private readonly bool _isControlBar;
        private IntPtr _hwnd;
        private HwndSource _source;
        private bool _isPinnedOnTop;
        private bool _allowZOrderChange;
        private bool _isDisposed;

        public event Action DisplayChanged;

        public IntPtr Hwnd => _hwnd;
        public bool IsControlBar => _isControlBar;
        public bool IsIntentionallyHidden { get; set; }
        public bool IsDragging { get; private set; }

        public bool IsPinnedOnTop
        {
            get => _isPinnedOnTop;
            set
            {
                if (_isPinnedOnTop == value) return;
                _isPinnedOnTop = value;
                if (_source != null) ApplyMode();
            }
        }

        public DesktopWindowManager(Window window, bool isControlBar = false)
        {
            _window = window ?? throw new ArgumentNullException(nameof(window));
            _isControlBar = isControlBar;
        }

        // ───────────────────────── Lifetime ─────────────────────────

        public void Initialize(bool rePinAll = false)
        {
            if (_isDisposed) return;

            // EnsureHandle can trigger SourceInitialized and re-enter this method.
            IntPtr hwnd = new WindowInteropHelper(_window).EnsureHandle();
            if (hwnd == IntPtr.Zero) return;

            if (_source == null)
            {
                _hwnd = hwnd;
                _source = HwndSource.FromHwnd(hwnd);
                _source?.AddHook(WndProc);
                if (!_instances.Contains(this))
                    _instances.Add(this);

                EnsureShellListener();
                ConfigureStyles();
                _window.IsVisibleChanged += OnVisibleChanged;
                _window.Closed += OnClosed;
                ApplyMode();
            }

            if (_window.IsLoaded) ClampToPrimaryScreen();
            if (rePinAll) Restack();
        }

        private void ConfigureStyles()
        {
            if (_hwnd == IntPtr.Zero) return;

            // Remove any hidden owner WPF assigns to ShowInTaskbar=False windows.
            Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_HWNDPARENT, IntPtr.Zero);

            long style = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_STYLE).ToInt64();
            style &= ~(Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX);
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_STYLE, new IntPtr(style));

            long ex = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE).ToInt64();
            ex = (ex & ~Win32.WS_EX_APPWINDOW) | Win32.WS_EX_TOOLWINDOW;
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));

            try
            {
                int exclude = 1;
                Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_EXCLUDED_FROM_PEEK, ref exclude, sizeof(int));
            }
            catch { }
        }

        private void ApplyMode()
        {
            if (_isDisposed || _hwnd == IntPtr.Zero) return;

            _allowZOrderChange = true;
            try
            {
                if (_isPinnedOnTop && !_isControlBar)
                {
                    if (!_window.Topmost) _window.Topmost = true;
                    Move(_hwnd, Win32.HWND_TOPMOST);
                }
                else
                {
                    if (_window.Topmost) _window.Topmost = false;
                    Move(_hwnd, Win32.HWND_NOTOPMOST);
                    if (!_lifted)
                        Move(_hwnd, Win32.HWND_BOTTOM);
                    QueueRestack(); // coalesces batch startup into one pass
                }
            }
            finally
            {
                _allowZOrderChange = false;
            }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            _window.IsVisibleChanged -= OnVisibleChanged;
            _window.Closed -= OnClosed;
            if (_source != null)
            {
                _source.RemoveHook(WndProc);
                _source = null;
            }
            _instances.Remove(this);

            if (_instances.Count == 0) ShutdownShellListener();
        }

        private void OnClosed(object sender, EventArgs e) => Dispose();

        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_window.IsVisible && !IsIntentionallyHidden)
                QueueRestack();
        }

        // ───────────────────────── Z-order ─────────────────────────

        private bool IsActiveVisible =>
            !_isDisposed && _hwnd != IntPtr.Zero && !IsIntentionallyHidden && _window.IsVisible;

        private static void Move(IntPtr hwnd, IntPtr insertAfter)
        {
            if (hwnd == IntPtr.Zero) return;
            // SWP_NOSENDCHANGING bypasses our WM_WINDOWPOSCHANGING guard for intentional moves.
            Win32.SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE |
                Win32.SWP_NOOWNERZORDER | Win32.SWP_NOSENDCHANGING);
        }

        private static void QueueRestack()
        {
            if (_restackQueued) return;
            _restackQueued = true;
            var disp = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
            disp.BeginInvoke(new Action(Restack), DispatcherPriority.Background);
        }

        private static void Restack()
        {
            _restackQueued = false;
            if (_instances.Any(m => m.IsDragging)) return;

            var active = _instances.Where(m => m.IsActiveVisible).ToList();

            foreach (var p in active.Where(m => m._isPinnedOnTop && !m._isControlBar))
            {
                Move(p._hwnd, Win32.HWND_TOPMOST);
            }

            // Top to bottom: control bar first, then unpinned cards from newest to oldest.
            var band = active.Where(m => m._isControlBar)
                .Concat(active.Where(m => !m._isControlBar && !m._isPinnedOnTop).Reverse())
                .ToList();

            if (!_lifted)
            {
                // Drop every unpinned widget out of topmost and park at HWND_BOTTOM in deck order.
                foreach (var m in band)
                {
                    if (IsTopmost(m._hwnd))
                        Move(m._hwnd, Win32.HWND_NOTOPMOST);
                    Move(m._hwnd, Win32.HWND_BOTTOM);
                }

                // Keep sentinel strictly at the very bottom below all widgets and apps.
                if (_sentinel != null && _sentinel.Handle != IntPtr.Zero)
                    Move(_sentinel.Handle, Win32.HWND_BOTTOM);
                return;
            }

            if (band.Count == 0) return;

            IntPtr host = GetDesktopHost();
            var unpinnedSet = new HashSet<IntPtr>(band.Select(m => m._hwnd));
            IntPtr previous = IntPtr.Zero;

            foreach (var m in band)
            {
                Move(m._hwnd, Win32.HWND_TOPMOST);
                if (previous == IntPtr.Zero)
                    TuckUnderLowestTopmost(m._hwnd, host, unpinnedSet);
                else
                    Move(m._hwnd, previous);
                previous = m._hwnd;
            }
        }

        // Places hwnd above the raised desktop host, but strictly below the taskbar and pinned cards.
        private static void TuckUnderLowestTopmost(IntPtr hwnd, IntPtr host, HashSet<IntPtr> unpinnedSet)
        {
            if (host != IntPtr.Zero)
            {
                for (IntPtr w = Win32.GetWindow(host, Win32.GW_HWNDPREV); w != IntPtr.Zero;
                     w = Win32.GetWindow(w, Win32.GW_HWNDPREV))
                {
                    if (w == hwnd || unpinnedSet.Contains(w) || !Win32.IsWindowVisible(w) || !IsTopmost(w))
                        continue;

                    if (Win32.SetWindowPos(hwnd, w, 0, 0, 0, 0,
                            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE |
                            Win32.SWP_NOOWNERZORDER | Win32.SWP_NOSENDCHANGING))
                        return;
                }
            }

            IntPtr taskbar = Win32.FindWindow("Shell_TrayWnd", null);
            if (taskbar != IntPtr.Zero && taskbar != hwnd && IsTopmost(taskbar))
            {
                Win32.SetWindowPos(hwnd, taskbar, 0, 0, 0, 0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE |
                    Win32.SWP_NOOWNERZORDER | Win32.SWP_NOSENDCHANGING);
            }
        }

        /// <summary>Kept for existing callers.</summary>
        public static void RePinAllDesktopWindows(bool forceOrder = true) => Restack();

        /// <summary>O(1) Win32 call: places the clicked card directly under the control bar.</summary>
        public static void PromoteInstanceToTopOfDeck(DesktopWindowManager promoted)
        {
            if (promoted == null || !promoted.IsActiveVisible || promoted._isControlBar || promoted._isPinnedOnTop)
                return;

            DesktopWindowManager lastCard = null;
            for (int i = _instances.Count - 1; i >= 0; i--)
            {
                var inst = _instances[i];
                if (inst.IsActiveVisible && !inst._isControlBar && !inst._isPinnedOnTop)
                {
                    lastCard = inst;
                    break;
                }
            }
            if (lastCard == promoted) return;

            if (!_instances.Remove(promoted)) return;
            _instances.Add(promoted);

            var bar = _instances.FirstOrDefault(m => m._isControlBar && m.IsActiveVisible);
            if (bar != null)
                Move(promoted._hwnd, bar._hwnd);
            else
                QueueRestack();
        }

        public static void RaiseControlBarOnly() => QueueRestack();

        // ───────────────────── Show Desktop detection ─────────────────────

        public static IntPtr GetDesktopHost()
        {
            // Progman on Windows 11 24H2+ (and some Windows 10 setups), otherwise a WorkerW.
            IntPtr progman = Win32.FindWindow("Progman", null);
            if (progman != IntPtr.Zero &&
                Win32.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                return progman;

            IntPtr worker = IntPtr.Zero;
            while ((worker = Win32.FindWindowEx(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero)
            {
                if (Win32.FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                    return worker;
            }
            return IntPtr.Zero;
        }

        private static bool IsTopmost(IntPtr hwnd) =>
            hwnd != IntPtr.Zero &&
            (Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64() & Win32.WS_EX_TOPMOST) != 0;

        private static bool IsNormalAppWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Win32.IsWindowVisible(hwnd) || Win32.IsIconic(hwnd)) return false;

            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)CurrentProcessId) return false;

            long ex = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & (Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW)) != 0) return false;

            var name = new StringBuilder(128);
            Win32.GetClassName(hwnd, name, name.Capacity);
            switch (name.ToString())
            {
                case "Progman":
                case "WorkerW":
                case "Shell_TrayWnd":
                case "Shell_SecondaryTrayWnd":
                case "Windows.UI.Core.CoreWindow":
                case "XamlExplorerHostIslandWindow":
                case "MultitaskingViewFrame":
                case "ForegroundStaging":
                case "TaskListThumbnailWnd":
                    return false;
                default:
                    return true;
            }
        }

        private static bool IsBehind(IntPtr hwnd, IntPtr host)
        {
            for (IntPtr w = Win32.GetWindow(host, Win32.GW_HWNDNEXT); w != IntPtr.Zero;
                 w = Win32.GetWindow(w, Win32.GW_HWNDNEXT))
            {
                if (w == hwnd) return true;
            }
            return false;
        }

        private static bool IsDesktopShown(IntPtr host)
        {
            if (host == IntPtr.Zero || _sentinel == null) return false;

            // Hard rule: NEVER stay lifted while any normal application window has the foreground.
            if (IsNormalAppWindow(Win32.GetForegroundWindow())) return false;

            // Searches the windows BELOW host in Z-order for our sentinel.
            return Win32.FindWindowEx(IntPtr.Zero, host, null, SentinelTitle) != IntPtr.Zero;
        }

        private static void CheckDesktopState()
        {
            if (_instances.Any(m => m.IsDragging)) return;

            IntPtr host = GetDesktopHost();
            bool shown = IsDesktopShown(host);

            if (shown != _lifted)
            {
                _lifted = shown;
                Restack();
            }
            else if (_lifted)
            {
                // Self-heal if Explorer re-raised WorkerW above our lifted cards.
                var lowest = _instances.FirstOrDefault(m => m.IsActiveVisible && !m._isControlBar && !m._isPinnedOnTop)
                             ?? _instances.FirstOrDefault(m => m.IsActiveVisible && m._isControlBar);
                if (lowest != null && host != IntPtr.Zero && IsBehind(lowest._hwnd, host))
                    Restack();
            }

            if (_watchTimer != null)
                _watchTimer.IsEnabled = _lifted;
        }

        private static void StartBurst()
        {
            if (_burstTimer == null) return;
            _burstStep = 0;
            _burstTimer.Stop();
            _burstTimer.Interval = TimeSpan.FromMilliseconds(BurstDelaysMs[0]);
            _burstTimer.Start();
        }

        private static void OnBurstTick(object sender, EventArgs e)
        {
            _burstTimer.Stop();
            CheckDesktopState();
            if (_burstTimer != null && ++_burstStep < BurstDelaysMs.Length)
            {
                _burstTimer.Interval = TimeSpan.FromMilliseconds(BurstDelaysMs[_burstStep]);
                _burstTimer.Start();
            }
        }

        private static void OnWatchTick(object sender, EventArgs e) => CheckDesktopState();

        private static void EnsureShellListener()
        {
            if (_sentinel != null) return;

            _taskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");

            var p = new HwndSourceParameters(SentinelTitle)
            {
                Width = 0,
                Height = 0,
                WindowStyle = unchecked((int)Win32.WS_POPUP), // invisible
                ExtendedWindowStyle = (int)(Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE)
            };
            _sentinel = new HwndSource(p);
            Move(_sentinel.Handle, Win32.HWND_BOTTOM);
            _sentinel.AddHook(SentinelProc);

            _burstTimer = new DispatcherTimer();
            _burstTimer.Tick += OnBurstTick;
            _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _watchTimer.Tick += OnWatchTick;

            _winEventProc = OnWinEvent; // static field keeps delegate rooted
            Hook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND);
            Hook(Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZEEND);
            Hook(Win32.EVENT_SYSTEM_DESKTOPSWITCH, Win32.EVENT_SYSTEM_DESKTOPSWITCH);
            Hook(Win32.EVENT_OBJECT_REORDER, Win32.EVENT_OBJECT_REORDER);
        }

        private static void Hook(uint min, uint max)
        {
            IntPtr h = Win32.SetWinEventHook(min, max, IntPtr.Zero, _winEventProc, 0, 0,
                Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
            if (h != IntPtr.Zero) _hooks.Add(h);
        }

        private static void ShutdownShellListener()
        {
            foreach (var h in _hooks) Win32.UnhookWinEvent(h);
            _hooks.Clear();
            _winEventProc = null;

            _burstTimer?.Stop();
            _watchTimer?.Stop();
            _burstTimer = null;
            _watchTimer = null;

            _sentinel?.Dispose();
            _sentinel = null;
            _lifted = false;
        }

        private static void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint thread, uint time)
        {
            try
            {
                if (eventType == Win32.EVENT_OBJECT_REORDER)
                {
                    if (hwnd == Win32.GetDesktopWindow() && IsDesktopShown(GetDesktopHost()) != _lifted)
                        StartBurst();
                    return;
                }

                if (eventType == Win32.EVENT_SYSTEM_FOREGROUND)
                    CheckDesktopState(); // drop behind apps immediately

                StartBurst(); // Explorer may still be rearranging windows
            }
            catch { }
        }

        private static IntPtr SentinelProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Win32.WM_WINDOWPOSCHANGING)
            {
                BlockZOrder(lParam);
            }
            else if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg)
            {
                // Explorer restarted
                QueueRestack();
                StartBurst();
            }
            return IntPtr.Zero;
        }

        private static void BlockZOrder(IntPtr lParam)
        {
            var pos = Marshal.PtrToStructure<Win32.WINDOWPOS>(lParam);
            pos.flags |= Win32.SWP_NOZORDER;
            Marshal.StructureToPtr(pos, lParam, false);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case Win32.WM_ERASEBKGND:
                    handled = true;
                    return new IntPtr(1);

                case Win32.WM_WINDOWPOSCHANGING:
                    // Prevents clicking or typing in a desktop widget from lifting it above normal apps.
                    if (!_isPinnedOnTop && !_allowZOrderChange)
                        BlockZOrder(lParam);
                    break;

                case Win32.WM_SYSCOMMAND:
                    if ((wParam.ToInt64() & 0xFFF0) == Win32.SC_MINIMIZE)
                        handled = true;
                    break;

                case Win32.WM_ACTIVATE:
                    StartBurst(); // clicking a widget can end Show Desktop in Explorer
                    break;

                case Win32.WM_DISPLAYCHANGE:
                    ClampToPrimaryScreen();
                    QueueRestack();
                    DisplayChanged?.Invoke();
                    break;
            }
            return IntPtr.Zero;
        }

        // ───────────────────── Position and dragging ─────────────────────

        private double Scale
        {
            get
            {
                if (_hwnd == IntPtr.Zero) return 1.0;
                uint dpi = Win32.GetDpiForWindow(_hwnd);
                return dpi > 0 ? dpi / 96.0 : 1.0;
            }
        }

        public Point GetScreenPositionDip()
        {
            if (_hwnd == IntPtr.Zero || !Win32.GetWindowRect(_hwnd, out var rc))
                return new Point(_window.Left, _window.Top);
            double s = Scale;
            return new Point(rc.Left / s, rc.Top / s);
        }

        public void MoveToDip(double x, double y)
        {
            if (_hwnd == IntPtr.Zero)
            {
                _window.Left = x;
                _window.Top = y;
                return;
            }
            double s = Scale;
            MoveToScreenPixels((int)Math.Round(x * s), (int)Math.Round(y * s));
        }

        public void MoveToScreenPixels(int screenX, int screenY)
        {
            if (_hwnd == IntPtr.Zero) return;
            Win32.SetWindowPos(_hwnd, IntPtr.Zero, screenX, screenY, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOSENDCHANGING);
        }

        public void BeginDrag(UIElement source, Action completed = null, Action onMove = null)
        {
            if (_hwnd == IntPtr.Zero || _isDisposed || source == null || IsDragging) return;
            if (!Win32.GetWindowRect(_hwnd, out var rc)) return;

            Win32.GetCursorPos(out var start);
            int startLeft = rc.Left, startTop = rc.Top;

            if (!_isControlBar && !_isPinnedOnTop)
                PromoteInstanceToTopOfDeck(this);

            IsDragging = true;
            source.CaptureMouse();

            void OnMove(object s, MouseEventArgs e)
            {
                Win32.GetCursorPos(out var cur);
                MoveToScreenPixels(startLeft + cur.X - start.X, startTop + cur.Y - start.Y);
                onMove?.Invoke();
            }

            void End()
            {
                if (!IsDragging) return;
                IsDragging = false;
                source.MouseMove -= OnMove;
                source.MouseLeftButtonUp -= OnUp;
                source.LostMouseCapture -= OnLost;
                if (source.IsMouseCaptured) source.ReleaseMouseCapture();
                completed?.Invoke();
                QueueRestack();
            }

            void OnUp(object s, MouseButtonEventArgs e) => End();
            void OnLost(object s, MouseEventArgs e) => End();

            source.MouseMove += OnMove;
            source.MouseLeftButtonUp += OnUp;
            source.LostMouseCapture += OnLost;
        }

        public void ClampToPrimaryScreen()
        {
            if (_isDisposed || _hwnd == IntPtr.Zero) return;
            if (!Win32.GetWindowRect(_hwnd, out var rc)) return;

            double s = Scale;
            int primW = Win32.GetSystemMetrics(Win32.SM_CXSCREEN);
            int primH = Win32.GetSystemMetrics(Win32.SM_CYSCREEN);
            int maxLeft = Math.Max(0, primW - (int)(120 * s));
            int maxTop = Math.Max(0, primH - (int)(80 * s));

            int x = Math.Max(0, Math.Min(rc.Left, maxLeft));
            int y = Math.Max(0, Math.Min(rc.Top, maxTop));
            if (x != rc.Left || y != rc.Top)
                MoveToScreenPixels(x, y);
        }

        // ───────────────────────── Interop ─────────────────────────

        private static class Win32
        {
            public static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
            public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
            public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

            public const int GWL_STYLE = -16, GWL_EXSTYLE = -20, GWLP_HWNDPARENT = -8;
            public const int SM_CXSCREEN = 0, SM_CYSCREEN = 1;
            public const long WS_POPUP = 0x80000000L;
            public const long WS_MINIMIZEBOX = 0x00020000L, WS_MAXIMIZEBOX = 0x00010000L;
            public const long WS_EX_TOPMOST = 0x8L, WS_EX_TOOLWINDOW = 0x80L;
            public const long WS_EX_APPWINDOW = 0x40000L, WS_EX_NOACTIVATE = 0x08000000L;

            public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4;
            public const uint SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_NOSENDCHANGING = 0x400;

            public const uint GW_HWNDNEXT = 2, GW_HWNDPREV = 3;
            public const int WM_ACTIVATE = 0x0006, WM_ERASEBKGND = 0x0014;
            public const int WM_WINDOWPOSCHANGING = 0x0046, WM_DISPLAYCHANGE = 0x007E, WM_SYSCOMMAND = 0x0112;
            public const long SC_MINIMIZE = 0xF020;
            public const int DWMWA_EXCLUDED_FROM_PEEK = 12;

            public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
            public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016, EVENT_SYSTEM_MINIMIZEEND = 0x0017;
            public const uint EVENT_SYSTEM_DESKTOPSWITCH = 0x0020, EVENT_OBJECT_REORDER = 0x8004;
            public const uint WINEVENT_OUTOFCONTEXT = 0x0, WINEVENT_SKIPOWNPROCESS = 0x2;

            [StructLayout(LayoutKind.Sequential)]
            public struct POINT { public int X; public int Y; }

            [StructLayout(LayoutKind.Sequential)]
            public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

            [StructLayout(LayoutKind.Sequential)]
            public struct WINDOWPOS
            {
                public IntPtr hwnd;
                public IntPtr hwndInsertAfter;
                public int x, y, cx, cy;
                public uint flags;
            }

            public delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd,
                int idObject, int idChild, uint thread, uint time);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
                int x, int y, int cx, int cy, uint flags);

            [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
            [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] public static extern IntPtr GetDesktopWindow();
            [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
            [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
            [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
            [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
            [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
            [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT pt);
            [DllImport("user32.dll", SetLastError = true)] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rc);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr FindWindow(string className, string title);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern uint RegisterWindowMessage(string name);

            [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
            public static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

            [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
            public static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

            [DllImport("dwmapi.dll")]
            public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

            [DllImport("user32.dll")]
            public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module,
                WinEventDelegate proc, uint process, uint thread, uint flags);

            [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
        }
    }
}