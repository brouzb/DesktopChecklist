using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using DesktopChecklist.Native;
using DesktopChecklist.Services.Implementations;
using DesktopChecklist.ViewModels;
using DesktopChecklist.Views;

namespace DesktopChecklist
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private readonly DesktopWindowManager _desktopWindowManager;
        private BoardWindowManager _boardWindowManager;
        private TrayIconManager _trayIconManager;
        private bool _isSyncing;
        private bool _isShuttingDown;

        public MainWindow()
        {
            InitializeComponent();

            var storageService = new StorageService();
            var textSyncService = new LiveTextSyncService(storageService.StorageFolder);
            var exportService = new DesktopExportService();
            var startupService = new StartupService();

            _viewModel = new MainViewModel(storageService, textSyncService, exportService, startupService);
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ExitRequested += ShutdownCompletely;

            DataContext = _viewModel;
            Left = _viewModel.ControlBarX;
            Top = _viewModel.ControlBarY;

            _desktopWindowManager = new DesktopWindowManager(this, isControlBar: true);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _desktopWindowManager.Initialize();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            _desktopWindowManager.Initialize();
            _boardWindowManager = new BoardWindowManager(_viewModel);

            _trayIconManager = new TrayIconManager(
                () => _viewModel.IsAutostartEnabled(),
                enabled => _viewModel.SetAutostart(enabled));

            _trayIconManager.ShowRequested += () =>
            {
                if (_viewModel.IsHidden) _viewModel.IsHidden = false;
                DesktopWindowManager.RePinAllDesktopWindows();
            };
            _trayIconManager.ToggleVisibilityRequested += () => _viewModel.ToggleVisibilityCommand.Execute(null);
            _trayIconManager.AddNewListRequested += () => _viewModel.AddNewListCommand.Execute(null);
            _trayIconManager.AddNewNoteRequested += () => _viewModel.AddNewNoteCommand.Execute(null);
            _trayIconManager.ExitRequested += ShutdownCompletely;
            _trayIconManager.Initialize();

            await _viewModel.InitializeAsync();
            _boardWindowManager.SyncAllExisting();
            _ = Dispatcher.BeginInvoke(new Action(StartupService.EnsureStartMenuShortcut), System.Windows.Threading.DispatcherPriority.Background);
        }

        public void BeginNativeDrag(UIElement source)
        {
            _desktopWindowManager.BeginDrag(source, () =>
            {
                _desktopWindowManager.ClampToPrimaryScreen();
                var p = _desktopWindowManager.GetScreenPositionDip();

                _isSyncing = true;
                try
                {
                    _viewModel.ControlBarX = p.X;
                    _viewModel.ControlBarY = p.Y;
                }
                finally { _isSyncing = false; }

                _viewModel.RequestSave();
                DesktopWindowManager.RaiseControlBarOnly();
            });
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_isSyncing) return;
            if (e.PropertyName == nameof(MainViewModel.ControlBarX) ||
                e.PropertyName == nameof(MainViewModel.ControlBarY))
            {
                var p = _desktopWindowManager.GetScreenPositionDip();
                if (Math.Abs(p.X - _viewModel.ControlBarX) >= 1 || Math.Abs(p.Y - _viewModel.ControlBarY) >= 1)
                    _desktopWindowManager.MoveToDip(_viewModel.ControlBarX, _viewModel.ControlBarY);
            }
        }

        private void ShutdownCompletely()
        {
            if (_isShuttingDown) return;
            _isShuttingDown = true;

            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _trayIconManager?.Dispose();
            _boardWindowManager?.Dispose();
            _desktopWindowManager.Dispose();
            _viewModel.FlushSaveWithTimeout();

            try { Close(); } catch { }
            Environment.Exit(0);
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            if (_isShuttingDown) return;

            try
            {
                string exe = DesktopChecklist.Core.Helpers.Compat.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    Process.Start(new ProcessStartInfo("cmd.exe",
                        $"/c ping -n 4 127.0.0.1 >nul & start \"\" \"{exe}\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                }
            }
            catch { }

            ShutdownCompletely();
        }
    }
}