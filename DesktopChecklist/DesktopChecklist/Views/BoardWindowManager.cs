using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using DesktopChecklist.Native;
using DesktopChecklist.ViewModels;

namespace DesktopChecklist.Views
{
    public class BoardWindowManager : IDisposable
    {
        private readonly MainViewModel _mainVm;
        private readonly Dictionary<ChecklistBoardViewModel, BoardWindow> _pinnedWindows = new();
        private DesktopSurfaceWindow _desktopSurface;
        private DeleteDialogWindow _deleteDialog;
        private bool _isDisposed;

        public BoardWindowManager(MainViewModel mainVm)
        {
            _mainVm = mainVm ?? throw new ArgumentNullException(nameof(mainVm));
            _mainVm.Boards.CollectionChanged += OnBoardsChanged;
            _mainVm.PropertyChanged += OnMainPropertyChanged;
        }

        private void EnsureDesktopSurface()
        {
            if (_desktopSurface != null || _isDisposed) return;
            _desktopSurface = new DesktopSurfaceWindow();
            _desktopSurface.PinChangedRequested += OnBoardPinTransitionRequested;
            _desktopSurface.DesktopManager.IsIntentionallyHidden = _mainVm.IsHidden;
            if (!_mainVm.IsHidden)
            {
                _desktopSurface.Show();
                _desktopSurface.DesktopManager.Initialize(rePinAll: false);
            }
        }

        public void SyncAllExisting()
        {
            EnsureDesktopSurface();
            foreach (var board in _mainVm.Boards)
                AttachBoard(board);

            if (_mainVm.IsHidden)
                ApplyHiddenState(true);
            else
                DesktopWindowManager.RePinAllDesktopWindows(forceOrder: false);
        }

        private void OnBoardsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (_isDisposed) return;
            EnsureDesktopSurface();

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                CloseAllPinnedWindows();
                _desktopSurface?.ClearAllBoards(stopTimers: true);
                foreach (var b in _mainVm.Boards) AttachBoard(b);
                if (_mainVm.IsHidden)
                    ApplyHiddenState(true);
                else
                    DesktopWindowManager.RePinAllDesktopWindows(forceOrder: false);
                return;
            }

            if (e.OldItems != null)
            {
                foreach (ChecklistBoardViewModel oldVm in e.OldItems)
                    DetachBoard(oldVm);
            }

