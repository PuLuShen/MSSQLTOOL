using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Win32;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;

namespace MSSQLTool
{
    /// <summary>
    /// Persists the SQL editor tabs from the current SSMS session and restores them on the next
    /// launch.  SSMS gives unsaved queries temporary paths, so their text is stored in the session
    /// file instead of relying on those short-lived files.
    /// </summary>
    internal static class QueryTabSessionService
    {
        private const int CurrentFormatVersion = 1;
        private const int MaximumTabs = 100;
        private const int MaximumTextLength = 4 * 1024 * 1024;
        private static DTE2 dte;
        private static DTEEvents dteEvents;
        private static DispatcherTimer snapshotTimer;
        private static DispatcherTimer restoreTimer;
        private static bool restoring;
        private static bool shuttingDown;
        private static WindowEvents windowEvents;
        private static TextEditorEvents textEvents;
        private static DispatcherTimer changeTimer;
        private static FileStream lease;
        private static string sessionFile;
        private static string lastPayload;
        private static Task pendingWrite = Task.CompletedTask;
        private static readonly ConditionalWeakTable<Document, ConnectionLabel> Connections =
            new ConditionalWeakTable<Document, ConnectionLabel>();
        private sealed class ConnectionLabel { public string Value; }
        private const int RetentionDays = 14;
        private const int MaximumSessionLength = 16 * 1024 * 1024;

        private enum StartupMode { Off, PromptAfterCrash, Always }
        private static StartupMode Mode
        {
            get
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\MSSQLTool\QuerySessions"))
                {
                    int value = key?.GetValue("StartupMode") as int? ?? (int)StartupMode.PromptAfterCrash;
                    return Enum.IsDefined(typeof(StartupMode), value) ? (StartupMode)value : StartupMode.PromptAfterCrash;
                }
            }
        }

        internal sealed class Session
        {
            public int Version { get; set; }
            public DateTime CapturedUtc { get; set; }
            public bool CleanExit { get; set; }
            public List<Tab> Tabs { get; set; } = new List<Tab>();
        }

        internal sealed class Tab
        {
            public string Title { get; set; }
            public string FilePath { get; set; }
            public string Text { get; set; }
            public bool WasSaved { get; set; }
            public bool WasActive { get; set; }
            public bool TextUnavailable { get; set; }
            public string Connection { get; set; }
        }

        public static void Initialize(DTE2 application)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (application == null || dte != null) return;

            dte = application;
            shuttingDown = false;
            lastPayload = null;
            pendingWrite = Task.CompletedTask;
            Directory.CreateDirectory(AppPaths.QueryTabsFolder);
            sessionFile = Path.Combine(AppPaths.QueryTabsFolder, Guid.NewGuid().ToString("N") + ".session");
            lease = new FileStream(sessionFile + ".lock", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            try
            {
                dteEvents = ((Events2)application.Events).DTEEvents;
                dteEvents.OnBeginShutdown += OnBeginShutdown;
                windowEvents = application.Events.WindowEvents;
                windowEvents.WindowClosing += OnWindowClosing;
                windowEvents.WindowActivated += OnWindowActivated;
                textEvents = application.Events.TextEditorEvents;
                textEvents.LineChanged += OnLineChanged;
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "Could not subscribe to SSMS shutdown for query tab history.");
            }

            // A periodic snapshot also makes the feature useful after an unclean SSMS exit.
            snapshotTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            snapshotTimer.Tick += SnapshotTimerOnTick;
            snapshotTimer.Start();
            changeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            changeTimer.Tick += (_, __) =>
            {
                changeTimer.Stop();
                SnapshotTimerOnTick(null, EventArgs.Empty);
            };

