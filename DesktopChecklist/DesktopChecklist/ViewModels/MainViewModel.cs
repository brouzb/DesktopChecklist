using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DesktopChecklist.Core.Models;
using DesktopChecklist.Services.Implementations;
using DesktopChecklist.Services.Interfaces;
using DesktopChecklist.Themes;
using DesktopChecklist.ViewModels.Common;

namespace DesktopChecklist.ViewModels
{
    public class MainViewModel : ViewModelBase
    {
        private readonly IStorageService _storageService;
        private readonly ITextSyncService _textSyncService;
        private readonly IExportService _exportService;
        private readonly IStartupService _startupService;

        private readonly DispatcherTimer _saveDebounceTimer;
        private readonly SemaphoreSlim _reconcileLock = new SemaphoreSlim(1, 1);
        private bool _isLoaded;
        private bool _suppressSave;
        private bool _isHidden;
        private string _dateString = string.Empty;
        private double _controlBarX = 30;
        private double _controlBarY = 25;

        private ChecklistBoardViewModel _pendingDeleteBoard;
        private bool _isDeleteDialogVisible;
        private string _deleteDialogMessage = string.Empty;

        public event Action ExitRequested;

        public ObservableCollection<ChecklistBoardViewModel> Boards { get; } = new ObservableCollection<ChecklistBoardViewModel>();

        public bool IsHidden
        {
            get => _isHidden;
            set
            {
                if (SetProperty(ref _isHidden, value))
                {
                    OnPropertyChanged(nameof(VisibilityToggleText));
                    OnPropertyChanged(nameof(BoardsVisibility));
                    RequestSave();
                }
            }
        }

        public string VisibilityToggleText => IsHidden ? "👁 Show" : "👁 Hide";
        public Visibility BoardsVisibility => IsHidden ? Visibility.Collapsed : Visibility.Visible;

        public string DateString { get => _dateString; set => SetProperty(ref _dateString, value); }
        public double ControlBarX { get => _controlBarX; set => SetProperty(ref _controlBarX, Math.Max(0, value)); }
        public double ControlBarY { get => _controlBarY; set => SetProperty(ref _controlBarY, Math.Max(0, value)); }
        public bool HasConfiguredLocation => _storageService.HasConfiguredFolder;
        public string LocationButtonText => HasConfiguredLocation ? "📁 Location" : "📁 Choose Folder";
        public string LocationButtonToolTip => HasConfiguredLocation
            ? $"Storage Vault: {_storageService.StorageFolder}\n(Live two-way .txt sync — click to change)"
            : "Click to select a storage folder";

        public ChecklistBoardViewModel PendingDeleteBoard { get => _pendingDeleteBoard; set => SetProperty(ref _pendingDeleteBoard, value); }
        public bool IsDeleteDialogVisible { get => _isDeleteDialogVisible; set => SetProperty(ref _isDeleteDialogVisible, value); }
        public string DeleteDialogMessage { get => _deleteDialogMessage; set => SetProperty(ref _deleteDialogMessage, value); }

        public ICommand AddNewListCommand { get; }
        public ICommand AddNewNoteCommand { get; }
        public ICommand ToggleVisibilityCommand { get; }
        public ICommand SelectLocationCommand { get; }
        public ICommand CopyDateCommand { get; }
        public ICommand ConfirmDeleteCommand { get; }
        public ICommand CancelDeleteCommand { get; }
        public ICommand ExitAppCommand { get; }

