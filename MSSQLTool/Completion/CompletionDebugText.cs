using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace MSSQLTool.Completion
{
    /// <summary>
    /// Turns a <see cref="CompletionDebugReport"/> into the shapes the debug panel needs:
    /// the parse/statement page, the data-source page, the candidate list, and the Markdown
    /// report pasted to an agent together with "why is this suggestion wrong".
    /// <para>
    /// Everything here is pure formatting: no analyzer or metadata call may run, and nothing may
    /// throw out of a report build.
    /// </para>
    /// </summary>
    internal static class CompletionDebugText
    {
        private const int StatementLinesBeforeCaret = 4;
        private const int StatementLinesAfterCaret = 7;
        private const int MaximumDocumentLines = 400;
        private const int MaximumPromptDocumentLines = 200;

        internal static string MatchChannel(int matchScore)
        {
            // Mirrors SqlCompletionAnalyzer.MatchScore: the score identifies the channel, so the
            // panel can say *why* a row matched instead of only its total.
            switch (matchScore)
            {
                case 60: return LocalizationManager.T("exact");
                case 40: return LocalizationManager.T("prefix");
                case 30: return LocalizationManager.T("name segment");
                case 25: return LocalizationManager.T("initials");
                case 10: return LocalizationManager.T("substring");
                case 5: return LocalizationManager.T("in order");
                case 2: return LocalizationManager.T("fuzzy");
                case 0: return LocalizationManager.T("empty prefix");
                default: return matchScore < 0 ? LocalizationManager.T("no match") : matchScore.ToString(CultureInfo.CurrentCulture);
            }
        }

        internal static string DescribeItemSource(CompletionItem item, ICollection<string> localObjectNames)
        {
            if (item == null) return string.Empty;

            DatabaseObjectMetadata source = item.ObjectSource;
            if (source != null)
            {
                bool scriptLocal = localObjectNames != null
                    && ((!string.IsNullOrEmpty(source.QualifiedName) && localObjectNames.Contains(source.QualifiedName))
                        || (!string.IsNullOrEmpty(source.Name) && localObjectNames.Contains(source.Name)));
                string origin = scriptLocal ? LocalizationManager.T("script object") : LocalizationManager.T("database metadata");
                return origin + " · " + source.Kind + " · " + source.QualifiedName;
            }

            if (!string.IsNullOrEmpty(item.SourceLabel))
                return string.IsNullOrEmpty(item.SourceOwner)
                    ? LocalizationManager.T(item.SourceLabel)
                    : LocalizationManager.T(item.SourceLabel) + " · " + item.SourceOwner;

            switch (item.Kind)
            {
                case CompletionItemKind.Snippet: return LocalizationManager.T("snippet library");
                case CompletionItemKind.Keyword: return LocalizationManager.T("built-in keyword list");
                case CompletionItemKind.Type: return LocalizationManager.T("built-in data types");
                case CompletionItemKind.Function: return LocalizationManager.T("built-in function list");
                case CompletionItemKind.Join: return LocalizationManager.T("join inference");
                case CompletionItemKind.Parameter: return LocalizationManager.T("variable / routine parameter");
                case CompletionItemKind.Column: return LocalizationManager.T("column");
                default: return item.Kind.ToString();
            }
        }

        /// <summary>
        /// The statement with the caret shown underneath.  Only a window around the caret line is
        /// rendered; a 400-line statement would bury the position the report is about.
        /// </summary>
        internal static string RenderStatementWithCaret(string statement, int caret)
        {
            string text = statement ?? string.Empty;
            int position = Math.Max(0, Math.Min(caret, text.Length));

            int caretLine = 0;
            int lineStart = 0;
            for (int i = 0; i < position; i++)
            {
                if (text[i] != '\n') continue;
                caretLine++;
                lineStart = i + 1;
            }
            int caretColumn = position - lineStart;

            var lines = new List<string>();
            int start = 0;
            while (true)
            {
                int newline = text.IndexOf('\n', start);
                string line = newline < 0 ? text.Substring(start) : text.Substring(start, newline - start);
                lines.Add(line.TrimEnd('\r'));
                if (newline < 0) break;
                start = newline + 1;
            }
            if (lines.Count == 0) lines.Add(string.Empty);
            if (caretLine >= lines.Count) caretLine = lines.Count - 1;

            int first = Math.Max(0, caretLine - StatementLinesBeforeCaret);
            int last = Math.Min(lines.Count - 1, caretLine + StatementLinesAfterCaret);
            int numberWidth = (last + 1).ToString(CultureInfo.CurrentCulture).Length;

            var builder = new StringBuilder();
            if (first > 0) builder.Append(' ', numberWidth + 3).Append('…').AppendLine();
            for (int index = first; index <= last; index++)
            {
                builder.Append(' ', Math.Max(0, numberWidth - (index + 1).ToString(CultureInfo.CurrentCulture).Length))
                    .Append(index + 1)
                    .Append(" | ")
                    .AppendLine(lines[index]);
                if (index != caretLine) continue;

                builder.Append(' ', numberWidth).Append(" | ").Append(DisplaySpaces(lines[index], caretColumn))
                    .Append("^ ").Append(LocalizationManager.T("caret")).AppendLine();
            }
            if (last < lines.Count - 1) builder.Append(' ', numberWidth + 3).Append('…').AppendLine();
            return builder.ToString().TrimEnd('\r', '\n');
        }

        /// <summary>
        /// The whole text of the request, numbered, with the statement the parser actually ran on
        /// marked and the caret shown.  The statement window above answers "what did it parse";
        /// this answers "what else was in the query", which is what separates a parser gap from a
        /// candidate-filtering problem.  A very long script is windowed around the caret; the
        /// caller reports that so the block is never mistaken for the full text.
        /// </summary>
        internal static string RenderDocumentWithCaret(string document, int caret, int statementStart,
            int statementEnd, int maximumLines)
        {
            string text = document ?? string.Empty;
            int position = Math.Max(0, Math.Min(caret, text.Length));
            int start = Math.Max(0, Math.Min(statementStart, text.Length));
            int end = Math.Max(start, Math.Min(statementEnd, text.Length));

            var lines = new List<string>();
            var starts = new List<int>();
            int index = 0;
            while (true)
            {
                int newline = text.IndexOf('\n', index);
                starts.Add(index);
                lines.Add((newline < 0 ? text.Substring(index) : text.Substring(index, newline - index)).TrimEnd('\r'));
                if (newline < 0) break;
                index = newline + 1;
            }

            int caretLine = 0;
            for (int i = 0; i < starts.Count; i++)
                if (starts[i] <= position) caretLine = i;
            int caretColumn = position - starts[caretLine];

            int firstStatementLine = 0;
            for (int i = 0; i < starts.Count; i++)
                if (starts[i] <= start) firstStatementLine = i;
            int lastStatementLine = firstStatementLine;
            if (end > start)
                for (int i = 0; i < starts.Count; i++)
                    if (starts[i] < end) lastStatementLine = i;

            int first = 0;
            int last = lines.Count - 1;
            if (maximumLines > 0 && lines.Count > maximumLines)
            {
                first = Math.Max(0, caretLine - maximumLines / 2);
                last = Math.Min(lines.Count - 1, first + maximumLines - 1);
                first = Math.Max(0, last - maximumLines + 1);
            }

            int numberWidth = (last + 1).ToString(CultureInfo.CurrentCulture).Length;
            var builder = new StringBuilder(Math.Min(text.Length + 256, 65536));
            if (first > 0) builder.Append(' ', numberWidth + 5).Append('…').AppendLine();
            for (int i = first; i <= last; i++)
            {
                bool inStatement = i >= firstStatementLine && i <= lastStatementLine;
                builder.Append(inStatement ? "> " : "  ")
                    .Append(' ', Math.Max(0, numberWidth - (i + 1).ToString(CultureInfo.CurrentCulture).Length))
                    .Append(i + 1)
                    .Append(" | ")
                    .AppendLine(lines[i]);
                if (i != caretLine) continue;

                builder.Append("  ").Append(' ', numberWidth).Append(" | ").Append(DisplaySpaces(lines[i], caretColumn))
                    .Append("^ ").Append(LocalizationManager.T("caret")).AppendLine();
            }
            if (last < lines.Count - 1) builder.Append(' ', numberWidth + 5).Append('…').AppendLine();
            return builder.ToString().TrimEnd('\r', '\n');
        }

        /// <summary>Line count of a text, 1 for an empty one: line numbers are 1-based in the report.</summary>
        internal static int CountLines(string value)
        {
            if (string.IsNullOrEmpty(value)) return 1;
            int count = 1;
            for (int i = 0; i < value.Length; i++)
                if (value[i] == '\n') count++;
            return count;
        }

        /// <summary>0-based line number of an offset, so the report can say which lines were parsed.</summary>
        internal static int LineNumberAt(string value, int offset)
        {
            string text = value ?? string.Empty;
            int limit = Math.Max(0, Math.Min(offset, text.Length));
            int line = 0;
            for (int i = 0; i < limit; i++)
                if (text[i] == '\n') line++;
            return line;
        }

        /// <summary>Spaces to the caret column, with tabs expanded so the marker lines up.</summary>
        private static string DisplaySpaces(string line, int column)
        {
            var spaces = new StringBuilder(Math.Max(0, column));
            int available = Math.Min(column, (line ?? string.Empty).Length);
            for (int i = 0; i < available; i++)
            {
                if (line[i] == '\t') spaces.Append("    ");
                else spaces.Append(' ');
            }
            // A caret past the end of the line still needs to sit under its position.
            if (column > available) spaces.Append(' ', column - available);
            return spaces.ToString();
        }

        /// <summary>Header, statement/caret and the parser result: the left half of the panel.</summary>
        internal static string BuildParseSection(CompletionDebugReport report)
        {
            if (report == null) return string.Empty;
            var text = new StringBuilder(3072);

            text.AppendLine(LocalizationManager.T("SQL completion debug snapshot"));
            text.Append("  ").Append(LocalizationManager.T("time")).Append(": ")
                .AppendLine(report.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
            text.Append("  ").Append(LocalizationManager.T("source")).Append(": ").Append(report.OriginText)
                .Append(" · ").Append(LocalizationManager.T("trigger")).Append(": ")
                .Append(report.ExplicitRequest ? LocalizationManager.T("Ctrl+Space / explicit") : LocalizationManager.T("typing"))
                .Append(" · ").Append(LocalizationManager.T("elapsed")).Append(": ")
                .Append(report.ElapsedMilliseconds.ToString(CultureInfo.CurrentCulture)).AppendLine(" ms");
            if (!string.IsNullOrWhiteSpace(report.Note))
                text.Append("  ").Append(LocalizationManager.T("note")).Append(": ").AppendLine(report.Note);
            text.Append("  ").Append(LocalizationManager.T("caret")).Append(": ")
                .AppendLine(LocalizationManager.Format("line {0}, column {1} (0-based)", report.CaretLine, report.CaretColumn));
            text.Append("  ").Append(LocalizationManager.T("document")).Append(": ")
                .AppendLine(LocalizationManager.Format("{0} characters · last line {1}:{2} · version {3}",
                    report.DocumentLength, report.DocumentLastLine, report.DocumentLastColumn, report.DocumentVersion));
            text.Append("  ").Append(LocalizationManager.T("connection")).Append(": ")
                .AppendLine(string.IsNullOrWhiteSpace(report.ConnectionName) ? LocalizationManager.T("(none)") : report.ConnectionName);
            text.Append("  ").Append(LocalizationManager.T("metadata scope")).Append(": ")
                .AppendLine(string.IsNullOrWhiteSpace(report.MetadataScope) ? LocalizationManager.T("(none)") : report.MetadataScope.Replace('|', '/'));
            text.Append("  ").Append(LocalizationManager.T("analysis cache")).Append(": ")
                .AppendLine(report.AnalysisCacheHit
                    ? LocalizationManager.T("hit (reused parse result)")
                    : LocalizationManager.T("new analysis this request"));
            if (report.SettingsSummary.Count > 0)
                text.Append("  ").Append(LocalizationManager.T("settings")).Append(": ")
                    .AppendLine(string.Join(" · ", report.SettingsSummary));
            text.AppendLine();

            text.AppendLine("== " + LocalizationManager.T("statement and caret") + " ==");
            text.AppendLine(RenderStatementWithCaret(report.StatementText, report.CaretInStatement));
            text.Append("  ").AppendLine(LocalizationManager.Format("caret offset in statement: {0} / {1} · batch length: {2}",
                report.CaretInStatement, (report.StatementText ?? string.Empty).Length, report.BatchLength));
            if (!string.IsNullOrEmpty(report.MaskedStatement)
                && !string.Equals(report.MaskedStatement, report.StatementText, StringComparison.Ordinal))
            {
                text.Append("  ").Append(LocalizationManager.T("masked statement (comments and strings blanked)")).Append(": ")
                    .AppendLine(OneLine(report.MaskedStatement, 400));
            }

            // The parser runs on one statement, not on the whole query; showing the whole text next
            // to it keeps "the parser never saw this part" from looking like a ranking bug.
            int documentLines = CountLines(report.DocumentText);
            int parsedFirstLine = LineNumberAt(report.DocumentText, report.StatementStartInDocument) + 1;
            int parsedLastLine = LineNumberAt(report.DocumentText,
                Math.Max(report.StatementStartInDocument, report.StatementStartInDocument + (report.StatementText ?? string.Empty).Length - 1)) + 1;
            text.Append("  ").AppendLine(LocalizationManager.Format(
                "query text: {0} characters, {1} lines · this request parsed lines {2}-{3} only",
                (report.DocumentText ?? string.Empty).Length, documentLines, parsedFirstLine, parsedLastLine));
            text.AppendLine();

            text.AppendLine("== " + LocalizationManager.T("complete query text") + " ==");
            text.AppendLine(RenderDocumentWithCaret(report.DocumentText, report.CaretInDocument,
                report.StatementStartInDocument, report.StatementStartInDocument + report.StatementText.Length,
                MaximumDocumentLines));
            if (documentLines > MaximumDocumentLines)
                text.Append("  ").AppendLine(LocalizationManager.Format(
                    "the block above is the window around the caret; the document has {0} lines", documentLines));
            text.Append("  ").AppendLine(LocalizationManager.T("lines marked > are the parsed statement; the rest is context only"));
            text.AppendLine();

            text.AppendLine("== " + LocalizationManager.T("parse result") + " ==");
            AppendField(text, LocalizationManager.T("context kind"), report.ContextKind);
            AppendField(text, LocalizationManager.T("caret position"), report.ResolvedKind
                + " · " + LocalizationManager.Format("resolved={0}, decided by parse tree={1}", report.PositionResolved, report.PositionDecidedByTree));
            AppendField(text, LocalizationManager.T("enclosing clause"), report.EnclosingClause);
            AppendField(text, LocalizationManager.T("statement kind"), report.StatementKind);
            AppendField(text, LocalizationManager.T("predicate"), report.PredicateState + " / " + report.PredicateDepth
                + (string.IsNullOrEmpty(report.PredicateOwner) ? string.Empty : " · " + report.PredicateOwner));
            AppendField(text, LocalizationManager.T("prefix"), "'" + report.Prefix + "'");
            AppendField(text, LocalizationManager.T("qualifier"), "'" + report.Qualifier + "'");
            AppendField(text, LocalizationManager.T("target object"), DescribeTarget(report.TargetObject, report.Aliases));
            if (!string.IsNullOrEmpty(report.TableSourceName))
                AppendField(text, LocalizationManager.T("table source"), report.TableSourceName
                    + " · " + LocalizationManager.Format("alias written: {0}", report.TableAliasWritten));
            AppendField(text, LocalizationManager.T("flags"), DescribeFlags(report));
            if (!string.IsNullOrEmpty(report.ExactSnippetPrefix))
                AppendField(text, LocalizationManager.T("exact snippet prefix"), report.ExactSnippetPrefix);

            if (report.Aliases.Count > 0)
            {
                text.Append("  ").Append(LocalizationManager.T("aliases")).AppendLine(":");
                foreach (CompletionDebugAlias alias in report.Aliases)
                    text.Append("    ").AppendLine(DescribeAlias(alias));
            }
            if (report.LocalObjects.Count > 0)
            {
                text.Append("  ").Append(LocalizationManager.T("script objects")).AppendLine(":");
                foreach (CompletionDebugLocal local in report.LocalObjects)
                    text.Append("    ").Append(local.Kind).Append(" ").Append(local.Name)
                        .Append(" (").Append(LocalizationManager.Format("{0} columns", local.Columns)).AppendLine(")");
            }
            if (report.Variables.Count > 0)
            {
                text.Append("  ").Append(LocalizationManager.T("variables")).AppendLine(":");
                foreach (CompletionDebugVariable variable in report.Variables)
                    text.Append("    ").Append(variable.Name).Append(" ").Append(variable.Type)
                        .Append(" (").Append(variable.Scope).AppendLine(")");
            }
            if (report.SelectAliases.Count > 0)
                AppendField(text, LocalizationManager.T("select aliases"), string.Join(", ", report.SelectAliases));
            if (report.GroupByColumns.Count > 0)
                AppendField(text, LocalizationManager.T("group by columns"), string.Join(", ", report.GroupByColumns));
            if (report.ReferencedColumns.Count > 0)
                AppendField(text, LocalizationManager.T("referenced columns"), string.Join(", ", report.ReferencedColumns));
            if (report.Diagnostics.Count > 0)
            {
                text.Append("  ").Append(LocalizationManager.T("parse diagnostics")).AppendLine(":");
                foreach (CompletionDebugDiagnostic diagnostic in report.Diagnostics)
                    text.Append("    ").Append(diagnostic.Code).Append(": ").AppendLine(diagnostic.Message);
            }

            if (report.Checks.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("== " + LocalizationManager.T("coverage check") + " ==");
                foreach (CompletionDebugCheck check in report.Checks)
                    text.Append("  ").Append(check.Label).Append(": ")
                        .Append(check.Expected).Append(" / ").Append(check.Offered)
                        .Append(check.HasGap ? "  [!]" : string.Empty).AppendLine()
                        .Append("      ").AppendLine(check.Detail);
            }
            return text.ToString().TrimEnd('\r', '\n');
        }

        /// <summary>The metadata snapshot the candidates came from: the bottom block of the panel.</summary>
        internal static string BuildDataSourceSection(CompletionDebugReport report)
        {
            if (report == null) return string.Empty;
            var text = new StringBuilder(1024);

            AppendField(text, LocalizationManager.T("connection scope"), (report.MetadataScope ?? string.Empty).Replace('|', '/'));
            AppendField(text, LocalizationManager.T("snapshot scope"), string.IsNullOrEmpty(report.MetadataScopeKey)
                ? LocalizationManager.T("(metadata not loaded)") : report.MetadataScopeKey.Replace('|', '/'));
            AppendField(text, LocalizationManager.T("snapshot origin"), string.IsNullOrEmpty(report.MetadataSource) ? "-" : report.MetadataSource);
            AppendField(text, LocalizationManager.T("snapshot contents"), LocalizationManager.Format(
                "{0} objects / {1} columns / {2} parameters / {3} databases / {4} linked servers",
                report.MetadataObjects, report.MetadataColumns, report.MetadataParameters,
                report.MetadataDatabases, report.MetadataLinkedServers));
            AppendField(text, LocalizationManager.T("snapshot version"), LocalizationManager.Format(
                "revision {0} · compatibility level {1} · stale={2} · partial={3}",
                report.MetadataRevision, report.MetadataCompatibility, report.MetadataStale, report.MetadataPartial));
            AppendField(text, LocalizationManager.T("snapshot times"), LocalizationManager.Format(
                "loaded {0} · published {1}", FormatTime(report.MetadataLoadedUtc), FormatTime(report.MetadataPublishedUtc)));
            if (!string.IsNullOrWhiteSpace(report.MetadataError))
                AppendField(text, LocalizationManager.T("snapshot error"), report.MetadataError);
            if (report.SourceDistribution.Count > 0)
            {
                text.Append("  ").Append(LocalizationManager.T("source distribution (shown rows)")).AppendLine(":");
                foreach (KeyValuePair<string, int> pair in report.SourceDistribution)
                    text.Append("    ").Append(pair.Value.ToString(CultureInfo.CurrentCulture).PadLeft(4)).Append("  ").AppendLine(pair.Key);
            }
            return text.ToString().TrimEnd('\r', '\n');
        }

        /// <summary>The candidate rows as text; the panel's grid shows the same data as columns.</summary>
        internal static string BuildItemsSection(CompletionDebugReport report)
        {
            if (report == null) return string.Empty;
            var text = new StringBuilder(2048);

            text.Append("  ").AppendLine(LocalizationManager.Format("candidates {0} → shown {1} (limit {2}, prefix '{3}')",
                report.CandidateCount, report.VisibleCount, report.VisibleLimit, report.Prefix));
            if (report.Items.Count > 0)
            {
                foreach (CompletionDebugItem item in report.Items)
                    text.AppendLine(DescribeItem(item));
                if (report.VisibleCount > report.Items.Count)
                    text.Append("  ").AppendLine(LocalizationManager.Format("… {0} more rows not shown", report.VisibleCount - report.Items.Count));
            }
            else
            {
                text.Append("  ").AppendLine(report.Suppress
                    ? LocalizationManager.T("the request was suppressed (caret in a comment/string or a disabled position)")
                    : LocalizationManager.T("no suggestion matched the current prefix"));
                if (report.SampleCandidates.Count > 0)
                {
                    text.Append("  ").AppendLine(LocalizationManager.T("first candidates before the prefix filter") + ":");
                    foreach (CompletionDebugItem item in report.SampleCandidates)
                        text.AppendLine(DescribeItem(item));
                }
            }
            return text.ToString().TrimEnd('\r', '\n');
        }

        /// <summary>Full plain-text report: all three panel sections, used by "copy as text".</summary>
        internal static string BuildPlainText(CompletionDebugReport report)
        {
            if (report == null) return string.Empty;
            return BuildParseSection(report)
                + Environment.NewLine + Environment.NewLine
                + "== " + LocalizationManager.T("data source") + " ==" + Environment.NewLine
                + BuildDataSourceSection(report)
                + Environment.NewLine + Environment.NewLine
                + "== " + LocalizationManager.T("completion results") + " ==" + Environment.NewLine
                + BuildItemsSection(report);
        }

        /// <summary>The report pasted to an agent: a question, then the structured snapshot.</summary>
        internal static string BuildAgentPrompt(CompletionDebugReport report)
        {
            if (report == null) return string.Empty;
            var text = new StringBuilder(6144);

            text.AppendLine(LocalizationManager.T("Please analyze this SQL Server T-SQL completion snapshot. The user says the suggestion is unreasonable."));
            text.AppendLine(LocalizationManager.T("Explain why the list was produced this way (position, parse result, ranking, data source), which part is wrong, and give a concrete fix. Ask for logs only if the data below is not enough."));
            text.AppendLine();
            text.AppendLine("# " + LocalizationManager.T("SQL completion debug report"));
            text.AppendLine();
            text.AppendLine("- " + LocalizationManager.T("time") + ": " + report.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
            text.AppendLine("- " + LocalizationManager.T("source") + ": " + report.OriginText
                + " · " + LocalizationManager.T("trigger") + ": " + (report.ExplicitRequest ? "Ctrl+Space" : "typing"));
            text.AppendLine("- " + LocalizationManager.T("elapsed") + ": " + report.ElapsedMilliseconds + " ms");
            if (!string.IsNullOrWhiteSpace(report.Note)) text.AppendLine("- " + LocalizationManager.T("note") + ": " + report.Note);
            text.AppendLine("- " + LocalizationManager.T("caret") + ": " + report.CaretLine + ":" + report.CaretColumn + " (0-based line:column)"
                + ", offset in statement " + report.CaretInStatement + "/" + (report.StatementText ?? string.Empty).Length);
            text.AppendLine("- " + LocalizationManager.T("document") + ": " + report.DocumentLength + " chars, last line "
                + report.DocumentLastLine + ":" + report.DocumentLastColumn + ", version " + report.DocumentVersion);
            text.AppendLine("- " + LocalizationManager.T("connection") + ": " + (string.IsNullOrWhiteSpace(report.ConnectionName) ? "(none)" : report.ConnectionName));
            text.AppendLine("- " + LocalizationManager.T("metadata scope") + ": " + (string.IsNullOrWhiteSpace(report.MetadataScope) ? "(none)" : report.MetadataScope.Replace('|', '/')));
            text.AppendLine("- " + LocalizationManager.T("analysis cache") + ": "
                + (report.AnalysisCacheHit ? LocalizationManager.T("hit (reused parse result)") : LocalizationManager.T("new analysis this request")));
            if (report.SettingsSummary.Count > 0)
                text.AppendLine("- " + LocalizationManager.T("settings") + ": " + string.Join(" · ", report.SettingsSummary));
            text.AppendLine();

            text.AppendLine("## " + LocalizationManager.T("statement and caret"));
            text.AppendLine("```text");
            text.AppendLine(RenderStatementWithCaret(report.StatementText, report.CaretInStatement));
            text.AppendLine("```");
            text.AppendLine();

            text.AppendLine("## " + LocalizationManager.T("complete query text"));
            text.AppendLine("```text");
            text.AppendLine(RenderDocumentWithCaret(report.DocumentText, report.CaretInDocument,
                report.StatementStartInDocument, report.StatementStartInDocument + report.StatementText.Length,
                MaximumPromptDocumentLines));
            text.AppendLine("```");
            text.AppendLine(LocalizationManager.T("lines marked > are the parsed statement; the rest is context only"));
            text.AppendLine();

            text.AppendLine("## " + LocalizationManager.T("parse result"));
            text.AppendLine("| " + LocalizationManager.T("item") + " | " + LocalizationManager.T("value") + " |");
            text.AppendLine("| --- | --- |");
            AppendRow(text, LocalizationManager.T("context kind"), report.ContextKind);
            AppendRow(text, LocalizationManager.T("caret position"), report.ResolvedKind
                + " (resolved=" + report.PositionResolved + ", tree=" + report.PositionDecidedByTree + ")");
            AppendRow(text, LocalizationManager.T("enclosing clause"), report.EnclosingClause);
            AppendRow(text, LocalizationManager.T("statement kind"), report.StatementKind);
            AppendRow(text, LocalizationManager.T("predicate"), report.PredicateState + " / " + report.PredicateDepth
                + (string.IsNullOrEmpty(report.PredicateOwner) ? string.Empty : " · " + report.PredicateOwner));
            AppendRow(text, LocalizationManager.T("prefix"), "'" + report.Prefix + "'");
            AppendRow(text, LocalizationManager.T("qualifier"), "'" + report.Qualifier + "'");
            AppendRow(text, LocalizationManager.T("target object"), DescribeTarget(report.TargetObject, report.Aliases));
            AppendRow(text, LocalizationManager.T("table source"), report.TableSourceName);
            AppendRow(text, LocalizationManager.T("flags"), DescribeFlags(report));
            AppendRow(text, LocalizationManager.T("aliases"), string.Join("; ", report.Aliases.Select(DescribeAlias)));
            AppendRow(text, LocalizationManager.T("script objects"), string.Join("; ", report.LocalObjects.Select(
                l => l.Kind + " " + l.Name + " (" + l.Columns + " cols)")));
            AppendRow(text, LocalizationManager.T("variables"), string.Join("; ", report.Variables.Select(
                v => v.Name + " " + v.Type + " (" + v.Scope + ")")));
            AppendRow(text, LocalizationManager.T("select aliases"), string.Join(", ", report.SelectAliases));
            AppendRow(text, LocalizationManager.T("group by columns"), string.Join(", ", report.GroupByColumns));
            AppendRow(text, LocalizationManager.T("referenced columns"), string.Join(", ", report.ReferencedColumns));
            AppendRow(text, LocalizationManager.T("parse diagnostics"), string.Join("; ", report.Diagnostics.Select(
                d => d.Code + ": " + d.Message)));
            text.AppendLine();

            if (report.Checks.Count > 0)
            {
                text.AppendLine("## " + LocalizationManager.T("coverage check"));
                text.AppendLine("| " + LocalizationManager.T("item") + " | " + LocalizationManager.T("expected")
                    + " | " + LocalizationManager.T("actual") + " | " + LocalizationManager.T("detail") + " |");
                text.AppendLine("| --- | --- | --- | --- |");
                foreach (CompletionDebugCheck check in report.Checks)
                    text.Append("| ").Append(Cell(check.Label)).Append(" | ").Append(Cell(check.Expected))
                        .Append(" | ").Append(Cell(check.Offered)).Append(" | ").Append(Cell(check.Detail)).AppendLine(" |");
                text.AppendLine();
            }

            text.AppendLine("## " + LocalizationManager.T("data source"));
            text.AppendLine("| " + LocalizationManager.T("item") + " | " + LocalizationManager.T("value") + " |");
            text.AppendLine("| --- | --- |");
            AppendRow(text, LocalizationManager.T("snapshot scope"), string.IsNullOrEmpty(report.MetadataScopeKey)
                ? "(metadata not loaded)" : report.MetadataScopeKey.Replace('|', '/'));
            AppendRow(text, LocalizationManager.T("snapshot origin"), report.MetadataSource);
            AppendRow(text, LocalizationManager.T("snapshot contents"), report.MetadataObjects + " objects / "
                + report.MetadataColumns + " columns / " + report.MetadataParameters + " parameters / "
                + report.MetadataDatabases + " databases / " + report.MetadataLinkedServers + " linked servers");
            AppendRow(text, LocalizationManager.T("snapshot version"), "revision " + report.MetadataRevision
                + " · compatibility " + report.MetadataCompatibility + " · stale=" + report.MetadataStale
                + " · partial=" + report.MetadataPartial);
            AppendRow(text, LocalizationManager.T("snapshot times"), "loaded " + FormatTime(report.MetadataLoadedUtc)
                + " · published " + FormatTime(report.MetadataPublishedUtc));
            if (!string.IsNullOrWhiteSpace(report.MetadataError))
                AppendRow(text, LocalizationManager.T("snapshot error"), report.MetadataError);
            text.AppendLine();

            text.AppendLine("## " + LocalizationManager.T("completion results"));
            text.AppendLine(LocalizationManager.Format("candidates {0} → shown {1} (limit {2}, prefix '{3}')",
                report.CandidateCount, report.VisibleCount, report.VisibleLimit, report.Prefix));
            text.AppendLine();
            if (report.SourceDistribution.Count > 0)
            {
                text.AppendLine("| " + LocalizationManager.T("source") + " | " + LocalizationManager.T("rows") + " |");
                text.AppendLine("| --- | --- |");
                foreach (KeyValuePair<string, int> pair in report.SourceDistribution)
                    AppendRow(text, pair.Key, pair.Value.ToString(CultureInfo.CurrentCulture));
                text.AppendLine();
            }

            List<CompletionDebugItem> rows = report.Items.Count > 0 ? report.Items : report.SampleCandidates;
            if (rows.Count > 0)
            {
                text.AppendLine("| # | " + LocalizationManager.T("kind") + " | " + LocalizationManager.T("suggestion")
                    + " | " + LocalizationManager.T("insert text") + " | " + LocalizationManager.T("score")
                    + " | " + LocalizationManager.T("match") + " | " + LocalizationManager.T("source")
                    + " | " + LocalizationManager.T("description") + " |");
                text.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
                foreach (CompletionDebugItem item in rows)
                {
                    text.Append("| ").Append(item.Rank)
                        .Append(" | ").Append(Cell(item.Kind))
                        .Append(" | ").Append(Cell(item.DisplayText))
                        .Append(" | ").Append(Cell(OneLine(item.InsertText, 160)))
                        .Append(" | ").Append(item.TotalScore).Append(" = ").Append(item.Score)
                        .Append("+").Append(item.MatchScore).Append("+").Append(item.UsageBoost)
                        .Append(" | ").Append(Cell(item.MatchChannel))
                        .Append(" | ").Append(Cell(item.Source))
                        .Append(" | ").Append(Cell(OneLine(item.Description, 160)))
                        .AppendLine(" |");
                }
                if (report.VisibleCount > rows.Count)
                    text.AppendLine(LocalizationManager.Format("({0} more rows not shown)", report.VisibleCount - rows.Count));
            }
            else
            {
                text.AppendLine(report.Suppress
                    ? LocalizationManager.T("the request was suppressed (caret in a comment/string or a disabled position)")
                    : LocalizationManager.T("no suggestion matched the current prefix"));
            }
            return text.ToString().TrimEnd('\r', '\n');
        }

        private static string DescribeItem(CompletionDebugItem item)
        {
            var text = new StringBuilder(160);
            text.Append("  ").Append(item.Rank.ToString(CultureInfo.CurrentCulture).PadLeft(3)).Append(". [")
                .Append(item.Kind).Append("] ").Append(item.DisplayText);
            if (item.IsSystem) text.Append(" (system)");
            text.Append("  ").Append(LocalizationManager.Format("total {0} = {1} + {2}({3}) + {4}",
                item.TotalScore, item.Score, item.MatchScore, item.MatchChannel, item.UsageBoost));
            text.Append("  ").Append(LocalizationManager.T("source")).Append(": ").Append(item.Source);
            text.Append("  ").Append(LocalizationManager.T("insert text")).Append(": ").Append(OneLine(item.InsertText, 120));
            if (!string.IsNullOrWhiteSpace(item.Description)) text.Append("  ·  ").Append(OneLine(item.Description, 120));
            return text.ToString();
        }

        private static string DescribeAlias(CompletionDebugAlias alias)
        {
            string resolution = alias.Resolved == null
                ? LocalizationManager.T("not found in the metadata snapshot")
                : alias.Resolved.Kind + " " + alias.Resolved.QualifiedName
                  + " (" + LocalizationManager.Format("{0} columns", alias.Resolved.Columns.Count) + ")";
            return alias.Alias + " → " + alias.Target + " · " + resolution;
        }

        private static string DescribeTarget(string target, IEnumerable<CompletionDebugAlias> aliases)
        {
            if (string.IsNullOrWhiteSpace(target)) return string.Empty;
            CompletionDebugAlias alias = aliases == null ? null
                : aliases.FirstOrDefault(a => string.Equals(a.Target, target, StringComparison.OrdinalIgnoreCase));
            if (alias != null && alias.Resolved != null)
                return "'" + target + "' → " + alias.Resolved.Kind + " " + alias.Resolved.QualifiedName
                    + " (" + LocalizationManager.Format("{0} columns", alias.Resolved.Columns.Count) + ")";
            return "'" + target + "'";
        }

        private static string DescribeFlags(CompletionDebugReport report)
        {
            var flags = new List<string>();
            if (report.Suppress) flags.Add("suppress");
            if (report.HasParseErrors) flags.Add("parse errors");
            if (report.OmittedSchemaQualifier) flags.Add("omitted schema");
            if (report.IsJoinSource) flags.Add("join source");
            if (report.IsDataSourceMember) flags.Add("data source member");
            if (report.AwaitingJoinPredicate) flags.Add("awaiting ON");
            if (report.InsertNeedsLeadingSpace) flags.Add("insert needs space");
            if (report.SnippetsEnabled) flags.Add("snippets on");
            if (report.ArgumentIndex != 0) flags.Add("argument " + report.ArgumentIndex);
            flags.Add("replacement column " + report.ReplacementStartColumn);
            return string.Join(" · ", flags);
        }

        private static void AppendField(StringBuilder text, string label, string value)
            => text.Append("  ").Append(label).Append(": ").Append(value ?? string.Empty).AppendLine();

        private static void AppendRow(StringBuilder text, string label, string value)
            => text.Append("| ").Append(Cell(label)).Append(" | ").Append(Cell(value)).AppendLine(" |");

        private static string Cell(string value)
            => OneLine(value, 400).Replace("|", "\\|");

        internal static string OneLine(string value, int maximum)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            string single = value.Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\n").Replace("\t", "\\t");
            if (maximum > 0 && single.Length > maximum) single = single.Substring(0, maximum) + "…";
            return single;
        }

        private static string FormatTime(DateTime? valueUtc)
            => valueUtc.HasValue ? valueUtc.Value.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture) : "-";
    }
}