            if (e.NewItems != null)
            {
                foreach (ChecklistBoardViewModel newVm in e.NewItems)
                    AttachBoard(newVm);
            }
        }

        private void OnMainPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_isDisposed) return;

            if (e.PropertyName == nameof(MainViewModel.IsHidden))
                ApplyHiddenState(_mainVm.IsHidden);
            else if (e.PropertyName == nameof(MainViewModel.IsDeleteDialogVisible))
                UpdateDeleteDialog(_mainVm.IsDeleteDialogVisible);
        }

        private void AttachBoard(ChecklistBoardViewModel vm)
        {
            if (vm == null) return;
            if (vm.IsPinnedOnTop)
            {
                CreatePinnedWindow(vm);
            }
            else
            {
                EnsureDesktopSurface();
                _desktopSurface.AddBoard(vm);
            }
        }

        private void DetachBoard(ChecklistBoardViewModel vm)
        {
            if (vm == null) return;
            if (_pinnedWindows.TryGetValue(vm, out var win))
            {
                _pinnedWindows.Remove(vm);
                win.PinRecreateRequested -= OnBoardPinTransitionRequested;
                win.DesktopManager.IsIntentionallyHidden = true;
                try { win.Close(); } catch { }
            }
            _desktopSurface?.RemoveBoard(vm, stopTimers: true, reflowGroup: true);
        }

        private void CreatePinnedWindow(ChecklistBoardViewModel vm)
        {
            if (_pinnedWindows.ContainsKey(vm)) return;
            var win = new BoardWindow(vm);
            win.PinRecreateRequested += OnBoardPinTransitionRequested;
            _pinnedWindows[vm] = win;
            win.DesktopManager.IsIntentionallyHidden = _mainVm.IsHidden;
            if (!_mainVm.IsHidden)
            {
                win.Show();
                win.DesktopManager.Initialize(rePinAll: false);
            }
        }

        private void OnBoardPinTransitionRequested(ChecklistBoardViewModel vm)
        {
            if (_isDisposed || vm == null) return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            dispatcher.BeginInvoke(new Action(() => SwitchBoardPinLayer(vm)), DispatcherPriority.Normal);
        }

        private void SwitchBoardPinLayer(ChecklistBoardViewModel vm)
        {
            if (_isDisposed || vm == null || !_mainVm.Boards.Contains(vm)) return;

            if (vm.IsPinnedOnTop)
            {
                // Move from DesktopSurfaceWindow -> floating Topmost BoardWindow
                _desktopSurface?.RemoveBoard(vm, stopTimers: false, reflowGroup: true);
                if (!_pinnedWindows.ContainsKey(vm))
                {
                    CreatePinnedWindow(vm);
                    if (!_mainVm.IsHidden && _pinnedWindows.TryGetValue(vm, out var win))
                        win.Activate();
                }
            }
            else
            {
                // Move from floating Topmost BoardWindow -> DesktopSurfaceWindow
                EnsureDesktopSurface();
                if (_pinnedWindows.TryGetValue(vm, out var oldWin))
                {
                    var pos = oldWin.DesktopManager.GetScreenPositionDip();
                    vm.X = pos.X;
                    vm.Y = pos.Y;
                    _pinnedWindows.Remove(vm);
                    oldWin.PinRecreateRequested -= OnBoardPinTransitionRequested;
                    oldWin.PrepareForReplacement();
                    _desktopSurface.AddBoard(vm);
                    try { oldWin.Close(); } catch { }
                }
                else if (!_desktopSurface.ContainsBoard(vm))
                {
                    _desktopSurface.AddBoard(vm);
                }
            }
        }

        private void ApplyHiddenState(bool isHidden)
        {
            if (_desktopSurface != null)
            {
                _desktopSurface.DesktopManager.IsIntentionallyHidden = isHidden;
                if (isHidden)
                {
                    if (_desktopSurface.IsVisible) _desktopSurface.Hide();
                }
                else
                {
                    if (!_desktopSurface.IsVisible) _desktopSurface.Show();
                    _desktopSurface.DesktopManager.Initialize(rePinAll: false);
                }
            }

            foreach (var win in _pinnedWindows.Values.ToList())
            {
                win.DesktopManager.IsIntentionallyHidden = isHidden;
                if (isHidden)
                {
                    if (win.IsVisible) win.Hide();
                }
                else
                {
                    if (!win.IsVisible) win.Show();
                    win.DesktopManager.Initialize(rePinAll: false);
                }
            }

            if (!isHidden) DesktopWindowManager.RePinAllDesktopWindows(forceOrder: false);
        }

        private void UpdateDeleteDialog(bool visible)
        {
            if (visible)
            {
                if (_deleteDialog == null)
                {
                    _deleteDialog = new DeleteDialogWindow(_mainVm);
                    _deleteDialog.Closed += (s, e) =>
                    {
                        _deleteDialog = null;
                        if (_mainVm.IsDeleteDialogVisible) _mainVm.IsDeleteDialogVisible = false;
                    };
                    _deleteDialog.Show();
                    _deleteDialog.Activate();
                }
            }
            else if (_deleteDialog != null)
            {
                var dlg = _deleteDialog;
                _deleteDialog = null;
                try { dlg.Close(); } catch { }
            }
        }

        private void CloseAllPinnedWindows()
        {
            foreach (var win in _pinnedWindows.Values.ToList())
            {
                win.PinRecreateRequested -= OnBoardPinTransitionRequested;
                win.DesktopManager.IsIntentionallyHidden = true;
                try { win.Close(); } catch { }
            }
            _pinnedWindows.Clear();
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _mainVm.Boards.CollectionChanged -= OnBoardsChanged;
            _mainVm.PropertyChanged -= OnMainPropertyChanged;
            UpdateDeleteDialog(false);
            CloseAllPinnedWindows();
            if (_desktopSurface != null)
            {
                _desktopSurface.PinChangedRequested -= OnBoardPinTransitionRequested;
                _desktopSurface.DesktopManager.IsIntentionallyHidden = true;
                try { _desktopSurface.Close(); } catch { }
                _desktopSurface = null;
            }
        }
    }
}