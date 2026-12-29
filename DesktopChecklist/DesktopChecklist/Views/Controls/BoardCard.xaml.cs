using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopChecklist.Core.Helpers;
using DesktopChecklist.Native;
using DesktopChecklist.ViewModels;

namespace DesktopChecklist.Views.Controls
{
    public partial class BoardCard : UserControl
    {
        private const double BodyTopMargin = 8.0;
        private const double ExpandedChromeHeight = 23.0;   // Padding 10+10 + Border 1.5+1.5
        private const double CollapsedChromeHeight = 17.0;  // Padding 7+7 + Border 1.5+1.5
        private const double MinNoteBodyHeight = 136.0;
        private const double MinChecklistBodyHeight = 148.0;
        private const double StandaloneMaxBodyCap = 420.0;

        private TaskItemViewModel _draggedTask;
        private bool _isDraggingTask;

        private bool _isResizing;
        private NativeMethods.POINT _resizeStartCursor;
        private double _resizeStartWidth;
        private double _resizeStartHeight;
        private long _lastResizeTick;

        private ChecklistBoardViewModel _subscribedVm;
        private bool _hasManualHeight;
        private bool _isExpandAnimating;
        private readonly DispatcherTimer _autoFitTimer;

        public event Action<bool> ContentAutoFitResized;
        public Func<double> MaxBodyHeightProvider { get; set; }

        public BoardCard()
        {
            InitializeComponent();

            TitleTextBox.CommandBindings.Add(
                new CommandBinding(ApplicationCommands.Paste, TitleTextBox_PasteExecuted, AnyTextPaste_CanExecute));
            NewTaskInput.CommandBindings.Add(
                new CommandBinding(ApplicationCommands.Paste, NewTaskInput_PasteExecuted, AnyTextPaste_CanExecute));

            _autoFitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
            _autoFitTimer.Tick += OnAutoFitTimerTick;

            DataContextChanged += OnCardDataContextChanged;
            Loaded += OnCardLoaded;
            Unloaded += OnCardUnloaded;
        }

        private void OnCardLoaded(object sender, RoutedEventArgs e)
        {
            AttachVmSubscriptions(DataContext as ChecklistBoardViewModel);
            SyncInitialExpandVisualState();
        }

        private void OnCardUnloaded(object sender, RoutedEventArgs e)
        {
            _autoFitTimer.Stop();
            DetachVmSubscriptions();
        }

        private void OnCardDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            DetachVmSubscriptions();
            if (IsLoaded)
            {
                AttachVmSubscriptions(e.NewValue as ChecklistBoardViewModel);
                SyncInitialExpandVisualState();
            }
        }

        private void AttachVmSubscriptions(ChecklistBoardViewModel vm)
        {
            if (ReferenceEquals(_subscribedVm, vm)) return;
            DetachVmSubscriptions();
            _subscribedVm = vm;
            if (_subscribedVm != null)
            {
                _subscribedVm.PropertyChanged += OnSubscribedVmPropertyChanged;
                _subscribedVm.Tasks.CollectionChanged += OnSubscribedTasksChanged;
            }
        }

        private void DetachVmSubscriptions()
        {
            if (_subscribedVm != null)
            {
                _subscribedVm.PropertyChanged -= OnSubscribedVmPropertyChanged;
                _subscribedVm.Tasks.CollectionChanged -= OnSubscribedTasksChanged;
                _subscribedVm = null;
            }
        }

