using System.Windows;
using System.Windows.Input;
using DesktopChecklist.ViewModels;

namespace DesktopChecklist.Views
{
    public partial class DeleteDialogWindow : Window
    {
        public DeleteDialogWindow(MainViewModel vm)
        {
            InitializeComponent();
            DataContext = vm;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            if (e.Key == Key.Escape) { vm.CancelDeleteCommand.Execute(null); e.Handled = true; }
            else if (e.Key == Key.Enter) { vm.ConfirmDeleteCommand.Execute(null); e.Handled = true; }
        }
    }
}