using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DesktopChecklist.Core.Models;
using DesktopChecklist.Services.Interfaces;

namespace DesktopChecklist.Services.Implementations
{
    public class DesktopExportService : IExportService
    {
        private static readonly Encoding Utf8WithBom = new UTF8Encoding(true);

        public async Task<string> ExportBoardWithDialogAsync(ChecklistBoardModel board)
        {
            if (board == null) return null;

            try
            {
                string rawTitle = string.IsNullOrWhiteSpace(board.Title) ? "Checklist" : board.Title.Trim();
                char[] invalidChars = Path.GetInvalidFileNameChars();
                string safeTitle = new string(rawTitle.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray()).Trim();
                if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "Checklist";

                string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(desktopPath) || !Directory.Exists(desktopPath))
                {
                    desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                }

                string filePath = await DesktopChecklist.Native.NativeDialogHelper.ShowSaveFileDialogAsync(
                    desktopPath,
                    safeTitle,
                    "Text Document (*.txt)|*.txt|All Files (*.*)|*.*",
                    "Save Note / Checklist");

                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return null;
                }

                string content = GenerateBoardContent(board, rawTitle);
                await DesktopChecklist.Core.Helpers.Compat.WriteAllTextAsync(filePath, content, Utf8WithBom);
                return filePath;
            }
            catch
            {
                return null;
            }
        }

        public async Task<string> ExportBoardToDesktopAsync(ChecklistBoardModel board)
        {
            if (board == null) return null;

            return await Task.Run(async () =>
            {
                try
                {
                    string rawTitle = string.IsNullOrWhiteSpace(board.Title) ? "Checklist" : board.Title.Trim();
                    char[] invalidChars = Path.GetInvalidFileNameChars();
                    string safeTitle = new string(rawTitle.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray()).Trim();
                    if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "Checklist";

                    string dateStr = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    string fileName = $"{safeTitle} - {dateStr}.txt";

                    string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    if (string.IsNullOrEmpty(desktopPath) || !Directory.Exists(desktopPath))
                    {
                        desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                    }

                    string filePath = Path.Combine(desktopPath, fileName);
                    string content = GenerateBoardContent(board, rawTitle);

                    await DesktopChecklist.Core.Helpers.Compat.WriteAllTextAsync(filePath, content, Utf8WithBom);
                    return filePath;
                }
                catch
                {
                    return null;
                }
            });
        }

        private string GenerateBoardContent(ChecklistBoardModel board, string rawTitle)
        {
            var sb = new StringBuilder();
            sb.AppendLine(rawTitle);
            sb.AppendLine($"Date: {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}");
            sb.AppendLine(new string('-', 40));
            sb.AppendLine();

            if (board.IsChecklistMode)
            {
                if (board.Tasks != null && board.Tasks.Count > 0)
                {
                    foreach (var task in board.Tasks)
                    {
                        string marker = task.IsDone ? "✔️" : "[ ]";
                        sb.AppendLine($"{marker} {task.Text}");
                    }
                    sb.AppendLine();
                    sb.AppendLine(new string('-', 40));
                    int completed = board.Tasks.Count(t => t.IsDone);
                    int pending = board.Tasks.Count - completed;
                    sb.AppendLine($"Total: {board.Tasks.Count} | Completed: {completed} | Pending: {pending}");
                }
                else
                {
                    sb.AppendLine("(Empty checklist)");
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(board.NoteContent))
                {
                    sb.AppendLine(board.NoteContent);
                }
                else
                {
                    sb.AppendLine("(Empty note)");
                }
            }

            return sb.ToString();
        }
    }
}
