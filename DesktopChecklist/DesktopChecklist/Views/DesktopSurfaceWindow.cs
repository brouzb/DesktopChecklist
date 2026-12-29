using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopChecklist.Native;
using DesktopChecklist.ViewModels;
using DesktopChecklist.Views.Controls;

namespace DesktopChecklist.Views
{
    public class DesktopSurfaceWindow : Window
    {
        private sealed class DesktopCardHost : IBoardHost
        {
            private readonly DesktopSurfaceWindow _surface;
            private readonly ChecklistBoardViewModel _vm;
            private readonly BoardCard _card;
            private bool _isSyncing;
            private bool _isDetaching;

            public ChecklistBoardViewModel BoardViewModel => _vm;
            public BoardCard Card => _card;
            public bool IsHostReady => _card.IsLoaded && _surface.IsVisible && _card.Visibility == Visibility.Visible;
            public double ActualCardWidth => _card.ActualWidth;
            public double ActualCardHeight => _card.ActualHeight;

            public DesktopCardHost(DesktopSurfaceWindow surface, ChecklistBoardViewModel vm, BoardCard card)
            {
                _surface = surface;
                _vm = vm;
                _card = card;
                _vm.PropertyChanged += OnVmPropertyChanged;
                _card.ContentAutoFitResized += OnCardContentAutoFitResized;
                _card.MaxBodyHeightProvider = () => CardSnapManager.GetMaxBodyHeightBudget(this);
            }

            private void OnCardContentAutoFitResized(bool animate)
            {
                if (_isDetaching || !_vm.IsExpanded) return;
                CardSnapManager.OnCardContentResized(this, animate);
            }

            public Point GetPositionDip()
            {
                double x = Canvas.GetLeft(_card);
                double y = Canvas.GetTop(_card);
                if (double.IsNaN(x)) x = _vm.X - _surface.Left;
                if (double.IsNaN(y)) y = _vm.Y - _surface.Top;
                return new Point(x + _surface.Left, y + _surface.Top);
            }

            public void ApplyPositionDip(double x, double y)
            {
                Canvas.SetLeft(_card, x - _surface.Left);
                Canvas.SetTop(_card, y - _surface.Top);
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

            public double MeasureNaturalCollapsedWidth() => _card.MeasureNaturalCollapsedWidth();

            public void RefreshSizeForSnap()
            {
                _card.InvalidateMeasure();
                _card.UpdateLayout();
            }

            public void BringToFrontInLayer() => _surface.BringCardToFront(_card);

            public double GetExpectedTotalHeight() => _card.GetExpectedTotalHeight();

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
                _card.PrepareExpandAnimation(
                    isExpanding,
                    targetCollapsedWidth,
                    maxBodyHeightBudget,
                    out startWidth,
                    out targetWidth,
                    out startBodyClipHeight,
                    out targetBodyClipHeight,
                    out targetTotalHeight);
            }

            public void ApplyExpandAnimationFrame(double cardWidth, double bodyClipHeight, double bodyOpacity)
            {
                _card.ApplyExpandAnimationFrame(cardWidth, bodyClipHeight, bodyOpacity);
            }

            public void FinishExpandAnimation(bool isExpanded)
            {
                _card.FinishExpandAnimation(isExpanded);
            }

            public void ClampAndSync()
            {
                var p = GetPositionDip();
                var wa = SystemParameters.WorkArea;
                double maxX = Math.Max(wa.Left, wa.Right - 120);
                double maxY = Math.Max(wa.Top, wa.Bottom - 60);
                double cx = DesktopChecklist.Core.Helpers.Compat.Clamp(p.X, wa.Left, maxX);
                double cy = DesktopChecklist.Core.Helpers.Compat.Clamp(p.Y, wa.Top, maxY);
                if (Math.Abs(cx - p.X) >= 0.5 || Math.Abs(cy - p.Y) >= 0.5)
                    ApplyPositionDip(cx, cy);
                CommitPositionSilently(cx, cy);
            }

            private void OnVmPropertyChanged(object sender, PropertyChangedEventArgs e)
            {
                if (_isSyncing || _isDetaching) return;

                if (e.PropertyName == nameof(ChecklistBoardViewModel.IsExpanded))
                {
                    if (_vm.IsExpanded)
                        BringToFrontInLayer();

                    CardSnapManager.OnCardExpandChanged(this, _vm.IsExpanded);
                }
                else if (e.PropertyName == nameof(ChecklistBoardViewModel.Title))
                {
                    if (!_vm.IsExpanded)
                    {
                        _ = _surface.Dispatcher.BeginInvoke(new Action(() => CardSnapManager.OnCardTitleChanged(this)),
                            DispatcherPriority.Background);
                    }
                }
                else if (e.PropertyName == nameof(ChecklistBoardViewModel.IsPinnedOnTop))
                {
                    if (_vm.IsPinnedOnTop)
                    {
                        _isDetaching = true;
                        CardSnapManager.DetachFromGroup(this, animateRemaining: true);
                        ClampAndSync();
                        _surface.PinChangedRequested?.Invoke(_vm);
                    }
                }
                else if (e.PropertyName == nameof(ChecklistBoardViewModel.X) ||
                         e.PropertyName == nameof(ChecklistBoardViewModel.Y))
                {
                    var cur = GetPositionDip();
                    if (Math.Abs(cur.X - _vm.X) >= 0.5 || Math.Abs(cur.Y - _vm.Y) >= 0.5)
                        ApplyPositionDip(_vm.X, _vm.Y);
                }
            }

