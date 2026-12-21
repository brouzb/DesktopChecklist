using System;
using System.Windows;
using System.Windows.Input;
using DesktopChecklist.Core.Models;
using DesktopChecklist.ViewModels.Common;

namespace DesktopChecklist.ViewModels
{
    public class TaskItemViewModel : ViewModelBase
    {
        private string _text = string.Empty;
        private bool _isDone;
        private bool _isBeingDragged;
        private bool _animateEntrance;
        private string _boardTextDirection = "AUTO";
        private FlowDirection _boardBaseFlowDirection = FlowDirection.RightToLeft;

        public event Action<TaskItemViewModel> DeleteRequested;
        public event Action<TaskItemViewModel> StatusChanged;
        public event Action ContentChanged;

        public string Text
        {
            get => _text;
            set
            {
                if (SetProperty(ref _text, value))
                {
                    OnPropertyChanged(nameof(ItemFlowDirection));
                    OnPropertyChanged(nameof(ItemTextAlignment));
                    ContentChanged?.Invoke();
                }
            }
        }

        public FlowDirection ItemFlowDirection =>
            ChecklistBoardViewModel.DetectFirstStrongDirection(_text, _boardBaseFlowDirection);

        public TextAlignment ItemTextAlignment =>
            ChecklistBoardViewModel.ResolveTextAlignment(_boardTextDirection, ItemFlowDirection);

        public void SetBoardDirectionState(string boardDirection, FlowDirection baseFlowDirection)
        {
            string norm = ChecklistBoardViewModel.NormalizeTextDirection(boardDirection);
            bool changed = !string.Equals(_boardTextDirection, norm, StringComparison.Ordinal) ||
                           _boardBaseFlowDirection != baseFlowDirection;
            _boardTextDirection = norm;
            _boardBaseFlowDirection = baseFlowDirection;

            if (changed)
            {
                OnPropertyChanged(nameof(ItemFlowDirection));
                OnPropertyChanged(nameof(ItemTextAlignment));
            }
        }

        public bool IsDone
        {
            get => _isDone;
            set
            {
                if (SetProperty(ref _isDone, value))
                {
                    StatusChanged?.Invoke(this);
                    ContentChanged?.Invoke();
                }
            }
        }

        public bool IsBeingDragged
        {
            get => _isBeingDragged;
            set => SetProperty(ref _isBeingDragged, value);
        }

        public bool AnimateEntrance
        {
            get => _animateEntrance;
            set => SetProperty(ref _animateEntrance, value);
        }

        public ICommand DeleteCommand { get; }

        public TaskItemViewModel()
        {
            DeleteCommand = new RelayCommand(() => DeleteRequested?.Invoke(this));
        }

        public TaskItemViewModel(TaskItemModel model) : this()
        {
            if (model != null)
            {
                _text = model.Text;
                _isDone = model.IsDone;
            }
        }

        public TaskItemModel ToModel()
        {
            return new TaskItemModel
            {
                Text = Text,
                IsDone = IsDone
            };
        }
    }
}