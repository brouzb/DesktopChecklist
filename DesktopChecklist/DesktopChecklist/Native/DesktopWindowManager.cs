using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DesktopChecklist.Native
{
    public class DesktopWindowManager : IDisposable
    {
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        private const int GWLP_HWNDPARENT = -8;
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TOPMOST = 0x8;
        private const long WS_EX_TOOLWINDOW = 0x80;
        private const long WS_EX_APPWINDOW = 0x40000;

        private const uint SWP_NOSIZE = 0x1;
        private const uint SWP_NOMOVE = 0x2;
        private const uint SWP_NOZORDER = 0x4;
        private const uint SWP_NOACTIVATE = 0x10;
        private const uint SWP_SHOWWINDOW = 0x40;
        private const uint SWP_NOOWNERZORDER = 0x200;
        private const uint SWP_NOSENDCHANGING = 0x400;

        // NOSENDCHANGING ensures our own Z-order moves bypass the WndProc freeze.
        private const uint ZFlags = SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE |
                                    SWP_NOOWNERZORDER | SWP_NOSENDCHANGING;

        private const uint GW_HWNDNEXT = 2;
        private const uint GW_HWNDPREV = 3;
        private const int WM_ERASEBKGND = 0x14;
        private const int WM_WINDOWPOSCHANGING = 0x46;
        private const int WM_DISPLAYCHANGE = 0x7E;
        private const int WM_SYSCOMMAND = 0x112;
        private const int SC_MINIMIZE = 0xF020;

        private static readonly TimeSpan BurstInterval = TimeSpan.FromMilliseconds(30);
        private static readonly TimeSpan ShownInterval = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(250);

        // Accessed on WPF UI thread only.
        private static readonly List<DesktopWindowManager> _instances = new List<DesktopWindowManager>();
        private static readonly string SentinelTitle = "DesktopChecklist.ZSentinel." + Guid.NewGuid().ToString("N");
        private static HwndSource _sentinel;
        private static DispatcherTimer _timer;
        private static WinEventProc _winEventProc;
        private static IntPtr _hook;
        private static bool _desktopShown;
        private static int _burstTicks;

        private readonly Window _window;
        private readonly bool _isControlBar;
        private IntPtr _hwnd;
        private HwndSource _hwndSource;
        private uint _taskbarCreatedMsg;
        private bool _isPinnedOnTop;
        private bool _isReady;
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

        private bool Pinned => _isPinnedOnTop && !_isControlBar;

        public DesktopWindowManager(Window window, bool isControlBar = false)
        {
            _window = window ?? throw new ArgumentNullException(nameof(window));
            _isControlBar = isControlBar;
            if (!window.IsLoaded)
            {
                try { _window.ShowActivated = false; } catch { }
            }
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
                _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

                int exclude = 1;
                try { DwmSetWindowAttribute(_hwnd, 12 /* DWMWA_EXCLUDED_FROM_PEEK */, ref exclude, sizeof(int)); } catch { }

                if (!_instances.Contains(this))
                    _instances.Add(this);

                EnsureWatcher();
            }

            _isReady = false;

            // Never attach a cross-process owner (Progman) or WPF hidden owner.
            SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, IntPtr.Zero);

            long ex = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
            ex = (ex & ~WS_EX_APPWINDOW) | WS_EX_TOOLWINDOW;
            SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(ex));

            _window.Topmost = Pinned;
            if (Pinned)
            {
                ApplyPinned();
            }
            else
            {
                SetZ(_hwnd, HWND_NOTOPMOST);
                Reconcile(true);
            }

            _isReady = true;

            if (_window.IsLoaded && (_isControlBar || Pinned))
                ClampToPrimaryScreen();

            if (rePinAll)
                RePinAllDesktopWindows(true);
        }

        public static void RePinAllDesktopWindows(bool forceOrder = true)
        {
            foreach (var m in _instances.Where(m => !m._isDisposed && m.Pinned).ToList())
                m.ApplyPinned();

            Reconcile(forceOrder);
        }

        public static void PromoteInstanceToTopOfDeck(DesktopWindowManager promoted)
        {
            if (promoted == null || promoted._hwnd == IntPtr.Zero || promoted._isDisposed)
                return;

            promoted.PromoteCore();
        }

        public static void RaiseControlBarOnly()
        {
            Reconcile(true);
        }

        private void PromoteCore()
        {
            if (!_instances.Remove(this)) return;
            _instances.Add(this);
            if (Pinned) ApplyPinned();
            else Reconcile(true);
        }

        private void ApplyPinned()
        {
            if (_hwnd == IntPtr.Zero || _isDisposed) return;
            uint flags = ZFlags;
            if (!IsIntentionallyHidden && _window.IsVisible)
                flags |= SWP_SHOWWINDOW;

            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, flags);
        }

        private static void EnsureWatcher()
        {
            if (_sentinel != null) return;

            _sentinel = new HwndSource(new HwndSourceParameters(SentinelTitle)
            {
                WindowStyle = unchecked((int)0x88000000), // WS_POPUP | WS_DISABLED
                ExtendedWindowStyle = (int)WS_EX_TOOLWINDOW,
                Width = 0,
                Height = 0
            });

            _desktopShown = false;
            IntPtr host = GetDesktopHost();
            if (host != IntPtr.Zero)
                AnchorSentinelAboveHost(host);
            else
                SetZ(_sentinel.Handle, HWND_BOTTOM);

            _winEventProc = (hook, ev, hwnd, obj, child, thread, time) =>
            {
                try
                {
                    _burstTicks = 12;
                    if (_timer != null && _timer.Interval != BurstInterval)
                        _timer.Interval = BurstInterval;
                    Reconcile();
                }
                catch { }
            };

            _hook = SetWinEventHook(3, 3 /* EVENT_SYSTEM_FOREGROUND */, IntPtr.Zero, _winEventProc, 0, 0, 0 /* WINEVENT_OUTOFCONTEXT */);

            _timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = IdleInterval };
            _timer.Tick += (s, e) =>
            {
                try
                {
                    Reconcile();
                    if (_burstTicks > 0) _burstTicks--;
                    var next = _burstTicks > 0 ? BurstInterval : (_desktopShown ? ShownInterval : IdleInterval);
                    if (_timer.Interval != next)
                        _timer.Interval = next;
                }
                catch { }
            };
            _timer.Start();
        }

        private static void AnchorSentinelAboveHost(IntPtr host)
        {
            if (_sentinel == null || host == IntPtr.Zero) return;

            var ours = new HashSet<IntPtr>(_instances.Where(m => !m._isDisposed && m._hwnd != IntPtr.Zero).Select(m => m._hwnd));
            ours.Add(_sentinel.Handle);

            IntPtr anchor = GetWindow(host, GW_HWNDPREV);
            int guard = 0;
            while (anchor != IntPtr.Zero && ours.Contains(anchor) && guard++ < 256)
                anchor = GetWindow(anchor, GW_HWNDPREV);

            bool anchorIsTopmost = anchor != IntPtr.Zero &&
                (GetWindowLongPtr(anchor, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;

            SetZ(_sentinel.Handle, (anchor != IntPtr.Zero && !anchorIsTopmost) ? anchor : HWND_NOTOPMOST);
        }

        // Idempotent: derives state from live OS Z-order on every event and timer tick.
        private static void Reconcile(bool force = false)
        {
            if (_sentinel == null || _instances.Any(m => m.IsDragging)) return;
            IntPtr host = GetDesktopHost();
            if (host == IntPtr.Zero) return;

            // Top to bottom: ControlBar first, then most recently promoted desktop windows.
            var layer = _instances
                .Where(m => !m._isDisposed && m._hwnd != IntPtr.Zero && !m.Pinned && !m.IsIntentionallyHidden)
                .Reverse()
                .OrderByDescending(m => m._isControlBar)
                .ToList();

            // If sentinel is currently BELOW host, Explorer has raised host for Show Desktop.
            bool shown = FindWindowEx(IntPtr.Zero, host, null, SentinelTitle) != IntPtr.Zero;
            bool stale = shown && layer.Any(m => !IsAbove(m._hwnd, host));
            if (!force && !stale && shown == _desktopShown) return;
            _desktopShown = shown;

            if (!shown)
            {
                // Normal mode (behind apps, strictly above WorkerW/Progman).
                var ours = new HashSet<IntPtr>(layer.Select(m => m._hwnd));
                ours.Add(_sentinel.Handle);

                IntPtr anchor = GetWindow(host, GW_HWNDPREV);
                int guard = 0;
                while (anchor != IntPtr.Zero && ours.Contains(anchor) && guard++ < 256)
                    anchor = GetWindow(anchor, GW_HWNDPREV);

                bool anchorIsTopmost = anchor != IntPtr.Zero &&
                    (GetWindowLongPtr(anchor, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;

                IntPtr insertAfter = (anchor != IntPtr.Zero && !anchorIsTopmost) ? anchor : HWND_NOTOPMOST;

                for (int i = 0; i < layer.Count; i++)
                {
                    IntPtr h = layer[i]._hwnd;
                    // Explicitly clear WS_EX_TOPMOST (HWND_BOTTOM alone does not clear it on Win10/11).
                    if ((GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0)
                        SetZ(h, HWND_NOTOPMOST);

                    SetZ(h, insertAfter);
                    insertAfter = h;
                }

                // Keep sentinel right under our desktop layer and strictly above host.
                SetZ(_sentinel.Handle, insertAfter);
                return;
            }

            // Show Desktop active: place layer at the bottom of the topmost band
            // (above raised icon host, below taskbar and pinned notes).
            if (layer.Count == 0) return;

            var layerSet = new HashSet<IntPtr>(layer.Select(m => m._hwnd));
            IntPtr first = layer[0]._hwnd;
            if ((GetWindowLongPtr(first, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) == 0)
                SetZ(first, HWND_TOPMOST);

            bool placed = false;
            int walkGuard = 0;
            for (IntPtr h = GetWindow(host, GW_HWNDPREV); h != IntPtr.Zero && !placed && walkGuard++ < 4096; h = GetWindow(h, GW_HWNDPREV))
            {
                if (!layerSet.Contains(h) && (GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0)
                    placed = SetZ(first, h);
            }
            if (!placed)
                SetZ(first, HWND_TOPMOST);

            for (int i = 1; i < layer.Count; i++)
            {
                IntPtr h = layer[i]._hwnd;
                if ((GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) == 0)
                    SetZ(h, HWND_TOPMOST);

                SetZ(h, layer[i - 1]._hwnd);
            }
        }

        // Dynamic lookup every time because Explorer can move SHELLDLL_DefView between Progman and WorkerW.
        public static IntPtr GetDesktopHost()
        {
            IntPtr progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero &&
                FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                return progman;

            IntPtr worker = IntPtr.Zero;
            while ((worker = FindWindowEx(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero)
            {
                if (FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                    return worker;
            }

            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindows((hwnd, lParam) =>
            {
                if (FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                {
                    found = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            return found != IntPtr.Zero ? found : progman;
        }

        private static bool SetZ(IntPtr hwnd, IntPtr after)
            => SetWindowPos(hwnd, after, 0, 0, 0, 0, ZFlags);

        private static bool IsAbove(IntPtr upper, IntPtr lower)
        {
            if (upper == IntPtr.Zero || lower == IntPtr.Zero || upper == lower) return false;
            int guard = 0;
            for (IntPtr h = GetWindow(upper, GW_HWNDNEXT); h != IntPtr.Zero && guard++ < 4096; h = GetWindow(h, GW_HWNDNEXT))
            {
                if (h == lower) return true;
            }
            return false;
        }

        // ---- Geometry & Drag ----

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
            SetWindowPos(
                _hwnd, IntPtr.Zero, screenX, screenY, 0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING);
        }

        public void BeginDrag(UIElement source, Action completed = null, Action onMove = null)
        {
            if (_hwnd == IntPtr.Zero || _isDisposed || source == null || IsDragging) return;
            if (!NativeMethods.GetWindowRect(_hwnd, out var rc)) return;

            NativeMethods.GetCursorPos(out var start);
            int startLeft = rc.Left, startTop = rc.Top;

            IsDragging = true;
            source.CaptureMouse();

            MouseEventHandler onMoveHandler = null;
            MouseButtonEventHandler onUpHandler = null;
            MouseEventHandler onLostHandler = null;

            Action endDrag = () =>
            {
                if (!IsDragging) return;
                IsDragging = false;
                source.MouseMove -= onMoveHandler;
                source.MouseLeftButtonUp -= onUpHandler;
                source.LostMouseCapture -= onLostHandler;
                if (source.IsMouseCaptured) source.ReleaseMouseCapture();
                completed?.Invoke();
            };

            onMoveHandler = (s, e) =>
            {
                NativeMethods.GetCursorPos(out var cur);
                MoveToScreenPixels(startLeft + cur.X - start.X, startTop + cur.Y - start.Y);
                onMove?.Invoke();
            };
            onUpHandler = (s, e) => endDrag();
            onLostHandler = (s, e) => endDrag();

            source.MouseMove += onMoveHandler;
            source.MouseLeftButtonUp += onUpHandler;
            source.LostMouseCapture += onLostHandler;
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

            int x = DesktopChecklist.Core.Helpers.Compat.Clamp(rc.Left, 0, maxLeft);
            int y = DesktopChecklist.Core.Helpers.Compat.Clamp(rc.Top, 0, maxTop);
            if (x != rc.Left || y != rc.Top)
                MoveToScreenPixels(x, y);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_ERASEBKGND)
            {
                handled = true;
                return new IntPtr(1);
            }

            if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_MINIMIZE)
            {
                handled = true;
                return IntPtr.Zero;
            }

            // Block external/WPF Z-order changes; our own moves pass SWP_NOSENDCHANGING.
            if (msg == WM_WINDOWPOSCHANGING && _isReady && lParam != IntPtr.Zero)
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if ((wp.flags & SWP_NOZORDER) == 0)
                {
                    wp.flags |= SWP_NOZORDER;
                    Marshal.StructureToPtr(wp, lParam, false);
                }
            }

            if (msg == WM_DISPLAYCHANGE || (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg))
            {
                _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_isDisposed) return;
                    if (!Pinned) DisplayChanged?.Invoke();
                    if (Pinned || _isControlBar) ClampToPrimaryScreen();
                    if (Pinned) ApplyPinned();
                    else Reconcile(true);
                }));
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

            _instances.Remove(this);
            if (_instances.Count > 0 || _sentinel == null) return;

            if (_timer != null)
            {
                _timer.Stop();
                _timer = null;
            }
            if (_hook != IntPtr.Zero)
            {
                UnhookWinEvent(_hook);
                _hook = IntPtr.Zero;
            }
            _winEventProc = null;
            _sentinel.Dispose();
            _sentinel = null;
        }

        // ---- P/Invoke ----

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

        private delegate void WinEventProc(
            IntPtr hook, uint ev, IntPtr hwnd,
            int idObject, int idChild, uint thread, uint time);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string cls, string title);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string cls, string title);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string name);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(
            uint min, uint max, IntPtr module, WinEventProc proc,
            uint pid, uint thread, uint flags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    }
}