        private void OnSubscribedVmPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_subscribedVm == null || !_subscribedVm.IsExpanded || _isExpandAnimating || _isResizing)
                return;

            if (e.PropertyName == nameof(ChecklistBoardViewModel.NoteContent) ||
                e.PropertyName == nameof(ChecklistBoardViewModel.FontSize) ||
                e.PropertyName == nameof(ChecklistBoardViewModel.IsBold) ||
                e.PropertyName == nameof(ChecklistBoardViewModel.IsChecklistMode) ||
                e.PropertyName == nameof(ChecklistBoardViewModel.IsFontSizePopupOpen) ||
                e.PropertyName == nameof(ChecklistBoardViewModel.IsQrOverlayOpen))
            {
                ScheduleAutoFitRefresh();
            }
        }

        private void OnSubscribedTasksChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (_subscribedVm == null || !_subscribedVm.IsExpanded || _isExpandAnimating || _isResizing)
                return;

            ScheduleAutoFitRefresh();
        }

        private void ScheduleAutoFitRefresh()
        {
            _autoFitTimer.Stop();
            _autoFitTimer.Start();
        }

        private void OnAutoFitTimerTick(object sender, EventArgs e)
        {
            _autoFitTimer.Stop();
            if (_subscribedVm == null || !_subscribedVm.IsExpanded || _isExpandAnimating || _isResizing)
                return;

            bool needsOverlayRoom = _subscribedVm.IsQrOverlayOpen || _subscribedVm.IsFontSizePopupOpen;
            if (_hasManualHeight && !needsOverlayRoom)
                return;

            double budget = ResolveEffectiveMaxBodyHeight(null);
            double ideal = CalculateAutoFitBodyHeight(budget);
            if (_hasManualHeight && needsOverlayRoom)
                ideal = Math.Max(_subscribedVm.Height, ideal);

            if (Math.Abs(ideal - _subscribedVm.Height) >= 6.0)
            {
                _subscribedVm.SetHeightSilently(ideal);
                ContentAutoFitResized?.Invoke(true);
            }
        }

        public void SyncInitialExpandVisualState()
        {
            if (_isExpandAnimating || BodyClipHost == null) return;
            bool expanded = DataContext is ChecklistBoardViewModel vm && vm.IsExpanded;

            CardRootBorder?.ClearValue(WidthProperty);
            if (expanded)
            {
                BodyClipHost.Visibility = Visibility.Visible;
                BodyClipHost.ClearValue(HeightProperty);
                BodyClipHost.Opacity = 1.0;
            }
            else
            {
                BodyClipHost.Visibility = Visibility.Collapsed;
                BodyClipHost.Height = 0.0;
                BodyClipHost.Opacity = 0.0;
            }
        }

        public double GetExpectedTotalHeight()
        {
            double headerH = HeaderGrid != null && HeaderGrid.ActualHeight >= 20 ? HeaderGrid.ActualHeight : 26.0;
            if (DataContext is ChecklistBoardViewModel vm && vm.IsExpanded)
                return Math.Ceiling(headerH + ExpandedChromeHeight + BodyTopMargin + vm.Height);
            return Math.Ceiling(headerH + CollapsedChromeHeight);
        }

        private double ResolveEffectiveMaxBodyHeight(double? explicitBudget)
        {
            double standaloneMax = Math.Min(StandaloneMaxBodyCap, Math.Max(220.0, SystemParameters.WorkArea.Height * 0.50));
            if (explicitBudget.HasValue && !double.IsNaN(explicitBudget.Value) && explicitBudget.Value > 0)
                return Compat.Clamp(explicitBudget.Value, MinChecklistBodyHeight, standaloneMax);

            if (MaxBodyHeightProvider != null)
            {
                double provided = MaxBodyHeightProvider();
                if (!double.IsNaN(provided) && provided > 0)
                    return Compat.Clamp(provided, MinChecklistBodyHeight, standaloneMax);
            }

            return standaloneMax;
        }

        public double CalculateAutoFitBodyHeight(double? maxBodyBudget = null)
        {
            if (DataContext is not ChecklistBoardViewModel vm) return MinNoteBodyHeight;

            var dpi = VisualTreeHelper.GetDpi(this);
            double pixelsPerDip = dpi.PixelsPerDip > 0 ? dpi.PixelsPerDip : 1.0;
            var fontFamily = NoteEditor?.FontFamily ?? FontFamily ?? new FontFamily("Segoe UI");
            double fontSize = Compat.Clamp(vm.FontSize, 10.0, 32.0);
            double cardWidth = Compat.Clamp(vm.Width, 240.0, 760.0);

            double toolbarH = 28.0;
            if (BottomToolbarGrid != null && BottomToolbarGrid.ActualHeight >= 22 && BottomToolbarGrid.ActualHeight <= 90)
                toolbarH = BottomToolbarGrid.ActualHeight;
            else if (cardWidth < 290)
                toolbarH = 54.0;

            double maxBodyH = ResolveEffectiveMaxBodyHeight(maxBodyBudget);
            double bodyH;

            if (vm.IsChecklistMode)
            {
                double taskTextWidth = Math.Max(100.0, cardWidth - 122.0);
                var weight = vm.IsBold ? FontWeights.Bold : FontWeights.Normal;
                var typeface = new Typeface(fontFamily, FontStyles.Normal, weight, FontStretches.Normal);
                double singleLine = Math.Ceiling(fontSize * 1.55);

                double tasksTotalH = 0.0;
                if (vm.Tasks.Count == 0)
                {
                    tasksTotalH = 38.0;
                }
                else
                {
                    for (int i = 0; i < vm.Tasks.Count; i++)
                    {
                        string t = vm.Tasks[i]?.Text ?? string.Empty;
                        double textH = singleLine;
                        if (!string.IsNullOrEmpty(t))
                        {
                            var dir = ChecklistBoardViewModel.DetectFirstStrongDirection(t, vm.EffectiveFlowDirection);
                            var ft = new FormattedText(t, CultureInfo.CurrentUICulture, dir, typeface, fontSize, Brushes.Black, pixelsPerDip)
                            {
                                MaxTextWidth = taskTextWidth
                            };
                            textH = Math.Max(singleLine, ft.Height * 1.05);
                        }
                        tasksTotalH += Math.Ceiling(textH + 22.0);
                    }
                    tasksTotalH += 4.0;
                }

                bodyH = 42.0 + tasksTotalH + 8.0 + toolbarH + 8.0;
                double minH = Math.Min(MinChecklistBodyHeight, maxBodyH);
                bodyH = Compat.Clamp(Math.Ceiling(bodyH), minH, maxBodyH);
            }
            else
            {
                double textWrapWidth = Math.Max(130.0, cardWidth - 54.0);
                string content = vm.NoteContent ?? string.Empty;
                bool hasMarkdownBold = content.IndexOf("**", StringComparison.Ordinal) >= 0;
                var weight = (vm.IsBold || hasMarkdownBold) ? FontWeights.Bold : FontWeights.Normal;
                var typeface = new Typeface(fontFamily, FontStyles.Normal, weight, FontStretches.Normal);
                double singleLine = Math.Ceiling(fontSize * 1.62);

                double textTotalH = 0.0;
                if (string.IsNullOrEmpty(content))
                {
                    textTotalH = singleLine * 2.0;
                }
                else
                {
                    string[] lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i];
                        if (hasMarkdownBold && line.IndexOf("**", StringComparison.Ordinal) >= 0)
                            line = line.Replace("**", string.Empty);

                        if (string.IsNullOrEmpty(line))
                        {
                            textTotalH += singleLine;
                        }
                        else
                        {
                            var dir = ChecklistBoardViewModel.DetectFirstStrongDirection(line, vm.EffectiveFlowDirection);
                            var ft = new FormattedText(line, CultureInfo.CurrentUICulture, dir, typeface, fontSize, Brushes.Black, pixelsPerDip)
                            {
                                MaxTextWidth = textWrapWidth
                            };
                            textTotalH += Math.Max(singleLine, ft.Height * 1.08);
                        }
                    }
                }

                bodyH = textTotalH + 24.0 + 8.0 + toolbarH + 8.0;
                double minH = Math.Min(MinNoteBodyHeight, maxBodyH);
                bodyH = Compat.Clamp(Math.Ceiling(bodyH), minH, maxBodyH);
            }

            if (vm.IsQrOverlayOpen)
                bodyH = Math.Max(bodyH, Math.Min(270.0, Math.Max(maxBodyH, 230.0)));
            else if (vm.IsFontSizePopupOpen)
                bodyH = Math.Max(bodyH, 148.0);

            return Math.Ceiling(bodyH);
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
            _autoFitTimer.Stop();
            _isExpandAnimating = true;

            var vm = DataContext as ChecklistBoardViewModel;
            double headerH = HeaderGrid != null && HeaderGrid.ActualHeight >= 20 ? HeaderGrid.ActualHeight : 26.0;

            if (isExpanding)
            {
                _hasManualHeight = false;

                double resolvedTargetW = vm != null ? vm.Width : 320.0;
                if (!double.IsNaN(targetCollapsedWidth) && targetCollapsedWidth >= 140 && resolvedTargetW < targetCollapsedWidth)
                {
                    resolvedTargetW = targetCollapsedWidth;
                    vm?.SetSizeSilently(resolvedTargetW, vm.Height);
                }

                double idealBodyH = CalculateAutoFitBodyHeight(maxBodyHeightBudget);
                vm?.SetHeightSilently(idealBodyH);

                double currentW = CardRootBorder != null && CardRootBorder.ActualWidth > 60
                    ? CardRootBorder.ActualWidth
                    : (vm != null && !double.IsNaN(vm.CollapsedSyncedWidth) ? vm.CollapsedSyncedWidth : MeasureNaturalCollapsedWidth());

                startWidth = currentW;
                targetWidth = resolvedTargetW;
                startBodyClipHeight = BodyClipHost != null && BodyClipHost.Visibility == Visibility.Visible && !double.IsNaN(BodyClipHost.Height)
                    ? BodyClipHost.Height
                    : (BodyClipHost != null && BodyClipHost.Visibility == Visibility.Visible ? BodyClipHost.ActualHeight : 0.0);
                targetBodyClipHeight = idealBodyH + BodyTopMargin;
                targetTotalHeight = Math.Ceiling(headerH + ExpandedChromeHeight + targetBodyClipHeight);

                if (BodyClipHost != null)
                {
                    BodyClipHost.Visibility = Visibility.Visible;
                    BodyClipHost.Height = startBodyClipHeight;
                    if (startBodyClipHeight <= 1.0)
                        BodyClipHost.Opacity = 0.0;
                }
                if (CardRootBorder != null)
                    CardRootBorder.Width = startWidth;
            }
            else
            {
                double currentW = CardRootBorder != null && CardRootBorder.ActualWidth > 60
                    ? CardRootBorder.ActualWidth
                    : (vm != null ? vm.Width : 320.0);

                double collapsedW = !double.IsNaN(targetCollapsedWidth) && targetCollapsedWidth >= 90
                    ? targetCollapsedWidth
                    : (vm != null && !double.IsNaN(vm.CollapsedSyncedWidth) ? vm.CollapsedSyncedWidth : MeasureNaturalCollapsedWidth());

                startWidth = currentW;
                targetWidth = collapsedW;

                double currentClipH = 0.0;
                if (BodyClipHost != null && BodyClipHost.Visibility == Visibility.Visible)
                {
                    currentClipH = !double.IsNaN(BodyClipHost.Height) && BodyClipHost.Height > 0
                        ? BodyClipHost.Height
                        : BodyClipHost.ActualHeight;
                }
                if (currentClipH <= 1.0 && vm != null)
                    currentClipH = vm.Height + BodyTopMargin;

                startBodyClipHeight = currentClipH;
                targetBodyClipHeight = 0.0;
                targetTotalHeight = Math.Ceiling(headerH + CollapsedChromeHeight);

                if (BodyClipHost != null)
                {
                    BodyClipHost.Visibility = Visibility.Visible;
                    BodyClipHost.Height = startBodyClipHeight;
                }
                if (CardRootBorder != null)
                    CardRootBorder.Width = startWidth;
            }
        }

        public void ApplyExpandAnimationFrame(double cardWidth, double bodyClipHeight, double bodyOpacity)
        {
            if (CardRootBorder != null && cardWidth >= 90)
                CardRootBorder.Width = cardWidth;

            if (BodyClipHost != null)
            {
                BodyClipHost.Height = Math.Max(0.0, bodyClipHeight);
                BodyClipHost.Opacity = Compat.Clamp(bodyOpacity, 0.0, 1.0);
            }
        }

        public void FinishExpandAnimation(bool isExpanded)
        {
            _isExpandAnimating = false;
            CardRootBorder?.ClearValue(WidthProperty);

            if (BodyClipHost != null)
            {
                if (isExpanded)
                {
                    BodyClipHost.Visibility = Visibility.Visible;
                    BodyClipHost.ClearValue(HeightProperty);
                    BodyClipHost.Opacity = 1.0;
                }
                else
                {
                    BodyClipHost.Visibility = Visibility.Collapsed;
                    BodyClipHost.Height = 0.0;
                    BodyClipHost.Opacity = 0.0;
                }
            }
        }

        private void AnyTextPaste_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            bool readOnly = sender is TextBox tb && tb.IsReadOnly;
            e.CanExecute = !readOnly;
            e.Handled = true;
        }

        // ─────────────── Title: Enter -> Body, Esc -> Blur, Single-Line Paste ───────────────

        private void TitleTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key effectiveKey = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
            var mods = Keyboard.Modifiers;

            if (effectiveKey == Key.Enter || effectiveKey == Key.Return)
            {
                e.Handled = true;
                TrimTitleSilently();
                FocusCardContentArea();
                return;
            }

            if (effectiveKey == Key.Escape)
            {
                e.Handled = true;
                TrimTitleSilently();
                Keyboard.ClearFocus();
                return;
            }

            bool isCtrlShift = (mods & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift) &&
                               (mods & (ModifierKeys.Alt | ModifierKeys.Windows)) == ModifierKeys.None;
            if (isCtrlShift && effectiveKey == Key.V)
            {
                e.Handled = true;
                try { PasteSingleLineIntoTextBox(TitleTextBox, Clipboard.GetDataObject()); } catch { }
            }
        }

        private void TitleTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            TrimTitleSilently();
        }

        private void TrimTitleSilently()
        {
            if (TitleTextBox == null) return;
            string current = TitleTextBox.Text ?? string.Empty;
            string sanitized = ClipboardTextHelper.SanitizeSingleLine(current);
            if (!string.Equals(current, sanitized, StringComparison.Ordinal))
            {
                TitleTextBox.Text = sanitized;
            }
        }

        private void FocusCardContentArea()
        {
            if (DataContext is not ChecklistBoardViewModel board) return;

            if (!board.IsExpanded)
                board.IsExpanded = true;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (board.IsChecklistMode)
                {
                    if (NewTaskInput != null)
                    {
                        NewTaskInput.Focus();
                        Keyboard.Focus(NewTaskInput);
                        NewTaskInput.CaretIndex = NewTaskInput.Text?.Length ?? 0;
                    }
                }
                else
                {
                    if (NoteEditor != null)
                    {
                        NoteEditor.Focus();
                        Keyboard.Focus(NoteEditor);
                        if (NoteEditor.Document != null)
                            NoteEditor.CaretPosition = NoteEditor.Document.ContentEnd;
                        NoteEditor.ScrollToEnd();
                    }
                }
            }), DispatcherPriority.Input);
        }

        private void TitleTextBox_PasteExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            e.Handled = true;
            try { PasteSingleLineIntoTextBox(TitleTextBox, Clipboard.GetDataObject()); } catch { }
        }

        private void TitleTextBox_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if (e == null) return;
            e.CancelCommand();
            PasteSingleLineIntoTextBox(TitleTextBox, e.DataObject);
        }

        private static void PasteSingleLineIntoTextBox(TextBox tb, IDataObject dataObject)
        {
            if (tb == null || tb.IsReadOnly) return;
            if (!ClipboardTextHelper.TryExtractSingleLineText(dataObject, out string clean) ||
                string.IsNullOrEmpty(clean))
                return;

            string current = tb.Text ?? string.Empty;
            int start = Compat.Clamp(tb.SelectionStart, 0, current.Length);
            int len = Compat.Clamp(tb.SelectionLength, 0, current.Length - start);

            string before = current.Substring(0, start);
            string after = current.Substring(start + len);
            string updated = before + clean + after;

            tb.Text = updated;
            tb.CaretIndex = Math.Min(updated.Length, start + clean.Length);
            tb.SelectionLength = 0;
        }

        // ─────────────── Checklist New Task Input: Enter & Clean Rich/Multiline Paste ───────────────

        private void NewTaskInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key effectiveKey = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
            var mods = Keyboard.Modifiers;

            if ((effectiveKey == Key.Enter || effectiveKey == Key.Return) &&
                DataContext is ChecklistBoardViewModel board)
            {
                board.ExecuteAddTask();
                e.Handled = true;
                return;
            }

            bool isCtrlShift = (mods & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift) &&
                               (mods & (ModifierKeys.Alt | ModifierKeys.Windows)) == ModifierKeys.None;
            if (isCtrlShift && effectiveKey == Key.V)
            {
                e.Handled = true;
                try { HandleNewTaskPaste(Clipboard.GetDataObject()); } catch { }
            }
        }

        private void NewTaskInput_PasteExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            e.Handled = true;
            try { HandleNewTaskPaste(Clipboard.GetDataObject()); } catch { }
        }

        private void NewTaskInput_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if (e == null) return;
            e.CancelCommand();
            HandleNewTaskPaste(e.DataObject);
        }

        private void HandleNewTaskPaste(IDataObject dataObject)
        {
            if (NewTaskInput == null || NewTaskInput.IsReadOnly) return;
            if (!ClipboardTextHelper.TryExtractMultilineText(dataObject, out string clean) ||
                string.IsNullOrEmpty(clean))
                return;

            if (clean.IndexOf('\n') >= 0 && DataContext is ChecklistBoardViewModel vm)
            {
                string current = NewTaskInput.Text ?? string.Empty;
                int start = Compat.Clamp(NewTaskInput.SelectionStart, 0, current.Length);
                int len = Compat.Clamp(NewTaskInput.SelectionLength, 0, current.Length - start);
                string combined = current.Substring(0, start) + clean + current.Substring(start + len);

                vm.NewItemText = string.Empty;
                vm.AddTasksFromMultilineText(combined);
                return;
            }

            string single = ClipboardTextHelper.SanitizeSingleLine(clean);
            if (string.IsNullOrEmpty(single)) return;

            string txt = NewTaskInput.Text ?? string.Empty;
            int s = Compat.Clamp(NewTaskInput.SelectionStart, 0, txt.Length);
            int l = Compat.Clamp(NewTaskInput.SelectionLength, 0, txt.Length - s);
            string next = txt.Substring(0, s) + single + txt.Substring(s + l);

            NewTaskInput.Text = next;
            NewTaskInput.CaretIndex = Math.Min(next.Length, s + single.Length);
            NewTaskInput.SelectionLength = 0;
        }

        // ─────────────── Drag, Resize & Card Actions ───────────────

        private void MoveGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            e.Handled = true;
            var hostWin = Window.GetWindow(this);
            if (hostWin is BoardWindow bw)
                bw.BeginNativeDrag(sender as UIElement);
            else if (hostWin is DesktopSurfaceWindow dsw && DataContext is ChecklistBoardViewModel vm)
                dsw.BeginCardDrag(vm, sender as UIElement);
        }

        private void ResizeGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (DataContext is not ChecklistBoardViewModel board) return;
            if (sender is not UIElement grip) return;

            e.Handled = true;
            NativeMethods.GetCursorPos(out _resizeStartCursor);
            _resizeStartWidth = board.Width;
            _resizeStartHeight = board.Height;
            _isResizing = true;
            _hasManualHeight = true;
            grip.CaptureMouse();
        }

        private void ResizeGrip_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isResizing || DataContext is not ChecklistBoardViewModel board) return;
            long now = Compat.TickCount64;
            if (now - _lastResizeTick < 16) return;
            _lastResizeTick = now;

            NativeMethods.GetCursorPos(out var cur);
            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
            board.SetSizeSilently(
                _resizeStartWidth + (cur.X - _resizeStartCursor.X) / scaleX,
                _resizeStartHeight + (cur.Y - _resizeStartCursor.Y) / scaleY);
            ContentAutoFitResized?.Invoke(false);
        }

        private void ResizeGrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isResizing) return;
            _isResizing = false;
            if (sender is UIElement grip && grip.IsMouseCaptured) grip.ReleaseMouseCapture();
            ContentAutoFitResized?.Invoke(true);
            if (DataContext is ChecklistBoardViewModel board) board.NotifyDataChanged();
        }

        private async void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is ChecklistBoardViewModel board)
            {
                bool saved = await board.ExecuteExportAsync();
                if (saved && ExportIcon != null)
                {
                    ExportIcon.Text = "✓ Saved";
                    ExportIcon.Foreground = new SolidColorBrush(Color.FromRgb(24, 138, 54));
                    await Task.Delay(1200);
                    ExportIcon.Text = "Save";
                    ExportIcon.Foreground = new SolidColorBrush(Color.FromRgb(20, 20, 22));
                }
            }
        }

        private void ColorButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is ChecklistBoardViewModel board)
            {
                board.ResetColorCommand.Execute(null);
                e.Handled = true;
            }
        }

        private async void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is ChecklistBoardViewModel board)
            {
                board.ExecuteCopyContent();
                if (CopyButtonText != null)
                {
                    CopyButtonText.Text = "✓ Copied";
                    CopyButtonText.Foreground = new SolidColorBrush(Color.FromRgb(24, 138, 54));
                    await Task.Delay(1200);
                    CopyButtonText.Text = "Copy";
                    CopyButtonText.Foreground = new SolidColorBrush(Color.FromRgb(20, 20, 22));
                }
            }
        }

        private void NoteTextBox_SelectionChanged(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox tb && DataContext is ChecklistBoardViewModel board)
                board.UpdateSelectionStats(tb.SelectedText);
        }

        private void NoteTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (DataContext is ChecklistBoardViewModel board)
                board.UpdateSelectionStats(null);
        }

        private void QrImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (DataContext is ChecklistBoardViewModel board)
            {
                board.ExtendQrTimeCommand.Execute(null);
                e.Handled = true;
            }
        }

        private void FontSliderToggle_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (DataContext is ChecklistBoardViewModel board)
            {
                board.FontSize += e.Delta > 0 ? 1 : -1;
                e.Handled = true;
            }
        }

        private void TaskRow_StartDragRequested(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is FrameworkElement el && el.DataContext is TaskItemViewModel item)
            {
                _draggedTask = item;
                _isDraggingTask = true;
                _draggedTask.IsBeingDragged = true;
                TasksListBox.CaptureMouse();
                e.Handled = true;
            }
        }

        private void TasksListBox_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDraggingTask || _draggedTask == null || DataContext is not ChecklistBoardViewModel board) return;
            var hit = VisualTreeHelper.HitTest(TasksListBox, e.GetPosition(TasksListBox));
            if (hit?.VisualHit is DependencyObject depObj)
            {
                var targetRow = FindVisualParent<TaskRow>(depObj);
                if (targetRow?.DataContext is TaskItemViewModel targetItem && !ReferenceEquals(targetItem, _draggedTask))
                {
                    int oldIndex = board.Tasks.IndexOf(_draggedTask);
                    int newIndex = board.Tasks.IndexOf(targetItem);
                    if (oldIndex >= 0 && newIndex >= 0 && oldIndex != newIndex)
                        board.Tasks.Move(oldIndex, newIndex);
                }
            }
        }

        private void TasksListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDraggingTask) return;
            _isDraggingTask = false;
            TasksListBox.ReleaseMouseCapture();
            if (_draggedTask != null) { _draggedTask.IsBeingDragged = false; _draggedTask = null; }
            if (DataContext is ChecklistBoardViewModel board) board.NotifyDataChanged();
        }

        public double MeasureNaturalCollapsedWidth()
        {
            if (DataContext is ChecklistBoardViewModel vm)
            {
                string title = vm.FirstWordTitle ?? string.Empty;
                var dpi = VisualTreeHelper.GetDpi(this);
                double pixelsPerDip = dpi.PixelsPerDip > 0 ? dpi.PixelsPerDip : 1.0;
                var fontFamily = FontFamily ?? new FontFamily("Segoe UI");
                var typeface = new Typeface(fontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

                double titleWidth = 28.0;
                if (!string.IsNullOrEmpty(title))
                {
                    var ft = new FormattedText(
                        title,
                        CultureInfo.CurrentUICulture,
                        vm.TitleFlowDirection,
                        typeface,
                        13.5,
                        Brushes.Black,
                        pixelsPerDip);
                    titleWidth = Math.Ceiling(ft.WidthIncludingTrailingWhitespace);
                }

                // Collapsed chrome: Border/Padding (19) + Move(29) + Expand(28) + Copy(29) + TitleMargins(11) + Pin(28) + Cushion(6) = 150
                return Math.Ceiling(150.0 + titleWidth);
            }
            return ActualWidth > 120 ? ActualWidth : 170;
        }

        private static T FindVisualParent<T>(DependencyObject child) where T : DependencyObject
        {
            while (child != null)
            {
                if (child is T match) return match;
                child = VisualTreeHelper.GetParent(child);
            }
            return null;
        }
    }
}