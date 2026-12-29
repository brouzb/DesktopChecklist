using System;
using System.ComponentModel;
using System.Windows;
using DesktopChecklist.Native;
using DesktopChecklist.ViewModels;
using DesktopChecklist.Views.Controls;

namespace DesktopChecklist.Views
{
    public partial class BoardWindow : Window, IBoardHost
    {
        private readonly ChecklistBoardViewModel _vm;
        private readonly DesktopWindowManager _desktopManager;
        private bool _isSyncing;
        private bool _isReplacingWindow;

        public event Action<ChecklistBoardViewModel> PinRecreateRequested;

        public DesktopWindowManager DesktopManager => _desktopManager;
        public ChecklistBoardViewModel BoardViewModel => _vm;
        public bool IsCurrentlyPinnedMode => _desktopManager.IsPinnedOnTop;
        public bool IsHostReady => IsLoaded && Visibility == Visibility.Visible;
        public double ActualCardWidth => ActualWidth;
        public double ActualCardHeight => ActualHeight;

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

        public void PrepareForReplacement()
        {
            _isReplacingWindow = true;
            _desktopManager.IsIntentionallyHidden = true;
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
            if (Content is BoardCard card)
            {
                card.ContentAutoFitResized += OnCardContentAutoFitResized;
                card.MaxBodyHeightProvider = () => CardSnapManager.GetMaxBodyHeightBudget(this);
            }
            if (!_vm.IsExpanded) RefreshWindowSizeToContent();
            CardSnapManager.Register(this);
        }

        private void OnCardContentAutoFitResized(bool animate)
        {
            if (_isReplacingWindow || !_vm.IsExpanded) return;
            CardSnapManager.OnCardContentResized(this, animate);
        }

        public void BeginNativeDrag(UIElement source)
        {
            DesktopWindowManager.PromoteInstanceToTopOfDeck(_desktopManager);
            CardSnapManager.OnDragStart(this);

            _desktopManager.BeginDrag(
                source,
                completed: () =>
                {
                    bool snapped = CardSnapManager.OnDragEnd(this);
                    if (!snapped)
                    {
                        _desktopManager.ClampToPrimaryScreen();
                        SyncBackPositionIfClamped();
                        _vm.NotifyDataChanged();
                    }
                    DesktopWindowManager.PromoteInstanceToTopOfDeck(_desktopManager);
                },
                onMove: () => CardSnapManager.OnDragMove(this));
        }

        public Point GetPositionDip() => _desktopManager.GetScreenPositionDip();

        public void ApplyPositionDip(double x, double y)
        {
            if (_isReplacingWindow) return;
            _desktopManager.MoveToDip(x, y);
        }

        public void CommitPositionSilently(double x, double y)
        {
            _isSyncing = true;
            try
            {
                if (Math.Abs(_vm.X - x) >= 0.5) _vm.X = x;
                if (Math.Abs(_vm.Y - y) >= 0.5) _vm.Y = y;
            }
            finally { _isSyncing = false; }
        }

        public double MeasureNaturalCollapsedWidth()
        {
            if (Content is BoardCard card)
                return card.MeasureNaturalCollapsedWidth();
            return ActualWidth > 90 ? ActualWidth : 160;
        }

        public double GetExpectedTotalHeight()
        {
            if (Content is BoardCard card)
                return card.GetExpectedTotalHeight();
            return ActualHeight > 30 ? ActualHeight : 43;
        }

        public void PrepareExpandAnimation(
            bool isExpanding,
            double targetCollapsedWidth,
            double maxBodyHeightBudget,
            out double startWidth,
            out double targetWidth,
            out double startBodyClipHeight,
            out double targetBodyClipHeight,
            out double targetTotalHeight)
        {
            if (Content is BoardCard card)
            {
                card.PrepareExpandAnimation(
                    isExpanding,
                    targetCollapsedWidth,
                    maxBodyHeightBudget,
                    out startWidth,
                    out targetWidth,
                    out startBodyClipHeight,
                    out targetBodyClipHeight,
                    out targetTotalHeight);
                return;
            }

            startWidth = ActualWidth > 90 ? ActualWidth : _vm.Width;
            targetWidth = isExpanding ? _vm.Width : (!double.IsNaN(targetCollapsedWidth) ? targetCollapsedWidth : 160);
            startBodyClipHeight = isExpanding ? 0 : _vm.Height + 8;
            targetBodyClipHeight = isExpanding ? _vm.Height + 8 : 0;
            targetTotalHeight = isExpanding ? _vm.Height + 57 : 43;
        }

        public void ApplyExpandAnimationFrame(double cardWidth, double bodyClipHeight, double bodyOpacity)
        {
            if (Content is BoardCard card)
                card.ApplyExpandAnimationFrame(cardWidth, bodyClipHeight, bodyOpacity);
        }

        public void FinishExpandAnimation(bool isExpanded)
        {
            if (Content is BoardCard card)
                card.FinishExpandAnimation(isExpanded);
            _desktopManager.ClampToPrimaryScreen();
            SyncBackPositionIfClamped();
        }

        public void RefreshSizeForSnap()
        {
            InvalidateMeasure();
            UpdateLayout();
        }

        public void BringToFrontInLayer()
        {
            DesktopWindowManager.PromoteInstanceToTopOfDeck(_desktopManager);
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
            if (_isSyncing || _isReplacingWindow) return;

            if (e.PropertyName == nameof(ChecklistBoardViewModel.IsExpanded))
            {
                if (_vm.IsExpanded)
                    DesktopWindowManager.PromoteInstanceToTopOfDeck(_desktopManager);

                CardSnapManager.OnCardExpandChanged(this, _vm.IsExpanded);
            }
            else if (e.PropertyName == nameof(ChecklistBoardViewModel.Title))
            {
                if (!_vm.IsExpanded)
                {
                    _ = Dispatcher.BeginInvoke(new Action(() => CardSnapManager.OnCardTitleChanged(this)),
                        System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            else if (e.PropertyName == nameof(ChecklistBoardViewModel.IsPinnedOnTop))
            {
                if (_desktopManager.IsPinnedOnTop != _vm.IsPinnedOnTop)
                {
                    CardSnapManager.DetachFromGroup(this, animateRemaining: true);
                    SyncBackPositionIfClamped();
                    PinRecreateRequested?.Invoke(_vm);
                }
            }
            else if (e.PropertyName == nameof(ChecklistBoardViewModel.X) ||
                     e.PropertyName == nameof(ChecklistBoardViewModel.Y))
            {
                var p = _desktopManager.GetScreenPositionDip();
                if (Math.Abs(p.X - _vm.X) >= 1 || Math.Abs(p.Y - _vm.Y) >= 1)
                    _desktopManager.MoveToDip(_vm.X, _vm.Y);
            }
        }

        private void RefreshWindowSizeToContent()
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                InvalidateMeasure();
                UpdateLayout();
                _desktopManager.ClampToPrimaryScreen();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void OnClosed(object sender, EventArgs e)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            if (Content is BoardCard card)
            {
                card.ContentAutoFitResized -= OnCardContentAutoFitResized;
                card.MaxBodyHeightProvider = null;
            }
            CardSnapManager.Unregister(this, reflowGroup: !_isReplacingWindow);
            if (!_isReplacingWindow)
                _vm.StopTimers();
            _desktopManager.Dispose();
        }
    }
}