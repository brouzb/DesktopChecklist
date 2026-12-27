using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;

namespace DesktopChecklist.Core.Helpers
{
    public static class ClipboardTextHelper
    {
        private static readonly Regex ScriptOrStyleRegex =
            new Regex(@"<(script|style|head)\b[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlBreakRegex =
            new Regex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlBlockEndRegex =
            new Regex(@"</(p|div|li|tr|h[1-6]|blockquote|pre|section|article|header|footer)\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlCellEndRegex =
            new Regex(@"</(td|th)\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlTagRegex =
            new Regex(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex MultiSpaceRegex =
            new Regex(@" {2,}", RegexOptions.Compiled);
        private static readonly Regex ExcessiveNewlinesRegex =
            new Regex(@"\n{3,}", RegexOptions.Compiled);

        public static bool HasAnyText(IDataObject dataObject)
        {
            if (HasAnyTextInObject(dataObject)) return true;
            try
            {
                return HasAnyTextInObject(Clipboard.GetDataObject());
            }
            catch
            {
                return false;
            }
        }

        private static bool HasAnyTextInObject(IDataObject obj)
        {
            if (obj == null) return false;
            return SafeHasFormat(obj, DataFormats.UnicodeText) ||
                   SafeHasFormat(obj, DataFormats.StringFormat) ||
                   SafeHasFormat(obj, DataFormats.Text) ||
                   SafeHasFormat(obj, DataFormats.OemText) ||
                   SafeHasFormat(obj, DataFormats.Rtf) ||
                   SafeHasFormat(obj, DataFormats.Html);
        }

        public static bool TryExtractMultilineText(IDataObject dataObject, out string clean)
        {
            string raw = ExtractRawPlainText(dataObject);
            if (string.IsNullOrEmpty(raw))
            {
                clean = string.Empty;
                return false;
            }

            clean = SanitizeMultiline(raw);
            return !string.IsNullOrEmpty(clean);
        }

        public static bool TryExtractSingleLineText(IDataObject dataObject, out string clean)
        {
            string raw = ExtractRawPlainText(dataObject);
            if (string.IsNullOrEmpty(raw))
            {
                clean = string.Empty;
                return false;
            }

            clean = SanitizeSingleLine(raw);
            return !string.IsNullOrEmpty(clean);
        }

        public static string ExtractRawPlainText(IDataObject dataObject)
        {
            string result = ExtractFromObject(dataObject);
            if (!string.IsNullOrEmpty(result)) return result;

            try
            {
                IDataObject clipObj = Clipboard.GetDataObject();
                if (!ReferenceEquals(clipObj, dataObject))
                {
                    result = ExtractFromObject(clipObj);
                    if (!string.IsNullOrEmpty(result)) return result;
                }
            }
            catch { }

            try
            {
                if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                    return Clipboard.GetText(TextDataFormat.UnicodeText);
                if (Clipboard.ContainsText(TextDataFormat.Text))
                    return Clipboard.GetText(TextDataFormat.Text);
                if (Clipboard.ContainsText(TextDataFormat.Rtf))
                    return ConvertRtfToPlainText(Clipboard.GetText(TextDataFormat.Rtf));
                if (Clipboard.ContainsText(TextDataFormat.Html))
                    return ConvertHtmlToPlainText(Clipboard.GetText(TextDataFormat.Html));
            }
            catch { }

            return string.Empty;
        }

        private static string ExtractFromObject(IDataObject obj)
        {
            if (obj == null) return string.Empty;

            string text = SafeGetString(obj, DataFormats.UnicodeText);
            if (!string.IsNullOrEmpty(text)) return text;

            text = SafeGetString(obj, DataFormats.StringFormat);
            if (!string.IsNullOrEmpty(text)) return text;

            text = SafeGetString(obj, DataFormats.Text);
            if (!string.IsNullOrEmpty(text)) return text;

            text = SafeGetString(obj, DataFormats.OemText);
            if (!string.IsNullOrEmpty(text)) return text;

            string rtf = SafeGetString(obj, DataFormats.Rtf);
            if (!string.IsNullOrEmpty(rtf))
            {
                string fromRtf = ConvertRtfToPlainText(rtf);
                if (!string.IsNullOrEmpty(fromRtf)) return fromRtf;
            }

            string html = SafeGetString(obj, DataFormats.Html);
            if (!string.IsNullOrEmpty(html))
            {
                string fromHtml = ConvertHtmlToPlainText(html);
                if (!string.IsNullOrEmpty(fromHtml)) return fromHtml;
            }

            return string.Empty;
        }

        public static string SanitizeMultiline(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;

            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];

                // Normalize all line break variants to '\n'
                if (ch == '\r')
                {
                    if (i + 1 < raw.Length && raw[i + 1] == '\n') i++;
                    sb.Append('\n');
                    continue;
                }
                if (ch == '\n' || ch == '\u2028' || ch == '\u2029' || ch == '\u0085' || ch == '\v' || ch == '\f')
                {
                    sb.Append('\n');
                    continue;
                }

                // Preserve tab
                if (ch == '\t')
                {
                    sb.Append('\t');
                    continue;
                }

                // Preserve Persian ZWNJ and emoji/ligature ZWJ
                if (ch == '\u200C' || ch == '\u200D')
                {
                    sb.Append(ch);
                    continue;
                }

                // Normalize non-breaking and exotic Unicode spaces to regular space
                if (ch == '\u00A0' || ch == '\u1680' || ch == '\u202F' || ch == '\u205F' || ch == '\u3000' ||
                    (ch >= '\u2000' && ch <= '\u200A'))
                {
                    sb.Append(' ');
                    continue;
                }

                // Strip invisible formatting garbage & BiDi override/isolate controls that break rendering
                if (ch == '\0' || ch == '\uFEFF' || ch == '\u00AD' || ch == '\u200B' || ch == '\u2060' || ch == '\u180E' ||
                    (ch >= '\u202A' && ch <= '\u202E') || (ch >= '\u2066' && ch <= '\u2069'))
                {
                    continue;
                }

                // Strip other C0/C1 control characters
                if (ch < 0x20 || (ch >= 0x7F && ch <= 0x9F))
                {
                    continue;
                }

                sb.Append(ch);
            }

            return sb.ToString();
        }

        public static string SanitizeSingleLine(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;

            string clean = SanitizeMultiline(raw);
            if (string.IsNullOrEmpty(clean)) return string.Empty;

            var sb = new StringBuilder(clean.Length);
            for (int i = 0; i < clean.Length; i++)
            {
                char ch = clean[i];
                if (ch == '\n' || ch == '\t')
                    sb.Append(' ');
                else
                    sb.Append(ch);
            }

            string collapsed = MultiSpaceRegex.Replace(sb.ToString(), " ");
            return collapsed.Trim();
        }

        public static string ConvertRtfToPlainText(string rtf)
        {
            if (string.IsNullOrWhiteSpace(rtf)) return string.Empty;
            try
            {
                var doc = new FlowDocument();
                var range = new TextRange(doc.ContentStart, doc.ContentEnd);
                byte[] bytes = Encoding.UTF8.GetBytes(rtf);
                using (var ms = new MemoryStream(bytes))
                {
                    range.Load(ms, DataFormats.Rtf);
                }
                return (range.Text ?? string.Empty).TrimEnd('\r', '\n');
            }
            catch
            {
                return string.Empty;
            }
        }

        public static string ConvertHtmlToPlainText(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;
            try
            {
                string fragment = html;
                const string startMarker = "<!--StartFragment-->";
                const string endMarker = "<!--EndFragment-->";
                int sIdx = fragment.IndexOf(startMarker, StringComparison.OrdinalIgnoreCase);
                int eIdx = fragment.IndexOf(endMarker, StringComparison.OrdinalIgnoreCase);
                if (sIdx >= 0 && eIdx > sIdx)
                {
                    fragment = fragment.Substring(sIdx + startMarker.Length, eIdx - (sIdx + startMarker.Length));
                }
                else
                {
                    int bodyStart = fragment.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
                    if (bodyStart >= 0)
                    {
                        int bodyTagEnd = fragment.IndexOf('>', bodyStart);
                        int bodyEnd = fragment.IndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                        if (bodyTagEnd >= 0)
                        {
                            fragment = bodyEnd > bodyTagEnd
                                ? fragment.Substring(bodyTagEnd + 1, bodyEnd - (bodyTagEnd + 1))
                                : fragment.Substring(bodyTagEnd + 1);
                        }
                    }
                }

                fragment = ScriptOrStyleRegex.Replace(fragment, string.Empty);
                fragment = HtmlBreakRegex.Replace(fragment, "\n");
                fragment = HtmlBlockEndRegex.Replace(fragment, "\n");
                fragment = HtmlCellEndRegex.Replace(fragment, "\t");
                fragment = HtmlTagRegex.Replace(fragment, string.Empty);
                fragment = WebUtility.HtmlDecode(fragment);
                fragment = fragment.Replace("\r\n", "\n").Replace("\r", "\n");
                fragment = ExcessiveNewlinesRegex.Replace(fragment, "\n\n");
                return fragment.Trim('\n');
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool SafeHasFormat(IDataObject obj, string format)
        {
            try { return obj.GetDataPresent(format, true); }
            catch { return false; }
        }

        private static string SafeGetString(IDataObject obj, string format)
        {
            try
            {
                if (!obj.GetDataPresent(format, true)) return null;
                object data = obj.GetData(format, true);
                if (data is string s) return s;
                if (data is MemoryStream ms)
                {
                    ms.Position = 0;
                    using (var sr = new StreamReader(ms, Encoding.UTF8, true))
                        return sr.ReadToEnd();
                }
            }
            catch { }
            return null;
        }
    }
}