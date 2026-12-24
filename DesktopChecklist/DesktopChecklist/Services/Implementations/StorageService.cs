using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DesktopChecklist.Core.Helpers;
using DesktopChecklist.Core.Models;
using DesktopChecklist.Services.Interfaces;

namespace DesktopChecklist.Services.Implementations
{
    public class StorageService : IStorageService
    {
        public const int MaxTxtImportCount = 250;
        private const long MaxTxtImportBytes = 200 * 1024;

        private string _storageFolder;
        private string _backupFilePath;
        private bool _hasConfiguredFolder;
        private readonly SemaphoreSlim _fileLock = new SemaphoreSlim(1, 1);
        private readonly JsonSerializerOptions _jsonOptions;
        private readonly string _settingsFilePath;
        private Dictionary<string, string> _lastLoadedBoardFileNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string StorageFolder => _storageFolder;
        public string BackupFilePath => _backupFilePath;
        public bool HasConfiguredFolder => _hasConfiguredFolder && !string.IsNullOrWhiteSpace(_storageFolder) && Directory.Exists(_storageFolder);
        public IReadOnlyDictionary<string, string> LastLoadedBoardFileNames => _lastLoadedBoardFileNames;
        public bool LastLoadMigratedFromJson { get; private set; }

        public StorageService()
        {
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DesktopChecklist");

            try { Directory.CreateDirectory(appDataDir); } catch { }
            _settingsFilePath = Path.Combine(appDataDir, "settings.json");

            _jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNameCaseInsensitive = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };

            LoadSettings();
        }

        private void LoadSettings()
        {
            try
            {
                if (File.Exists(_settingsFilePath))
                {
                    string json = File.ReadAllText(_settingsFilePath);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("StorageFolder", out var prop))
                    {
                        string folder = prop.GetString();
                        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                        {
                            _storageFolder = folder;
                            _backupFilePath = Path.Combine(_storageFolder, "checklist_boards_backup.json");
                            _hasConfiguredFolder = true;
                            return;
                        }
                    }
                }
            }
            catch { }

