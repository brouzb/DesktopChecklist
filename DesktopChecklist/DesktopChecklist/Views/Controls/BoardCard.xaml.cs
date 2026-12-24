using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
        }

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
            long now = DesktopChecklist.Core.Helpers.Compat.TickCount64;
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
        private void NewTaskInput_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if (e == null || e.DataObject == null) return;

            string pasted = null;
            if (e.DataObject.GetDataPresent(DataFormats.UnicodeText))
                pasted = e.DataObject.GetData(DataFormats.UnicodeText) as string;
            else if (e.DataObject.GetDataPresent(DataFormats.Text))
                pasted = e.DataObject.GetData(DataFormats.Text) as string;

            if (string.IsNullOrEmpty(pasted) || pasted.IndexOfAny(new[] { '\r', '\n' }) < 0)
                return;

            if (DataContext is DesktopChecklist.ViewModels.ChecklistBoardViewModel vm)
            {
                string combined = pasted;
                if (sender is System.Windows.Controls.TextBox tb && !string.IsNullOrEmpty(tb.Text))
                {
                    int start = DesktopChecklist.Core.Helpers.Compat.Clamp(tb.SelectionStart, 0, tb.Text.Length);
                    int len = DesktopChecklist.Core.Helpers.Compat.Clamp(tb.SelectionLength, 0, tb.Text.Length - start);
                    combined = tb.Text.Substring(0, start) + pasted + tb.Text.Substring(start + len);
                }

                e.CancelCommand();
                vm.NewItemText = string.Empty;
                vm.AddTasksFromMultilineText(combined);
            }
        }


        private void NewTaskInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && DataContext is ChecklistBoardViewModel board)
            {
                board.ExecuteAddTask();
                e.Handled = true;
            }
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
                    int col = DesktopChecklist.Core.Helpers.Compat.Clamp(Grid.GetColumn(child), 0, colCount - 1);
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