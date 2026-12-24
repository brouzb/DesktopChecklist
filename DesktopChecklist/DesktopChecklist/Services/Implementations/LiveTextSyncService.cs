using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopChecklist.Core.Models;
using DesktopChecklist.Services.Interfaces;

namespace DesktopChecklist.Services.Implementations
{
    public class LiveTextSyncService : ITextSyncService, IDisposable
    {
        private const int SelfWriteGuardMs = 2500;
        private const int WatcherDebounceMs = 700;

        private string _syncFolder;
        private readonly SemaphoreSlim _syncLock = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, string> _lastWrittenBodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _boardFilePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _selfWriteGuard = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private readonly object _watcherSync = new object();
        private FileSystemWatcher _watcher;
        private System.Timers.Timer _debounceTimer;
        private readonly Dictionary<string, string> _pendingExternalRenames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Encoding Utf8WithBom = new UTF8Encoding(true);

        public event Action<Dictionary<string, string>> ExternalVaultChanged;

        public LiveTextSyncService(string baseFolder)
        {
            UpdateSyncFolder(baseFolder);
        }

        public static string SanitizeTitle(string title)
        {
            string rawTitle = string.IsNullOrWhiteSpace(title) ? "Checklist" : title.Trim();
            char[] invalidChars = Path.GetInvalidFileNameChars();
            string safeTitle = new string(rawTitle.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray()).Trim();
            safeTitle = safeTitle.TrimEnd('.');
            if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "Checklist";
            return safeTitle;
        }

        public static string BuildCleanFileContent(ChecklistBoardModel board)
        {
            if (board == null) return string.Empty;

            if (board.IsChecklistMode)
            {
                if (board.Tasks != null && board.Tasks.Count > 0)
                {
                    var sb = new StringBuilder();
                    foreach (var task in board.Tasks)
                    {
                        if (task == null) continue;
                        string marker = task.IsDone ? "✔️" : "[ ]";
                        sb.AppendLine($"{marker} {task.Text}");
                    }
                    return sb.ToString();
                }
                return "(Empty checklist)" + Environment.NewLine;
            }

            return board.NoteContent ?? string.Empty;
        }

        public static Dictionary<string, string> ComputeBoardFileNames(
            IEnumerable<ChecklistBoardModel> boards,
            IDictionary<string, string> existingPathsById = null)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var usedNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (boards == null) return result;

            foreach (var board in boards)
            {
                if (board == null) continue;
                string id = string.IsNullOrEmpty(board.Id) ? Guid.NewGuid().ToString("N") : board.Id;

                string baseName;
                if (string.IsNullOrWhiteSpace(board.Title) &&
                    existingPathsById != null &&
                    existingPathsById.TryGetValue(id, out string existingPath) &&
                    !string.IsNullOrWhiteSpace(existingPath))
                {
                    baseName = Path.GetFileNameWithoutExtension(existingPath);
                }
                else
                {
                    baseName = SanitizeTitle(board.Title);
                }

                string fileName;
                if (usedNames.TryGetValue(baseName, out int count))
                {
                    count++;
                    usedNames[baseName] = count;
                    fileName = $"{baseName} ({count}).txt";
                }
                else
                {
                    usedNames[baseName] = 1;
                    fileName = $"{baseName}.txt";
                }

                result[id] = fileName;
            }

            return result;
        }

        public void UpdateSyncFolder(string folderPath)
        {
            StopWatching();

            if (string.IsNullOrWhiteSpace(folderPath))
            {
                _syncFolder = null;
                return;
            }

            _syncFolder = folderPath;
            try { Directory.CreateDirectory(_syncFolder); } catch { }

            _syncLock.Wait();
            try
            {
                _lastWrittenBodies.Clear();
                _boardFilePaths.Clear();
                _selfWriteGuard.Clear();
            }
            finally
            {
                _syncLock.Release();
            }

            StartWatching(_syncFolder);
        }

