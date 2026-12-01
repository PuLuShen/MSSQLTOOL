using System;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using MSSQLTool.Completion;
using MSSQLTool.Model;

namespace MSSQLTool.Editor.Vs2022
{
    /// <summary>
    /// Native quick info for SQL objects, function calls and column references.
    /// </summary>
    [Export(typeof(IAsyncQuickInfoSourceProvider))]
    [ContentType("SQL Server Tools")]
    [ContentType("SQL")]
    [Name("MSSQLTool object preview")]
    [Order(Before = "default")]
    public sealed class SqlObjectPreviewQuickInfoProvider : IAsyncQuickInfoSourceProvider
    {
        public IAsyncQuickInfoSource TryCreateQuickInfoSource(ITextBuffer buffer)
        {
            try
            {
                return new SqlObjectPreviewQuickInfoSource(buffer);
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("SQL Quick Info", "The object preview source could not be created", ex);
                return null;
            }
        }
    }

    internal sealed class SqlObjectPreviewQuickInfoSource : IAsyncQuickInfoSource
    {
        private readonly ITextBuffer buffer;

        public SqlObjectPreviewQuickInfoSource(ITextBuffer buffer)
        {
            this.buffer = buffer;
        }

        public async Task<QuickInfoItem> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
        {
            try
            {
                if (session == null || buffer == null || cancellationToken.IsCancellationRequested)
                    return null;

                ITextSnapshot snapshot = buffer.CurrentSnapshot;
                SnapshotPoint? trigger = session.GetTriggerPoint(snapshot);
                if (trigger == null) return null;

                string document = snapshot.GetText();
                var model = SqlDocumentModel.Get(document);
                SqlObjectName name;
                if (!SqlObjectNameFinder.TryFind(document, trigger.Value.Position, model.Tokens, out name, allowKeywords: true)
                    || !SqlObjectPreviewService.CanPreview(name)) return null;
                int start = name.Start;
                int next = name.NextTokenIndex;
                while (next < model.Tokens.Count && model.Tokens[next].IsComment) next++;
                if (name.Qualifier == null && next < model.Tokens.Count && model.Tokens[next].Text == "("
                    && SqlCompletionAnalyzer.HasUsageNotes(name.Text))
                    return await CreateItemAsync(snapshot, name, SqlCompletionAnalyzer.FunctionDocumentation(name.Name), cancellationToken);
                if (SqlTokenizer.IsKeyword(name.Text)) return null;

                var statement = model.StatementAt(start);
                var scope = statement == null ? null : model.ScopeOf(statement);

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                if (!SqlEditorServices.TryGetTextView(ActiveEditorLocator.GetActiveView(false), out var activeView)
                    || activeView.TextBuffer != buffer || snapshot != buffer.CurrentSnapshot) return null;
                var connection = ScriptFactoryAccess.GetCurrentConnectionInfo(useMemo: false);
                await TaskScheduler.Default;
                MetadataSnapshot metadata = null;
                if (connection != null) SqlMetadataCache.TryGetCached(connection, out metadata);
                string text = SqlObjectPreviewService.BuildReferenceText(scope, name, trigger.Value.Position, metadata);
                if (text != null)
                    return await CreateItemAsync(snapshot, name, text, cancellationToken);
                if (SqlObjectNameFinder.IsLocalReference(document, start, name)) return null;

                SqlObjectPreview preview = await SqlObjectPreviewService.ResolveAsync(name, connection, cancellationToken).ConfigureAwait(false);
                return await CreateItemAsync(snapshot, name, SqlObjectPreviewService.BuildText(preview), cancellationToken);
            }
            catch (Exception)
            {
                // Quick info is cosmetic: never surface an editor error for it.
                return null;
            }
        }

        private async Task<QuickInfoItem> CreateItemAsync(ITextSnapshot snapshot, SqlObjectName name, string text, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (token.IsCancellationRequested || snapshot != buffer.CurrentSnapshot) return null;
            ITrackingSpan span = snapshot.CreateTrackingSpan(name.Start, name.Length, SpanTrackingMode.EdgeInclusive);
            return new QuickInfoItem(span, new SqlObjectPreviewTextBox(text));
        }

        public void Dispose()
        {
        }
    }

    internal sealed class SqlObjectPreviewTextBox : TextBox, IInteractiveQuickInfoContent
    {
        public SqlObjectPreviewTextBox(string text)
        {
            Text = text;
            IsReadOnly = true;
            TextWrapping = TextWrapping.NoWrap;
            MaxWidth = 720;
            MaxHeight = 320;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            FontFamily = new FontFamily("Consolas");
            BorderThickness = new Thickness(0);
            Padding = new Thickness(4);
            Background = Brushes.Transparent;
            SetResourceReference(ForegroundProperty, EnvironmentColors.ToolTipTextBrushKey);
        }

        public bool IsMouseOverAggregated => IsMouseOver || IsMouseCaptureWithin;
        public bool KeepQuickInfoOpen => false;
    }
}
