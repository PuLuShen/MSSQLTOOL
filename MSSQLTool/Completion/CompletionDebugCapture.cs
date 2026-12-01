using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using MSSQLTool.Editor.Vs2022;

namespace MSSQLTool.Completion
{
    /// <summary>
    /// Runs one completion analysis for the debug panel without opening the popup.
    /// <para>
    /// It mirrors the request pipeline in <see cref="CompletionController"/> (statement window,
    /// session locals, metadata snapshot, candidate build, prefix filter) so a manual capture shows
    /// the same result the popup would have produced at that caret.  The popup itself publishes its
    /// own snapshots, so this path only runs when the user asks for a fresh reading or opens the
    /// panel.
    /// </para>
    /// </summary>
    internal static class CompletionDebugCapture
    {
        /// <summary>The active SQL editor view, or null when the user is not in one.</summary>
        internal static IVsTextView GetActiveView()
        {
            try
            {
                var textManager = Package.GetGlobalService(typeof(SVsTextManager)) as IVsTextManager;
                if (textManager != null && textManager.GetActiveView(1, null, out IVsTextView view) == VSConstants.S_OK)
                    return view;
            }
            catch (Exception)
            {
            }
            return null;
        }

        /// <summary>
        /// Reads the caret and document on the calling thread (the view is UI-thread bound), then
        /// analyzes on a background thread.  Returns null when no document can be read.
        /// </summary>
        internal static async Task<CompletionDebugReport> CaptureAsync(IVsTextView view, CompletionDebugOrigin origin,
            CancellationToken token)
        {
            if (view == null) return null;
            string text;
            int line, column, lastLine, lastColumn;
            if (!TryReadDocument(view, out text, out line, out column, out lastLine, out lastColumn)) return null;

            int caretOffset = OffsetOf(text, line, column);
            SqlStatementWindow window = SqlStatementWindow.Find(text, caretOffset);
            ScriptFactoryAccess.ConnectionInfo connection = ScriptFactoryAccess.GetCurrentConnectionInfo();
            string scope = connection == null ? string.Empty : connection.ServerName + "|" + connection.Database;
            int compatibilityLevel = 170;
            MetadataSnapshot cached;
            if (connection != null && SqlMetadataCache.TryGetCached(connection, out cached) && cached.CompatibilityLevel > 0)
                compatibilityLevel = cached.CompatibilityLevel;

            var watch = Stopwatch.StartNew();
            CompletionContext context = await Task.Run(() =>
            {
                // Same two session-scoped inputs the popup collects: #temp/CTE objects from the whole
                // script prefix and @variables from the current batch.
                List<DatabaseObjectMetadata> locals = SqlCompletionAnalyzer.CollectSessionLocalObjects(
                    text.Substring(0, Math.Min(window.Start, text.Length)));
                List<DeclaredVariableInfo> variables = window.BatchStart < window.Start
                    ? SqlCompletionAnalyzer.CollectDeclaredVariables(text.Substring(window.BatchStart, window.Start - window.BatchStart))
                    : new List<DeclaredVariableInfo>();
                CompletionContext analyzed = SqlCompletionAnalyzer.Analyze(window.BeforeCaret, window.CaretColumn,
                    window.AfterCaret, locals, compatibilityLevel, variables);
                if (analyzed != null)
                {
                    analyzed.IsExplicitRequest = true;
                    analyzed.MetadataScope = scope;
                    analyzed.CaretLine = line;
                    analyzed.CaretColumn = column;
                }
                return analyzed;
            }, token).ConfigureAwait(false);

            MetadataSnapshot metadata = null;
            try
            {
                if (connection != null)
                    metadata = await SqlMetadataCache.GetAsync(connection, token, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // A metadata failure is itself useful debug data: the report shows the empty source.
            }
            if (metadata == null) metadata = MetadataSnapshot.Empty;

            long analysisMilliseconds = watch.ElapsedMilliseconds;
            List<CompletionItem> candidates = null;
            List<CompletionItem> visible = null;
            if (context != null && !context.Suppress)
            {
                await Task.Run(() =>
                {
                    candidates = SqlCompletionAnalyzer.BuildCandidates(context, metadata);
                    visible = SqlCompletionAnalyzer.FilterCandidates(candidates, context.Prefix);
                }, token).ConfigureAwait(false);
            }
            candidates = candidates ?? new List<CompletionItem>();
            visible = visible ?? new List<CompletionItem>();

            token.ThrowIfCancellationRequested();
            return CompletionDebugReport.Create(origin, context, candidates, visible, metadata,
                LocalizationManager.T("captured from the active editor without opening the popup"),
                analysisMilliseconds, line, column, text.Length, lastLine, lastColumn,
                TryGetVersion(view), connection == null ? string.Empty : connection.DisplayName,
                true);
        }

        private static int TryGetVersion(IVsTextView view)
        {
            try
            {
                if (SqlEditorServices.TryGetSnapshot(view, out ITextSnapshot snapshot)) return snapshot.Version.VersionNumber;
            }
            catch (Exception)
            {
            }
            return -1;
        }

        private static bool TryReadDocument(IVsTextView view, out string text, out int line, out int column,
            out int lastLine, out int lastColumn)
        {
            text = null;
            line = column = lastLine = lastColumn = 0;
            if (view == null) return false;
            try
            {
                if (SqlEditorServices.TryGetSnapshot(view, out ITextSnapshot snapshot))
                {
                    if (view.GetCaretPos(out line, out column) != VSConstants.S_OK) return false;
                    text = snapshot.GetText();
                    lastLine = Math.Max(0, snapshot.LineCount - 1);
                    lastColumn = snapshot.GetLineFromLineNumber(lastLine).Length;
                    return true;
                }

                if (view.GetBuffer(out IVsTextLines lines) != VSConstants.S_OK) return false;
                if (view.GetCaretPos(out line, out column) != VSConstants.S_OK) return false;
                if (lines.GetLastLineIndex(out lastLine, out lastColumn) != VSConstants.S_OK) return false;
                return lines.GetLineText(0, 0, lastLine, lastColumn, out text) == VSConstants.S_OK;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int OffsetOf(string text, int line, int column)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int offset = 0;
            for (int i = 0; i < line && offset < text.Length; i++)
            {
                int next = text.IndexOf('\n', offset);
                if (next < 0) return text.Length;
                offset = next + 1;
            }
            return Math.Min(text.Length, offset + Math.Max(0, column));
        }
    }
}