            public void Detach(bool stopTimers, bool reflowGroup)
            {
                _isDetaching = true;
                _vm.PropertyChanged -= OnVmPropertyChanged;
                _card.ContentAutoFitResized -= OnCardContentAutoFitResized;
                _card.MaxBodyHeightProvider = null;
                CardSnapManager.Unregister(this, reflowGroup: reflowGroup);
                if (stopTimers)
                    _vm.StopTimers();
            }
        }

        private readonly Canvas _canvas = new Canvas { Background = null, ClipToBounds = false };
        private readonly DesktopWindowManager _desktopManager;
        private readonly Dictionary<ChecklistBoardViewModel, DesktopCardHost> _hosts = new();
        private int _topZIndex = 1;
        private bool _isDraggingCard;

        public event Action<ChecklistBoardViewModel> PinChangedRequested;
        public DesktopWindowManager DesktopManager => _desktopManager;

        public DesktopSurfaceWindow()
        {
            Title = "DesktopChecklistSurface";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = null;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            ShowActivated = false;
            FlowDirection = FlowDirection.LeftToRight;

            if (Application.Current?.TryFindResource("AppFontFamily") is FontFamily ff)
            {
                FontFamily = ff;
                TextElement.SetFontFamily(this, ff);
            }

            Content = _canvas;
            SyncBoundsToWorkArea();

            _desktopManager = new DesktopWindowManager(this, isControlBar: false);
            _desktopManager.DisplayChanged += OnDisplayChanged;
            Closed += OnClosed;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _desktopManager.Initialize(rePinAll: false);
        }

        private void OnDisplayChanged()
        {
            SyncBoundsToWorkArea();
            foreach (var h in _hosts.Values.ToList())
                h.ClampAndSync();
        }

        public void SyncBoundsToWorkArea()
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left;
            Top = wa.Top;
            Width = Math.Max(320, wa.Width);
            Height = Math.Max(240, wa.Height);
        }

        public bool ContainsBoard(ChecklistBoardViewModel vm) => vm != null && _hosts.ContainsKey(vm);

        public void AddBoard(ChecklistBoardViewModel vm)
        {
            if (vm == null || _hosts.ContainsKey(vm)) return;

            var card = new BoardCard { DataContext = vm };
            var host = new DesktopCardHost(this, vm, card);
            _hosts[vm] = host;

            card.PreviewMouseLeftButtonDown += (s, e) => BringCardToFront(card);

            var wa = SystemParameters.WorkArea;
            double x = DesktopChecklist.Core.Helpers.Compat.Clamp(vm.X, wa.Left, Math.Max(wa.Left, wa.Right - 120));
            double y = DesktopChecklist.Core.Helpers.Compat.Clamp(vm.Y, wa.Top, Math.Max(wa.Top, wa.Bottom - 60));
            host.ApplyPositionDip(x, y);
            Panel.SetZIndex(card, ++_topZIndex);

            card.Loaded += OnCardLoaded;
            void OnCardLoaded(object s, RoutedEventArgs e)
            {
                card.Loaded -= OnCardLoaded;
                if (_hosts.ContainsKey(vm))
                    CardSnapManager.Register(host);
            }

            _canvas.Children.Add(card);
        }

        public void RemoveBoard(ChecklistBoardViewModel vm, bool stopTimers, bool reflowGroup)
        {
            if (vm == null || !_hosts.TryGetValue(vm, out var host)) return;
            _hosts.Remove(vm);
            host.Detach(stopTimers: stopTimers, reflowGroup: reflowGroup);
            _canvas.Children.Remove(host.Card);
        }

        public void ClearAllBoards(bool stopTimers)
        {
            foreach (var host in _hosts.Values.ToList())
                host.Detach(stopTimers: stopTimers, reflowGroup: false);
            _hosts.Clear();
            _canvas.Children.Clear();
        }

        public void BringCardToFront(BoardCard card)
        {
            if (card == null) return;
            Panel.SetZIndex(card, ++_topZIndex);
        }

        public void BeginCardDrag(ChecklistBoardViewModel vm, UIElement source)
        {
            if (vm == null || source == null || _isDraggingCard) return;
            if (!_hosts.TryGetValue(vm, out var host)) return;

            host.BringToFrontInLayer();
            CardSnapManager.OnDragStart(host);

            NativeMethods.GetCursorPos(out var startCursor);
            var startPos = host.GetPositionDip();
            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            _isDraggingCard = true;
            source.CaptureMouse();

            void OnMove(object s, MouseEventArgs e)
            {
                NativeMethods.GetCursorPos(out var cur);
                double nx = startPos.X + (cur.X - startCursor.X) / scaleX;
                double ny = startPos.Y + (cur.Y - startCursor.Y) / scaleY;
                host.ApplyPositionDip(nx, ny);
                CardSnapManager.OnDragMove(host);
            }

            void End()
            {
                if (!_isDraggingCard) return;
                _isDraggingCard = false;
                source.MouseMove -= OnMove;
                source.MouseLeftButtonUp -= OnUp;
                source.LostMouseCapture -= OnLost;
                if (source.IsMouseCaptured) source.ReleaseMouseCapture();

                bool snapped = CardSnapManager.OnDragEnd(host);
                if (!snapped)
                {
                    host.ClampAndSync();
                    vm.NotifyDataChanged();
                }
            }

            void OnUp(object s, MouseButtonEventArgs e) => End();
            void OnLost(object s, MouseEventArgs e) => End();

            source.MouseMove += OnMove;
            source.MouseLeftButtonUp += OnUp;
            source.LostMouseCapture += OnLost;
        }

        private void OnClosed(object sender, EventArgs e)
        {
            _desktopManager.DisplayChanged -= OnDisplayChanged;
            ClearAllBoards(stopTimers: true);
            _desktopManager.Dispose();
        }
    }
}