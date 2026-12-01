using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.TextManager.Interop;
using MSSQLTool.Completion;

namespace MSSQLTool
{
    /// <summary>
    /// The completion debug panel: what the parser/analyzer decided about the caret, which metadata
    /// the candidate list was built from, and the rows the popup showed — with one click that copies
    /// a self-contained report for an agent.
    /// </summary>
    public partial class CompletionDebugWindowControl : UserControl, IDisposable
    {
        private readonly ToolWindowThemeController themeController;
        private readonly Action<CompletionDebugReport> reportHandler;
        private CancellationTokenSource captureCancellation;
        private bool subscribed;
        private CompletionDebugReport currentReport;

        public CompletionDebugWindowControl()
        {
            InitializeComponent();
            themeController = new ToolWindowThemeController(this, () => ToolWindowThemeResources.ApplySharedTheme(this));
            reportHandler = OnReportPublished;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += OnIsVisibleChanged;
            FollowCheckBox.IsChecked = CompletionDebugStore.Follow;
            ShowPlaceholder();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Subscribe();
            // Opening the panel is a request for the caret's current state: capture it even though
            // the last popup (if any) already published a snapshot.
            RefreshAsync();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Unsubscribe();
            captureCancellation?.Cancel();
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!IsVisible) return;
            Subscribe();
            RefreshAsync();
        }

        private void Subscribe()
        {
            if (subscribed) return;
            CompletionDebugStore.Subscribe(reportHandler);
            subscribed = true;
        }

        private void Unsubscribe()
        {
            if (!subscribed) return;
            CompletionDebugStore.Unsubscribe(reportHandler);
            subscribed = false;
        }

        private void OnReportPublished(CompletionDebugReport report)
        {
            if (report == null) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => Render(report)));
                return;
            }
            Render(report);
        }

        private void Render(CompletionDebugReport report)
        {
            if (report == null) return;
            try
            {
                currentReport = report;
                ParseText.Text = CompletionDebugText.BuildParseSection(report);
                DataSourceText.Text = CompletionDebugText.BuildDataSourceSection(report);
                ItemsGrid.ItemsSource = report.Items;
                ItemDetailText.Text = string.Empty;
                SummaryText.Text = BuildSummary(report);
                string status = LocalizationManager.Format("{0} · {1} · {2} ms",
                    report.TimestampLocal.ToString("HH:mm:ss"), report.OriginText, report.ElapsedMilliseconds);
                if (!string.IsNullOrWhiteSpace(report.Note)) status += " · " + report.Note;
                StatusText.Text = status;
            }
            catch (Exception ex)
            {
                StatusText.Text = LocalizationManager.T("could not render the snapshot") + ": " + ex.Message;
            }
        }

        private static string BuildSummary(CompletionDebugReport report)
        {
            var summary = new List<string>
            {
                LocalizationManager.Format("caret {0}:{1}", report.CaretLine, report.CaretColumn),
                LocalizationManager.Format("context {0}", report.ContextKind),
                LocalizationManager.Format("clause {0}", string.IsNullOrEmpty(report.EnclosingClause) ? "-" : report.EnclosingClause),
                LocalizationManager.Format("prefix '{0}' qualifier '{1}'", report.Prefix, report.Qualifier),
                LocalizationManager.Format("candidates {0} → shown {1}", report.CandidateCount, report.VisibleCount),
                LocalizationManager.Format("snapshot {0} ({1} objects)",
                    string.IsNullOrEmpty(report.MetadataScopeKey) ? "-" : report.MetadataScopeKey.Replace('|', '/'),
                    report.MetadataObjects)
            };
            if (!string.IsNullOrEmpty(report.TargetObject))
                summary.Add(LocalizationManager.Format("target '{0}'", report.TargetObject));
            if (report.VisibleCount == 0) summary.Add(LocalizationManager.T("no suggestion matched"));
            return string.Join(" · ", summary);
        }

        private void ShowPlaceholder()
        {
            SummaryText.Text = LocalizationManager.T("Open a connected query window, place the caret, then press Refresh or type to see a snapshot.");
            ParseText.Text = LocalizationManager.T("No snapshot yet.");
        }

        private async void RefreshAsync()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            captureCancellation?.Cancel();
            var cancellation = new CancellationTokenSource();
            captureCancellation = cancellation;

            IVsTextView view = CompletionDebugCapture.GetActiveView();
            if (view == null)
            {
                StatusText.Text = LocalizationManager.T("no active SQL editor");
                return;
            }

            StatusText.Text = LocalizationManager.T("Analyzing…");
            try
            {
                CompletionDebugReport report = await CompletionDebugCapture.CaptureAsync(view, CompletionDebugOrigin.Manual, cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                if (report == null)
                {
                    StatusText.Text = LocalizationManager.T("could not read the active editor");
                    return;
                }
                // A user-requested capture wins even when "follow" is off.
                CompletionDebugStore.Publish(report, true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
                // The window was closed while this capture was waiting on metadata.
            }
            catch (Exception ex)
            {
                StatusText.Text = LocalizationManager.T("analysis failed") + ": " + ex.Message;
            }
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshAsync();

        private void Follow_Changed(object sender, RoutedEventArgs e)
        {
            CompletionDebugStore.Follow = FollowCheckBox.IsChecked == true;
        }

        private void CopyAgent_Click(object sender, RoutedEventArgs e)
        {
            if (currentReport == null) { StatusText.Text = LocalizationManager.T("nothing to copy yet"); return; }
            CopyToClipboard(currentReport.BuildAgentPrompt(), LocalizationManager.T("report copied for the agent"));
        }

        private void CopyText_Click(object sender, RoutedEventArgs e)
        {
            if (currentReport == null) { StatusText.Text = LocalizationManager.T("nothing to copy yet"); return; }
            CopyToClipboard(currentReport.BuildPlainText(), LocalizationManager.T("report copied as plain text"));
        }

        private void CopyToClipboard(string text, string successMessage)
        {
            if (string.IsNullOrEmpty(text)) { StatusText.Text = LocalizationManager.T("nothing to copy yet"); return; }
            try
            {
                Clipboard.SetText(text);
                StatusText.Text = successMessage;
            }
            catch (Exception ex)
            {
                StatusText.Text = LocalizationManager.T("clipboard is busy") + ": " + ex.Message;
            }
        }

        private void ItemsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var item = ItemsGrid.SelectedItem as CompletionDebugItem;
            if (item == null)
            {
                ItemDetailText.Text = string.Empty;
                return;
            }
            ItemDetailText.Text = LocalizationManager.Format("total {0} = {1} + {2}({3}) + {4} · {5}",
                    item.TotalScore, item.Score, item.MatchScore, item.MatchChannel, item.UsageBoost, item.Source)
                + Environment.NewLine
                + LocalizationManager.T("insert text") + ": " + item.InsertText
                + (string.IsNullOrWhiteSpace(item.Description) ? string.Empty : Environment.NewLine + item.Description);
        }

        public void Dispose()
        {
            Unsubscribe();
            CancellationTokenSource cancellation = captureCancellation;
            captureCancellation = null;
            if (cancellation != null)
            {
                try
                {
                    cancellation.Cancel();
                    cancellation.Dispose();
                }
                catch (Exception)
                {
                }
            }
            themeController.Dispose();
        }
    }
}