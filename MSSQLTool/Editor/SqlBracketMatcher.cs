using System;
using System.Collections.Generic;
using MSSQLTool.Model;

namespace MSSQLTool.Editor
{
    /// <summary>Offsets of the parenthesis pair to highlight.  <c>OpenStart &lt; CloseStart</c>.</summary>
    internal struct SqlBracketPair
    {
        public int OpenStart;
        public int CloseStart;

        public bool IsValid => OpenStart >= 0 && CloseStart > OpenStart;
    }

    /// <summary>
    /// Finds the parenthesis pair the caret is standing next to.  Matching runs over the
    /// tokenizer's output, so a parenthesis inside a string literal or a comment is never
    /// taken for structure — "SELECT '(' + ')'" has no pair to highlight.
    /// </summary>
    internal static class SqlBracketMatcher
    {
        /// <summary>Convenience overload that tokenizes <paramref name="text"/> first.</summary>
        internal static bool TryFind(string text, int caret, out SqlBracketPair pair)
            => TryFind(SqlTokenizer.Tokenize(text ?? string.Empty), caret, out pair);

        /// <summary>
        /// The pair for the caret.  The caret may sit immediately before or immediately after
        /// either parenthesis; anything else has no match.
        /// </summary>
        internal static bool TryFind(IList<SqlToken> tokens, int caret, out SqlBracketPair pair)
        {
            pair = new SqlBracketPair { OpenStart = -1, CloseStart = -1 };
            if (tokens == null || tokens.Count == 0 || caret < 0) return false;

            int index = ParenthesisAt(tokens, caret);
            if (index < 0) return false;

            SqlToken token = tokens[index];
            if (token.Text == "(")
            {
                int depth = 0;
                for (int i = index + 1; i < tokens.Count; i++)
                {
                    bool open;
                    if (!IsParenthesis(tokens[i], out open)) continue;
                    if (open)
                    {
                        depth++;
                        continue;
                    }

                    if (depth == 0)
                    {
                        pair.OpenStart = token.Start;
                        pair.CloseStart = tokens[i].Start;
                        return true;
                    }
                    depth--;
                }
                return false;
            }

            int backwards = 0;
            for (int i = index - 1; i >= 0; i--)
            {
                bool open;
                if (!IsParenthesis(tokens[i], out open)) continue;
                if (!open)
                {
                    backwards++;
                    continue;
                }

                if (backwards == 0)
                {
                    pair.OpenStart = tokens[i].Start;
                    pair.CloseStart = token.Start;
                    return true;
                }
                backwards--;
            }
            return false;
        }

        /// <summary>Token index of the parenthesis the caret touches, or -1.</summary>
        internal static int ParenthesisAt(IList<SqlToken> tokens, int caret)
        {
            if (tokens == null || tokens.Count == 0) return -1;

            // IndexAt is "first token that ends after the offset": the token containing the
            // caret, or the one that ends exactly at it.
            int index = SqlTokenizer.IndexAt(tokens, caret);
            bool open;
            if (index < tokens.Count && tokens[index].Start == caret && IsParenthesis(tokens[index], out open))
                return index;
            if (index > 0 && tokens[index - 1].End == caret && IsParenthesis(tokens[index - 1], out open))
                return index - 1;
            return -1;
        }

        private static bool IsParenthesis(SqlToken token, out bool open)
        {
            open = false;
            if (token == null || token.Kind != SqlTokenKind.Punctuation || token.Length != 1) return false;
            if (token.Text == "(")
            {
                open = true;
                return true;
            }
            return token.Text == ")";
        }
    }
}
