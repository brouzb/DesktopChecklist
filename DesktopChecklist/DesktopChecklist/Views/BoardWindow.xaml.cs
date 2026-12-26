using System;
using System.ComponentModel;
using System.Windows;
using DesktopChecklist.Native;
using DesktopChecklist.ViewModels;

namespace DesktopChecklist.Views
{
    public partial class BoardWindow : Window
    {
        private readonly ChecklistBoardViewModel _vm;
        private readonly DesktopWindowManager _desktopManager;
        private bool _isSyncing;

        public DesktopWindowManager DesktopManager => _desktopManager;
        public ChecklistBoardViewModel BoardViewModel => _vm;

        public BoardWindow(ChecklistBoardViewModel vm)
        {
            InitializeComponent();
            _vm = vm ?? throw new ArgumentNullException(nameof(vm));
            DataContext = _vm;

            Left = Math.Max(0, _vm.X);
            Top = Math.Max(0, _vm.Y);
            Topmost = _vm.IsPinnedOnTop;

            _desktopManager = new DesktopWindowManager(this, isControlBar: false)
            {
                IsPinnedOnTop = _vm.IsPinnedOnTop
            };
            Loaded += OnLoaded;
            Closed += OnClosed;
            PreviewMouseLeftButtonDown += (s, e) => DesktopWindowManager.PromoteInstanceToTopOfDeck(_desktopManager);
            _vm.PropertyChanged += OnVmPropertyChanged;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _desktopManager.Initialize(rePinAll: false);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_desktopManager.Hwnd == IntPtr.Zero)
                _desktopManager.Initialize(rePinAll: false);
            _desktopManager.ClampToPrimaryScreen();
            SyncBackPositionIfClamped();
        }

        public void BeginNativeDrag(UIElement source)
        {
            _desktopManager.BeginDrag(source, () =>
            {
                _desktopManager.ClampToPrimaryScreen();
                SyncBackPositionIfClamped();
                _vm.NotifyDataChanged();
            });
        }

        private void SyncBackPositionIfClamped()
        {
            var p = _desktopManager.GetScreenPositionDip();
            _isSyncing = true;
            try
            {
                if (Math.Abs(_vm.X - p.X) >= 1) _vm.X = p.X;
                if (Math.Abs(_vm.Y - p.Y) >= 1) _vm.Y = p.Y;
            }
            finally { _isSyncing = false; }
        }

        private void OnVmPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_isSyncing) return;

            if (e.PropertyName == nameof(ChecklistBoardViewModel.IsPinnedOnTop))
            {
                _desktopManager.IsPinnedOnTop = _vm.IsPinnedOnTop;
            }
            else if (e.PropertyName == nameof(ChecklistBoardViewModel.X) ||
                     e.PropertyName == nameof(ChecklistBoardViewModel.Y))
            {
                var p = _desktopManager.GetScreenPositionDip();
                if (Math.Abs(p.X - _vm.X) >= 1 || Math.Abs(p.Y - _vm.Y) >= 1)
                    _desktopManager.MoveToDip(_vm.X, _vm.Y);
            }
        }

        private void OnClosed(object sender, EventArgs e)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.StopTimers();
            _desktopManager.Dispose();
        }
    }
}