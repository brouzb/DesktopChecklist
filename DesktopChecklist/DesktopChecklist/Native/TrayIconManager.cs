using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace DesktopChecklist.Native
{
    public class TrayIconManager : IDisposable
    {
        private const uint WM_NULL = 0x0000;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_CLOSE = 0x0010;

        private const uint MF_STRING = 0x0000;
        private const uint MF_CHECKED = 0x0008;
        private const uint MF_SEPARATOR = 0x0800;

        private const uint TPM_LEFTALIGN = 0x0000;
        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint TPM_NONOTIFY = 0x0080;
        private const uint TPM_RETURNCMD = 0x0100;

        private const uint CMD_SHOW = 1001;
        private const uint CMD_TOGGLE = 1002;
        private const uint CMD_NEW_LIST = 1003;
        private const uint CMD_NEW_NOTE = 1004;
        private const uint CMD_AUTOSTART = 1005;
        private const uint CMD_EXIT = 1006;

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public NativeMethods.POINT pt;
        }

        private readonly Func<bool> _getAutostart;
        private readonly Action<bool> _setAutostart;
        private Dispatcher _uiDispatcher;
        private Thread _trayThread;
        private WndProcDelegate _wndProcDelegate;
        private string _className;
        private IntPtr _hwnd = IntPtr.Zero;
        private IntPtr _ownedIcon = IntPtr.Zero;
        private NativeMethods.NOTIFYICONDATA _trayData;
        private bool _isIconAdded;
        private uint _taskbarCreatedMsg;
        private bool _isMenuOpen;
        private volatile bool _isDisposed;

        public event Action ShowRequested;
        public event Action ToggleVisibilityRequested;
        public event Action AddNewListRequested;
        public event Action AddNewNoteRequested;
        public event Action ExitRequested;

        public TrayIconManager(Func<bool> getAutostart, Action<bool> setAutostart)
        {
            _getAutostart = getAutostart;
            _setAutostart = setAutostart;
        }

        public void Initialize()
        {
            if (_trayThread != null || _isDisposed) return;

            _uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
            _trayThread = new Thread(TrayMessageLoop)
            {
                IsBackground = true,
                Name = "DesktopChecklistTrayThread"
            };
            _trayThread.SetApartmentState(ApartmentState.STA);
            _trayThread.Start();
        }

        private void TrayMessageLoop()
        {
            IntPtr hInstance = GetModuleHandle(null);
            _className = "DesktopChecklist_Tray_" + Guid.NewGuid().ToString("N");
            _wndProcDelegate = WndProc;

            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = _wndProcDelegate,
                hInstance = hInstance,
                lpszClassName = _className
            };

            if (RegisterClassEx(ref wc) == 0) return;

            _hwnd = CreateWindowEx(
                NativeConstants.WS_EX_TOOLWINDOW,
                _className,
                "DesktopChecklistTrayHost",
                unchecked((int)NativeConstants.WS_POPUP_U),
                0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                UnregisterClass(_className, hInstance);
                return;
            }

            _taskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");

            IntPtr hIcon = LoadAppIcon();
            _trayData = new NativeMethods.NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf(typeof(NativeMethods.NOTIFYICONDATA)),
                hWnd = _hwnd,
                uID = NativeConstants.TRAY_ICON_ID,
                uFlags = NativeConstants.NIF_MESSAGE | NativeConstants.NIF_ICON | NativeConstants.NIF_TIP,
                uCallbackMessage = NativeConstants.WM_TRAYICON,
                hIcon = hIcon,
                szTip = "Desktop Checklist (Right-click for menu)"
            };

            _isIconAdded = NativeMethods.Shell_NotifyIcon(NativeConstants.NIM_ADD, ref _trayData);

            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            RemoveIconSafe();
            if (_ownedIcon != IntPtr.Zero)
            {
                DestroyIcon(_ownedIcon);
                _ownedIcon = IntPtr.Zero;
            }
            UnregisterClass(_className, hInstance);
        }

        private IntPtr LoadAppIcon()
        {
            try
            {
                string localIco = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.ico");
                if (File.Exists(localIco))
                {
                    IntPtr hIcon = NativeMethods.LoadImage(IntPtr.Zero, localIco, NativeConstants.IMAGE_ICON, 16, 16, NativeConstants.LR_LOADFROMFILE);
                    if (hIcon != IntPtr.Zero)
                    {
                        _ownedIcon = hIcon;
                        return hIcon;
                    }
                }

                string currentExe = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(currentExe))
                {
                    NativeMethods.ExtractIconEx(currentExe, 0, out IntPtr hLarge, out IntPtr hSmall, 1);
                    if (hLarge != IntPtr.Zero) DestroyIcon(hLarge);
                    if (hSmall != IntPtr.Zero)
                    {
                        _ownedIcon = hSmall;
                        return hSmall;
                    }
                }
            }
            catch { }

            return NativeMethods.LoadIcon(IntPtr.Zero, new IntPtr(32512));
        }

        private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
            {
                _isIconAdded = NativeMethods.Shell_NotifyIcon(NativeConstants.NIM_ADD, ref _trayData);
                return IntPtr.Zero;
            }

            if (msg == (uint)NativeConstants.WM_TRAYICON)
            {
                int mouseEvent = (int)(lParam.ToInt64() & 0xFFFF);
                if (mouseEvent == NativeConstants.WM_LBUTTONUP || mouseEvent == NativeConstants.WM_LBUTTONDBLCLK)
                {
                    DispatchToUi(() => ShowRequested?.Invoke());
                    return IntPtr.Zero;
                }
                if (mouseEvent == NativeConstants.WM_RBUTTONUP)
                {
                    ShowNativeContextMenu(hwnd);
                    return IntPtr.Zero;
                }
            }
            else if (msg == WM_CLOSE)
            {
                RemoveIconSafe();
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            }
            else if (msg == WM_DESTROY)
            {
                _hwnd = IntPtr.Zero;
                PostQuitMessage(0);
                return IntPtr.Zero;
            }

            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        private void ShowNativeContextMenu(IntPtr hwnd)
        {
            if (_isMenuOpen || _isDisposed) return;
            _isMenuOpen = true;

            IntPtr hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero)
            {
                _isMenuOpen = false;
                return;
            }

            uint selectedCmd = 0;
            bool autostartBefore = false;
            try
            {
                autostartBefore = _getAutostart?.Invoke() ?? false;

                AppendMenu(hMenu, MF_STRING, new UIntPtr(CMD_SHOW), "Show on Desktop");
                AppendMenu(hMenu, MF_STRING, new UIntPtr(CMD_TOGGLE), "Toggle Hide / Show Notes");
                AppendMenu(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                AppendMenu(hMenu, MF_STRING, new UIntPtr(CMD_NEW_LIST), "New Checklist");
                AppendMenu(hMenu, MF_STRING, new UIntPtr(CMD_NEW_NOTE), "New Note");
                AppendMenu(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                AppendMenu(hMenu, MF_STRING | (autostartBefore ? MF_CHECKED : 0u), new UIntPtr(CMD_AUTOSTART), "Start with Windows");
                AppendMenu(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                AppendMenu(hMenu, MF_STRING, new UIntPtr(CMD_EXIT), "Quit DesktopChecklist");

                SetMenuDefaultItem(hMenu, CMD_SHOW, 0);

                NativeMethods.GetCursorPos(out var pt);
                NativeMethods.SetForegroundWindow(hwnd);
                selectedCmd = TrackPopupMenuEx(
                    hMenu,
                    TPM_LEFTALIGN | TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD,
                    pt.X, pt.Y,
                    hwnd,
                    IntPtr.Zero);
                PostMessage(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            }
            finally
            {
                DestroyMenu(hMenu);
                _isMenuOpen = false;
            }

            switch (selectedCmd)
            {
                case CMD_SHOW:
                    DispatchToUi(() => ShowRequested?.Invoke());
                    break;
                case CMD_TOGGLE:
                    DispatchToUi(() => ToggleVisibilityRequested?.Invoke());
                    break;
                case CMD_NEW_LIST:
                    DispatchToUi(() => AddNewListRequested?.Invoke());
                    break;
                case CMD_NEW_NOTE:
                    DispatchToUi(() => AddNewNoteRequested?.Invoke());
                    break;
                case CMD_AUTOSTART:
                    bool nextState = !autostartBefore;
                    DispatchToUi(() => _setAutostart?.Invoke(nextState));
                    break;
                case CMD_EXIT:
                    DispatchToUi(() => ExitRequested?.Invoke());
                    break;
            }
        }

        private void DispatchToUi(Action action)
        {
            if (_isDisposed || _uiDispatcher == null || _uiDispatcher.HasShutdownStarted) return;
            _uiDispatcher.BeginInvoke(action);
        }

        private void RemoveIconSafe()
        {
            if (!_isIconAdded) return;
            try
            {
                NativeMethods.Shell_NotifyIcon(NativeConstants.NIM_DELETE, ref _trayData);
                _isIconAdded = false;
            }
            catch { }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            IntPtr h = _hwnd;
            if (h != IntPtr.Zero)
            {
                PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }

            try { _trayThread?.Join(500); } catch { }
            RemoveIconSafe();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);
    }
}