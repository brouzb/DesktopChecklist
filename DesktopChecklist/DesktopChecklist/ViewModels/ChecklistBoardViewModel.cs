using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopChecklist.Core.Models;
using DesktopChecklist.Services.Implementations;
using DesktopChecklist.Themes;
using DesktopChecklist.ViewModels.Common;

namespace DesktopChecklist.ViewModels
{
    public class ChecklistBoardViewModel : ViewModelBase
    {
        private static readonly Regex _mdBoldRegex =
            new Regex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*", RegexOptions.Compiled);

        private string _id = Guid.NewGuid().ToString("N");
        private string _title = "Note";
        private double _x = 50;
        private double _y = 90;
        private double _width = 320;
        private double _height = 360;
        private bool _isExpanded = true;
        private bool _isMiniCollapsed;
        private bool _isChecklistMode;
        private bool _isPinnedOnTop;
        private string _noteContent = string.Empty;
        public const string DefaultGlassColor = "DEFAULT_GLASS";
        private string _boardColor = DefaultGlassColor;
        private double _fontSize = 15;
        private string _snapGroupId = string.Empty;
        private int _snapOrder;
        private double _collapsedSyncedWidth = double.NaN;
        private bool _isBold = true;
        private string _textDirection = "AUTO";
        private FlowDirection _lastDetectedBaseFlow = FlowDirection.RightToLeft;
        private int _selectedChars;
        private int _selectedLines;
        private bool _isFontSizePopupOpen;
        private string _newItemText = string.Empty;
        private Brush _cachedCardBackground;

        // Offline QR Code state
        private bool _isQrOverlayOpen;
        private ImageSource _qrImage;
        private string _qrErrorMessage = string.Empty;
        private int _qrSecondsRemaining;
        private DispatcherTimer _qrTimer;

        public event Action<ChecklistBoardViewModel> DeleteRequested;
        public event Action<ChecklistBoardViewModel> DuplicateOrAddRequested;
        public event Func<ChecklistBoardViewModel, Task<bool>> ExportRequested;
        public event Action DataChanged;

        public string Id { get => _id; set => SetProperty(ref _id, value); }

        public string SnapGroupId
        {
            get => _snapGroupId ?? string.Empty;
            set => SetProperty(ref _snapGroupId, value ?? string.Empty);
        }

        public int SnapOrder
        {
            get => _snapOrder;
            set => SetProperty(ref _snapOrder, value);
        }

        public double CollapsedSyncedWidth
        {
            get => _collapsedSyncedWidth;
            set => SetProperty(ref _collapsedSyncedWidth, value);
        }

        public string Title
        {
            get => _title;
            set
            {
                if (SetProperty(ref _title, value))
                {
                    OnPropertyChanged(nameof(FirstWordTitle));
                    OnPropertyChanged(nameof(CollapsedTitle));
                    RefreshDirectionState();
                    NotifyDataChanged();
                }
            }
        }

        public string CollapsedTitle
        {
            get
            {
                string raw = (_title ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(raw)) return string.Empty;
                var si = new System.Globalization.StringInfo(raw);
                return si.LengthInTextElements <= 20 ? raw : si.SubstringByTextElements(0, 20) + "\u2026";
            }
        }

        public string FirstWordTitle => CollapsedTitle;

        public double X
        {
            get => _x;
            set => SetProperty(ref _x, Math.Max(0, value));
        }

        public double Y
        {
            get => _y;
            set => SetProperty(ref _y, Math.Max(0, value));
        }

        public double Width
        {
            get => _width;
            set
            {
                double clamped = DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round(value), 240, 760);
                if (SetProperty(ref _width, clamped))
                {
                    OnPropertyChanged(nameof(CardSizeSliderValue));
                    OnPropertyChanged(nameof(CardDimensionsText));
                    NotifyDataChanged();
                }
            }
        }