            _hasConfiguredFolder = false;
            _storageFolder = null;
            _backupFilePath = null;
        }

        public void SetStorageFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return;
            try { Directory.CreateDirectory(folderPath); } catch { }

            _storageFolder = folderPath;
            _backupFilePath = Path.Combine(_storageFolder, "checklist_boards_backup.json");
            _hasConfiguredFolder = true;

            try
            {
                string dir = Path.GetDirectoryName(_settingsFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(new { StorageFolder = _storageFolder }, _jsonOptions);
                AtomicFileWriter.WriteText(_settingsFilePath, json, keepBackup: true);
            }
            catch { }
        }

        public async Task<AppStateModel> LoadStateAsync()
        {
            if (!HasConfiguredFolder || string.IsNullOrEmpty(_storageFolder))
                return new AppStateModel();

            return await LoadStateFromFolderAsync(_storageFolder);
        }

        public async Task<AppStateModel> LoadStateFromFolderAsync(string folderPath)
        {
            _lastLoadedBoardFileNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            LastLoadMigratedFromJson = false;

            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return new AppStateModel();

            AppStateModel metaState = null;
            string backupPath = Path.Combine(folderPath, "checklist_boards_backup.json");
            if (File.Exists(backupPath))
            {
                await _fileLock.WaitAsync();
                try
                {
                    foreach (string candidate in new[] { backupPath, backupPath + ".bak" })
                    {
                        if (!File.Exists(candidate)) continue;
                        try
                        {
                            string json = await DesktopChecklist.Core.Helpers.Compat.ReadAllTextAsync(candidate);
                            var parsed = JsonSerializer.Deserialize<AppStateModel>(json, _jsonOptions);
                            if (parsed != null) { metaState = parsed; break; }
                        }
                        catch { }
                    }
                }
                catch { }
                finally { _fileLock.Release(); }
            }

            var scannedFiles = await ScanTxtFilesInFolderAsync(folderPath);

            if (scannedFiles.Count == 0 && metaState?.Boards != null && metaState.Boards.Count > 0)
            {
                LastLoadMigratedFromJson = true;
                var computed = LiveTextSyncService.ComputeBoardFileNames(metaState.Boards);
                foreach (var kv in computed)
                    _lastLoadedBoardFileNames[kv.Key] = kv.Value;
                return metaState;
            }

            var metaByFileName = new Dictionary<string, ChecklistBoardModel>(StringComparer.OrdinalIgnoreCase);
            if (metaState?.Boards != null && metaState.Boards.Count > 0)
            {
                var computedMetaNames = LiveTextSyncService.ComputeBoardFileNames(metaState.Boards);
                foreach (var b in metaState.Boards)
                {
                    if (b == null) continue;
                    if (!string.IsNullOrEmpty(b.Id) && computedMetaNames.TryGetValue(b.Id, out string fname))
                    {
                        metaByFileName[fname] = b;
                    }
                }
            }

            var finalBoards = new List<ChecklistBoardModel>();
            int newCardIndex = 0;

            foreach (var kv in scannedFiles)
            {
                string fileNameWithExt = kv.Key;
                ChecklistBoardModel txtBoard = kv.Value;

                if (metaByFileName.TryGetValue(fileNameWithExt, out var meta))
                {
                    string fileBase = Path.GetFileNameWithoutExtension(fileNameWithExt);
                    string resolvedTitle = (!string.IsNullOrWhiteSpace(meta.Title) &&
                                            string.Equals(LiveTextSyncService.SanitizeTitle(meta.Title), fileBase, StringComparison.OrdinalIgnoreCase))
                        ? meta.Title
                        : txtBoard.Title;

                    var merged = new ChecklistBoardModel
                    {
                        Id = string.IsNullOrEmpty(meta.Id) ? Guid.NewGuid().ToString("N") : meta.Id,
                        Title = resolvedTitle,
                        X = meta.X,
                        Y = meta.Y,
                        Width = meta.Width >= 220 ? meta.Width : 320,
                        Height = meta.Height >= 160 ? meta.Height : 360,
                        IsExpanded = meta.IsExpanded,
                        IsMiniCollapsed = meta.IsMiniCollapsed,
                        IsChecklistMode = txtBoard.IsChecklistMode,
                        IsPinnedOnTop = meta.IsPinnedOnTop,
                        NoteContent = txtBoard.NoteContent,
                        BoardColor = string.IsNullOrEmpty(meta.BoardColor) ? Themes.ColorPalettes.GetRandomPastelHex() : meta.BoardColor,
                        FontSize = meta.FontSize >= 10 && meta.FontSize <= 32 ? meta.FontSize : 15,
                        IsBold = meta.IsBold,
                        TextDirection = "AUTO",
                        Tasks = txtBoard.Tasks
                    };

                    finalBoards.Add(merged);
                    _lastLoadedBoardFileNames[merged.Id] = fileNameWithExt;
                }
                else
                {
                    int col = newCardIndex / 5;
                    int row = newCardIndex % 5;
                    txtBoard.X = 60 + (col % 3) * 340 + row * 22;
                    txtBoard.Y = 90 + row * 48;
                    newCardIndex++;

                    finalBoards.Add(txtBoard);
                    _lastLoadedBoardFileNames[txtBoard.Id] = fileNameWithExt;
                }
            }

            return new AppStateModel
            {
                Boards = finalBoards,
                IsHidden = metaState?.IsHidden ?? false,
                UseLiquidGlass = false,
                FontSize = 15,
                ControlBarX = metaState != null && metaState.ControlBarX >= 0 ? metaState.ControlBarX : 30,
                ControlBarY = metaState != null && metaState.ControlBarY >= 0 ? metaState.ControlBarY : 25
            };
        }

        public async Task<Dictionary<string, ChecklistBoardModel>> ScanTxtFilesInFolderAsync(string folderPath)
        {
            var result = new Dictionary<string, ChecklistBoardModel>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return result;

            try
            {
                var txtFiles = await Task.Run(() =>
                    Directory.GetFiles(folderPath, "*.txt")
                        .Where(f =>
                        {
                            try
                            {
                                string name = Path.GetFileName(f);
                                if (string.IsNullOrWhiteSpace(name) || name.StartsWith(".", StringComparison.Ordinal))
                                    return false;
                                var fi = new FileInfo(f);
                                return fi.Length <= MaxTxtImportBytes && (fi.Attributes & FileAttributes.Hidden) == 0;
                            }
                            catch { return false; }
                        })
                        .OrderBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
                        .Take(MaxTxtImportCount)
                        .ToArray());

                for (int i = 0; i < txtFiles.Length; i++)
                {
                    string filePath = txtFiles[i];
                    var board = await ParseTxtFileToBoardAsync(filePath, i);
                    if (board != null)
                    {
                        result[Path.GetFileName(filePath)] = board;
                    }
                }
            }
            catch { }

            return result;
        }


        private static async Task<string[]> ReadAllLinesWithRetryAsync(string filePath)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                    var lines = new List<string>();
                    string line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        lines.Add(line);
                    }
                    return lines.ToArray();
                }
                catch (IOException) when (attempt < 3)
                {
                    await Task.Delay(120);
                }
                catch
                {
                    return null;
                }
            }
            return null;
        }

        public static async Task<ChecklistBoardModel> ParseTxtFileToBoardAsync(string filePath, int index)
        {
            string fileName = Path.GetFileNameWithoutExtension(filePath);
            string[] lines = await ReadAllLinesWithRetryAsync(filePath);
            if (lines == null) return null;

            string title = fileName;
            int startIndex = 0;

            if (lines.Length >= 3 &&
                lines[0].Trim().StartsWith("====") &&
                lines[2].Trim().StartsWith("===="))
            {
                string headerTitle = lines[1].Trim();
                string fileBaseNoIndex = Regex.Replace(fileName, @"\s*\(\d+\)$", "").Trim();
                if (!string.IsNullOrWhiteSpace(headerTitle) &&
                    string.Equals(LiveTextSyncService.SanitizeTitle(headerTitle), fileBaseNoIndex, StringComparison.OrdinalIgnoreCase))
                {
                    title = headerTitle;
                }

                startIndex = 3;
                if (startIndex < lines.Length && lines[startIndex].Trim().StartsWith("Last Updated:", StringComparison.OrdinalIgnoreCase))
                    startIndex++;
                while (startIndex < lines.Length && string.IsNullOrWhiteSpace(lines[startIndex]))
                    startIndex++;
                if (startIndex < lines.Length &&
                    (lines[startIndex].Trim().Equals(headerTitle, StringComparison.OrdinalIgnoreCase) ||
                     lines[startIndex].Trim().Equals(fileName, StringComparison.OrdinalIgnoreCase)))
                {
                    startIndex++;
                }
            }
            else if (lines.Length >= 3 &&
                     lines[1].Trim().StartsWith("Date:", StringComparison.OrdinalIgnoreCase) &&
                     lines[2].Trim().StartsWith("----"))
            {
                string headerTitle = lines[0].Trim();
                if (!string.IsNullOrWhiteSpace(headerTitle) &&
                    string.Equals(LiveTextSyncService.SanitizeTitle(headerTitle), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    title = headerTitle;
                }
                startIndex = 3;
                while (startIndex < lines.Length && string.IsNullOrWhiteSpace(lines[startIndex]))
                    startIndex++;
            }

            var bodyLines = lines.Skip(startIndex).ToList();

            for (int i = bodyLines.Count - 1; i >= 0; i--)
            {
                string trimmed = bodyLines[i].Trim();
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                if (trimmed.StartsWith("Total:", StringComparison.OrdinalIgnoreCase) && trimmed.Contains("Completed:"))
                {
                    bodyLines.RemoveAt(i);
                    for (int j = i - 1; j >= 0; j--)
                    {
                        string prev = bodyLines[j].Trim();
                        if (string.IsNullOrWhiteSpace(prev)) { bodyLines.RemoveAt(j); continue; }
                        if (prev.StartsWith("----")) { bodyLines.RemoveAt(j); }
                        break;
                    }
                }
                break;
            }

            var nonEmptyBody = bodyLines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            bool isChecklist = nonEmptyBody.Any(l =>
            {
                string t = l.TrimStart();
                return t.StartsWith("[X]", StringComparison.OrdinalIgnoreCase) ||
                       t.StartsWith("[ ]") ||
                       t.StartsWith("- [X]", StringComparison.OrdinalIgnoreCase) ||
                       t.StartsWith("- [ ]") ||
                       t.StartsWith("✔️") ||
                       t.StartsWith("✔") ||
                       t.StartsWith("✅") ||
                       t.StartsWith("☑") ||
                       t.Equals("(Empty checklist)", StringComparison.OrdinalIgnoreCase);
            });

            int col = index / 5;
            int row = index % 5;
            double posX = 60 + (col % 3) * 340 + row * 22;
            double posY = 90 + row * 48;

            var board = new ChecklistBoardModel
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = title,
                X = posX,
                Y = posY,
                Width = 320,
                Height = 360,
                IsExpanded = true,
                IsChecklistMode = isChecklist,
                BoardColor = Themes.ColorPalettes.GetRandomPastelHex(),
                FontSize = 15,
                IsBold = true,
                TextDirection = "AUTO"
            };

            if (isChecklist)
            {
                foreach (var line in bodyLines)
                {
                    string t = line.Trim();
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    if (t.StartsWith("----") || t.StartsWith("Total:", StringComparison.OrdinalIgnoreCase)) continue;
                    if (t.Equals("(Empty checklist)", StringComparison.OrdinalIgnoreCase) ||
                        t.Equals("(No tasks in this list)", StringComparison.OrdinalIgnoreCase)) continue;

                    bool done = false;
                    string text = t;
                    if (text.StartsWith("- [X]", StringComparison.OrdinalIgnoreCase)) { done = true; text = text.Substring(5).Trim(); }
                    else if (text.StartsWith("- [ ]")) { done = false; text = text.Substring(5).Trim(); }
                    else if (text.StartsWith("[X]", StringComparison.OrdinalIgnoreCase)) { done = true; text = text.Substring(3).Trim(); }
                    else if (text.StartsWith("[ ]")) { done = false; text = text.Substring(3).Trim(); }
                    else if (text.StartsWith("✔️")) { done = true; text = text.Substring("✔️".Length).Trim(); }
                    else if (text.StartsWith("✔")) { done = true; text = text.Substring("✔".Length).Trim(); }
                    else if (text.StartsWith("✅")) { done = true; text = text.Substring("✅".Length).Trim(); }
                    else if (text.StartsWith("☑")) { done = true; text = text.Substring("☑".Length).Trim(); }

                    if (!string.IsNullOrWhiteSpace(text))
                        board.Tasks.Add(new TaskItemModel { Text = text, IsDone = done });
                }
            }
            else
            {
                if (nonEmptyBody.Count == 1 && nonEmptyBody[0].Trim().Equals("(Empty note)", StringComparison.OrdinalIgnoreCase))
                {
                    board.NoteContent = string.Empty;
                }
                else
                {
                    board.NoteContent = string.Join(Environment.NewLine, bodyLines).TrimEnd('\r', '\n');
                }
            }

            return board;
        }

        public async Task SaveStateAsync(AppStateModel state)
        {
            if (state == null || !HasConfiguredFolder || string.IsNullOrEmpty(_backupFilePath)) return;

            await _fileLock.WaitAsync();
            try
            {
                string targetPath = _backupFilePath;
                await Task.Run(() =>
                {
                    string json = JsonSerializer.Serialize(state, _jsonOptions);
                    string tempPath = targetPath + ".tmp";
                    AtomicFileWriter.WriteText(targetPath, json, keepBackup: true);
                });
            }
            catch { }
            finally
            {
                _fileLock.Release();
            }
        }
    }
}