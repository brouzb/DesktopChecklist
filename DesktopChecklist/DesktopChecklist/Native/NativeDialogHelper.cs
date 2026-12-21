using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace DesktopChecklist.Native
{
    public static class NativeDialogHelper
    {
        private static T RunWithOwner<T>(Func<Window, T> show)
        {
            var owner = new Window
            {
                Width = 1,
                Height = 1,
                Left = -10000,
                Top = -10000,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true
            };
            owner.Show();
            owner.Activate();
            try { return show(owner); }
            finally { try { owner.Close(); } catch { } }
        }

        public static Task<string> ShowOpenFolderDialogAsync(string initialDirectory, string title)
        {
            string result = null;
            try
            {
                result = RunWithOwner(owner =>
                {
                    var dialog = new Microsoft.Win32.OpenFolderDialog
                    {
                        Title = title ?? "Select Storage Folder",
                        Multiselect = false
                    };

                    if (!string.IsNullOrEmpty(initialDirectory) && Directory.Exists(initialDirectory))
                        dialog.InitialDirectory = initialDirectory;

                    return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
                });
            }
            catch { }

            return Task.FromResult(result);
        }

        public static Task<string> ShowSaveFileDialogAsync(string initialDirectory, string defaultFileName, string filter, string title)
        {
            string result = null;
            try
            {
                result = RunWithOwner(owner =>
                {
                    var dialog = new Microsoft.Win32.SaveFileDialog
                    {
                        Title = title ?? "Save As",
                        Filter = filter ?? "Text Document (*.txt)|*.txt|All Files (*.*)|*.*",
                        DefaultExt = ".txt",
                        AddExtension = true,
                        FileName = defaultFileName ?? "Note"
                    };

                    if (!string.IsNullOrEmpty(initialDirectory) && Directory.Exists(initialDirectory))
                        dialog.InitialDirectory = initialDirectory;

                    return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
                });
            }
            catch { }

            return Task.FromResult(result);
        }
    }
}