            // Let SSMS finish constructing its editor shell before opening the previous tabs.
            restoreTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(7) };
            restoreTimer.Tick += RestoreTimerOnTick;
            restoreTimer.Start();
        }

        public static void Shutdown()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            StopTimers();
            try
            {
                if (dteEvents != null) dteEvents.OnBeginShutdown -= OnBeginShutdown;
                if (textEvents != null) textEvents.LineChanged -= OnLineChanged;
                if (windowEvents != null)
                {
                    windowEvents.WindowClosing -= OnWindowClosing;
                    windowEvents.WindowActivated -= OnWindowActivated;
                }
            }
            catch (Exception) { }
            dteEvents = null;
            textEvents = null;
            windowEvents = null;
            lease?.Dispose();
            lease = null;
            dte = null;
        }

        private static void OnBeginShutdown()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            shuttingDown = true;
            try { Capture(cleanExit: true); } catch (Exception ex) { LogFailure("Query tab session could not be saved", ex); }
        }

        private static void OnWindowClosing(Window window) => ScheduleCapture();

        private static void OnWindowActivated(Window current, Window previous) => ScheduleCapture();

        private static void OnLineChanged(TextPoint start, TextPoint end, int hint) => ScheduleCapture();

        private static void ScheduleCapture()
        {
            if (restoring || shuttingDown || changeTimer == null) return;
            changeTimer.Stop();
            changeTimer.Start();
        }

        private static void SnapshotTimerOnTick(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (restoring || shuttingDown) return;
            try { Capture(); } catch (Exception ex) { LogFailure("Query tab session snapshot failed", ex); }
        }

        private static void RestoreTimerOnTick(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            restoreTimer?.Stop();
            restoreTimer = null;
            try
            {
                if (Mode == StartupMode.Off) return;
                var latest = GetSessions().FirstOrDefault();
                if (latest == null || latest.Session.Tabs.Count == 0) return;
                if (Mode == StartupMode.Always)
                    Restore(latest.Session.Tabs);
                else if (Mode == StartupMode.PromptAfterCrash && !latest.Session.CleanExit)
                    ShowRecoveryCenter(latest);
            }
            catch (Exception ex) { LogFailure("Query tab session could not be restored", ex); }
        }

        internal static void Capture(bool cleanExit = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (dte == null || lease == null || Mode == StartupMode.Off) return;
            if (!cleanExit && !pendingWrite.IsCompleted) return;

            var session = new Session { Version = CurrentFormatVersion, CleanExit = cleanExit };
            Document active = null;
            try { active = dte.ActiveDocument; } catch (Exception) { }

            int remaining = MaximumSessionLength;
            foreach (Document document in dte.Documents)
            {
                if (session.Tabs.Count >= MaximumTabs) break;
                Tab tab = CreateTab(document, active);
                if (tab == null) continue;
                if (tab.Text?.Length > remaining)
                {
                    tab.Text = null;
                    tab.TextUnavailable = true;
                }
                remaining -= tab.Text?.Length ?? 0;
                session.Tabs.Add(tab);
            }

            string path = sessionFile;
            if (cleanExit)
            {
                pendingWrite.GetAwaiter().GetResult();
                SaveIfChanged(path, session);
            }
            else
            {
                pendingWrite = Task.Run(() =>
                {
                    try { SaveIfChanged(path, session); }
                    catch (Exception ex) { LogFailure("Query tab session snapshot failed", ex); }
                });
            }
        }

        private static void SaveIfChanged(string path, Session session)
        {
            string payload = JsonConvert.SerializeObject(session);
            if (payload == lastPayload) return;
            session.CapturedUtc = DateTime.UtcNow;
            WriteSession(path, session);
            lastPayload = payload;
        }

        private static Tab CreateTab(Document document, Document active)
        {
            if (document == null) return null;
            string path = Safe(() => document.FullName);
            if (!IsSqlDocument(path)) return null;

            TextDocument textDocument;
            try { textDocument = document.Object("TextDocument") as TextDocument; }
            catch (Exception) { return null; }
            if (textDocument == null) return null;

            string text = null;
            bool textUnavailable;
            try
            {
                textUnavailable = textDocument.EndPoint.AbsoluteCharOffset - textDocument.StartPoint.AbsoluteCharOffset
                    > MaximumTextLength;
                if (!textUnavailable)
                {
                    text = textDocument.StartPoint.CreateEditPoint().GetText(textDocument.EndPoint) ?? string.Empty;
                    if (text.Length > MaximumTextLength)
                    {
                        text = null;
                        textUnavailable = true;
                    }
                }
            }
            catch (Exception) { return null; }
            if (!textUnavailable && string.IsNullOrWhiteSpace(text)) return null;

            bool temporary = string.IsNullOrWhiteSpace(path) || QueryTextHistoryStore.IsTemporaryQueryPath(path)
                || path.StartsWith(Path.Combine(AppPaths.Root, "RecoveredQueries") + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);
            bool saved = false;
            try { saved = document.Saved; } catch (Exception) { }
            bool isActive = ReferenceEquals(document, active);
            var connection = Connections.GetValue(document, _ => new ConnectionLabel());
            if (isActive)
            {
                try { connection.Value = ScriptFactoryAccess.GetCurrentConnectionInfo(useMemo: false)?.DisplayName; }
                catch (Exception) { }
            }
            return new Tab
            {
                Title = Safe(() => document.Name),
                FilePath = temporary ? string.Empty : path,
                Text = textUnavailable ? null : text,
                WasSaved = saved && !temporary,
                WasActive = isActive,
                TextUnavailable = textUnavailable,
                Connection = connection.Value
            };
        }

        internal sealed class SavedSession
        {
            public string Path { get; set; }
            public Session Session { get; set; }
            public override string ToString() =>
                $"{Session.CapturedUtc.ToLocalTime():g} · {Session.Tabs.Count} SQL · " +
                (Session.CleanExit ? Label("正常退出", "Clean exit") : Label("异常退出", "Interrupted"));
        }

        private static string Label(string chinese, string english) => LocalizationManager.IsChinese ? chinese : english;

        private static Controls.StackPanel AddGroup(Controls.StackPanel page, string title)
        {
            var content = new Controls.StackPanel();
            page.Children.Add(new Controls.GroupBox
            {
                Header = title,
                Content = content,
                Padding = new Wpf.Thickness(12),
                Margin = new Wpf.Thickness(0, 0, 0, 12)
            });
            return content;
        }

        private static List<SavedSession> GetSessions()
        {
            var sessions = new List<SavedSession>();
            string folder = AppPaths.QueryTabsFolder;
            if (!Directory.Exists(folder)) return sessions;
            foreach (string path in Directory.EnumerateFiles(folder, "*.session"))
            {
                if (File.Exists(path + ".lock")) continue;
                if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-RetentionDays))
                {
                    DeleteSession(path);
                    continue;
                }
                var session = ReadSession(path) ?? ReadSession(path + ".bak");
                if (session?.Version == CurrentFormatVersion && session.Tabs != null)
                    sessions.Add(new SavedSession { Path = path, Session = session });
            }
            return sessions.OrderByDescending(item => item.Session.CapturedUtc).ToList();
        }

        private static void DeleteSession(string path)
        {
            if (File.Exists(path + ".lock")) return;
            try
            {
                File.Delete(path + ".bak");
                File.Delete(path + ".tmp");
                File.Delete(path);
            }
            catch (Exception ex) { LogFailure("Could not remove the saved query session", ex); }
        }

        internal static Wpf.UIElement CreateRecoverySettings() => CreateRecoveryPanel(null, null);

        private static void ShowRecoveryCenter(SavedSession preferred)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dialog = new Wpf.Window
            {
                Title = "查询会话 / Query sessions",
                Width = 710,
                Height = 500,
                WindowStartupLocation = Wpf.WindowStartupLocation.CenterScreen
            };
            if (dte != null)
            {
                try { new Wpf.Interop.WindowInteropHelper(dialog).Owner = dte.MainWindow.HWnd; }
                catch (Exception) { }
            }
            dialog.Content = CreateRecoveryPanel(preferred, dialog);
            dialog.ShowDialog();
        }

        private static Wpf.UIElement CreateRecoveryPanel(SavedSession preferred, Wpf.Window dialog)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var sessions = GetSessions();
            var panel = new Controls.StackPanel
            {
                Margin = new Wpf.Thickness(dialog == null ? 0 : 14),
                VerticalAlignment = Wpf.VerticalAlignment.Top
            };
            Wpf.Documents.TextElement.SetFontWeight(panel, Wpf.FontWeights.Normal);
            var settings = AddGroup(panel, Label("启动时", "On startup"));
            var modes = new[] { Label("关闭", "Off"), Label("异常退出后提示", "Prompt after crash"), Label("自动恢复上次会话", "Restore last session") };
            int activeMode = (int)Mode;
            for (int index = 0; index < modes.Length; index++)
            {
                int selectedMode = index;
                var option = new Controls.RadioButton
                {
                    Content = modes[index],
                    IsChecked = index == activeMode,
                    Margin = new Wpf.Thickness(0, 3, 0, 3)
                };
                option.Checked += (_, __) =>
                {
                    try
                    {
                        using (var key = Registry.CurrentUser.CreateSubKey(@"Software\MSSQLTool\QuerySessions"))
                            key.SetValue("StartupMode", selectedMode, RegistryValueKind.DWord);
                        ScheduleCapture();
                    }
                    catch (Exception ex) { LogFailure("Could not save query recovery preferences", ex); }
                };
                settings.Children.Add(option);
            }
            var history = AddGroup(panel, Label("历史会话", "Saved sessions"));
            var picker = new Controls.ListBox
            {
                ItemsSource = sessions,
                MaxHeight = 136,
                Visibility = sessions.Count > 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed
            };
            history.Children.Add(picker);
            var list = new Controls.ListBox
            {
                SelectionMode = Controls.SelectionMode.Extended,
                MaxHeight = 180,
                Margin = new Wpf.Thickness(0, 8, 0, 0)
            };
            history.Children.Add(list);
            var buttons = new Controls.StackPanel { Orientation = Controls.Orientation.Horizontal, Margin = new Wpf.Thickness(0, 8, 0, 0) };
            history.Children.Add(buttons);
            var status = new Controls.TextBlock
            {
                TextWrapping = Wpf.TextWrapping.Wrap,
                Margin = new Wpf.Thickness(0, 6, 0, 0)
            };
            history.Children.Add(status);
            string pendingDelete = null;
            var restore = new Controls.Button { Content = Label("恢复选中查询", "Restore selected queries"), Padding = new Wpf.Thickness(8, 4, 8, 4), IsEnabled = false };
            var remove = new Controls.Button { Content = Label("删除会话", "Delete session"), Margin = new Wpf.Thickness(8, 0, 0, 0), IsEnabled = false };
            list.SelectionChanged += (_, __) => restore.IsEnabled = list.SelectedItems.Count > 0;
            status.Text = Label("暂无已保存会话", "No saved sessions");
            list.Visibility = Wpf.Visibility.Collapsed;
            picker.SelectionChanged += (_, __) =>
            {
                var session = picker.SelectedItem as SavedSession;
                pendingDelete = null;
                status.Text = session == null ? Label("暂无已保存会话", "No saved sessions") : "";
                list.Visibility = session == null ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
                remove.IsEnabled = session != null;
                list.Items.Clear();
                if (session == null) return;
                foreach (var tab in session.Session.Tabs.Where(item => item != null))
                {
                    bool available = tab.WasSaved || (!tab.TextUnavailable && !string.IsNullOrWhiteSpace(tab.Text));
                    var row = new Controls.ListBoxItem
                    {
                        Content = tab.Title + (string.IsNullOrEmpty(tab.Connection) ? "" : "    " + tab.Connection)
                            + (available ? "" : Label("    正文超限", "    Draft exceeds backup limit")),
                        Tag = tab,
                        IsEnabled = available
                    };
                    list.Items.Add(row);
                    row.IsSelected = available;
                }
            };
            picker.SelectedItem = sessions.FirstOrDefault(item => item.Path == preferred?.Path) ?? sessions.FirstOrDefault();
            buttons.Children.Add(restore);
            restore.Click += (_, __) =>
            {
                var selected = list.SelectedItems.Cast<Controls.ListBoxItem>().Select(item => (Tab)item.Tag).ToArray();
                dialog?.Close();
                Restore(selected, dialog == null ? (Action<string>)(message => status.Text = message) : null);
            };
            buttons.Children.Add(remove);
            remove.Click += (_, __) =>
            {
                if (!(picker.SelectedItem is SavedSession item)) return;
                if (pendingDelete != item.Path)
                {
                    pendingDelete = item.Path;
                    status.Text = Label("再次点击删除以确认。", "Click Delete again to confirm.");
                    return;
                }
                DeleteSession(item.Path);
                picker.ItemsSource = GetSessions();
                picker.Visibility = picker.Items.Count > 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
                picker.SelectedIndex = 0;
            };
            var storage = AddGroup(panel, Label("存储与保留", "Storage and retention"));
            storage.Children.Add(new Controls.TextBlock
            {
                Text = Label("草稿按 Windows 用户加密，保留 14 天。连接信息仅供核对。",
                    "Drafts are encrypted for your Windows user and kept for 14 days. Connection details are for reference."),
                TextWrapping = Wpf.TextWrapping.Wrap
            });
            storage.Children.Add(new Controls.TextBlock
            {
                Text = AppPaths.QueryTabsFolder,
                TextWrapping = Wpf.TextWrapping.Wrap,
                Opacity = 0.8,
                Margin = new Wpf.Thickness(0, 4, 0, 0)
            });
            return panel;
        }

        private static void Restore(IEnumerable<Tab> tabs, Action<string> report = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (dte == null) return;

            restoring = true;
            try
            {
                var openPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var openDrafts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (Document document in dte.Documents)
                {
                    string path = Safe(() => document.FullName);
                    if (!string.IsNullOrWhiteSpace(path)) openPaths.Add(path);
                    var existing = CreateTab(document, null);
                    if (existing?.Text != null && string.IsNullOrEmpty(existing.FilePath))
                    {
                        string key = NormalizeText(existing.Text);
                        openDrafts.TryGetValue(key, out int count);
                        openDrafts[key] = count + 1;
                    }
                }

                Window activeWindow = null;
                int failed = 0;
                foreach (Tab tab in tabs.Take(MaximumTabs))
                {
                    if (tab == null) continue;
                    if (tab.TextUnavailable && !tab.WasSaved)
                    {
                        failed++;
                        continue;
                    }
                    if (string.IsNullOrEmpty(tab.FilePath) && tab.Text != null)
                    {
                        string key = NormalizeText(tab.Text);
                        if (openDrafts.TryGetValue(key, out int count) && count > 0)
                        {
                            openDrafts[key] = count - 1;
                            continue;
                        }
                    }
                    Window window = RestoreTab(tab, openPaths);
                    if (window == null) failed++;
                    else if (tab.WasActive) activeWindow = window;
                }
                try { activeWindow?.Activate(); } catch (Exception) { }
                if (failed > 0)
                {
                    string message = Label($"{failed} 个查询未能恢复。", $"Queries that could not be restored: {failed}.");
                    if (report != null) report(message);
                    else Wpf.MessageBox.Show(message, "查询会话 / Query sessions");
                }
                else report?.Invoke(Label("已处理所选查询。", "Selected queries processed."));
            }
            finally
            {
                restoring = false;
            }
        }

        private static string NormalizeText(string text) => text.Replace("\r\n", "\n");

        private static Window RestoreTab(Tab tab, ISet<string> openPaths)
        {
            if (tab == null) return null;
            Document document = null;
            bool realFile = !string.IsNullOrWhiteSpace(tab.FilePath) && File.Exists(tab.FilePath);
            try
            {
                if (realFile)
                {
                    if (openPaths.Contains(tab.FilePath))
                    {
                        var existing = FindOpenDocument(tab.FilePath);
                        if (tab.WasSaved || string.Equals(CreateTab(existing, null)?.Text, tab.Text, StringComparison.Ordinal))
                            return existing?.ActiveWindow;
                        // Keep the already-open buffer intact. Recover conflicting edits in a separate tab.
                        realFile = false;
                    }
                }
                if (realFile && tab.WasSaved)
                {
                    Window window = dte.ItemOperations.OpenFile(tab.FilePath);
                    document = window?.Document;
                    openPaths.Add(tab.FilePath);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(tab.Text)) return null;
                    Window window = dte.ItemOperations.NewFile("General\\SQL File", SafeTitle(tab.Title));
                    document = window?.Document;
                    realFile = false;
                }

                // Saved files already contain this text.  Reapply text only for dirty files and
                // unsaved tabs, preserving edits that had not reached disk when SSMS closed.
                if (document != null && (!tab.WasSaved || !realFile)) ReplaceText(document, tab.Text ?? string.Empty);
                return document?.ActiveWindow;
            }
            catch (Exception ex)
            {
                LogFailure("A query tab could not be restored", ex);
                return null;
            }
        }

        private static Document FindOpenDocument(string path)
        {
            foreach (Document document in dte.Documents)
            {
                if (string.Equals(Safe(() => document.FullName), path, StringComparison.OrdinalIgnoreCase)) return document;
            }
            return null;
        }

        private static void ReplaceText(Document document, string text)
        {
            TextDocument target = document.Object("TextDocument") as TextDocument;
            if (target == null) return;
            EditPoint start = target.StartPoint.CreateEditPoint();
            start.Delete(target.EndPoint);
            start.Insert(text);
        }

        internal static Session ReadSession(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                return JsonConvert.DeserializeObject<Session>(Encoding.UTF8.GetString(bytes));
            }
            catch (Exception ex)
            {
                LogFailure("The saved query tab session is invalid", ex);
                return null;
            }
        }

        internal static void WriteSession(string path, Session session)
        {
            string folder = Path.GetDirectoryName(path);
            Directory.CreateDirectory(folder);
            string temporary = path + ".tmp";
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(session));
            File.WriteAllBytes(temporary, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            if (File.Exists(path)) File.Replace(temporary, path, path + ".bak", true);
            else File.Move(temporary, path);
        }

        private static bool IsSqlDocument(string path)
        {
            return string.IsNullOrWhiteSpace(path)
                || QueryTextHistoryStore.IsTemporaryQueryPath(path)
                || string.Equals(Path.GetExtension(path), ".sql", StringComparison.OrdinalIgnoreCase);
        }

        private static string SafeTitle(string title)
        {
            string value = string.IsNullOrWhiteSpace(title) ? "Restored query.sql" : Path.GetFileName(title);
            return value.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? value : value + ".sql";
        }

        private static string Safe(Func<string> getter)
        {
            try { return getter() ?? string.Empty; } catch (Exception) { return string.Empty; }
        }

        private static void StopTimers()
        {
            snapshotTimer?.Stop();
            restoreTimer?.Stop();
            changeTimer?.Stop();
            changeTimer = null;
            snapshotTimer = null;
            restoreTimer = null;
        }

        private static void LogFailure(string message, Exception ex)
        {
            MSSQLToolPackage._logger?.Debug(ex, message);
            FeatureDiagnostics.Report("QueryTabs", message, ex);
        }
    }
}