        private void StartWatching(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;

            lock (_watcherSync)
            {
                try
                {
                    _debounceTimer = new System.Timers.Timer(WatcherDebounceMs)
                    {
                        AutoReset = false
                    };
                    _debounceTimer.Elapsed += OnDebounceTimerElapsed;

                    _watcher = new FileSystemWatcher(folderPath, "*.txt")
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
                    };

                    _watcher.Changed += (s, e) => HandleWatcherEvent(e.FullPath);
                    _watcher.Created += (s, e) => HandleWatcherEvent(e.FullPath);
                    _watcher.Deleted += (s, e) => HandleWatcherEvent(e.FullPath);
                    _watcher.Renamed += (s, e) => HandleWatcherRenamed(e.OldFullPath, e.FullPath);
                    _watcher.EnableRaisingEvents = true;
                }
                catch { }
            }
        }

        public void StopWatching()
        {
            lock (_watcherSync)
            {
                try
                {
                    if (_watcher != null)
                    {
                        _watcher.EnableRaisingEvents = false;
                        _watcher.Dispose();
                        _watcher = null;
                    }
                }
                catch { }

                try
                {
                    if (_debounceTimer != null)
                    {
                        _debounceTimer.Stop();
                        _debounceTimer.Dispose();
                        _debounceTimer = null;
                    }
                }
                catch { }

                _pendingExternalRenames.Clear();
            }
        }

        private void MarkSelfTouched(string path)
        {
            if (!string.IsNullOrWhiteSpace(path))
                _selfWriteGuard[path] = DateTime.UtcNow;
        }

        private bool IsSelfTouched(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (_selfWriteGuard.TryGetValue(path, out DateTime ts))
            {
                if ((DateTime.UtcNow - ts).TotalMilliseconds <= SelfWriteGuardMs)
                    return true;
                _selfWriteGuard.TryRemove(path, out _);
            }
            return false;
        }

        private static bool IsIgnoredFile(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return true;
            string name = Path.GetFileName(fullPath);
            if (string.IsNullOrWhiteSpace(name)) return true;
            if (name.StartsWith(".", StringComparison.Ordinal)) return true;
            if (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private void HandleWatcherEvent(string fullPath)
        {
            if (IsIgnoredFile(fullPath)) return;
            if (IsSelfTouched(fullPath)) return;
            TriggerWatcherDebounce();
        }

        private void HandleWatcherRenamed(string oldFullPath, string newFullPath)
        {
            bool oldIgnored = IsIgnoredFile(oldFullPath);
            bool newIgnored = IsIgnoredFile(newFullPath);
            if (oldIgnored && newIgnored) return;

            if (IsSelfTouched(oldFullPath) || IsSelfTouched(newFullPath)) return;

            if (!oldIgnored && !newIgnored)
            {
                string oldName = Path.GetFileName(oldFullPath);
                string newName = Path.GetFileName(newFullPath);
                lock (_watcherSync)
                {
                    // Chain renames if file was renamed twice before debounce fired
                    string originalKey = _pendingExternalRenames
                        .FirstOrDefault(kv => string.Equals(kv.Value, oldName, StringComparison.OrdinalIgnoreCase)).Key;
                    if (!string.IsNullOrEmpty(originalKey))
                        _pendingExternalRenames[originalKey] = newName;
                    else
                        _pendingExternalRenames[oldName] = newName;
                }
            }

            TriggerWatcherDebounce();
        }

        private void TriggerWatcherDebounce()
        {
            lock (_watcherSync)
            {
                if (_debounceTimer == null) return;
                _debounceTimer.Stop();
                _debounceTimer.Start();
            }
        }

        private void OnDebounceTimerElapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            Dictionary<string, string> renames;
            lock (_watcherSync)
            {
                renames = new Dictionary<string, string>(_pendingExternalRenames, StringComparer.OrdinalIgnoreCase);
                _pendingExternalRenames.Clear();
            }

            ExternalVaultChanged?.Invoke(renames);
        }

        public void SeedBoardFileMap(IDictionary<string, string> boardIdToFileName, IEnumerable<ChecklistBoardModel> boards = null)
        {
            if (string.IsNullOrWhiteSpace(_syncFolder)) return;

            var boardsById = boards?
                .Where(b => b != null && !string.IsNullOrEmpty(b.Id))
                .ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);

            _syncLock.Wait();
            try
            {
                _boardFilePaths.Clear();
                _lastWrittenBodies.Clear();

                if (boardIdToFileName != null)
                {
                    foreach (var kv in boardIdToFileName)
                    {
                        string fullPath = Path.Combine(_syncFolder, kv.Value);
                        _boardFilePaths[kv.Key] = fullPath;
                        if (boardsById != null && boardsById.TryGetValue(kv.Key, out var b))
                        {
                            _lastWrittenBodies[fullPath] = BuildCleanFileContent(b);
                        }
                    }
                }
            }
            finally
            {
                _syncLock.Release();
            }
        }

        public Dictionary<string, string> GetBoardFileMapSnapshot()
        {
            _syncLock.Wait();
            try
            {
                return _boardFilePaths.ToDictionary(
                    kv => kv.Key,
                    kv => Path.GetFileName(kv.Value),
                    StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                _syncLock.Release();
            }
        }

        public void RegisterExternalBoard(string boardId, string fileName, ChecklistBoardModel board)
        {
            if (string.IsNullOrWhiteSpace(_syncFolder) || string.IsNullOrEmpty(boardId) || string.IsNullOrWhiteSpace(fileName))
                return;

            string fullPath = Path.Combine(_syncFolder, fileName);
            _syncLock.Wait();
            try
            {
                _boardFilePaths[boardId] = fullPath;
                if (board != null)
                    _lastWrittenBodies[fullPath] = BuildCleanFileContent(board);
            }
            finally
            {
                _syncLock.Release();
            }
        }

        public void UpdateTrackedFileName(string boardId, string newFileName, ChecklistBoardModel board)
        {
            if (string.IsNullOrWhiteSpace(_syncFolder) || string.IsNullOrEmpty(boardId) || string.IsNullOrWhiteSpace(newFileName))
                return;

            string fullPath = Path.Combine(_syncFolder, newFileName);
            _syncLock.Wait();
            try
            {
                if (_boardFilePaths.TryGetValue(boardId, out string oldPath))
                    _lastWrittenBodies.Remove(oldPath);

                _boardFilePaths[boardId] = fullPath;
                if (board != null)
                    _lastWrittenBodies[fullPath] = BuildCleanFileContent(board);
            }
            finally
            {
                _syncLock.Release();
            }
        }

        public void UntrackBoard(string boardId)
        {
            if (string.IsNullOrEmpty(boardId)) return;

            _syncLock.Wait();
            try
            {
                if (_boardFilePaths.TryGetValue(boardId, out string oldPath))
                {
                    _boardFilePaths.Remove(boardId);
                    _lastWrittenBodies.Remove(oldPath);
                }
            }
            finally
            {
                _syncLock.Release();
            }
        }

        public async Task DeleteBoardFileAsync(string boardId, string fallbackTitle)
        {
            if (string.IsNullOrWhiteSpace(_syncFolder)) return;

            await _syncLock.WaitAsync();
            try
            {
                await Task.Run(() =>
                {
                    string pathToDelete = null;

                    if (!string.IsNullOrEmpty(boardId) && _boardFilePaths.TryGetValue(boardId, out string trackedPath))
                    {
                        pathToDelete = trackedPath;
                        _boardFilePaths.Remove(boardId);
                    }
                    else if (!string.IsNullOrWhiteSpace(fallbackTitle))
                    {
                        string candidate = Path.Combine(_syncFolder, $"{SanitizeTitle(fallbackTitle)}.txt");
                        bool ownedByOther = _boardFilePaths.Values.Any(p => string.Equals(p, candidate, StringComparison.OrdinalIgnoreCase));
                        if (!ownedByOther) pathToDelete = candidate;
                    }

                    if (!string.IsNullOrEmpty(pathToDelete))
                    {
                        bool stillOwned = _boardFilePaths.Values.Any(p => string.Equals(p, pathToDelete, StringComparison.OrdinalIgnoreCase));
                        if (!stillOwned && File.Exists(pathToDelete))
                        {
                            MarkSelfTouched(pathToDelete);
                            try { File.Delete(pathToDelete); } catch { }
                        }
                        _lastWrittenBodies.Remove(pathToDelete);
                    }
                });
            }
            catch { }
            finally
            {
                _syncLock.Release();
            }
        }

        public async Task SyncNotesAsync(IEnumerable<ChecklistBoardModel> boards)
        {
            if (boards == null || string.IsNullOrWhiteSpace(_syncFolder)) return;
            var boardsList = boards.Where(b => b != null).ToList();

            await _syncLock.WaitAsync();
            try
            {
                await Task.Run(() =>
                {
                    if (!Directory.Exists(_syncFolder))
                        Directory.CreateDirectory(_syncFolder);

                    var desiredNames = ComputeBoardFileNames(boardsList, _boardFilePaths);
                    var desiredPaths = desiredNames.ToDictionary(
                        kv => kv.Key,
                        kv => Path.Combine(_syncFolder, kv.Value),
                        StringComparer.OrdinalIgnoreCase);

                    // 1. Delete files of boards that were removed
                    var removedIds = _boardFilePaths.Keys.Where(id => !desiredPaths.ContainsKey(id)).ToList();
                    foreach (var removedId in removedIds)
                    {
                        string oldPath = _boardFilePaths[removedId];
                        _boardFilePaths.Remove(removedId);

                        bool usedBySurvivor = _boardFilePaths.Values.Any(p => string.Equals(p, oldPath, StringComparison.OrdinalIgnoreCase)) ||
                                              desiredPaths.Values.Any(p => string.Equals(p, oldPath, StringComparison.OrdinalIgnoreCase));
                        if (!usedBySurvivor && File.Exists(oldPath))
                        {
                            MarkSelfTouched(oldPath);
                            try { File.Delete(oldPath); } catch { }
                        }
                        _lastWrittenBodies.Remove(oldPath);
                    }

                    // 2. Two-phase rename for boards whose title/filename changed
                    var pendingMoves = new List<(string BoardId, string TempPath, string TargetPath)>();
                    foreach (var board in boardsList)
                    {
                        if (!desiredPaths.TryGetValue(board.Id, out string targetPath)) continue;
                        if (_boardFilePaths.TryGetValue(board.Id, out string oldPath) &&
                            !string.Equals(oldPath, targetPath, StringComparison.Ordinal) &&
                            File.Exists(oldPath))
                        {
                            string tempPath = Path.Combine(_syncFolder, $".dc_rename_{Guid.NewGuid():N}.tmp");
                            MarkSelfTouched(oldPath);
                            MarkSelfTouched(tempPath);
                            MarkSelfTouched(targetPath);
                            try
                            {
                                File.Move(oldPath, tempPath);
                                pendingMoves.Add((board.Id, tempPath, targetPath));
                                _lastWrittenBodies.Remove(oldPath);
                                _lastWrittenBodies.Remove(targetPath);
                            }
                            catch { }
                        }
                    }

                    foreach (var move in pendingMoves)
                    {
                        MarkSelfTouched(move.TempPath);
                        MarkSelfTouched(move.TargetPath);
                        try
                        {
                            DesktopChecklist.Core.Helpers.Compat.MoveOverwrite(move.TempPath, move.TargetPath);
                            _boardFilePaths[move.BoardId] = move.TargetPath;
                        }
                        catch
                        {
                            try { if (File.Exists(move.TempPath)) File.Delete(move.TempPath); } catch { }
                        }
                    }

                    // 3. Write clean Obsidian-style .txt bodies when changed (1 directory scan instead of N File.Exists calls)
                    var existingTxtPaths = new HashSet<string>(
                        Directory.GetFiles(_syncFolder, "*.txt"),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var board in boardsList)
                    {
                        if (!desiredPaths.TryGetValue(board.Id, out string filePath)) continue;
                        _boardFilePaths[board.Id] = filePath;

                        string cleanContent = BuildCleanFileContent(board);
                        if (_lastWrittenBodies.TryGetValue(filePath, out string prev) &&
                            string.Equals(prev, cleanContent, StringComparison.Ordinal) &&
                            existingTxtPaths.Contains(filePath))
                        {
                            continue;
                        }

                        MarkSelfTouched(filePath);
                        File.WriteAllText(filePath, cleanContent, Utf8WithBom);
                        _lastWrittenBodies[filePath] = cleanContent;
                        existingTxtPaths.Add(filePath);
                    }
                });
            }
            catch { }
            finally
            {
                _syncLock.Release();
            }
        }

        public void Dispose()
        {
            StopWatching();
        }
    }
}