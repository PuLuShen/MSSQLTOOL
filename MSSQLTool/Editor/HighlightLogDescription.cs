using System;
using System.Collections.Generic;
using System.Text;
using System.Windows.Media;
using MSSQLTool.Completion;

namespace MSSQLTool.Editor
{
    /// <summary>
    /// Builds the one-line descriptions the highlight log switch records.  Kept free of editor
    /// types so the wording can be verified without loading the SSMS editor assemblies.
    /// </summary>
    internal static class HighlightLogDescription
    {
        /// <summary>
        /// The token under the caret, the related tokens with their text, and the statement
        /// context.  The colour is appended by the caller.
        /// </summary>
        internal static string DescribeHighlight(string text, int caret, IList<HighlightSpan> spans)
        {
            int count = spans == null ? 0 : spans.Count;
            var builder = new StringBuilder();
            builder.Append("related highlight caret=").Append(caret);
            builder.Append(" token='").Append(TokenAt(text, caret)).Append('\'');
            builder.Append(" related=").Append(count);
            if (count > 0)
            {
                builder.Append(" [");
                int shown = Math.Min(count, 12);
                for (int i = 0; i < shown; i++)
                {
                    if (i > 0) builder.Append(", ");
                    builder.Append(Snippet(text, spans[i].Start, spans[i].Length, 32));
                }
                if (count > shown) builder.Append(", +").Append(count - shown);
                builder.Append(']');
            }
            builder.Append(" statement='").Append(StatementContext(text, caret)).Append('\'');
            return builder.ToString();
        }

        /// <summary>The word the caret stands on, or an empty string when it is not on a word.</summary>
        internal static string TokenAt(string text, int caret)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            int start = Math.Min(Math.Max(caret, 0), text.Length);
            int end = start;
            while (start > 0 && IsWordCharacter(text[start - 1])) start--;
            while (end < text.Length && IsWordCharacter(text[end])) end++;
            return Snippet(text, start, end - start, 48);
        }

        /// <summary>The statement (not the whole batch) around the caret, on one line and bounded.</summary>
        internal static string StatementContext(string text, int caret)
        {
            try
            {
                SqlStatementWindow window = SqlStatementWindow.Find(text, caret);
                if (window == null) return string.Empty;
                int length = Math.Min(Math.Max(window.End - window.Start, 0), 160);
                return Snippet(text, window.Start, length, 160);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        internal static string ColorText(Color color)
            => "#" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2");

        private static bool IsWordCharacter(char value)
            => char.IsLetterOrDigit(value) || value == '_' || value == '@' || value == '#' || value == '$';

        private static string Snippet(string text, int start, int length, int limit)
        {
            if (string.IsNullOrEmpty(text) || start < 0 || length <= 0 || start >= text.Length) return string.Empty;
            int safeLength = Math.Min(length, text.Length - start);
            string value = text.Substring(start, safeLength).Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
            if (limit > 0 && value.Length > limit) value = value.Substring(0, limit) + "…";
            return value;
        }
    }
}
