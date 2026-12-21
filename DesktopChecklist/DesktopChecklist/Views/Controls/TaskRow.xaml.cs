using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DesktopChecklist.Views.Controls
{
    public partial class TaskRow : UserControl
    {
        public static readonly RoutedEvent StartDragRequestedEvent = EventManager.RegisterRoutedEvent(
            nameof(StartDragRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(TaskRow));

        public event RoutedEventHandler StartDragRequested
        {
            add => AddHandler(StartDragRequestedEvent, value);
            remove => RemoveHandler(StartDragRequestedEvent, value);
        }

        public TaskRow()
        {
            InitializeComponent();
        }

        private void DragHandle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            RaiseEvent(new RoutedEventArgs(StartDragRequestedEvent, this));
        }
    }
}