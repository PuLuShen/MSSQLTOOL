using System;
using System.Collections.Generic;
using MSSQLTool.Model;

namespace MSSQLTool.Editor
{
    /// <summary>An object name written in the script, with the span it occupies.</summary>
    internal sealed class SqlObjectName
    {
        /// <summary>The name exactly as written: <c>[dbo].[Order Header]</c>.</summary>
        public string Text { get; set; }

        /// <summary>Unquoted, dot-joined parts: <c>dbo.Order Header</c>.</summary>
        public string Clean { get; set; }

        /// <summary>Last part of the name.</summary>
        public string Name { get; set; }

        /// <summary>Second to last part, when the name is qualified.</summary>
        public string Schema { get; set; }

        /// <summary>Third to last part, when the name is fully qualified.</summary>
        public string Database { get; set; }
        public string Server { get; set; }
        public string Qualifier { get; set; }
        public int MemberStart { get; set; }
        public int NextTokenIndex { get; set; }

        /// <summary>Offset inside the line the name was read from.</summary>
        public int Start { get; set; }

        public int Length { get; set; }
    }

    /// <summary>
    /// Reads the (possibly qualified) name the pointer is on.  Only a real identifier token can
    /// be previewed: a keyword, a string, a comment or a variable has nothing to look up.
    /// </summary>
    internal static class SqlObjectNameFinder
    {
        internal static bool TryFind(string lineText, int column, out SqlObjectName name)
            => TryFind(lineText, column, SqlTokenizer.Tokenize(lineText), out name);

        internal static bool TryFind(string lineText, int column, IList<SqlToken> tokens, out SqlObjectName name,
            bool allowKeywords = false)
        {
            name = null;
            if (string.IsNullOrEmpty(lineText) || column < 0 || column > lineText.Length) return false;

            int index = TokenIndexAt(tokens, column);
            if (index < 0) return false;

            SqlToken token = tokens[index];
            if (token.Kind != SqlTokenKind.Identifier && !(allowKeywords && token.Kind == SqlTokenKind.Keyword)) return false;

            int first = index;
            int last = index;
            while (first >= 2 && IsDot(tokens[first - 1]) && IsIdentifier(tokens[first - 2])) first -= 2;
            while (last + 2 < tokens.Count && IsDot(tokens[last + 1]) && IsIdentifier(tokens[last + 2])) last += 2;

            var parts = new List<string>();
            for (int i = first; i <= last; i += 2) parts.Add(SqlTokenizer.Unquote(tokens[i].Text));
            if (parts.Count == 0 || parts.Count > 4) return false;

            string lastPart = parts[parts.Count - 1];
            // Variables and temp tables have no persistent catalog object to preview.
            if (lastPart.Length == 0) return false;
            if (lastPart[0] == '@' || lastPart[0] == '#') return false;

            int start = tokens[first].Start;
            int end = tokens[last].End;
            name = new SqlObjectName
            {
                Text = lineText.Substring(start, end - start),
                Clean = string.Join(".", parts),
                Name = lastPart,
                Schema = parts.Count >= 2 ? parts[parts.Count - 2] : null,
                Database = parts.Count >= 3 ? parts[parts.Count - 3] : null,
                Server = parts.Count == 4 ? parts[0] : null,
                Qualifier = parts.Count > 1 ? string.Join(".", parts.GetRange(0, parts.Count - 1)) : null,
                MemberStart = tokens[last].Start,
                NextTokenIndex = last + 1,
                Start = start,
                Length = end - start
            };
            return true;
        }

        internal static bool IsLocalReference(string document, int start, SqlObjectName name)
        {
            if (name == null || name.Database != null) return false;
            var model = SqlDocumentModel.Get(document);
            var statement = model.StatementAt(start);
            if (statement == null) return false;
            var scope = model.ScopeOf(statement);
            if (name.Schema != null)
            {
                var source = scope.Resolve(name.Schema, start);
                return source != null && source.Start != start && source.AliasLength > 0
                    && string.Equals(source.Alias, name.Schema, StringComparison.OrdinalIgnoreCase);
            }
            if (scope.CteNames.Exists(cte => string.Equals(cte, name.Name, StringComparison.OrdinalIgnoreCase))) return true;
            var alias = scope.Resolve(name.Name, start);
            return alias != null && alias.AliasLength > 0 && start != alias.Start
                && string.Equals(alias.Alias, name.Name, StringComparison.OrdinalIgnoreCase);
        }

        private static int TokenIndexAt(IList<SqlToken> tokens, int column)
        {
            if (tokens == null || tokens.Count == 0) return -1;

            int index = SqlTokenizer.IndexAt(tokens, column);
            if (index < tokens.Count && tokens[index].Start <= column && column <= tokens[index].End)
                return index;
            // The pointer on the character right after a name belongs to that name.
            if (index > 0 && tokens[index - 1].End == column) return index - 1;
            return -1;
        }

        private static bool IsDot(SqlToken token)
            => token != null && token.Kind == SqlTokenKind.Punctuation && token.Text == ".";

        private static bool IsIdentifier(SqlToken token)
            => token != null && token.Kind == SqlTokenKind.Identifier;
    }
}
