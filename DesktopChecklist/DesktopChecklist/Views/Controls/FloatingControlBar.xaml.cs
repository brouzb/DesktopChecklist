using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DesktopChecklist.Views.Controls
{
    public partial class FloatingControlBar : UserControl
    {
        public FloatingControlBar()
        {
            InitializeComponent();
        }

        private void MoveGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            e.Handled = true;
            if (Window.GetWindow(this) is MainWindow mainWin)
                mainWin.BeginNativeDrag(sender as UIElement);
        }
    }
}