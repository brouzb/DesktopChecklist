using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DesktopChecklist.Native
{
    public class DesktopWindowManager : IDisposable
    {
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        private const int WM_WINDOWPOSCHANGING = 0x0046;
        private const uint SWP_HIDEWINDOW = 0x0080;
        private const uint GW_HWNDPREV = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private static readonly uint _ownProcessId = (uint)Environment.ProcessId;
        private static readonly List<DesktopWindowManager> _instances = new List<DesktopWindowManager>();
        private static IntPtr _cachedDesktopHwnd = IntPtr.Zero;

        private static NativeMethods.WinEventDelegate _winEventProc;
        private static IntPtr _hookForeground = IntPtr.Zero;
        private static IntPtr _hookDesktopSwitch = IntPtr.Zero;
        private static DispatcherTimer _winDVerifyTimer;
        private static bool _isWinDRaised;
        private static bool _allowInternalZOrder;

        private readonly Window _window;
        private readonly bool _isControlBar;
        private IntPtr _hwnd = IntPtr.Zero;
        private HwndSource _hwndSource;
        private uint _taskbarCreatedMsg;
        private bool _isPinnedOnTop;
        private bool _isDesktopLayerReady;
        private bool _isDisposed;

        public event Action DisplayChanged;

        public IntPtr Hwnd => _hwnd;
        public bool IsControlBar => _isControlBar;
        public bool IsIntentionallyHidden { get; set; }
        public bool IsDragging { get; private set; }
        public bool IsPinnedOnTop
        {
            get => _isPinnedOnTop;
            set => _isPinnedOnTop = value;
        }

        public DesktopWindowManager(Window window, bool isControlBar = false)
        {
            _window = window ?? throw new ArgumentNullException(nameof(window));
            _isControlBar = isControlBar;
        }

        public void Initialize(bool rePinAll = false)
        {
            if (_isDisposed) return;

            if (_hwndSource == null)
            {
                _hwnd = new WindowInteropHelper(_window).EnsureHandle();
                if (_hwnd == IntPtr.Zero) return;

                _hwndSource = HwndSource.FromHwnd(_hwnd);
                _hwndSource?.AddHook(WndProc);
                _taskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");

                ExcludeFromAeroPeek(_hwnd);

                lock (_instances)
                {
                    if (!_instances.Contains(this))
                        _instances.Add(this);
                }

                EnsureWinEventHooks();
            }

            if (_isPinnedOnTop && !_isControlBar)
            {
                ConfigureTopmost();
                if (_window.IsLoaded)
                    ClampToPrimaryScreen();
            }
            else
            {
                ConfigureDesktopBottomWindow();
                if (_window.IsLoaded && _isControlBar)
                    ClampToPrimaryScreen();
                if (rePinAll)
                    RePinAllDesktopWindows(forceOrder: true);
            }
        }

        private static void ExcludeFromAeroPeek(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int exclude = 1;
                NativeMethods.DwmSetWindowAttribute(
                    hwnd,
                    NativeConstants.DWMWA_EXCLUDED_FROM_PEEK,
                    ref exclude,
                    sizeof(int));
            }
            catch { }
        }

        private static void EnsureWinEventHooks()
        {
            if (_winEventProc != null) return;

            _winEventProc = OnWinEvent;
            uint flags = NativeConstants.WINEVENT_OUTOFCONTEXT | NativeConstants.WINEVENT_SKIPOWNPROCESS;

            _hookForeground = NativeMethods.SetWinEventHook(
                NativeConstants.EVENT_SYSTEM_FOREGROUND,
                NativeConstants.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _winEventProc, 0, 0, flags);

            _hookDesktopSwitch = NativeMethods.SetWinEventHook(
                NativeConstants.EVENT_SYSTEM_DESKTOPSWITCH,
                NativeConstants.EVENT_SYSTEM_DESKTOPSWITCH,
                IntPtr.Zero, _winEventProc, 0, 0, flags);

            _winDVerifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _winDVerifyTimer.Tick += (s, e) =>
            {
                _winDVerifyTimer.Stop();
                VerifyDesktopLayerAfterWinD();
            };
        }

        private static void ReleaseWinEventHooks()
        {
            if (_winDVerifyTimer != null)
            {
                _winDVerifyTimer.Stop();
                _winDVerifyTimer = null;
            }

            if (_hookForeground != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_hookForeground);
                _hookForeground = IntPtr.Zero;
            }
            if (_hookDesktopSwitch != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_hookDesktopSwitch);
                _hookDesktopSwitch = IntPtr.Zero;
            }

            _winEventProc = null;
        }

        private static void OnWinEvent(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            try
            {
                if (eventType == NativeConstants.EVENT_SYSTEM_DESKTOPSWITCH)
                {
                    ScheduleWinDVerify();
                    return;
                }

                if (eventType != NativeConstants.EVENT_SYSTEM_FOREGROUND || hwnd == IntPtr.Zero)
                    return;

                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == _ownProcessId) return;

                string cls = GetWindowClassName(hwnd);

                // Ignore taskbar / tray / system popups completely -> ZERO flicker on tray/taskbar clicks!
                if (cls == "Shell_TrayWnd" ||
                    cls == "Shell_SecondaryTrayWnd" ||
                    cls == "NotifyIconOverflowWindow" ||
                    cls == "TopLevelWindowForOverflowXamlIsland" ||
                    cls == "Windows.UI.Core.CoreWindow" ||
                    cls == "XamlExplorerHostIslandWindow")
                {
                    return;
                }

                if (cls == "WorkerW" || cls == "Progman" || cls == "SHELLDLL_DefView" || cls == "SysListView32")
                {
                    // Check immediately if Win+D raised the desktop above our layer
                    VerifyDesktopLayerAfterWinD(hwnd);
                    ScheduleWinDVerify();
                }
                else
                {
                    // A normal app (Chrome, VS Code, Explorer window, etc.) became foreground
                    if (_isWinDRaised || IsDesktopLayerAboveWindow(hwnd))
                    {
                        SendDesktopLayerToBottom();
                    }
                    ReassertPinnedWindowsIfNeeded();
                }
            }
            catch { }
        }

        private static void ScheduleWinDVerify()
        {
            if (_winDVerifyTimer == null) return;
            _winDVerifyTimer.Stop();
            _winDVerifyTimer.Start();
        }

        private static void VerifyDesktopLayerAfterWinD(IntPtr foregroundHint = default)
        {
            List<DesktopWindowManager> desktopWins;
            lock (_instances)
            {
                if (_instances.Any(m => m.IsDragging)) return;
                desktopWins = _instances
                    .Where(m => !m._isDisposed && m._hwnd != IntPtr.Zero && !m.IsIntentionallyHidden && !m._isPinnedOnTop)
                    .ToList();
            }
            if (desktopWins.Count == 0) return;

            IntPtr desktopHost = GetDesktopHost();
            IntPtr refHost = (foregroundHint != IntPtr.Zero &&
                              (GetWindowClassName(foregroundHint) == "WorkerW" || GetWindowClassName(foregroundHint) == "Progman"))
                ? foregroundHint
                : desktopHost;

            if (refHost == IntPtr.Zero) return;

            // Only raise if Win+D actually pushed WorkerW/Progman ABOVE our desktop surface!
            // Normal desktop clicks keep Progman below us, so this returns false -> ZERO flicker!
            bool coveredByDesktop = desktopWins.Any(w => IsWindowAbove(refHost, w._hwnd));
            if (coveredByDesktop)
            {
                RaiseDesktopLayerAboveDesktopHost(desktopWins, refHost);
            }

            ReassertPinnedWindowsIfNeeded();
        }

        private static void RaiseDesktopLayerAboveDesktopHost(List<DesktopWindowManager> desktopWins, IntPtr desktopHost)
        {
            var ordered = desktopWins.Where(m => !m._isControlBar)
                .Concat(desktopWins.Where(m => m._isControlBar))
                .ToList();
            if (ordered.Count == 0) return;

            IntPtr prev = NativeMethods.GetWindow(desktopHost, GW_HWNDPREV);
            IntPtr insertAfter = prev != IntPtr.Zero ? prev : NativeConstants.HWND_TOP;

            _isWinDRaised = true;
            _allowInternalZOrder = true;
            try
            {
                // Place control bar on top of surface, both directly above the raised WorkerW
                for (int i = ordered.Count - 1; i >= 0; i--)
                {
                    var m = ordered[i];
                    uint flags = NativeConstants.SWP_NOMOVE |
                                 NativeConstants.SWP_NOSIZE |
                                 NativeConstants.SWP_NOACTIVATE |
                                 NativeConstants.SWP_NOOWNERZORDER |
                                 NativeConstants.SWP_NOSENDCHANGING;
                    if (m._window.IsVisible && !NativeMethods.IsWindowVisible(m._hwnd))
                        flags |= NativeConstants.SWP_SHOWWINDOW;

                    NativeMethods.SetWindowPos(m._hwnd, insertAfter, 0, 0, 0, 0, flags);
                    insertAfter = m._hwnd;
                }
            }
            finally { _allowInternalZOrder = false; }
        }

        private static void SendDesktopLayerToBottom()
        {
            List<DesktopWindowManager> desktopWins;
            lock (_instances)
            {
                if (_instances.Any(m => m.IsDragging)) return;
                desktopWins = _instances
                    .Where(m => !m._isDisposed && m._hwnd != IntPtr.Zero && !m.IsIntentionallyHidden && !m._isPinnedOnTop)
                    .ToList();
            }
            if (desktopWins.Count == 0) return;

            // Put control bar at bottom first, then desktop surface below it -> ControlBar stays 1 slot above cards, both behind all apps
            var topToBottom = desktopWins.Where(m => m._isControlBar)
                .Concat(desktopWins.Where(m => !m._isControlBar))
                .ToList();

            _isWinDRaised = false;
            _allowInternalZOrder = true;
            try
            {
                foreach (var m in topToBottom)
                {
                    uint flags = NativeConstants.SWP_NOMOVE |
                                 NativeConstants.SWP_NOSIZE |
                                 NativeConstants.SWP_NOACTIVATE |
                                 NativeConstants.SWP_NOOWNERZORDER |
                                 NativeConstants.SWP_NOSENDCHANGING;
                    if (m._window.IsVisible && !NativeMethods.IsWindowVisible(m._hwnd))
                        flags |= NativeConstants.SWP_SHOWWINDOW;

                    NativeMethods.SetWindowPos(m._hwnd, HWND_BOTTOM, 0, 0, 0, 0, flags);
                }
            }
            finally { _allowInternalZOrder = false; }
        }

        private static void ReassertPinnedWindowsIfNeeded()
        {
            List<DesktopWindowManager> pinned;
            lock (_instances)
            {
                pinned = _instances
                    .Where(m => !m._isDisposed && m._hwnd != IntPtr.Zero && !m.IsIntentionallyHidden && m._isPinnedOnTop)
                    .ToList();
            }

            foreach (var p in pinned)
            {
                if (p._window.IsVisible && (NativeMethods.IsIconic(p._hwnd) || !NativeMethods.IsWindowVisible(p._hwnd)))
                {
                    NativeMethods.ShowWindow(p._hwnd, NativeConstants.SW_SHOWNOACTIVATE);
                    p.ConfigureTopmost();
                }
            }
        }

        private static bool IsDesktopLayerAboveWindow(IntPtr targetHwnd)
        {
            List<IntPtr> hwnds;
            lock (_instances)
            {
                hwnds = _instances
                    .Where(m => !m._isDisposed && m._hwnd != IntPtr.Zero && !m.IsIntentionallyHidden && !m._isPinnedOnTop)
                    .Select(m => m._hwnd)
                    .ToList();
            }
            foreach (var h in hwnds)
            {
                if (IsWindowAbove(h, targetHwnd)) return true;
            }
            return false;
        }

        private static bool IsWindowAbove(IntPtr upper, IntPtr lower)
        {
            if (upper == IntPtr.Zero || lower == IntPtr.Zero || upper == lower) return false;
            IntPtr cur = NativeMethods.GetWindow(upper, NativeConstants.GW_HWNDNEXT);
            int guard = 0;
            while (cur != IntPtr.Zero && guard++ < 512)
            {
                if (cur == lower) return true;
                cur = NativeMethods.GetWindow(cur, NativeConstants.GW_HWNDNEXT);
            }
            return false;
        }

        private static string GetWindowClassName(IntPtr hwnd)
        {
            var sb = new StringBuilder(64);
            return NativeMethods.GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
        }

        public static IntPtr GetDesktopHost()
        {
            if (_cachedDesktopHwnd != IntPtr.Zero &&
                NativeMethods.IsWindow(_cachedDesktopHwnd) &&
                NativeMethods.FindWindowEx(_cachedDesktopHwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                return _cachedDesktopHwnd;
            }

            IntPtr progman = NativeMethods.FindWindow("Progman", null);
            if (progman != IntPtr.Zero &&
                NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                _cachedDesktopHwnd = progman;
                return progman;
            }

            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindows((hwnd, lParam) =>
            {
                if (NativeMethods.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                {
                    found = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            _cachedDesktopHwnd = found != IntPtr.Zero ? found : progman;
            return _cachedDesktopHwnd;
        }

        private void ConfigureTopmost()
        {
            if (_hwnd == IntPtr.Zero || _isDisposed) return;

            _isDesktopLayerReady = false;
            if (!_window.Topmost)
                _window.Topmost = true;

            unchecked
            {
                uint ex = (uint)NativeMethods.GetWindowLongPtr(_hwnd, NativeConstants.GWL_EXSTYLE).ToInt64();
                ex = (ex & ~(uint)NativeConstants.WS_EX_APPWINDOW)
                     | (uint)NativeConstants.WS_EX_TOOLWINDOW
                     | (uint)NativeConstants.WS_EX_TOPMOST;
                NativeMethods.SetWindowLongPtr(_hwnd, NativeConstants.GWL_EXSTYLE, (IntPtr)(int)ex);
            }

            uint flags = NativeConstants.SWP_NOMOVE |
                         NativeConstants.SWP_NOSIZE |
                         NativeConstants.SWP_NOACTIVATE |
                         NativeConstants.SWP_FRAMECHANGED;
            if (!IsIntentionallyHidden && _window.IsVisible)
                flags |= NativeConstants.SWP_SHOWWINDOW;

            NativeMethods.SetWindowPos(_hwnd, NativeConstants.HWND_TOPMOST, 0, 0, 0, 0, flags);
        }

        private void ConfigureDesktopBottomWindow()
        {
            if (_hwnd == IntPtr.Zero || _isDisposed || _isPinnedOnTop) return;

            if (_window.Topmost)
                _window.Topmost = false;

            unchecked
            {
                uint ex = (uint)NativeMethods.GetWindowLongPtr(_hwnd, NativeConstants.GWL_EXSTYLE).ToInt64();
                ex = (ex & ~(uint)NativeConstants.WS_EX_APPWINDOW & ~(uint)NativeConstants.WS_EX_TOPMOST)
                     | (uint)NativeConstants.WS_EX_TOOLWINDOW;
                NativeMethods.SetWindowLongPtr(_hwnd, NativeConstants.GWL_EXSTYLE, (IntPtr)(int)ex);
            }

            _isDesktopLayerReady = true;
            SendDesktopLayerToBottom();
        }

        public static void RePinAllDesktopWindows(bool forceOrder = true)
        {
            if (_isWinDRaised)
                VerifyDesktopLayerAfterWinD();
            else
                SendDesktopLayerToBottom();
        }

        public static void PromoteInstanceToTopOfDeck(DesktopWindowManager promoted)
        {
            if (promoted == null || promoted._hwnd == IntPtr.Zero || promoted._isDisposed)
                return;

            // Only pinned topmost windows need Win32 Z-order promotion; desktop cards use pure WPF Canvas ZIndex
            if (promoted._isPinnedOnTop)
            {
                NativeMethods.SetWindowPos(
                    promoted._hwnd,
                    NativeConstants.HWND_TOPMOST,
                    0, 0, 0, 0,
                    NativeConstants.SWP_NOMOVE |
                    NativeConstants.SWP_NOSIZE |
                    NativeConstants.SWP_NOACTIVATE |
                    NativeConstants.SWP_NOOWNERZORDER |
                    NativeConstants.SWP_NOSENDCHANGING);
            }
        }

        public static void RaiseControlBarOnly()
        {
            if (_isWinDRaised)
                VerifyDesktopLayerAfterWinD();
            else
                SendDesktopLayerToBottom();
        }

        private double Scale
        {
            get
            {
                if (_hwnd == IntPtr.Zero) return 1.0;
                uint dpi = NativeMethods.GetDpiForWindow(_hwnd);
                return dpi > 0 ? dpi / 96.0 : 1.0;
            }
        }

        public Point GetScreenPositionDip()
        {
            if (_hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(_hwnd, out var rc))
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

        private void MoveToScreenPixels(int screenX, int screenY)
        {
            if (_hwnd == IntPtr.Zero) return;
            NativeMethods.SetWindowPos(
                _hwnd, IntPtr.Zero, screenX, screenY, 0, 0,
                NativeConstants.SWP_NOSIZE |
                NativeConstants.SWP_NOZORDER |
                NativeConstants.SWP_NOACTIVATE |
                NativeConstants.SWP_NOSENDCHANGING);
        }

        public void BeginDrag(UIElement source, Action completed = null, Action onMove = null)
        {
            if (_hwnd == IntPtr.Zero || _isDisposed || source == null || IsDragging) return;
            if (!NativeMethods.GetWindowRect(_hwnd, out var rc)) return;

            NativeMethods.GetCursorPos(out var start);
            int startLeft = rc.Left, startTop = rc.Top;

            IsDragging = true;
            source.CaptureMouse();

            void OnMove(object s, MouseEventArgs e)
            {
                NativeMethods.GetCursorPos(out var cur);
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
            if (!NativeMethods.GetWindowRect(_hwnd, out var rc)) return;

            double s = Scale;
            int primW = NativeMethods.GetSystemMetrics(NativeConstants.SM_CXSCREEN);
            int primH = NativeMethods.GetSystemMetrics(NativeConstants.SM_CYSCREEN);
            int maxLeft = Math.Max(0, primW - (int)(120 * s));
            int maxTop = Math.Max(0, primH - (int)(80 * s));

            int x = Math.Clamp(rc.Left, 0, maxLeft);
            int y = Math.Clamp(rc.Top, 0, maxTop);
            if (x != rc.Left || y != rc.Top)
                MoveToScreenPixels(x, y);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeConstants.WM_ERASEBKGND)
            {
                handled = true;
                return new IntPtr(1);
            }

            if (msg == NativeConstants.WM_SYSCOMMAND)
            {
                int cmd = wParam.ToInt32() & 0xFFF0;
                if (cmd == NativeConstants.SC_MINIMIZE)
                {
                    handled = true;
                    return IntPtr.Zero;
                }
            }

            if (msg == WM_WINDOWPOSCHANGING && _isPinnedOnTop && !_allowInternalZOrder && lParam != IntPtr.Zero)
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if ((wp.flags & NativeConstants.SWP_NOZORDER) == 0 &&
                    wp.hwndInsertAfter != NativeConstants.HWND_TOPMOST)
                {
                    wp.flags |= NativeConstants.SWP_NOZORDER;
                    Marshal.StructureToPtr(wp, lParam, false);
                }
            }

            if (msg == WM_WINDOWPOSCHANGING && !_isPinnedOnTop && _isDesktopLayerReady && lParam != IntPtr.Zero)
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                bool modified = false;

                // Block Win+D off-screen banish (-32000, -32000)
                if ((wp.flags & NativeConstants.SWP_NOMOVE) == 0 && (wp.x <= -10000 || wp.y <= -10000))
                {
                    wp.flags |= NativeConstants.SWP_NOMOVE | NativeConstants.SWP_NOSIZE;
                    modified = true;
                }

                // Block unsolicited hiding unless user toggled Hide Notes
                if (!IsIntentionallyHidden && (wp.flags & SWP_HIDEWINDOW) != 0)
                {
                    wp.flags &= ~SWP_HIDEWINDOW;
                    modified = true;
                }

                // Lock Z-order so clicking/typing NEVER raises over other apps and NEVER triggers DWM flicker
                if (!_allowInternalZOrder && (wp.flags & NativeConstants.SWP_NOZORDER) == 0)
                {
                    wp.flags |= NativeConstants.SWP_NOZORDER;
                    modified = true;
                }

                if (modified)
                    Marshal.StructureToPtr(wp, lParam, false);
            }

            if (msg == NativeConstants.WM_DISPLAYCHANGE ||
                (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg))
            {
                _cachedDesktopHwnd = IntPtr.Zero;
                if (_isPinnedOnTop)
                {
                    ConfigureTopmost();
                    ClampToPrimaryScreen();
                }
                else
                {
                    DisplayChanged?.Invoke();
                    if (_isControlBar) ClampToPrimaryScreen();
                    RePinAllDesktopWindows(forceOrder: true);
                }
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource = null;
            }

            bool empty;
            lock (_instances)
            {
                _instances.Remove(this);
                empty = _instances.Count == 0;
            }

            if (empty)
            {
                ReleaseWinEventHooks();
            }
        }
    }
}