        public MainViewModel(
            IStorageService storageService,
            ITextSyncService textSyncService,
            IExportService exportService,
            IStartupService startupService)
        {
            _storageService = storageService;
            _textSyncService = textSyncService;
            _exportService = exportService;
            _startupService = startupService;

            _textSyncService.ExternalVaultChanged += OnExternalVaultChanged;

            _saveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _saveDebounceTimer.Tick += (s, e) =>
            {
                _saveDebounceTimer.Stop();
                SaveDataAsync();
            };

            AddNewListCommand = new RelayCommand(async () =>
            {
                if (!HasConfiguredLocation && !(await PromptSelectLocationAsync())) return;
                AddBoard(isChecklist: true);
            });

            AddNewNoteCommand = new RelayCommand(async () =>
            {
                if (!HasConfiguredLocation && !(await PromptSelectLocationAsync())) return;
                AddBoard(isChecklist: false);
            });

            ToggleVisibilityCommand = new RelayCommand(() => IsHidden = !IsHidden);
            SelectLocationCommand = new RelayCommand(async () => await PromptSelectLocationAsync());
            CopyDateCommand = new RelayCommand(ExecuteCopyDate);
            ConfirmDeleteCommand = new RelayCommand(ExecuteConfirmDelete);
            CancelDeleteCommand = new RelayCommand(() => IsDeleteDialogVisible = false);
            ExitAppCommand = new RelayCommand(() => ExitRequested?.Invoke());

            UpdateDateDisplay();
        }

        public bool IsAutostartEnabled() => _startupService.IsAutostartEnabled();
        public void SetAutostart(bool enabled) => _startupService.SetAutostart(enabled);

        private static string ResolveSafeVaultFolder(string chosenFolder)
        {
            if (string.IsNullOrWhiteSpace(chosenFolder)) return chosenFolder;
            string normalized = Path.GetFullPath(chosenFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // If a backup JSON already exists directly here, respect it as-is
            if (File.Exists(Path.Combine(normalized, "checklist_boards_backup.json")))
                return normalized;

            // Protect cluttered system folders by using a dedicated Vault subfolder inside them
            var protectedFolders = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            };

            bool isSystemFolder = protectedFolders.Any(pf =>
                !string.IsNullOrWhiteSpace(pf) &&
                string.Equals(Path.GetFullPath(pf).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                              normalized,
                              StringComparison.OrdinalIgnoreCase));

            if (isSystemFolder)
            {
                string vaultSubfolder = Path.Combine(normalized, "DesktopChecklist_Notes");
                try { Directory.CreateDirectory(vaultSubfolder); } catch { }
                return vaultSubfolder;
            }

            return normalized;
        }