        public double Height
        {
            get => _height;
            set
            {
                double clamped = DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round(value), 180, 860);
                if (SetProperty(ref _height, clamped))
                {
                    OnPropertyChanged(nameof(CardDimensionsText));
                    NotifyDataChanged();
                }
            }
        }

        public void SetSizeSilently(double width, double height)
        {
            double w = DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round(width), 240, 760);
            double h = DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round(height), 180, 860);
            bool changed = false;
            if (Math.Abs(_width - w) >= 1) { _width = w; OnPropertyChanged(nameof(Width)); OnPropertyChanged(nameof(CardSizeSliderValue)); changed = true; }
            if (Math.Abs(_height - h) >= 1) { _height = h; OnPropertyChanged(nameof(Height)); changed = true; }
            if (changed) OnPropertyChanged(nameof(CardDimensionsText));
        }

        public double CardSizeSliderValue
        {
            get => _width;
            set
            {
                double newWidth = DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round(value), 240, 640);
                double delta = newWidth - _width;
                if (Math.Abs(delta) >= 1)
                {
                    _width = newWidth;
                    _height = DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round(_height + delta * 1.05), 180, 760);
                    OnPropertyChanged(nameof(Width));
                    OnPropertyChanged(nameof(Height));
                    OnPropertyChanged(nameof(CardSizeSliderValue));
                    OnPropertyChanged(nameof(CardDimensionsText));
                    NotifyDataChanged();
                }
            }
        }

        public string CardDimensionsText => $"{Width:0} × {Height:0}";

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (SetProperty(ref _isExpanded, value))
                {
                    if (_isMiniCollapsed != !value)
                    {
                        _isMiniCollapsed = !value;
                        OnPropertyChanged(nameof(IsMiniCollapsed));
                    }
                    if (!value && IsQrOverlayOpen) CloseQrOverlay();
                    if (!value && IsFontSizePopupOpen) IsFontSizePopupOpen = false;
                    NotifyDataChanged();
                }
            }
        }

        public bool IsMiniCollapsed
        {
            get => !_isExpanded;
            set => IsExpanded = !value;
        }

        private void ExecuteToggleExpand()
        {
            IsExpanded = !IsExpanded;
        }


        public bool IsChecklistMode
        {
            get => _isChecklistMode;
            set
            {
                if (SetProperty(ref _isChecklistMode, value))
                {
                    OnPropertyChanged(nameof(ModeIcon));
                    OnPropertyChanged(nameof(ModeBadgeText));
                    OnPropertyChanged(nameof(ModeToggleToolTip));
                    RefreshDirectionState();
                    NotifyDataChanged();
                }
            }
        }

        public bool IsPinnedOnTop
        {
            get => _isPinnedOnTop;
            set
            {
                if (SetProperty(ref _isPinnedOnTop, value))
                {
                    OnPropertyChanged(nameof(PinToolTip));
                    _cachedCardBackground = null;
                    OnPropertyChanged(nameof(CardBackgroundBrush));
                    NotifyDataChanged();
                }
            }
        }

        public string PinToolTip => IsPinnedOnTop
            ? "Pinned on top (click to return to desktop)"
            : "Pin on top of all windows";

        public string ModeIcon => IsChecklistMode ? "☑" : "📝";
        public string ModeBadgeText => IsChecklistMode ? "⇄ Note" : "⇄ List";
        public string ModeToggleToolTip => IsChecklistMode ? "Convert to Note" : "Convert to Checklist";

        public string NoteContent
        {
            get => _noteContent ?? string.Empty;
            set
            {
                if (SetProperty(ref _noteContent, value))
                {
                    var newBase = DetectCardBaseFlowDirection();
                    if (newBase != _lastDetectedBaseFlow)
                    {
                        _lastDetectedBaseFlow = newBase;
                        RefreshDirectionState();
                    }
                    NotifyDataChanged();
                }
            }
        }


        public string BoardColor
        {
            get => string.IsNullOrEmpty(_boardColor) ? DefaultGlassColor : _boardColor;
            set
            {
                if (SetProperty(ref _boardColor, value))
                {
                    _cachedCardBackground = null;
                    OnPropertyChanged(nameof(CardBackgroundBrush));
                    NotifyDataChanged();
                }
            }
        }

        public double FontSize
        {
            get => _fontSize >= 10 && _fontSize <= 32 ? _fontSize : 15;
            set
            {
                double clamped = DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round(value), 10, 32);
                if (SetProperty(ref _fontSize, clamped))
                {
                    OnPropertyChanged(nameof(FontSizeText));
                    NotifyDataChanged();
                }
            }
        }

        public string FontSizeText => $"{FontSize:0}px";

        public bool IsBold
        {
            get => _isBold;
            set
            {
                if (SetProperty(ref _isBold, value))
                {
                    OnPropertyChanged(nameof(ContentFontWeight));
                    NotifyDataChanged();
                }
            }
        }

        public FontWeight ContentFontWeight => IsBold ? FontWeights.Bold : FontWeights.Normal;

        public static string NormalizeTextDirection(string value) => "AUTO";

        public static FlowDirection? TryDetectFirstStrongDirection(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;

            foreach (char ch in text)
            {
                if ((ch >= '\u0660' && ch <= '\u0669') || (ch >= '\u06F0' && ch <= '\u06F9'))
                    continue;

                if ((ch >= '\u0590' && ch <= '\u08FF') ||
                    (ch >= '\uFB1D' && ch <= '\uFDFF') ||
                    (ch >= '\uFE70' && ch <= '\uFEFF'))
                {
                    if (char.IsLetter(ch))
                        return FlowDirection.RightToLeft;
                }
                else if (char.IsLetter(ch))
                {
                    return FlowDirection.LeftToRight;
                }
            }

            return null;
        }

        public static FlowDirection DetectFirstStrongDirection(string text, FlowDirection fallback)
        {
            return TryDetectFirstStrongDirection(text) ?? fallback;
        }

        public static TextAlignment ResolveTextAlignment(string visualMode, FlowDirection lineFlowDirection)
        {
            string norm = NormalizeTextDirection(visualMode);

            // AUTO: each line aligns to its own leading edge (Visual Right for Persian/RTL, Visual Left for English/LTR)
            if (norm == "AUTO")
                return TextAlignment.Left;

            if (norm == "CENTER")
                return TextAlignment.Center;

            bool wantVisualRight = (norm == "RTL");
            if (lineFlowDirection == FlowDirection.RightToLeft)
                return wantVisualRight ? TextAlignment.Left : TextAlignment.Right;

            return wantVisualRight ? TextAlignment.Right : TextAlignment.Left;
        }

        private static bool IsDefaultGeneratedTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return true;
            string t = title.Trim();
            if (t.Equals("Note", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("Checklist", StringComparison.OrdinalIgnoreCase))
                return true;

            return Regex.IsMatch(t, @"^(Note|List)\s+\d+$", RegexOptions.IgnoreCase);
        }

        public FlowDirection DetectCardBaseFlowDirection()
        {
            if (IsChecklistMode)
            {
                foreach (var task in Tasks)
                {
                    if (task == null || string.IsNullOrWhiteSpace(task.Text)) continue;
                    var dir = TryDetectFirstStrongDirection(task.Text);
                    if (dir.HasValue) return dir.Value;
                }

                if (Tasks.Count == 0 && !string.IsNullOrWhiteSpace(NewItemText))
                {
                    var dir = TryDetectFirstStrongDirection(NewItemText);
                    if (dir.HasValue) return dir.Value;
                }
            }
            else if (!string.IsNullOrEmpty(NoteContent))
            {
                var dir = TryDetectFirstStrongDirection(NoteContent);
                if (dir.HasValue) return dir.Value;
            }

            if (!string.IsNullOrWhiteSpace(Title) && !IsDefaultGeneratedTitle(Title))
            {
                var titleDir = TryDetectFirstStrongDirection(Title);
                if (titleDir.HasValue) return titleDir.Value;
            }

            return FlowDirection.RightToLeft;
        }

        public void EnableAutoDirection()
        {
            TextDirection = "AUTO";
        }

        public string TextDirection
        {
            get => NormalizeTextDirection(_textDirection);
            set
            {
                string norm = NormalizeTextDirection(value);
                if (SetProperty(ref _textDirection, norm))
                {
                    OnPropertyChanged(nameof(DirectionButtonText));
                    RefreshDirectionState();
                    NotifyDataChanged();
                }
            }
        }

        public FlowDirection EffectiveFlowDirection => DetectCardBaseFlowDirection();

        public TextAlignment EffectiveTextAlignment =>
            ResolveTextAlignment(TextDirection, EffectiveFlowDirection);

        public FlowDirection TitleFlowDirection =>
            DetectFirstStrongDirection(Title, EffectiveFlowDirection);

        public TextAlignment TitleTextAlignment =>
            ResolveTextAlignment(TextDirection, TitleFlowDirection);

        public FlowDirection NewItemFlowDirection =>
            DetectFirstStrongDirection(NewItemText, EffectiveFlowDirection);

        public TextAlignment NewItemTextAlignment =>
            ResolveTextAlignment(TextDirection, NewItemFlowDirection);

        public string DirectionButtonText => "Auto";

        public string DirectionToolTip =>
            $"Auto per-line (Base: {(EffectiveFlowDirection == FlowDirection.LeftToRight ? "LTR" : "RTL")})";

        private void RefreshDirectionState()
        {
            var baseFlow = EffectiveFlowDirection;
            _lastDetectedBaseFlow = baseFlow;
            OnPropertyChanged(nameof(EffectiveFlowDirection));
            OnPropertyChanged(nameof(EffectiveTextAlignment));
            OnPropertyChanged(nameof(TitleFlowDirection));
            OnPropertyChanged(nameof(TitleTextAlignment));
            OnPropertyChanged(nameof(NewItemFlowDirection));
            OnPropertyChanged(nameof(NewItemTextAlignment));
            OnPropertyChanged(nameof(DirectionToolTip));

            foreach (var task in Tasks)
            {
                task.SetBoardDirectionState(TextDirection, baseFlow);
            }
        }

        public bool IsSelectionActive => _selectedChars > 0;

        public string StatsText
        {
            get
            {
                if (_selectedChars > 0)
                    return $"Sel: {_selectedChars} ch \u00B7 {_selectedLines} ln";

                if (IsChecklistMode)
                {
                    int totalLines = Tasks.Count;
                    int totalChars = Tasks.Sum(t => t?.Text?.Length ?? 0);
                    return $"{totalChars} ch \u00B7 {totalLines} ln";
                }

                string s = StripMarkdownBold(NoteContent ?? string.Empty);
                int chars = s.Length;
                int lines = chars == 0 ? 0 : CountLines(s);
                return $"{chars} ch \u00B7 {lines} ln";
            }
        }

        public void UpdateSelectionStats(string selectedText)
        {
            int c = string.IsNullOrEmpty(selectedText) ? 0 : selectedText.Length;
            int l = c == 0 ? 0 : CountLines(selectedText);
            if (_selectedChars != c || _selectedLines != l)
            {
                _selectedChars = c;
                _selectedLines = l;
                OnPropertyChanged(nameof(IsSelectionActive));
                OnPropertyChanged(nameof(StatsText));
            }
        }

        public static string StripMarkdownBold(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf("**", StringComparison.Ordinal) < 0)
                return text ?? string.Empty;
            return _mdBoldRegex.Replace(text, "$1");
        }

        private static int CountLines(string text)
        {
            int count = 1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n') count++;
                else if (text[i] == '\r')
                {
                    count++;
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                }
            }
            return count;
        }

        public bool IsFontSizePopupOpen
        {
            get => _isFontSizePopupOpen;
            set
            {
                if (SetProperty(ref _isFontSizePopupOpen, value) && value && IsQrOverlayOpen)
                {
                    CloseQrOverlay();
                }
            }
        }

        public bool IsQrOverlayOpen
        {
            get => _isQrOverlayOpen;
            set => SetProperty(ref _isQrOverlayOpen, value);
        }

        public ImageSource QrImage
        {
            get => _qrImage;
            set
            {
                if (SetProperty(ref _qrImage, value))
                    OnPropertyChanged(nameof(HasQrImage));
            }
        }

        public string QrErrorMessage
        {
            get => _qrErrorMessage;
            set
            {
                if (SetProperty(ref _qrErrorMessage, value))
                {
                    OnPropertyChanged(nameof(HasQrError));
                    OnPropertyChanged(nameof(HasQrImage));
                }
            }
        }

        public bool HasQrError => !string.IsNullOrEmpty(_qrErrorMessage);
        public bool HasQrImage => _qrImage != null && string.IsNullOrEmpty(_qrErrorMessage);

        public int QrSecondsRemaining
        {
            get => _qrSecondsRemaining;
            set
            {
                if (SetProperty(ref _qrSecondsRemaining, value))
                    OnPropertyChanged(nameof(QrCountdownText));
            }
        }

        public string QrCountdownText => $"{QrSecondsRemaining}s";

        public string NewItemText
        {
            get => _newItemText;
            set
            {
                if (SetProperty(ref _newItemText, value))
                {
                    if (Tasks.Count == 0)
                        RefreshDirectionState();
                    else
                    {
                        OnPropertyChanged(nameof(NewItemFlowDirection));
                        OnPropertyChanged(nameof(NewItemTextAlignment));
                    }
                }
            }
        }

        public ObservableCollection<TaskItemViewModel> Tasks { get; } = new ObservableCollection<TaskItemViewModel>();

        public Brush CardBackgroundBrush
        {
            get
            {
                if (_cachedCardBackground != null) return _cachedCardBackground;
                if (string.Equals(BoardColor, DefaultGlassColor, StringComparison.OrdinalIgnoreCase))
                {
                    var defaultGlass = new LinearGradientBrush
                    {
                        StartPoint = new Point(0, 0),
                        EndPoint = new Point(0.35, 1)
                    };
                    if (_isPinnedOnTop)
                    {
                        defaultGlass.GradientStops.Add(new GradientStop(Color.FromArgb(0xDC, 255, 255, 255), 0.0));
                        defaultGlass.GradientStops.Add(new GradientStop(Color.FromArgb(0xBE, 255, 255, 255), 0.48));
                        defaultGlass.GradientStops.Add(new GradientStop(Color.FromArgb(0xCE, 255, 255, 255), 1.0));
                    }
                    else
                    {
                        defaultGlass.GradientStops.Add(new GradientStop(Color.FromArgb(0xB8, 255, 255, 255), 0.0));
                        defaultGlass.GradientStops.Add(new GradientStop(Color.FromArgb(0x82, 255, 255, 255), 0.48));
                        defaultGlass.GradientStops.Add(new GradientStop(Color.FromArgb(0xA4, 255, 255, 255), 1.0));
                    }
                    defaultGlass.Freeze();
                    _cachedCardBackground = defaultGlass;
                    return _cachedCardBackground;
                }
                Color raw = ColorPalettes.ParseHex(BoardColor, Color.FromRgb(216, 238, 254));
                Color tint = BoostPastel(raw, 0.82);

                byte aTop = _isPinnedOnTop ? (byte)239 : (byte)221;
                byte aMid = _isPinnedOnTop ? (byte)225 : (byte)200;
                byte aBot = _isPinnedOnTop ? (byte)233 : (byte)214;

                var glass = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(0.35, 1)
                };
                glass.GradientStops.Add(new GradientStop(MixWhite(tint, 0.38, aTop), 0.0));
                glass.GradientStops.Add(new GradientStop(MixWhite(tint, 0.06, aMid), 0.44));
                glass.GradientStops.Add(new GradientStop(MixWhite(tint, 0.18, aBot), 1.0));
                glass.Freeze();

                _cachedCardBackground = glass;
                return _cachedCardBackground;
            }
        }

        private static Color BoostPastel(Color c, double factor)
        {
            static byte B(byte v, double f) => (byte)DesktopChecklist.Core.Helpers.Compat.Clamp((int)Math.Round(255.0 - (255.0 - v) * f), 0, 255);
            return Color.FromRgb(B(c.R, factor), B(c.G, factor), B(c.B, factor));
        }

        private static Color MixWhite(Color c, double whiteRatio, byte alpha)
        {
            byte M(byte v) => (byte)DesktopChecklist.Core.Helpers.Compat.Clamp((int)Math.Round(v * (1.0 - whiteRatio) + 255.0 * whiteRatio), 0, 255);
            return Color.FromArgb(alpha, M(c.R), M(c.G), M(c.B));
        }

        public Brush CardBorderBrush => _defaultBorderBrush;
        private static readonly Brush _defaultBorderBrush = CreateFrozenBorder();
        private static Brush CreateFrozenBorder()
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(238, 255, 255, 255), 0.0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(148, 255, 255, 255), 0.48));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(212, 255, 255, 255), 1.0));
            brush.Freeze();
            return brush;
        }

        public ICommand ToggleExpandCommand { get; }
        public ICommand ToggleModeCommand { get; }
        public ICommand CycleDirectionCommand { get; }
        public ICommand TogglePinCommand { get; }
        public ICommand ToggleFontSizePopupCommand { get; }
        public ICommand ShowOrExtendQrCommand { get; }
        public ICommand ExtendQrTimeCommand { get; }
        public ICommand CloseQrCommand { get; }
        public ICommand AddTaskCommand { get; }
        public ICommand ChangeColorCommand { get; }
        public ICommand ResetColorCommand { get; }
        public ICommand ExportCommand { get; }
        public ICommand CopyCommand { get; }
        public ICommand DeleteBoardCommand { get; }
        public ICommand AddBoardFromHereCommand { get; }

        public ChecklistBoardViewModel()
        {
            ToggleExpandCommand = new RelayCommand(ExecuteToggleExpand);
            ToggleModeCommand = new RelayCommand(ExecuteToggleMode);
            CycleDirectionCommand = new RelayCommand(() => TextDirection = "AUTO");
            TogglePinCommand = new RelayCommand(() => IsPinnedOnTop = !IsPinnedOnTop);
            ToggleFontSizePopupCommand = new RelayCommand(() => IsFontSizePopupOpen = !IsFontSizePopupOpen);
            ShowOrExtendQrCommand = new RelayCommand(ExecuteShowOrExtendQr);
            ExtendQrTimeCommand = new RelayCommand(ExecuteExtendQrTime);
            CloseQrCommand = new RelayCommand(CloseQrOverlay);
            AddTaskCommand = new RelayCommand(ExecuteAddTask);
            ChangeColorCommand = new RelayCommand(() => BoardColor = ColorPalettes.GetRandomPastelHex(
                string.Equals(BoardColor, DefaultGlassColor, StringComparison.OrdinalIgnoreCase) ? null : BoardColor));
            ResetColorCommand = new RelayCommand(() => BoardColor = DefaultGlassColor);
            ExportCommand = new RelayCommand(async () => await ExecuteExportAsync());
            CopyCommand = new RelayCommand(ExecuteCopyContent);
            DeleteBoardCommand = new RelayCommand(() => DeleteRequested?.Invoke(this));
            AddBoardFromHereCommand = new RelayCommand(() => DuplicateOrAddRequested?.Invoke(this));
        }

        public ChecklistBoardViewModel(ChecklistBoardModel model) : this()
        {
            if (model != null)
            {
                _id = string.IsNullOrEmpty(model.Id) ? Guid.NewGuid().ToString("N") : model.Id;
                _title = model.Title ?? "Note";
                _x = Math.Max(0, model.X);
                _y = Math.Max(0, model.Y);
                _width = model.Width >= 220 ? model.Width : 320;
                _height = model.Height >= 160 ? model.Height : 360;
                _isExpanded = model.IsExpanded;
                _isMiniCollapsed = !model.IsExpanded;
                _isChecklistMode = model.IsChecklistMode;
                _isPinnedOnTop = model.IsPinnedOnTop;
                _snapGroupId = model.SnapGroupId ?? string.Empty;
                _snapOrder = model.SnapOrder;
                _noteContent = model.NoteContent ?? string.Empty;
                _boardColor = string.IsNullOrEmpty(model.BoardColor) ? DefaultGlassColor : model.BoardColor;
                _fontSize = model.FontSize >= 10 && model.FontSize <= 32 ? model.FontSize : 15;
                _isBold = model.IsBold;
                _textDirection = NormalizeTextDirection(model.TextDirection);

                if (model.Tasks != null)
                {
                    foreach (var taskModel in model.Tasks)
                    {
                        var taskVm = new TaskItemViewModel(taskModel);
                        AttachTaskEvents(taskVm);
                        Tasks.Add(taskVm);
                    }
                }

                RefreshDirectionState();
            }
        }

        private string GetPlainContentForTransfer()
        {
            string text = IsChecklistMode
                ? string.Join(Environment.NewLine, Tasks
                    .Where(t => t != null && !string.IsNullOrWhiteSpace(t.Text))
                    .Select(t => t.IsDone ? $"✔️ {t.Text.Trim()}" : t.Text.Trim()))
                : StripMarkdownBold((NoteContent ?? string.Empty).Trim());

            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(Title))
                text = Title.Trim();

            return text;
        }

        private void EnsureQrTimer()
        {
            if (_qrTimer != null) return;
            _qrTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _qrTimer.Tick += (s, e) =>
            {
                if (QrSecondsRemaining <= 1)
                {
                    CloseQrOverlay();
                }
                else
                {
                    QrSecondsRemaining -= 1;
                }
            };
        }

        public void ExecuteShowOrExtendQr()
        {
            if (!IsExpanded || IsMiniCollapsed)
            {
                _isMiniCollapsed = false;
                OnPropertyChanged(nameof(IsMiniCollapsed));
                IsExpanded = true;
            }
            if (IsFontSizePopupOpen) IsFontSizePopupOpen = false;

            if (IsQrOverlayOpen && HasQrImage)
            {
                ExecuteExtendQrTime();
                return;
            }

            string text = GetPlainContentForTransfer();
            if (string.IsNullOrWhiteSpace(text))
            {
                QrImage = null;
                QrErrorMessage = "This card is empty. Add some text first.";
                QrSecondsRemaining = 4;
                IsQrOverlayOpen = true;
                EnsureQrTimer();
                _qrTimer.Stop();
                _qrTimer.Start();
                return;
            }

            int utf8Bytes = Encoding.UTF8.GetByteCount(text);
            if (utf8Bytes > OfflineQrGenerator.MaxUtf8Bytes)
            {
                QrImage = null;
                QrErrorMessage =
                    $"Too long for a scannable QR code ({utf8Bytes} / {OfflineQrGenerator.MaxUtf8Bytes} bytes).\n" +
                    "Keep it under ~250 Persian or 500 English characters.";
                QrSecondsRemaining = 5;
                IsQrOverlayOpen = true;
                EnsureQrTimer();
                _qrTimer.Stop();
                _qrTimer.Start();
                return;
            }

            var bmp = OfflineQrGenerator.GenerateBitmap(text);
            if (bmp == null)
            {
                QrImage = null;
                QrErrorMessage = "Could not generate QR code for this text.";
                QrSecondsRemaining = 4;
                IsQrOverlayOpen = true;
                EnsureQrTimer();
                _qrTimer.Stop();
                _qrTimer.Start();
                return;
            }

            QrErrorMessage = string.Empty;
            QrImage = bmp;
            QrSecondsRemaining = 5;
            IsQrOverlayOpen = true;

            EnsureQrTimer();
            _qrTimer.Stop();
            _qrTimer.Start();
        }

        public void ExecuteExtendQrTime()
        {
            if (!IsQrOverlayOpen || !HasQrImage) return;
            QrSecondsRemaining = Math.Min(120, QrSecondsRemaining + 5);
            EnsureQrTimer();
            _qrTimer.Stop();
            _qrTimer.Start();
        }

        public void CloseQrOverlay()
        {
            _qrTimer?.Stop();
            IsQrOverlayOpen = false;
            QrSecondsRemaining = 0;
            QrImage = null;
            QrErrorMessage = string.Empty;
        }

        public void StopTimers()
        {
            _qrTimer?.Stop();
        }

        public void ExecuteAddTask()
        {
            if (string.IsNullOrWhiteSpace(NewItemText)) return;

            if (NewItemText.IndexOfAny(new[] { '\r', '\n' }) >= 0)
            {
                string multi = NewItemText;
                NewItemText = string.Empty;
                AddTasksFromMultilineText(multi);
                return;
            }

            if (TryParseChecklistLine(NewItemText, out string itemText, out bool isChecked))
            {
                var task = new TaskItemViewModel { Text = itemText, IsDone = isChecked };
                AttachTaskEvents(task);
                if (isChecked) Tasks.Add(task);
                else Tasks.Insert(Tasks.Count(t => !t.IsDone), task);
                NewItemText = string.Empty;
                RefreshDirectionState();
                NotifyDataChanged();
            }
        }

        public void AddTasksFromMultilineText(string rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText)) return;

            var rawLines = rawText.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            bool addedAny = false;

            foreach (var rawLine in rawLines)
            {
                if (!TryParseChecklistLine(rawLine, out string itemText, out bool isChecked))
                    continue;

                var task = new TaskItemViewModel { Text = itemText, IsDone = isChecked };
                AttachTaskEvents(task);
                if (isChecked) Tasks.Add(task);
                else Tasks.Insert(Tasks.Count(t => !t.IsDone), task);
                addedAny = true;
            }

            if (addedAny)
            {
                RefreshDirectionState();
                NotifyDataChanged();
            }
        }

        private static bool TryParseChecklistLine(string rawLine, out string itemText, out bool isChecked)
        {
            itemText = string.Empty;
            isChecked = false;
            if (string.IsNullOrWhiteSpace(rawLine)) return false;

            string text = rawLine.Trim();

            if (text.StartsWith("\u2714\uFE0F", StringComparison.Ordinal)) { isChecked = true; text = text.Substring(2).TrimStart(); }
            else if (text.StartsWith("\u2714", StringComparison.Ordinal)) { isChecked = true; text = text.Substring(1).TrimStart(); }
            else if (text.StartsWith("\u2705", StringComparison.Ordinal)) { isChecked = true; text = text.Substring(1).TrimStart(); }
            else if (text.StartsWith("\u2611", StringComparison.Ordinal)) { isChecked = true; text = text.Substring(1).TrimStart(); }
            else if (text.StartsWith("- [x]", StringComparison.OrdinalIgnoreCase) ||
                     text.StartsWith("* [x]", StringComparison.OrdinalIgnoreCase) ||
                     text.StartsWith("- [\u2713]", StringComparison.Ordinal) ||
                     text.StartsWith("[x]", StringComparison.OrdinalIgnoreCase) ||
                     text.StartsWith("[\u2713]", StringComparison.Ordinal))
            {
                isChecked = true;
                text = text.Substring(text.IndexOf(']') + 1).TrimStart();
            }
            else if (text.StartsWith("- [ ]", StringComparison.Ordinal) ||
                     text.StartsWith("* [ ]", StringComparison.Ordinal) ||
                     text.StartsWith("[ ]", StringComparison.Ordinal))
            {
                isChecked = false;
                text = text.Substring(text.IndexOf(']') + 1).TrimStart();
            }
            else if (text.StartsWith("\u2610", StringComparison.Ordinal))
            {
                isChecked = false;
                text = text.Substring(1).TrimStart();
            }
            else if (text.StartsWith("- ", StringComparison.Ordinal) ||
                     text.StartsWith("* ", StringComparison.Ordinal) ||
                     text.StartsWith("\u2022 ", StringComparison.Ordinal) ||
                     text.StartsWith("\u2013 ", StringComparison.Ordinal) ||
                     text.StartsWith("\u2014 ", StringComparison.Ordinal) ||
                     text.StartsWith("\u25AA ", StringComparison.Ordinal))
            {
                text = text.Substring(2).TrimStart();
            }

            if (string.IsNullOrWhiteSpace(text)) return false;

            itemText = text;
            return true;
        }

        private void ExecuteToggleMode()
        {
            if (!IsChecklistMode)
            {
                var rawLines = StripMarkdownBold(NoteContent ?? string.Empty).Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                foreach (var t in Tasks) DetachTaskEvents(t);
                Tasks.Clear();

                foreach (var rawLine in rawLines)
                {
                    if (TryParseChecklistLine(rawLine, out string itemText, out bool isChecked))
                    {
                        var task = new TaskItemViewModel { Text = itemText, IsDone = isChecked };
                        AttachTaskEvents(task);
                        Tasks.Add(task);
                    }
                }
                IsChecklistMode = true;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(NewItemText)) ExecuteAddTask();
                var lines = Tasks
                    .Where(t => t != null && !string.IsNullOrWhiteSpace(t.Text))
                    .Select(t => t.IsDone ? $"✔️ {t.Text.Trim()}" : t.Text.Trim());
                NoteContent = string.Join(Environment.NewLine, lines);
                IsChecklistMode = false;
            }
            RefreshDirectionState();
            NotifyDataChanged();
        }

        public void ExecuteCopyContent()
        {
            try
            {
                string textToCopy = GetPlainContentForTransfer();
                if (!string.IsNullOrEmpty(textToCopy))
                    Clipboard.SetDataObject(textToCopy, true);
            }
            catch { }
        }

        public async Task<bool> ExecuteExportAsync() =>
            ExportRequested != null && await ExportRequested.Invoke(this);

        private void DetachTaskEvents(TaskItemViewModel task)
        {
            if (task == null) return;
            task.DeleteRequested -= OnTaskDeleteRequested;
            task.StatusChanged -= OnTaskStatusChanged;
            task.ContentChanged -= OnTaskContentChanged;
        }

        private void AttachTaskEvents(TaskItemViewModel task)
        {
            task.SetBoardDirectionState(TextDirection, EffectiveFlowDirection);
            task.DeleteRequested += OnTaskDeleteRequested;
            task.StatusChanged += OnTaskStatusChanged;
            task.ContentChanged += OnTaskContentChanged;
        }

        private void OnTaskContentChanged()
        {
            RefreshDirectionState();
            NotifyDataChanged();
        }

        private void OnTaskDeleteRequested(TaskItemViewModel task)
        {
            DetachTaskEvents(task);
            Tasks.Remove(task);
            RefreshDirectionState();
            NotifyDataChanged();
        }

        private void OnTaskStatusChanged(TaskItemViewModel task)
        {
            int currentIdx = Tasks.IndexOf(task);
            if (currentIdx < 0) return;
            int targetIdx = Tasks.Count(t => !ReferenceEquals(t, task) && !t.IsDone);
            if (currentIdx != targetIdx && targetIdx < Tasks.Count) Tasks.Move(currentIdx, targetIdx);
            RefreshDirectionState();
            NotifyDataChanged();
        }

        public bool ApplyExternalContent(string newTitle, bool updateTitle, bool isChecklistMode, string noteContent, List<TaskItemModel> tasks)
        {
            bool changed = false;

            if (updateTitle && !string.IsNullOrWhiteSpace(newTitle) && !string.Equals(_title, newTitle, StringComparison.Ordinal))
            {
                _title = newTitle;
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(FirstWordTitle));
                changed = true;
            }

            if (_isChecklistMode != isChecklistMode)
            {
                _isChecklistMode = isChecklistMode;
                OnPropertyChanged(nameof(IsChecklistMode));
                OnPropertyChanged(nameof(ModeIcon));
                OnPropertyChanged(nameof(ModeBadgeText));
                OnPropertyChanged(nameof(ModeToggleToolTip));
                changed = true;
            }

            if (isChecklistMode)
            {
                var incoming = tasks ?? new List<TaskItemModel>();
                bool tasksDiffer = Tasks.Count != incoming.Count;
                if (!tasksDiffer)
                {
                    for (int i = 0; i < incoming.Count; i++)
                    {
                        if (!string.Equals(Tasks[i].Text ?? string.Empty, incoming[i].Text ?? string.Empty, StringComparison.Ordinal) ||
                            Tasks[i].IsDone != incoming[i].IsDone)
                        {
                            tasksDiffer = true;
                            break;
                        }
                    }
                }

                if (tasksDiffer)
                {
                    foreach (var oldTask in Tasks) DetachTaskEvents(oldTask);
                    Tasks.Clear();
                    foreach (var item in incoming)
                    {
                        var vm = new TaskItemViewModel(item);
                        AttachTaskEvents(vm);
                        Tasks.Add(vm);
                    }
                    changed = true;
                }
            }
            else
            {
                string currentNorm = (_noteContent ?? string.Empty).Replace("\r\n", "\n");
                string incomingNorm = (noteContent ?? string.Empty).Replace("\r\n", "\n");
                if (!string.Equals(currentNorm, incomingNorm, StringComparison.Ordinal))
                {
                    _noteContent = noteContent ?? string.Empty;
                    OnPropertyChanged(nameof(NoteContent));
                    changed = true;
                }
            }

            if (changed)
            {
                RefreshDirectionState();
                OnPropertyChanged(nameof(StatsText));
            }
            return changed;
        }

        public void NotifyDataChanged() { OnPropertyChanged(nameof(StatsText)); DataChanged?.Invoke(); }

        public ChecklistBoardModel ToModel() => new ChecklistBoardModel
        {
            Id = Id, Title = Title, X = X, Y = Y, Width = Width, Height = Height,
            IsExpanded = IsExpanded, IsMiniCollapsed = IsMiniCollapsed, IsChecklistMode = IsChecklistMode,
            IsPinnedOnTop = IsPinnedOnTop,
            SnapGroupId = SnapGroupId, SnapOrder = SnapOrder,
            NoteContent = NoteContent, BoardColor = BoardColor, FontSize = FontSize, IsBold = IsBold, TextDirection = TextDirection,
            Tasks = Tasks.Select(t => t.ToModel()).ToList()
        };
    }
}