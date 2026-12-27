using System;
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
        private TaskItemViewModel _draggedTask;
        private bool _isDraggingTask;

        private bool _isResizing;
        private NativeMethods.POINT _resizeStartCursor;
        private double _resizeStartWidth;
        private double _resizeStartHeight;
        private long _lastResizeTick;

        public BoardCard()
        {
            InitializeComponent();

            TitleTextBox.CommandBindings.Add(
                new CommandBinding(ApplicationCommands.Paste, TitleTextBox_PasteExecuted, AnyTextPaste_CanExecute));
            NewTaskInput.CommandBindings.Add(
                new CommandBinding(ApplicationCommands.Paste, NewTaskInput_PasteExecuted, AnyTextPaste_CanExecute));
        }

        private void AnyTextPaste_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            bool readOnly = sender is TextBox tb && tb.IsReadOnly;
            e.CanExecute = !readOnly && ClipboardTextHelper.HasAnyText(null);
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
        }

        private void ResizeGrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isResizing) return;
            _isResizing = false;
            if (sender is UIElement grip && grip.IsMouseCaptured) grip.ReleaseMouseCapture();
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
            if (CardRootBorder?.Child is Grid rootGrid &&
                rootGrid.Children.Count > 0 &&
                rootGrid.Children[0] is Grid headerGrid)
            {
                int colCount = Math.Max(1, headerGrid.ColumnDefinitions.Count);
                double[] colWidths = new double[colCount];
                foreach (UIElement child in headerGrid.Children)
                {
                    if (child.Visibility != Visibility.Visible) continue;
                    int col = Compat.Clamp(Grid.GetColumn(child), 0, colCount - 1);
                    child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    if (child.DesiredSize.Width > colWidths[col])
                        colWidths[col] = child.DesiredSize.Width;
                }
                headerGrid.InvalidateMeasure();

                double sum = CardRootBorder.Padding.Left + CardRootBorder.Padding.Right +
                             CardRootBorder.BorderThickness.Left + CardRootBorder.BorderThickness.Right;
                for (int i = 0; i < colCount; i++) sum += colWidths[i];
                if (sum >= 90) return Math.Ceiling(sum) + 2;
            }
            return ActualWidth > 90 ? ActualWidth : 160;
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