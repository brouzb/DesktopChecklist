using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using DesktopChecklist.ViewModels;

namespace DesktopChecklist.Views.Controls
{
    public class MarkdownRichTextBox : RichTextBox
    {
        private static readonly Regex BoldSpanRegex = new Regex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*", RegexOptions.Compiled);
        private bool _isInternalUpdate;
        private bool _hasPendingSync;
        private readonly DispatcherTimer _syncDebounceTimer;
        private FlowDirection _lastDocBaseFlow = FlowDirection.RightToLeft;

        public static readonly DependencyProperty MarkdownTextProperty =
            DependencyProperty.Register(
                nameof(MarkdownText),
                typeof(string),
                typeof(MarkdownRichTextBox),
                new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnMarkdownTextChanged));

        public static readonly DependencyProperty DefaultIsBoldProperty =
            DependencyProperty.Register(
                nameof(DefaultIsBold),
                typeof(bool),
                typeof(MarkdownRichTextBox),
                new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnDefaultIsBoldChanged));

        public static readonly DependencyProperty VisualAlignModeProperty =
            DependencyProperty.Register(
                nameof(VisualAlignMode),
                typeof(string),
                typeof(MarkdownRichTextBox),
                new FrameworkPropertyMetadata("AUTO", OnVisualAlignModeChanged));

        public static readonly DependencyProperty FallbackFlowDirectionProperty =
            DependencyProperty.Register(
                nameof(FallbackFlowDirection),
                typeof(FlowDirection),
                typeof(MarkdownRichTextBox),
                new FrameworkPropertyMetadata(FlowDirection.RightToLeft, OnFallbackFlowDirectionChanged));

        public string MarkdownText
        {
            get => (string)GetValue(MarkdownTextProperty);
            set => SetValue(MarkdownTextProperty, value);
        }

        public bool DefaultIsBold
        {
            get => (bool)GetValue(DefaultIsBoldProperty);
            set => SetValue(DefaultIsBoldProperty, value);
        }

        public string VisualAlignMode
        {
            get => (string)GetValue(VisualAlignModeProperty);
            set => SetValue(VisualAlignModeProperty, value);
        }

        public FlowDirection FallbackFlowDirection
        {
            get => (FlowDirection)GetValue(FallbackFlowDirectionProperty);
            set => SetValue(FallbackFlowDirectionProperty, value);
        }

        public MarkdownRichTextBox()
        {
            FlowDirection = FlowDirection.LeftToRight;
            AcceptsReturn = true;
            AcceptsTab = true;
            IsDocumentEnabled = false;
            SpellCheck.IsEnabled = false;

            _syncDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _syncDebounceTimer.Tick += OnSyncDebounceTick;

            Document = CreateBaseDocument();

            CommandBindings.Add(new CommandBinding(EditingCommands.ToggleBold, OnToggleBoldCommand));
            DataObject.AddPastingHandler(this, OnPasting);
            Loaded += OnControlLoaded;
            Unloaded += OnControlUnloaded;
        }

        private FlowDocument CreateBaseDocument()
        {
            return new FlowDocument
            {
                PagePadding = new Thickness(4, 2, 4, 2),
                PageWidth = double.NaN,
                FlowDirection = FlowDirection.LeftToRight,
                FontWeight = FontWeights.Normal
            };
        }

        private void OnControlLoaded(object sender, RoutedEventArgs e)
        {
            LoadDocumentFromMarkdown(MarkdownText ?? string.Empty);
        }

        private void OnControlUnloaded(object sender, RoutedEventArgs e)
        {
            FlushPendingSync();
        }

        private void OnSyncDebounceTick(object sender, EventArgs e)
        {
            _syncDebounceTimer.Stop();
            if (_hasPendingSync)
            {
                _hasPendingSync = false;
                SyncMarkdownFromDocument();
            }
        }

        public void FlushPendingSync()
        {
            _syncDebounceTimer.Stop();
            if (_hasPendingSync)
            {
                _hasPendingSync = false;
                SyncMarkdownFromDocument();
            }
        }

        private void ScheduleMarkdownSync()
        {
            _hasPendingSync = true;
            _syncDebounceTimer.Stop();
            _syncDebounceTimer.Start();
        }

        private static void OnMarkdownTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MarkdownRichTextBox box && !box._isInternalUpdate && box.IsLoaded)
            {
                box._syncDebounceTimer.Stop();
                box._hasPendingSync = false;
                box.LoadDocumentFromMarkdown(e.NewValue as string ?? string.Empty);
            }
        }

        private static void OnDefaultIsBoldChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MarkdownRichTextBox box && !box._isInternalUpdate && box.IsLoaded)
            {
                box._syncDebounceTimer.Stop();
                box._hasPendingSync = false;
                box.ApplyWholeDocumentBold((bool)e.NewValue);
            }
        }

        private static void OnVisualAlignModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MarkdownRichTextBox box && !box._isInternalUpdate && box.IsLoaded)
            {
                box.ApplySmartDirectionsToAllParagraphs();
            }
        }

        private static void OnFallbackFlowDirectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MarkdownRichTextBox box && !box._isInternalUpdate && box.IsLoaded)
            {
                box.ApplySmartDirectionsToAllParagraphs();
            }
        }

        private void OnToggleBoldCommand(object sender, ExecutedRoutedEventArgs e)
        {
            ToggleBoldOnSelection();
            e.Handled = true;
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            var mods = Keyboard.Modifiers;
            bool isCtrlOnly = (mods & ModifierKeys.Control) == ModifierKeys.Control &&
                              (mods & (ModifierKeys.Alt | ModifierKeys.Shift | ModifierKeys.Windows)) == ModifierKeys.None;

            if (isCtrlOnly && (e.Key == Key.B || (e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.B)))
            {
                ToggleBoldOnSelection();
                e.Handled = true;
                return;
            }

            base.OnPreviewKeyDown(e);
        }

        private void OnPasting(object sender, DataObjectPastingEventArgs e)
        {
            if (e == null || e.DataObject == null) return;

            string pasted = null;
            if (e.DataObject.GetDataPresent(DataFormats.UnicodeText))
                pasted = e.DataObject.GetData(DataFormats.UnicodeText) as string;
            else if (e.DataObject.GetDataPresent(DataFormats.Text))
                pasted = e.DataObject.GetData(DataFormats.Text) as string;

            e.CancelCommand();
            if (string.IsNullOrEmpty(pasted)) return;

            string normalized = pasted.Replace("\r\n", "\n").Replace("\r", "\n");
            Selection.Text = normalized;
            Selection.Select(Selection.End, Selection.End);
            ApplySmartDirectionsToAllParagraphs();
            _syncDebounceTimer.Stop();
            _hasPendingSync = false;
            SyncMarkdownFromDocument();
        }

        private void ToggleBoldOnSelection()
        {
            object currentWeight = Selection.GetPropertyValue(TextElement.FontWeightProperty);
            bool isCurrentlyBold = currentWeight is FontWeight fw &&
                                   fw.ToOpenTypeWeight() >= FontWeights.SemiBold.ToOpenTypeWeight();
            FontWeight targetWeight = isCurrentlyBold ? FontWeights.Normal : FontWeights.Bold;

            Selection.ApplyPropertyValue(TextElement.FontWeightProperty, targetWeight);
            _syncDebounceTimer.Stop();
            _hasPendingSync = false;
            SyncMarkdownFromDocument();
        }

        private void ApplyWholeDocumentBold(bool bold)
        {
            _isInternalUpdate = true;
            try
            {
                FontWeight target = bold ? FontWeights.Bold : FontWeights.Normal;
                foreach (var block in Document.Blocks)
                {
                    if (block is Paragraph p)
                        p.FontWeight = target;
                }

                var fullRange = new TextRange(Document.ContentStart, Document.ContentEnd);
                fullRange.ApplyPropertyValue(TextElement.FontWeightProperty, target);

                string synced = SerializeDocumentToMarkdown(out _, out _);
                if (!string.Equals(MarkdownText ?? string.Empty, synced, StringComparison.Ordinal))
                {
                    SetCurrentValue(MarkdownTextProperty, synced);
                }
            }
            finally
            {
                _isInternalUpdate = false;
            }
        }

        protected override void OnTextChanged(TextChangedEventArgs e)
        {
            base.OnTextChanged(e);
            if (_isInternalUpdate || !IsLoaded) return;

            ApplySmartDirectionFast();
            ScheduleMarkdownSync();
        }

        protected override void OnSelectionChanged(RoutedEventArgs e)
        {
            base.OnSelectionChanged(e);
            if (DataContext is ChecklistBoardViewModel vm)
            {
                if (Selection == null || Selection.IsEmpty)
                    vm.UpdateSelectionStats(string.Empty);
                else
                    vm.UpdateSelectionStats(Selection.Text);
            }
        }

        protected override void OnPreviewLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            FlushPendingSync();
            base.OnPreviewLostKeyboardFocus(e);
        }

        protected override void OnLostFocus(RoutedEventArgs e)
        {
            FlushPendingSync();
            base.OnLostFocus(e);
            if (DataContext is ChecklistBoardViewModel vm)
            {
                vm.UpdateSelectionStats(string.Empty);
            }
        }

        private FlowDirection ResolveBaseFlowForDocument(string mode)
        {
            if (mode == "LTR") return FlowDirection.LeftToRight;
            if (mode == "RTL") return FlowDirection.RightToLeft;

            if (Document != null)
            {
                foreach (var block in Document.Blocks)
                {
                    if (block is Paragraph p)
                    {
                        var found = DetectInlinesDirection(p.Inlines);
                        if (found.HasValue) return found.Value;
                    }
                }
            }

            return FallbackFlowDirection;
        }

        private void ApplySmartDirectionFast()
        {
            if (Document == null) return;

            string mode = ChecklistBoardViewModel.NormalizeTextDirection(VisualAlignMode);
            var activeParagraph = CaretPosition?.Paragraph;

            if (activeParagraph == null)
            {
                ApplySmartDirectionsToAllParagraphs();
                return;
            }

            FlowDirection baseFlow = ResolveBaseFlowForDocument(mode);
            if (baseFlow != _lastDocBaseFlow)
            {
                _lastDocBaseFlow = baseFlow;
                ApplySmartDirectionsToAllParagraphs();
                return;
            }

            FlowDirection paraFlow = DetectInlinesDirection(activeParagraph.Inlines) ?? baseFlow;
            TextAlignment paraAlign = ChecklistBoardViewModel.ResolveTextAlignment(mode, paraFlow);

            if (activeParagraph.FlowDirection != paraFlow)
                activeParagraph.FlowDirection = paraFlow;
            if (activeParagraph.TextAlignment != paraAlign)
                activeParagraph.TextAlignment = paraAlign;
        }

        private void ApplySmartDirectionsToAllParagraphs()
        {
            if (Document == null) return;
            string mode = ChecklistBoardViewModel.NormalizeTextDirection(VisualAlignMode);
            FlowDirection baseFlow = ResolveBaseFlowForDocument(mode);
            _lastDocBaseFlow = baseFlow;

            foreach (var block in Document.Blocks)
            {
                if (block is Paragraph p)
                {
                    FlowDirection paraFlow = DetectInlinesDirection(p.Inlines) ?? baseFlow;
                    TextAlignment paraAlign = ChecklistBoardViewModel.ResolveTextAlignment(mode, paraFlow);

                    if (p.FlowDirection != paraFlow)
                        p.FlowDirection = paraFlow;
                    if (p.TextAlignment != paraAlign)
                        p.TextAlignment = paraAlign;
                }
            }
        }

        private static FlowDirection? DetectInlinesDirection(InlineCollection inlines)
        {
            foreach (var inline in inlines)
            {
                if (inline is Run run && !string.IsNullOrEmpty(run.Text))
                {
                    var found = ChecklistBoardViewModel.TryDetectFirstStrongDirection(run.Text);
                    if (found.HasValue) return found.Value;
                }
                else if (inline is Span span)
                {
                    var found = DetectInlinesDirection(span.Inlines);
                    if (found.HasValue) return found.Value;
                }
            }
            return null;
        }

        private void LoadDocumentFromMarkdown(string markdown)
        {
            _isInternalUpdate = true;
            try
            {
                var doc = CreateBaseDocument();
                string text = markdown ?? string.Empty;
                bool hasMarkdownBold = text.IndexOf("**", StringComparison.Ordinal) >= 0 && BoldSpanRegex.IsMatch(text);
                bool defaultBold = !hasMarkdownBold && DefaultIsBold;

                string mode = ChecklistBoardViewModel.NormalizeTextDirection(VisualAlignMode);
                string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);

                FlowDirection baseFlow;
                if (mode == "LTR") baseFlow = FlowDirection.LeftToRight;
                else if (mode == "RTL") baseFlow = FlowDirection.RightToLeft;
                else
                {
                    baseFlow = ChecklistBoardViewModel.TryDetectFirstStrongDirection(text) ?? FallbackFlowDirection;
                }
                _lastDocBaseFlow = baseFlow;

                foreach (var line in lines)
                {
                    FlowDirection paraFlow = ChecklistBoardViewModel.DetectFirstStrongDirection(line, baseFlow);
                    TextAlignment paraAlign = ChecklistBoardViewModel.ResolveTextAlignment(mode, paraFlow);

                    var p = new Paragraph
                    {
                        Margin = new Thickness(0),
                        FlowDirection = paraFlow,
                        TextAlignment = paraAlign,
                        FontWeight = defaultBold ? FontWeights.Bold : FontWeights.Normal
                    };

                    if (line.Length > 0)
                    {
                        if (hasMarkdownBold)
                        {
                            foreach (var seg in ParseLineSegments(line))
                            {
                                p.Inlines.Add(new Run(seg.Text)
                                {
                                    FontWeight = seg.IsBold ? FontWeights.Bold : FontWeights.Normal
                                });
                            }
                        }
                        else
                        {
                            p.Inlines.Add(new Run(line)
                            {
                                FontWeight = defaultBold ? FontWeights.Bold : FontWeights.Normal
                            });
                        }
                    }

                    doc.Blocks.Add(p);
                }

                Document = doc;
            }
            finally
            {
                _isInternalUpdate = false;
            }
        }

        private static IEnumerable<(string Text, bool IsBold)> ParseLineSegments(string line)
        {
            int pos = 0;
            foreach (Match m in BoldSpanRegex.Matches(line))
            {
                if (m.Index > pos)
                    yield return (line.Substring(pos, m.Index - pos), false);

                yield return (m.Groups[1].Value, true);
                pos = m.Index + m.Length;
            }

            if (pos < line.Length)
                yield return (line.Substring(pos), false);
        }

        private void SyncMarkdownFromDocument()
        {
            if (_isInternalUpdate) return;
            _isInternalUpdate = true;
            try
            {
                string markdown = SerializeDocumentToMarkdown(out bool allBold, out bool hasMixedOrNormal);

                if (allBold && !DefaultIsBold)
                {
                    SetCurrentValue(DefaultIsBoldProperty, true);
                }
                else if (hasMixedOrNormal && DefaultIsBold)
                {
                    SetCurrentValue(DefaultIsBoldProperty, false);
                }

                if (!string.Equals(MarkdownText ?? string.Empty, markdown, StringComparison.Ordinal))
                {
                    SetCurrentValue(MarkdownTextProperty, markdown);
                }
            }
            finally
            {
                _isInternalUpdate = false;
            }
        }

        private string SerializeDocumentToMarkdown(out bool allBold, out bool hasMixedOrNormal)
        {
            var paragraphLines = new List<List<(string Text, bool IsBold)>>();
            bool anyBoldNonWs = false;
            bool anyNormalNonWs = false;

            foreach (var block in Document.Blocks)
            {
                if (block is not Paragraph p) continue;

                var currentLine = new List<(string Text, bool IsBold)>();
                CollectInlineSegments(p.Inlines, currentLine, paragraphLines, ref anyBoldNonWs, ref anyNormalNonWs);
                paragraphLines.Add(currentLine);
            }

            bool isMixed = anyBoldNonWs && anyNormalNonWs;
            allBold = anyBoldNonWs && !anyNormalNonWs;
            hasMixedOrNormal = anyNormalNonWs;

            var sb = new StringBuilder();
            for (int i = 0; i < paragraphLines.Count; i++)
            {
                if (i > 0) sb.Append(Environment.NewLine);
                var merged = MergeAdjacentSegments(paragraphLines[i]);

                foreach (var seg in merged)
                {
                    if (!isMixed || !seg.IsBold || string.IsNullOrWhiteSpace(seg.Text))
                    {
                        sb.Append(seg.Text);
                    }
                    else
                    {
                        int lead = 0;
                        while (lead < seg.Text.Length && char.IsWhiteSpace(seg.Text[lead])) lead++;
                        int trail = seg.Text.Length;
                        while (trail > lead && char.IsWhiteSpace(seg.Text[trail - 1])) trail--;

                        if (lead > 0) sb.Append(seg.Text, 0, lead);
                        sb.Append("**");
                        sb.Append(seg.Text, lead, trail - lead);
                        sb.Append("**");
                        if (trail < seg.Text.Length) sb.Append(seg.Text, trail, seg.Text.Length - trail);
                    }
                }
            }

            return sb.ToString();
        }

        private static void CollectInlineSegments(
            InlineCollection inlines,
            List<(string Text, bool IsBold)> currentLine,
            List<List<(string Text, bool IsBold)>> completedLines,
            ref bool anyBoldNonWs,
            ref bool anyNormalNonWs)
        {
            foreach (var inline in inlines)
            {
                if (inline is LineBreak)
                {
                    completedLines.Add(new List<(string Text, bool IsBold)>(currentLine));
                    currentLine.Clear();
                }
                else if (inline is Run run)
                {
                    string txt = run.Text;
                    if (string.IsNullOrEmpty(txt)) continue;

                    bool isBold = run.FontWeight.ToOpenTypeWeight() >= FontWeights.SemiBold.ToOpenTypeWeight();
                    if (txt.IndexOfAny(new[] { '\r', '\n' }) >= 0)
                    {
                        string[] parts = txt.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                        for (int k = 0; k < parts.Length; k++)
                        {
                            if (k > 0)
                            {
                                completedLines.Add(new List<(string Text, bool IsBold)>(currentLine));
                                currentLine.Clear();
                            }
                            if (parts[k].Length > 0)
                            {
                                currentLine.Add((parts[k], isBold));
                                if (!string.IsNullOrWhiteSpace(parts[k]))
                                {
                                    if (isBold) anyBoldNonWs = true;
                                    else anyNormalNonWs = true;
                                }
                            }
                        }
                    }
                    else
                    {
                        currentLine.Add((txt, isBold));
                        if (!string.IsNullOrWhiteSpace(txt))
                        {
                            if (isBold) anyBoldNonWs = true;
                            else anyNormalNonWs = true;
                        }
                    }
                }
                else if (inline is Span span)
                {
                    CollectInlineSegments(span.Inlines, currentLine, completedLines, ref anyBoldNonWs, ref anyNormalNonWs);
                }
            }
        }

        private static List<(string Text, bool IsBold)> MergeAdjacentSegments(List<(string Text, bool IsBold)> raw)
        {
            var result = new List<(string Text, bool IsBold)>();
            foreach (var seg in raw)
            {
                if (string.IsNullOrEmpty(seg.Text)) continue;
                if (result.Count > 0 && result[result.Count - 1].IsBold == seg.IsBold)
                {
                    var prev = result[result.Count - 1];
                    result[result.Count - 1] = (prev.Text + seg.Text, prev.IsBold);
                }
                else
                {
                    result.Add(seg);
                }
            }
            return result;
        }
    }
}