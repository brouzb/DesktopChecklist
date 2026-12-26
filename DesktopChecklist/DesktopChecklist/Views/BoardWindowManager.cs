using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using DesktopChecklist.Native;
using DesktopChecklist.ViewModels;

namespace DesktopChecklist.Views
{
    public class BoardWindowManager : IDisposable
    {
        private readonly MainViewModel _mainVm;
        private readonly Dictionary<ChecklistBoardViewModel, BoardWindow> _windows = new Dictionary<ChecklistBoardViewModel, BoardWindow>();
        private DeleteDialogWindow _deleteDialog;
        private bool _isDisposed;

        public BoardWindowManager(MainViewModel mainVm)
        {
            _mainVm = mainVm ?? throw new ArgumentNullException(nameof(mainVm));
            _mainVm.Boards.CollectionChanged += OnBoardsChanged;
            _mainVm.PropertyChanged += OnMainPropertyChanged;
        }

        public void SyncAllExisting()
        {
            foreach (var board in _mainVm.Boards)
                CreateWindow(board, batchMode: true);

            if (_mainVm.IsHidden)
                ApplyHiddenState(true);
            else
                DesktopWindowManager.RePinAllDesktopWindows(forceOrder: false);
        }

        private void OnBoardsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (_isDisposed) return;

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                CloseAllBoardWindows();
                foreach (var b in _mainVm.Boards) CreateWindow(b, batchMode: true);
                if (_mainVm.IsHidden)
                    ApplyHiddenState(true);
                else
                    DesktopWindowManager.RePinAllDesktopWindows(forceOrder: false);
                return;
            }

            if (e.OldItems != null)
            {
                foreach (ChecklistBoardViewModel oldVm in e.OldItems)
                    CloseWindow(oldVm);
            }

            if (e.NewItems != null)
            {
                bool batch = e.NewItems.Count > 1;
                foreach (ChecklistBoardViewModel newVm in e.NewItems)
                    CreateWindow(newVm, batchMode: batch);

                if (batch && !_mainVm.IsHidden)
                    DesktopWindowManager.RePinAllDesktopWindows(forceOrder: false);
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

        private void CreateWindow(ChecklistBoardViewModel vm, bool batchMode = false)
        {
            if (_windows.ContainsKey(vm)) return;
            var win = new BoardWindow(vm);
            _windows[vm] = win;
            win.DesktopManager.IsIntentionallyHidden = _mainVm.IsHidden;
            if (!_mainVm.IsHidden)
            {
                win.Show();
                win.DesktopManager.Initialize(rePinAll: false);
                if (!batchMode && !vm.IsPinnedOnTop)
                {
                    DesktopWindowManager.RaiseControlBarOnly();
                }
            }
        }

        private void CloseWindow(ChecklistBoardViewModel vm)
        {
            if (_windows.TryGetValue(vm, out var win))
            {
                _windows.Remove(vm);
                win.DesktopManager.IsIntentionallyHidden = true;
                try { win.Close(); } catch { }
            }
        }

        private void ApplyHiddenState(bool isHidden)
        {
            foreach (var win in _windows.Values.ToList())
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

        private void CloseAllBoardWindows()
        {
            foreach (var win in _windows.Values.ToList())
            {
                win.DesktopManager.IsIntentionallyHidden = true;
                try { win.Close(); } catch { }
            }
            _windows.Clear();
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _mainVm.Boards.CollectionChanged -= OnBoardsChanged;
            _mainVm.PropertyChanged -= OnMainPropertyChanged;
            UpdateDeleteDialog(false);
            CloseAllBoardWindows();
        }
    }
}