        public async Task<bool> PromptSelectLocationAsync()
        {
            try
            {
                string initDir = _storageService.HasConfiguredFolder && Directory.Exists(_storageService.StorageFolder)
                    ? _storageService.StorageFolder
                    : Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

                string chosenFolder = await DesktopChecklist.Native.NativeDialogHelper.ShowOpenFolderDialogAsync(
                    initDir, "Select Storage Folder (Vault) for Notes & Checklists");

                if (!string.IsNullOrWhiteSpace(chosenFolder) && Directory.Exists(chosenFolder))
                {
                    string vaultFolder = ResolveSafeVaultFolder(chosenFolder);
                    var state = await _storageService.LoadStateFromFolderAsync(vaultFolder);
                    var loadedMap = _storageService.LastLoadedBoardFileNames;
                    bool migratedFromJson = _storageService.LastLoadMigratedFromJson;

                    _storageService.SetStorageFolder(vaultFolder);
                    _textSyncService.UpdateSyncFolder(vaultFolder);

                    OnPropertyChanged(nameof(HasConfiguredLocation));
                    OnPropertyChanged(nameof(LocationButtonText));
                    OnPropertyChanged(nameof(LocationButtonToolTip));

                    if (state?.Boards != null && state.Boards.Count > 0)
                    {
                        _suppressSave = true;
                        try
                        {
                            foreach (var old in Boards) old.StopTimers();
                            Boards.Clear();

                            foreach (var m in state.Boards)
                            {
                                var vm = new ChecklistBoardViewModel(m);
                                AttachBoardEvents(vm);
                                Boards.Add(vm);
                            }

                            if (_isHidden)
                            {
                                _isHidden = false;
                                OnPropertyChanged(nameof(IsHidden));
                                OnPropertyChanged(nameof(VisibilityToggleText));
                                OnPropertyChanged(nameof(BoardsVisibility));
                            }
                        }
                        finally
                        {
                            _suppressSave = false;
                        }

                        var models = Boards.Select(b => b.ToModel()).ToList();
                        _textSyncService.SeedBoardFileMap(DesktopChecklist.Core.Helpers.Compat.CopyDictionary(loadedMap, StringComparer.OrdinalIgnoreCase), models);

                        // Save metadata JSON (and only write .txt if migrating from JSON-only folder)
                        await _storageService.SaveStateAsync(BuildState(models));
                        if (migratedFromJson)
                            await _textSyncService.SyncNotesAsync(models);
                    }
                    else
                    {
                        // Selected folder is empty: migrate any currently open cards into the new vault
                        SaveDataAsync();
                    }

                    _startupService.ConfigureStartup(_storageService.StorageFolder);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public async Task InitializeAsync()
        {
            if (_storageService.HasConfiguredFolder)
            {
                var state = await _storageService.LoadStateAsync();
                var loadedMap = _storageService.LastLoadedBoardFileNames;
                bool migratedFromJson = _storageService.LastLoadMigratedFromJson;

                if ((state?.Boards == null || state.Boards.Count == 0) && Directory.Exists(@"C:\DesktopChecklistData"))
                {
                    var legacy = await _storageService.LoadStateFromFolderAsync(@"C:\DesktopChecklistData");
                    if (legacy?.Boards != null && legacy.Boards.Count > 0)
                    {
                        state = legacy;
                        loadedMap = _storageService.LastLoadedBoardFileNames;
                        migratedFromJson = true;
                    }
                }

                _suppressSave = true;
                try
                {
                    _isHidden = state.IsHidden;
                    _controlBarX = state.ControlBarX >= 0 ? state.ControlBarX : 30;
                    _controlBarY = state.ControlBarY >= 0 ? state.ControlBarY : 25;

                    OnPropertyChanged(nameof(IsHidden));
                    OnPropertyChanged(nameof(VisibilityToggleText));
                    OnPropertyChanged(nameof(BoardsVisibility));
                    OnPropertyChanged(nameof(ControlBarX));
                    OnPropertyChanged(nameof(ControlBarY));

                    Boards.Clear();
                    if (state.Boards != null)
                    {
                        foreach (var m in state.Boards)
                        {
                            var vm = new ChecklistBoardViewModel(m);
                            AttachBoardEvents(vm);
                            Boards.Add(vm);
                        }
                    }
                }
                finally
                {
                    _suppressSave = false;
                }

                var models = Boards.Select(b => b.ToModel()).ToList();
                _textSyncService.SeedBoardFileMap(DesktopChecklist.Core.Helpers.Compat.CopyDictionary(loadedMap, StringComparer.OrdinalIgnoreCase), models);

                _isLoaded = true;
                _startupService.ConfigureStartup(_storageService.StorageFolder);

                // Keep metadata JSON synchronized with the .txt vault state
                await _storageService.SaveStateAsync(BuildState(models));
                if (migratedFromJson && models.Count > 0)
                {
                    await _textSyncService.SyncNotesAsync(models);
                }
            }
            else
            {
                _isLoaded = true;
                OnPropertyChanged(nameof(HasConfiguredLocation));
                OnPropertyChanged(nameof(LocationButtonText));
                OnPropertyChanged(nameof(LocationButtonToolTip));
                await Task.Delay(250);
                await PromptSelectLocationAsync();
            }
        }

        private void OnExternalVaultChanged(Dictionary<string, string> externalRenames)
        {
            if (!_isLoaded || !HasConfiguredLocation) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            _ = dispatcher.InvokeAsync(async () =>
            {
                await ReconcileExternalChangesAsync(externalRenames ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            });
        }

        private async Task ReconcileExternalChangesAsync(Dictionary<string, string> externalRenames)
        {
            if (!_isLoaded || !HasConfiguredLocation) return;

            // If user just typed inside the app, wait briefly for debounce save to finish first
            if (_saveDebounceTimer.IsEnabled)
                await Task.Delay(500);

            await _reconcileLock.WaitAsync();
            try
            {
                string folder = _storageService.StorageFolder;
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;

                var diskBoards = await _storageService.ScanTxtFilesInFolderAsync(folder);
                var trackedMap = _textSyncService.GetBoardFileMapSnapshot();

                bool metadataChanged = false;
                _suppressSave = true;
                try
                {
                    // 1. Update existing cards in-place or remove cards whose .txt file was deleted
                    foreach (var board in Boards.ToList())
                    {
                        if (!trackedMap.TryGetValue(board.Id, out string trackedFileName) || string.IsNullOrWhiteSpace(trackedFileName))
                            continue;

                        bool renamedExternally = false;
                        if (externalRenames.TryGetValue(trackedFileName, out string renamedTo) &&
                            !string.IsNullOrWhiteSpace(renamedTo))
                        {
                            trackedFileName = renamedTo;
                            renamedExternally = true;
                        }

                        if (diskBoards.TryGetValue(trackedFileName, out var diskBoard))
                        {
                            diskBoards.Remove(trackedFileName);

                            bool contentUpdated = board.ApplyExternalContent(
                                diskBoard.Title,
                                updateTitle: renamedExternally,
                                diskBoard.IsChecklistMode,
                                diskBoard.NoteContent,
                                diskBoard.Tasks);

                            if (renamedExternally)
                            {
                                _textSyncService.UpdateTrackedFileName(board.Id, trackedFileName, board.ToModel());
                                metadataChanged = true;
                            }
                            else if (contentUpdated)
                            {
                                _textSyncService.RegisterExternalBoard(board.Id, trackedFileName, board.ToModel());
                                metadataChanged = true;
                            }
                        }
                        else
                        {
                            // Double-check file is genuinely gone before removing the card
                            string expectedFullPath = Path.Combine(folder, trackedFileName);
                            if (!File.Exists(expectedFullPath))
                            {
                                board.StopTimers();
                                Boards.Remove(board);
                                _textSyncService.UntrackBoard(board.Id);
                                metadataChanged = true;
                            }
                        }
                    }

                    // 2. Spawn cards for brand-new .txt files created externally in the vault
                    foreach (var kv in diskBoards)
                    {
                        if (Boards.Count >= StorageService.MaxTxtImportCount) break;

                        string newFileName = kv.Key;
                        var newModel = kv.Value;

                        int idx = Boards.Count;
                        newModel.X = 80 + (idx % 6) * 38;
                        newModel.Y = 95 + (idx % 6) * 38;

                        var vm = new ChecklistBoardViewModel(newModel);
                        AttachBoardEvents(vm);
                        Boards.Add(vm);
                        _textSyncService.RegisterExternalBoard(vm.Id, newFileName, newModel);
                        metadataChanged = true;
                    }
                }
                finally
                {
                    _suppressSave = false;
                }

                if (metadataChanged)
                {
                    var snapshot = Boards.Select(b => b.ToModel()).ToList();
                    await _storageService.SaveStateAsync(BuildState(snapshot));
                }
            }
            catch { }
            finally
            {
                _reconcileLock.Release();
            }
        }

        public void AddBoard(double? x = null, double? y = null, string title = null, bool isChecklist = false)
        {
            if (!HasConfiguredLocation) return;
            if (IsHidden) IsHidden = false;

            double posX = x ?? (120 + (Boards.Count % 6) * 35);
            double posY = y ?? (100 + (Boards.Count % 6) * 35);
            string defaultTitle = isChecklist ? $"List {Boards.Count + 1}" : $"Note {Boards.Count + 1}";

            var newBoard = new ChecklistBoardViewModel
            {
                Title = title ?? defaultTitle,
                X = posX, Y = posY, Width = 320, Height = 360,
                IsExpanded = true, IsChecklistMode = isChecklist,
                BoardColor = ChecklistBoardViewModel.DefaultGlassColor
            };

            newBoard.EnableAutoDirection();
            AttachBoardEvents(newBoard);
            Boards.Add(newBoard);
            SaveDataAsync();
        }

        private void AttachBoardEvents(ChecklistBoardViewModel board)
        {
            board.DeleteRequested += OnBoardDeleteRequested;
            board.DuplicateOrAddRequested += b => AddBoard(b.X + 35, b.Y + 35, isChecklist: b.IsChecklistMode);
            board.ExportRequested += async b => !string.IsNullOrEmpty(await _exportService.ExportBoardWithDialogAsync(b.ToModel()));
            board.DataChanged += RequestSave;
        }

        private void OnBoardDeleteRequested(ChecklistBoardViewModel board)
        {
            bool isEmpty = (!board.IsChecklistMode && string.IsNullOrWhiteSpace(board.NoteContent)) ||
                           (board.IsChecklistMode && board.Tasks.Count == 0);
            if (isEmpty)
            {
                string id = board.Id;
                string title = board.Title;
                board.StopTimers();
                Boards.Remove(board);
                _ = DeleteBoardAndSaveAsync(id, title);
                return;
            }

            PendingDeleteBoard = board;
            DeleteDialogMessage = $"Are you sure you want to delete \"{board.Title}\"?";
            IsDeleteDialogVisible = true;
        }

        private void ExecuteConfirmDelete()
        {
            if (PendingDeleteBoard != null)
            {
                var board = PendingDeleteBoard;
                PendingDeleteBoard = null;
                IsDeleteDialogVisible = false;
                board.StopTimers();
                Boards.Remove(board);
                _ = DeleteBoardAndSaveAsync(board.Id, board.Title);
            }
        }

        private async Task DeleteBoardAndSaveAsync(string boardId, string boardTitle)
        {
            _saveDebounceTimer.Stop();
            await _textSyncService.DeleteBoardFileAsync(boardId, boardTitle);
            var snapshot = Boards.Select(b => b.ToModel()).ToList();
            await _storageService.SaveStateAsync(BuildState(snapshot));
        }

        public void RequestSave()
        {
            if (!_isLoaded || _suppressSave || !HasConfiguredLocation) return;
            _saveDebounceTimer.Stop();
            _saveDebounceTimer.Start();
        }

        private bool _isSaveInProgress;
        private bool _saveAgainRequested;

        public async void SaveDataAsync()
        {
            if (!_isLoaded || _suppressSave || !HasConfiguredLocation) return;
            if (_isSaveInProgress)
            {
                _saveAgainRequested = true;
                return;
            }

            _isSaveInProgress = true;
            try
            {
                do
                {
                    _saveAgainRequested = false;
                    var snapshot = Boards.Select(b => b.ToModel()).ToList();
                    var state = BuildState(snapshot);
                    await _textSyncService.SyncNotesAsync(snapshot);
                    await _storageService.SaveStateAsync(state);
                }
                while (_saveAgainRequested && _isLoaded && !_suppressSave && HasConfiguredLocation);
            }
            catch { }
            finally
            {
                _isSaveInProgress = false;
            }
        }


        public void FlushSaveWithTimeout()
        {
            _textSyncService.StopWatching();
            if (!_isLoaded || !HasConfiguredLocation) return;
            _saveDebounceTimer.Stop();
            var snapshot = Boards.Select(b => b.ToModel()).ToList();
            var state = BuildState(snapshot);
            try
            {
                Task.Run(async () =>
                {
                    await _textSyncService.SyncNotesAsync(snapshot);
                    await _storageService.SaveStateAsync(state);
                }).Wait(TimeSpan.FromMilliseconds(800));
            }
            catch { }
        }

        private AppStateModel BuildState(List<ChecklistBoardModel> boards) => new AppStateModel
        {
            Boards = boards,
            IsHidden = IsHidden,
            UseLiquidGlass = false,
            FontSize = 15,
            ControlBarX = ControlBarX,
            ControlBarY = ControlBarY
        };

        public void UpdateDateDisplay() =>
            DateString = DateTime.Now.ToString("dddd - MMMM dd - yyyy", CultureInfo.InvariantCulture);

        private async void ExecuteCopyDate()
        {
            if (string.IsNullOrEmpty(DateString)) return;
            try
            {
                Clipboard.SetDataObject(DateString, true);
                DateString = "✓ Copied!";
                await Task.Delay(1000);
                UpdateDateDisplay();
            }
            catch { }
        }
    }
}