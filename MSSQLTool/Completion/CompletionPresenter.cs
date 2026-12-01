using Microsoft.VisualStudio;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Text.Editor;
using MSSQLTool.Editor.Vs2022;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System.Diagnostics;
using System.Linq;
using System.Drawing.Drawing2D;

namespace MSSQLTool.Completion
{
    internal sealed class CompletionPresenter : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X; public int Y; }
        [DllImport("user32.dll")] private static extern bool GetCaretPos(out NativePoint point);
        [DllImport("user32.dll")] private static extern IntPtr GetFocus();
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(
            IntPtr hwnd, int attribute, ref uint value, int size);

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoZorder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpShowWindow = 0x0040;
        private const uint GaRoot = 2;

        /// <summary>How long after a click the session poll treats the popup as still being used, so it
        /// does not dismiss the window the gesture happened in.</summary>
        private const int PointerGestureGraceMilliseconds = 1000;

        /// <summary>How long after a click a shell activation change is treated as churn caused by that
        /// click instead of a real window switch.</summary>
        private const int PointerActivationGraceMilliseconds = 400;

        private readonly CompletionForm window;
        private readonly PopupPointerFilter pointerFilter;
        private bool focusRestorePending;
        private IntPtr focusBeforePopupClick;
        private DateTime lastPointerGestureUtc = DateTime.MinValue;
        private IntPtr ownerHandle;
        private int anchorLine = -1;
        private int anchorColumn = 0;
        private int anchorFirstVisible = 0;
        private readonly SplitContainer contentSplit;
        private readonly ListBox list;
        private readonly TextBox details;
        private readonly RichTextBox parameterInfo;
        private readonly Label footer;
        private readonly Font iconFont;
        private Font matchFont;
        private string lastFilterPrefix = string.Empty;
        private const TextFormatFlags ItemTextFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter
            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        private IReadOnlyList<CompletionItem> items;
        private IVsTextView lastTextView;
        private CompletionContext lastContext;
        private bool lastShowUsedEmptyMetadata;
        private bool updatingSplitter;
        // True only after the user moved the highlight with the arrow keys or the mouse.  A
        // refresh triggered by typing must not keep an older row selected: the first row is the
        // best match and has to stay the default until the user chooses something else.
        private bool userMovedSelection;
        private string lastParameterText = string.Empty;
        private float lastParameterWidth = -1;

        /// <summary>True once the user picked a row with the keyboard or mouse in this session.</summary>
        public bool HasUserNavigated => userMovedSelection;
        private int textLineHeight;
        private int parameterMinHeight;
        private Font parameterBoldFont;

        /// <summary>
        /// The size the user last had, before any placement-driven shrinking.  Kept separately
        /// because the form itself is resized to fit the space beside the caret on every show.
        /// </summary>
        private Size preferredWindowSize;

        /// <summary>Smallest popup the layout may fall back to, matching the form's design minimum.</summary>
        private static readonly Size PreferredMinimumSize = new Size(640, 220);
        private int iconSize;
        private Color selectionBackColor = SystemColors.Highlight;
        private Color selectionForeColor = SystemColors.HighlightText;
        private Color triggerColor;
        private Color selectedTriggerColor;
        private Color iconTextColor;
        private Color? focusColor;

        // Theme colors and GDI brushes are resolved once and reused across
        // popup updates; re-resolving WPF theme brushes on every keystroke
        // added measurable overhead to each frame.
        private bool themeResolved;
        private bool themeEventSubscribed;
        private SolidBrush selectionBackBrush;
        private readonly Dictionary<int, SolidBrush> kindBrushCache = new Dictionary<int, SolidBrush>();

        public CompletionPresenter()
        {
            list = new ListBox
            {
                Dock = DockStyle.Fill,
                IntegralHeight = false,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 9F),
                DrawMode = DrawMode.OwnerDrawFixed
            };
            details = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9F)
            };
            parameterInfo = new RichTextBox
            {
                Dock = DockStyle.Top,
                Height = 58,
                ReadOnly = true,
                DetectUrls = false,
                // Parameters wrap instead of scrolling sideways: a procedure with a dozen arguments
                // cannot be read on a single line, and the horizontal scrollbar hid most of it.
                WordWrap = true,
                BorderStyle = BorderStyle.None,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                Font = new Font("Consolas", 9F),
                Visible = false,
                TabStop = false
            };
            parameterInfo.MouseClick += (_, __) =>
            {
                if (parameterSignatures.Length < 2) return;
                parameterSignatureIndex = (parameterSignatureIndex + 1) % parameterSignatures.Length;
                ShowParameterSignature();
            };
            contentSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                Size = new Size(780, 500),
                SplitterWidth = 6,
                Panel1MinSize = 260,
                Panel2MinSize = 220
            };
            list.AccessibleName = LocalizationManager.T("SQL completion suggestions");
            iconFont = new Font("Segoe UI", 7.5F, FontStyle.Bold);
            footer = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 28,
                Padding = new Padding(6, 4, 6, 0),
                Text = LocalizationManager.T("Up/Down select | Tab insert | Esc close"),
                AutoEllipsis = true
            };
            window = new CompletionForm
            {
                Text = LocalizationManager.T("SQL completion"),
                FormBorderStyle = FormBorderStyle.SizableToolWindow,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                TopMost = false,
                AutoScaleMode = AutoScaleMode.Dpi,
                Size = SettingsManager.GetCompletionWindowSize()
            };
            window.AccessibleName = LocalizationManager.T("SQL completion");
            window.Padding = new Padding(1);
            preferredWindowSize = window.Size;
            UpdateScaledMetrics();
            contentSplit.Panel1.Controls.Add(list);
            contentSplit.Panel2.Controls.Add(details);
            window.Controls.Add(contentSplit);
            window.Controls.Add(parameterInfo);
            window.Controls.Add(footer);
            list.DoubleClick += (_, __) => CommitRequested?.Invoke();
            list.MouseDown += (_, __) => userMovedSelection = true;
            list.DrawItem += DrawCompletionItem;
            list.SelectedIndexChanged += (_, __) => UpdateDetails();
            window.ResizeEnd += (_, __) =>
            {
                // Only a user resize counts as the new preference; placement-driven resizing does
                // not raise ResizeEnd.
                preferredWindowSize = window.Size;
                SettingsManager.SaveCompletionWindowSize(window.Size);
                // A wider or narrower popup rewraps the parameters.
                UpdateParameterInfoHeight();
            };
            contentSplit.SplitterMoved += (_, __) =>
            {
                if (!updatingSplitter && !contentSplit.Panel2Collapsed)
                    SettingsManager.SaveCompletionDetailsWidth(contentSplit.Panel2.Width);
            };
            window.DpiChanged += (_, __) => UpdateScaledMetrics();
            window.FormClosing += Window_FormClosing;
            window.SizeMoveFinished += OnPopupSizeMoveFinished;
            // WinForms hands the Win32 keyboard focus to the clicked control even though the popup
            // is non-activating (verified: the ListBox handle becomes the focus window).  That is
            // what made the SQL editor lose focus on every click, and it is why the shell and the
            // 200 ms poll answered with a dismissal.  The filter keeps the editor focused.
            pointerFilter = new PopupPointerFilter(this);
            Application.AddMessageFilter(pointerFilter);
            ColorSettingsRuntime.Changed += OnColorSettingsChanged;
        }

        private void OnPopupSizeMoveFinished()
        {
            lastPointerGestureUtc = DateTime.UtcNow;
            PostFocusRestore();
        }

        /// <summary>
        /// Notices a pointer gesture that belongs to the popup.  Only focus is handled here; the
        /// click itself is never swallowed.
        /// </summary>
        private void OnPopupPointerMessage(IntPtr target)
        {
            try
            {
                if (!window.Visible || !window.IsHandleCreated || target == IntPtr.Zero) return;
                if (target != window.Handle && !IsChild(window.Handle, target)) return;
                lastPointerGestureUtc = DateTime.UtcNow;
                // Remember what had the keyboard before the click: that is the editor host window the
                // popup must hand focus back to.
                if (focusBeforePopupClick == IntPtr.Zero)
                {
                    IntPtr current = GetFocus();
                    if (current != IntPtr.Zero && current != window.Handle && !IsChild(window.Handle, current))
                        focusBeforePopupClick = current;
                }
                CompletionTrace.Write("pointer target=" + CompletionTrace.Describe(target) + " " + CompletionTrace.State(window.Handle)
                    + " restoreFrom=" + CompletionTrace.Describe(focusBeforePopupClick));
                PostFocusRestore();
            }
            catch (Exception ex)
            {
                CompletionTrace.Failure("pointer handling failed", ex);
            }
        }

        /// <summary>
        /// Returns the keyboard to the editor after a click inside the popup.  Posted rather than
        /// called inline: the control has to finish its own mouse handling (selecting the row,
        /// moving the splitter) before focus is taken away again.
        /// </summary>
        private void PostFocusRestore()
        {
            if (focusRestorePending || !window.IsHandleCreated) return;
            focusRestorePending = true;
            try
            {
                window.BeginInvoke((Action)RestoreEditorFocus);
            }
            catch (Exception)
            {
                focusRestorePending = false;
            }
        }

        private void RestoreEditorFocus()
        {
            focusRestorePending = false;
            IntPtr previous = focusBeforePopupClick;
            focusBeforePopupClick = IntPtr.Zero;
            TraceFocus("pointer.restore.before", previous);
            try
            {
                IVsTextView target = lastTextView;
                if (!window.Visible || !window.IsHandleCreated) return;
                IntPtr popup = window.Handle;
                // Only step in when the popup really holds the keyboard; when the editor still has
                // it, forcing focus would needlessly restart the editor's input session.
                if (!PopupHasFocus(popup)) return;

                // First choice: give the keyboard back to the very window that had it before the
                // click, so nothing about the editor session changes.
                if (previous != IntPtr.Zero && IsWindow(previous))
                {
                    SetFocus(previous);
                    if (!PopupHasFocus(popup)) { CompletionTrace.Write("focus restored to=" + CompletionTrace.Describe(previous)); return; }
                }

                // The editor host is HWND-less in SSMS 22, so the window above may not take focus.
                // Ask the text view for the focus the supported way instead.
                target?.SendExplicitFocus();
                CompletionTrace.Write("focus sent to the editor view=" + (target == null ? "null" : "set") + " " + CompletionTrace.State(popup));
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "The editor focus could not be restored after a click in the completion popup.");
            }
            finally { TraceFocus("pointer.restore.after", previous); }
        }

        private static bool PopupHasFocus(IntPtr popup)
        {
            IntPtr focus = GetFocus();
            if (focus == IntPtr.Zero) return false;
            return focus == popup || IsChild(popup, focus);
        }

        private void OnVsThemeChanged(ThemeChangedEventArgs e)
        {
            // Re-resolve colors on the next Show; brushes are rebuilt lazily.
            themeResolved = false;
        }

        /// <summary>
        /// A presenter lives for the lifetime of its editor, so saving the Colors page must repaint
        /// the existing popup instead of waiting for another completion session to recreate it.
        /// </summary>
        private void OnColorSettingsChanged(object sender, EventArgs e)
        {
            try
            {
                if (window.IsDisposed) return;
                Action repaint = () =>
                {
                    if (window.IsDisposed) return;
                    foreach (SolidBrush brush in kindBrushCache.Values) brush.Dispose();
                    kindBrushCache.Clear();
                    ApplySsmsTheme();
                    ApplyParameterColors();
                    list.Invalidate();
                };

                if (window.IsHandleCreated && window.InvokeRequired) window.BeginInvoke(repaint);
                else repaint();
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("SQL Completion", "The completion colours could not be refreshed", ex);
            }
        }

        public event Action CommitRequested;
        public event Action DismissRequested;
        public bool IsVisible => window.Visible;
        public CompletionItem SelectedItem => list.SelectedIndex >= 0 && items != null && list.SelectedIndex < items.Count ? items[list.SelectedIndex] : null;
        internal bool IsShowingContext(CompletionContext context) => ReferenceEquals(lastContext, context);
        internal CompletionItem FirstItem => items != null && items.Count > 0 ? items[0] : null;
        public List<CompletionItem> SelectedItems
        {
            get
            {
                var selected = new List<CompletionItem>();
                if (items == null) return selected;
                foreach (int index in list.SelectedIndices)
                    if (index >= 0 && index < items.Count) selected.Add(items[index]);
                return selected;
            }
        }

        public void Show(IVsTextView textView, IReadOnlyList<CompletionItem> newItems, MetadataSnapshot metadata, CompletionContext context)
        {
            IntPtr editorFocus = IntPtr.Zero;
            IWpfTextView editor = null;
            // The popup is refreshed from the editor's key handling; a failure here must never take
            // the editor (or the whole SSMS window) down with it.
            try
            {
                editorFocus = CaptureEditorFocus(textView, out editor);
                TraceFocus("refresh.before", editorFocus, editor);
                using (CompletionTrace.FocusEnabled
                    ? new CompletionTrace.PopupFocusCapture(() => window.IsHandleCreated ? window.Handle : IntPtr.Zero)
                    : null)
                    ShowCore(textView, newItems, metadata, context);
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("SQL Completion", "The completion popup could not be refreshed", ex);
                try { window.Hide(); } catch { }
            }
            finally
            {
                TraceFocus("refresh.after-layout", editorFocus, editor);
                PreserveEditorFocus(textView, editor, editorFocus);
                TraceFocus("refresh.after-restore", editorFocus, editor);
            }
        }

        private void TraceFocus(string stage, IntPtr previous = default, IWpfTextView editor = null)
        {
            if (!CompletionTrace.FocusEnabled) return;
            if (editor == null && lastTextView != null) SqlEditorServices.TryGetTextView(lastTextView, out editor);
            CompletionTrace.Focus(stage, editor, window.IsHandleCreated ? window.Handle : IntPtr.Zero, previous);
        }

        private static IntPtr CaptureEditorFocus(IVsTextView textView, out IWpfTextView editor)
        {
            if (SqlEditorServices.TryGetTextView(textView, out editor))
                return editor.HasAggregateFocus ? GetFocus() : IntPtr.Zero;

            IntPtr focus = GetFocus();
            IntPtr handle = textView.GetWindowHandle();
            return handle != IntPtr.Zero && (focus == handle || IsChild(handle, focus)) ? focus : IntPtr.Zero;
        }

        private void PreserveEditorFocus(IVsTextView textView, IWpfTextView editor, IntPtr previous)
        {
            if (previous == IntPtr.Zero) return;
            try
            {
                IntPtr current = GetFocus();
                bool popupFocused = window.IsHandleCreated && PopupHasFocus(window.Handle);
                bool editorLostFocus = editor != null && !editor.IsClosed && !editor.HasAggregateFocus;
                if (!popupFocused && !(editorLostFocus && (current == IntPtr.Zero || current == previous))) return;
                if (!popupFocused && !IsOwnerForeground(ResolveOwnerWindow(textView.GetWindowHandle()))) return;

                // A signature-only frame can leave the editor without logical WPF focus even
                // when its Win32 host still reports the same focus HWND.
                if (current != previous && IsWindow(previous)) SetFocus(previous);
                if (GetFocus() != previous || (editorLostFocus && !editor.HasAggregateFocus))
                    textView.SendExplicitFocus();
            }
            catch (Exception ex)
            {
                CompletionTrace.Failure("preserving editor focus after popup layout failed", ex);
            }
        }

        private void ShowCore(IVsTextView textView, IReadOnlyList<CompletionItem> newItems, MetadataSnapshot metadata, CompletionContext context)
        {
            bool themeChanged = !themeResolved;
            if (themeChanged) ApplySsmsTheme();

            // The list is refreshed on every keystroke.  Keeping the row the user moved to is part
            // of the editing feel: only a brand-new popup starts at the first row.
            CompletionItem previousItem = SelectedItem;
            string previousKey = previousItem != null ? ItemKey(previousItem) : null;
            int previousIndex = list.SelectedIndex;
            bool sessionContinues = window.Visible && lastContext != null && context != null
                && lastContext.Kind == context.Kind
                && string.Equals(lastContext.CurrentStatement ?? string.Empty, context.CurrentStatement ?? string.Empty, StringComparison.Ordinal);
            // Typing replaces the manual choice.  The flag used to survive for the whole session, so
            // one earlier arrow press made every later preview get force-cleared as "navigated",
            // and the highlight stayed on a row the new prefix no longer matched.
            bool prefixChanged = !string.Equals(lastFilterPrefix, context?.Prefix ?? string.Empty, StringComparison.Ordinal);
            bool keepPreviewSelection = sessionContinues && !prefixChanged && ReferenceEquals(lastContext, context)
                && lastShowUsedEmptyMetadata && metadata != null && !ReferenceEquals(metadata, MetadataSnapshot.Empty);
            lastFilterPrefix = context?.Prefix ?? string.Empty;
            lastShowUsedEmptyMetadata = ReferenceEquals(metadata, MetadataSnapshot.Empty);

            lastTextView = textView;
            lastContext = context;
            var completionSettings = SettingsManager.GetSqlCompletionSettings();
            list.SelectionMode = completionSettings.enableColumnPicker && context?.IsExplicitRequest == true
                && newItems.All(item => item.Kind == CompletionItemKind.Column)
                ? SelectionMode.MultiExtended : SelectionMode.One;
            bool showDetails = completionSettings.showObjectDetails;
            if (contentSplit.Panel2Collapsed == showDetails)
                contentSplit.Panel2Collapsed = !showDetails;
            UpdateParameterInfo(metadata, context, themeChanged);
            if (CompletionTrace.FocusEnabled) TraceFocus("candidates.visibility.before requested=" + (newItems.Count > 0));
            contentSplit.Visible = newItems.Count > 0;
            TraceFocus("candidates.visibility.after");
            list.BeginUpdate();
            try
            {
                // The control only has to know *how many* rows exist: DrawCompletionItem paints
                // from items[e.Index], so assigning items[i] one by one (a change notification
                // each, ~130 per keystroke) was pure overhead.  Sync the count and repaint once.
                items = newItems;
                // Shrinking removes only the tail; growing adds in one batch notification
                // instead of one Add per row.
                while (list.Items.Count > newItems.Count)
                    list.Items.RemoveAt(list.Items.Count - 1);
                int missing = newItems.Count - list.Items.Count;
                if (missing > 0)
                {
                    var placeholders = new object[missing];
                    object placeholder = 0;
                    for (int i = 0; i < missing; i++) placeholders[i] = placeholder;
                    list.Items.AddRange(placeholders);
                }
                list.Invalidate();
            }
            finally { list.EndUpdate(); }
            TraceFocus("candidates.rows.after");
            if (items.Count == 0 && string.IsNullOrWhiteSpace(parameterInfo.Text)) { Hide(); return; }
            footer.Visible = items.Count > 0;
            TraceFocus("footer.visibility.after");

            // A popup that was already open keeps the selected row when it survives the filter;
            // a new popup starts at the first row.  Without an explicit arrow/mouse move the
            // refresh always returns to the first row, which is the best match for the new input.
            if (!KeepsManualSelection(sessionContinues, prefixChanged)) userMovedSelection = false;
            list.SelectedIndex = ChooseSelectionIndex(sessionContinues, userMovedSelection || keepPreviewSelection,
                items, previousKey, keepPreviewSelection && !userMovedSelection ? 0 : previousIndex);
            TraceFocus("candidates.selection.after");
            UpdateDetails();
            int maximumItems = SettingsManager.GetSqlCompletionSettings().maximumItems;
            footer.Text = newItems.Count >= maximumItems
                ? LocalizationManager.Format("Showing first {0} matches - keep typing to narrow results", maximumItems)
                : LocalizationManager.Format("{0} matches | Up/Down select | Tab insert | Esc close", newItems.Count);
            if (newItems.Count > 0 && !string.IsNullOrWhiteSpace(newItems[0].ScopeKey))
                footer.Text += " | " + newItems[0].ScopeKey;
            if (metadata != null && metadata != MetadataSnapshot.Empty)
                footer.Text += " | " + metadata.StatusText;
            SqlEditorDiagnostic diagnostic = context?.Diagnostics?.Find(d => d.Code != "SQL_PARSE");
            if (diagnostic != null) footer.Text += " | Warning: " + diagnostic.Message;

            TraceFocus("layout.before");
            PositionAndShow(textView);
            CompletionTrace.Write("show kind=" + (context?.Kind.ToString() ?? "null")
                + " qualifier='" + (context?.Qualifier ?? string.Empty) + "' prefix='" + (context?.Prefix ?? string.Empty) + "'"
                + " items=" + items.Count + " visible=" + window.Visible + " size=" + window.Width + "x" + window.Height
                + " at=" + window.Location.X + "," + window.Location.Y
                + " parameterInfo=" + parameterInfo.Visible);
            if (CompletionTrace.DetailEnabled)
            {
                // Detailed autocomplete: what the window actually contains, row by row, so a report
                // can be checked against what the user saw.  Bounded — the candidate list can hold
                // thousands of rows while the popup shows a few dozen.
                CompletionTrace.Detail("popup visible=" + window.Visible
                    + " bounds=" + window.Location.X + "," + window.Location.Y + " " + window.Width + "x" + window.Height
                    + " shown=" + items.Count
                    + " selected=" + list.SelectedIndex
                    + " details=" + !contentSplit.Panel2Collapsed
                    + " parameterInfo=" + parameterInfo.Visible);
                CompletionTrace.Detail("popup rows " + CompletionTrace.DescribeItems(items, 50));
                if (parameterInfo.Visible)
                    CompletionTrace.Detail("popup parameters=" + CompletionTrace.Quote(
                        CompletionTrace.Snippet(LogRedaction.RedactSql(parameterInfo.Text), 300)));
                if (!contentSplit.Panel2Collapsed)
                    CompletionTrace.Detail("popup details=" + CompletionTrace.Quote(
                        CompletionTrace.Snippet(LogRedaction.RedactSql(details.Text), 400)));
                CompletionTrace.Detail("popup footer=" + CompletionTrace.Quote(
                    CompletionTrace.Snippet(LogRedaction.RedactSql(footer.Text), 300)));
            }
            // The strip wraps against the popup width, so its height is only final once the
            // window has the size it is shown with.  Re-measuring every keystroke forces a full
            // layout pass, so only the visible text or the width triggers it.
            string parameterText = parameterInfo.Text ?? string.Empty;
            if (!string.Equals(parameterText, lastParameterText, StringComparison.Ordinal)
                || window.Width != lastParameterWidth)
            {
                lastParameterText = parameterText;
                lastParameterWidth = window.Width;
                UpdateParameterInfoHeight();
            }
        }

        /// <summary>
        /// Shows the popup with no suggestions while the metadata cache is
        /// loading, so a member-list request (e.g. "dbo.") during the first
        /// seconds on a connection is visibly pending instead of silent.
        /// </summary>
        public void ShowLoading(IVsTextView textView)
        {
            contentSplit.Visible = true;
            footer.Visible = true;
            if (!themeResolved) ApplySsmsTheme();
            lastTextView = textView;
            lastContext = null;
            items = new List<CompletionItem>();
            list.BeginUpdate();
            try { list.Items.Clear(); }
            finally { list.EndUpdate(); }
            list.SelectedIndex = -1;
            parameterInfo.Visible = false;
            UpdateDetails();
            string progress = SqlMetadataCache.LoadProgress.Current;
            footer.Text = string.IsNullOrWhiteSpace(progress)
                ? LocalizationManager.T("Metadata loading — suggestions will appear when ready.")
                : progress;
            PositionAndShow(textView);
            if (CompletionTrace.DetailEnabled)
                CompletionTrace.Detail("popup loading shown=0 footer=" + CompletionTrace.Quote(
                    CompletionTrace.Snippet(footer.Text, 300)));
        }

        private void PositionAndShow(IVsTextView textView)
        {
            IntPtr handle = textView.GetWindowHandle();

            // The popup must sit on the line *below* the caret, so the caret stays visible while
            // typing. The editor's own APIs are asked first: they report the true caret line, the
            // real line height (font/DPI aware) and screen coordinates. The Win32 caret is only a
            // fallback, because the SSMS 22 SQL editor is a WPF surface whose Win32 caret position
            // can be stale and would place the popup right on top of the caret.
            if (!TryGetCaretPlacement(textView, out Point caretTop, out int lineHeight))
            {
                NativePoint point;
                IntPtr coordinateWindow = GetFocus();
                if (coordinateWindow == IntPtr.Zero) coordinateWindow = handle;
                if (!GetCaretPos(out point))
                {
                    // No caret information at all: fall back to the top of the editor.
                    point = new NativePoint { X = 0, Y = 0 };
                }

                ClientToScreen(coordinateWindow, ref point);
                caretTop = new Point(point.X, point.Y);
                lineHeight = textLineHeight;
            }

            // A host that reports the caret without a line height would otherwise place the popup
            // one pixel under the caret and clip the line, so an unusable height is replaced by the
            // presenter's own metrics.
            if (lineHeight < 8)
                lineHeight = Math.Max(textLineHeight, 16);

            Screen screen = Screen.FromPoint(caretTop);
            Rectangle area = screen.WorkingArea;

            // The popup is sized to the room on the side of the caret it is placed on, so it can
            // never end up covering the line being edited.
            CompletionPopupLayout layout = CompletionPopupPlacement.Resolve(
                area,
                items.Count == 0 && !string.IsNullOrWhiteSpace(parameterInfo.Text)
                    ? new Size(preferredWindowSize.Width, parameterInfo.Height + 4) : preferredWindowSize,
                items.Count == 0 && !string.IsNullOrWhiteSpace(parameterInfo.Text)
                    ? new Size(PreferredMinimumSize.Width, parameterInfo.Height + 4) : PreferredMinimumSize,
                caretTop,
                lineHeight);

            bool sizeChanged = window.Size != layout.Size;
            bool locationChanged = window.Location != layout.Location;
            window.MinimumTrackSize = layout.MinimumSize;

            IntPtr owner = ResolveOwnerWindow(handle);
            bool ownerChanged = owner != ownerHandle;
            bool wasVisible = window.Visible;
            if (ownerChanged && wasVisible)
            {
                // A WinForms form cannot change its native owner while it is visible.  Recreate
                // the ownership so the popup is tied to the visible SSMS frame, not the hidden
                // HwndlessEditorFakeHwndWrapper that reports itself as the editor window.
                window.Hide();
                wasVisible = false;
            }
            if (!wasVisible)
            {
                // Size the hidden window first so its previous bounds never flash on screen.
                SetPopupBounds(layout, SwpNoActivate | SwpNoZorder);
                TraceFocus("window.show.before");
                window.Show(new NativeWindowOwner(owner));
                TraceFocus("window.show.after");
            }
            ownerHandle = owner;

            // The editor HWND is a hidden HwndlessEditorFakeHwndWrapper.  A popup owned by that
            // window is still below the visible SSMS frame, so SWP_NOZORDER alone leaves it
            // invisible.  Raise it only while the real owner is foreground; when the user switches
            // to another application, the session timer dismisses it instead of leaving it on top.
            bool ownerForeground = IsOwnerForeground(owner);
            if (!wasVisible || ownerChanged || locationChanged || sizeChanged || ownerForeground)
            {
                uint flags = SwpNoActivate | SwpShowWindow;
                if (!ownerForeground) flags |= SwpNoZorder;
                if (window.Size == layout.Size) flags |= SwpNoSize;
                TraceFocus("window.position.before");
                SetPopupBounds(layout, flags);
                TraceFocus("window.position.after");
            }
            ApplyDetailsWidth();
            TraceFocus("window.splitter.after");
            CaptureAnchor(textView);
        }

        private void SetPopupBounds(CompletionPopupLayout layout, uint flags)
            => SetWindowPos(window.Handle, IntPtr.Zero, layout.Location.X, layout.Location.Y,
                layout.Size.Width, layout.Size.Height, flags);

        /// <summary>
        /// The visible SSMS frame, not the editor's hidden fake HWND, owns the popup.  Owning the
        /// popup to the real frame keeps it above SSMS without forcing it above other applications.
        /// </summary>
        private static IntPtr ResolveOwnerWindow(IntPtr editorHandle)
        {
            try
            {
                var uiShell = Package.GetGlobalService(typeof(SVsUIShell)) as IVsUIShell;
                if (uiShell != null
                    && uiShell.GetDialogOwnerHwnd(out IntPtr owner) == VSConstants.S_OK
                    && owner != IntPtr.Zero)
                    return owner;
            }
            catch (Exception) { }

            try
            {
                IntPtr foreground = GetForegroundWindow();
                if (foreground != IntPtr.Zero && BelongsToCurrentProcess(foreground))
                {
                    IntPtr root = GetAncestor(foreground, GaRoot);
                    if (root != IntPtr.Zero) return root;
                }
            }
            catch (Exception) { }

            try
            {
                using (Process process = Process.GetCurrentProcess())
                {
                    process.Refresh();
                    if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle;
                }
            }
            catch (Exception) { }

            return editorHandle;
        }

        private static bool BelongsToCurrentProcess(IntPtr window)
        {
            GetWindowThreadProcessId(window, out uint processId);
            return processId == GetCurrentProcessId();
        }

        private static bool IsOwnerForeground(IntPtr owner)
        {
            if (owner == IntPtr.Zero) return false;
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return false;
            if (foreground == owner) return true;
            // A child of the SSMS frame (the editor, a toolbar) is still owned by that frame.
            // A modal dialog is deliberately not: the timer then dismisses the popup instead of
            // raising it above the dialog.
            return GetAncestor(foreground, GaRoot) == owner;
        }

        /// <summary>True while the popup's real owner is the foreground window.</summary>
        public bool OwnerIsForeground => IsOwnerForeground(ownerHandle);

        /// <summary>
        /// True while the foreground window belongs to this process: the SSMS frame, the popup, its
        /// category drop-down or any other SSMS window.  Only another application taking the
        /// foreground has to close the popup; a shell re-activation of one of its own windows must
        /// not, and that was what closed the popup on every click.
        /// </summary>
        public bool ForegroundIsInProcess
        {
            get
            {
                try
                {
                    IntPtr foreground = GetForegroundWindow();
                    return foreground == IntPtr.Zero || BelongsToCurrentProcess(foreground);
                }
                catch (Exception)
                {
                    return true;
                }
            }
        }

        /// <summary>
        /// True while the popup is being used with the mouse: a splitter or resize border is being
        /// dragged, the category drop-down is open, or a click inside the popup just happened.  The
        /// editor caret cannot move during those gestures, so the session poll must not treat the
        /// popup as abandoned.
        /// </summary>
        public bool IsPointerInteracting
            => window.Visible && (IsPointerGestureActive || MillisecondsSincePointerGesture() < PointerGestureGraceMilliseconds);

        /// <summary>
        /// True while a click inside the popup may still be settling.  Window activation raised by
        /// such a click must not be read as "another window was activated" and close the popup.
        /// </summary>
        internal bool IsPointerClickSettling
            => window.Visible && (IsPointerGestureActive || MillisecondsSincePointerGesture() < PointerActivationGraceMilliseconds);

        private bool IsPointerGestureActive
        {
            get
            {
                try
                {
                    // A resize/move gesture keeps the popup busy even while the pointer is dragged
                    // outside its bounds; the drop-down is a window of its own that owns the pointer.
                    return window.IsInSizeMove
                        || window.Capture || contentSplit.Capture || list.Capture;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        private double MillisecondsSincePointerGesture()
        {
            if (lastPointerGestureUtc == DateTime.MinValue) return double.MaxValue;
            return (DateTime.UtcNow - lastPointerGestureUtc).TotalMilliseconds;
        }

        /// <summary>
        /// The session poll's decision.  A popup the user is clicking or dragging stays open even
        /// though no keystroke arrives; it is closed only when another application took the
        /// foreground, or when the caret really moved somewhere else in the editor.
        /// </summary>
        internal static bool ShouldDismissFromPoll(bool foregroundInProcess, bool pointerInteracting, bool caretCurrent)
            => !foregroundInProcess || (!pointerInteracting && !caretCurrent);

        /// <summary>
        /// Resolves the visual top-left corner of the caret in screen coordinates together with
        /// the editor's line height.  Asking for the caret column (rather than column 0) is what
        /// makes wrapped lines work: the returned point is the caret's actual wrapped row, not the
        /// first screen row of the logical line.  Returns false when the editor cannot report the
        /// caret, so the caller can fall back to the Win32 caret.
        /// </summary>
        private static bool TryGetCaretPlacement(IVsTextView textView, out Point caretTop, out int lineHeight)
        {
            caretTop = Point.Empty;
            lineHeight = 0;
            if (textView == null) return false;

            try
            {
                IntPtr editorHandle = textView.GetWindowHandle();

                if (textView.GetLineHeight(out int editorLineHeight) == VSConstants.S_OK && editorLineHeight > 0)
                    lineHeight = editorLineHeight;

                if (textView.GetCaretPos(out int line, out int column) != VSConstants.S_OK)
                    return false;

                // Use the caret's visual column.  With word wrap enabled SSMS can put the caret on
                // a continuation row; column 0 would report the first row and the popup would then
                // be placed over the caret.
                Microsoft.VisualStudio.OLE.Interop.POINT[] points = new Microsoft.VisualStudio.OLE.Interop.POINT[1];
                if (textView.GetPointOfLineColumn(line, column, points) != VSConstants.S_OK)
                    return false;

                int x = points[0].x;
                int y = points[0].y;

                // SSMS 22's editor returns this point in client coordinates (the diagnostic log
                // showed raw (798,685) with the editor at screen (507,202), i.e. the real caret was
                // (1305,887)).  Converting unconditionally is required: the old "is the raw point
                // inside the editor rect?" heuristic was ambiguous once Object Explorer closed and
                // the editor moved left, which put the popup over the caret.
                NativePoint screenPoint = new NativePoint { X = x, Y = y };
                if (ClientToScreen(editorHandle, ref screenPoint))
                {
                    x = screenPoint.X;
                    y = screenPoint.Y;
                }

                caretTop = new Point(x, y);
                return true;
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "The editor could not report the caret position; falling back to the Win32 caret.");
                return false;
            }
        }

        public bool HandleNavigation(uint commandId)
        {
            if (!IsVisible) return false;
            if (items.Count == 0 && commandId != (uint)VSConstants.VSStd2KCmdID.CANCEL) return false;
            if (commandId == (uint)VSConstants.VSStd2KCmdID.UP) { userMovedSelection = true; list.SelectedIndex = Math.Max(0, list.SelectedIndex - 1); return true; }
            if (commandId == (uint)VSConstants.VSStd2KCmdID.DOWN) { userMovedSelection = true; list.SelectedIndex = Math.Min(items.Count - 1, list.SelectedIndex + 1); return true; }
            if (commandId == (uint)VSConstants.VSStd2KCmdID.PAGEUP) { MoveSelection(-VisibleItemCount); return true; }
            if (commandId == (uint)VSConstants.VSStd2KCmdID.PAGEDN) { MoveSelection(VisibleItemCount); return true; }
            // HOME/END and BOL/EOL stay with the editor: hijacking them for list
            // navigation breaks line-navigation muscle memory while the popup is
            // open. The caret-moved watcher closes the popup after the jump.
            if (commandId == (uint)VSConstants.VSStd2KCmdID.CANCEL)
            {
                LogEscapeDismissal();
                DismissRequested?.Invoke();
                return true;
            }
            return false;
        }

        /// <summary>
        /// ESC is the one dismissal the user asks for explicitly, so it is recorded together with
        /// what the popup was showing: the number of candidates, the selected row and the typed
        /// prefix.  <see cref="Hide"/> only writes to the test-mode trace, which is off by default.
        /// </summary>
        private void LogEscapeDismissal()
        {
            try
            {
                MSSQLToolPackage._logger?.Info(DescribeEscapeDismissal(items.Count, SelectedItem?.DisplayText, lastFilterPrefix));
            }
            catch (Exception)
            {
                // Logging must never break the key.
            }
        }

        internal static string DescribeEscapeDismissal(int itemCount, string selectedText, string prefix)
            => "completion dismissed: escape items=" + itemCount
                + " selected='" + (selectedText ?? string.Empty) + "'"
                + " prefix='" + (prefix ?? string.Empty) + "'";

        private int VisibleItemCount => Math.Max(1, list.ClientSize.Height / Math.Max(1, list.ItemHeight));

        private void MoveSelection(int offset)
        {
            if (items.Count == 0) return;
            userMovedSelection = true;
            list.SelectedIndex = Math.Max(0, Math.Min(items.Count - 1, list.SelectedIndex + offset));
        }

        private static string ItemKey(CompletionItem item) => item?.Key;

        /// <summary>
        /// The row a refreshed list selects.  Always the first one: the popup never restores a row
        /// the user moved to earlier, so the highlight cannot end up parked further down the list.
        /// </summary>
        internal static int InitialSelectionIndex(int itemCount) => itemCount <= 0 ? -1 : 0;

        /// <summary>
        /// True only while a manual arrow/mouse choice still describes the current input.  A new
        /// prefix makes the filter's own best match authoritative again; keeping the old row there
        /// left the list highlighting a word the caret no longer typed, and the inline preview was
        /// force-cleared as "navigated" on every keystroke that followed.
        /// </summary>
        internal static bool KeepsManualSelection(bool sessionContinues, bool prefixChanged)
            => sessionContinues && !prefixChanged;

        /// <summary>
        /// The row a refreshed list selects: the same item when it survived the new filter, the
        /// closest index otherwise.  Never row 0 when the user had moved elsewhere.
        /// </summary>
        internal static int ResolveSelectionIndex(IReadOnlyList<CompletionItem> current, string previousKey, int previousIndex)
        {
            if (current == null || current.Count == 0) return -1;
            if (!string.IsNullOrEmpty(previousKey))
            {
                for (int i = 0; i < current.Count; i++)
                    if (string.Equals(ItemKey(current[i]), previousKey, StringComparison.Ordinal)) return i;
            }

            return Math.Max(0, Math.Min(current.Count - 1, previousIndex));
        }

        /// <summary>
        /// The highlight after a refresh: a row the user picked with the keyboard or the mouse is
        /// preserved when it survives the filter, otherwise the first row (the best match) wins.
        /// Typing therefore never leaves the highlight parked on an earlier, now less relevant row.
        /// </summary>
        internal static int ChooseSelectionIndex(bool sessionContinues, bool userMovedSelection,
            IReadOnlyList<CompletionItem> current, string previousKey, int previousIndex)
        {
            if (!sessionContinues || !userMovedSelection) return InitialSelectionIndex(current?.Count ?? 0);
            if (current == null || current.Count == 0) return -1;

            // Keep the row the user moved to only while it is still part of the list; when it was
            // filtered out, the best match takes over so the highlight is never arbitrary.
            if (!string.IsNullOrEmpty(previousKey))
            {
                for (int i = 0; i < current.Count; i++)
                    if (string.Equals(ItemKey(current[i]), previousKey, StringComparison.Ordinal)) return i;
            }

            return InitialSelectionIndex(current.Count);
        }


        private void UpdateDetails()
        {
            CompletionItem item = SelectedItem;
            details.Text = item == null ? string.Empty : (!string.IsNullOrWhiteSpace(item.DetailText) ? item.DetailText : item.Description ?? string.Empty);
            if (item != null && !string.IsNullOrWhiteSpace(item.SourceLabel))
            {
                string source = LocalizationManager.T(item.SourceLabel);
                if (!string.IsNullOrWhiteSpace(item.SourceOwner)) source += " · " + item.SourceOwner;
                details.Text = source + Environment.NewLine + details.Text;
            }
        }

        private void ApplyDetailsWidth()
        {
            if (contentSplit.Panel2Collapsed || contentSplit.ClientSize.Width <= 0) return;
            updatingSplitter = true;
            try
            {
                contentSplit.SplitterDistance = CalculateSplitterDistance(contentSplit.ClientSize.Width,
                    SettingsManager.GetCompletionDetailsWidth(), contentSplit.Panel1MinSize,
                    contentSplit.Panel2MinSize, contentSplit.SplitterWidth);
            }
            finally { updatingSplitter = false; }
        }

        internal static int CalculateSplitterDistance(int totalWidth, int detailsWidth, int minimumLeft, int minimumRight, int splitterWidth)
        {
            int available = Math.Max(0, totalWidth - splitterWidth);
            int right = Math.Max(minimumRight, Math.Min(detailsWidth, Math.Max(minimumRight, available - minimumLeft)));
            return Math.Max(minimumLeft, Math.Min(available - minimumRight, available - right));
        }

        private void Window_FormClosing(object sender, FormClosingEventArgs e)
        {
            CompletionTrace.Write("form closing reason=" + e.CloseReason + " cancel=" + (e.CloseReason == CloseReason.UserClosing));
            if (e.CloseReason != CloseReason.UserClosing)
                return;

            e.Cancel = true;
            window.Hide();
            DismissRequested?.Invoke();
        }

        private void UpdateScaledMetrics()
        {
            textLineHeight = Math.Max(list.Font.Height + 2, TextRenderer.MeasureText("Ag", list.Font).Height);
            iconSize = Math.Max(16, textLineHeight - 1);
            list.ItemHeight = textLineHeight + 8;
            footer.Height = textLineHeight + 10;
            parameterMinHeight = (textLineHeight * 2) + 14;
            parameterInfo.Height = parameterMinHeight;
            footer.Padding = new Padding(6, Math.Max(2, (footer.Height - list.Font.Height) / 2), 6, 0);
            list.Invalidate();
        }

        private void DrawCompletionItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || items == null || e.Index >= items.Count) return;
            CompletionItem item = items[e.Index];
            e.DrawBackground();

            bool selected = (e.State & DrawItemState.Selected) != 0;
            if (selected)
            {
                e.Graphics.FillRectangle(GetSelectionBackBrush(), e.Bounds);
            }
            Color primary = selected ? selectionForeColor : list.ForeColor;
            Rectangle bounds = e.Bounds;
            int iconLeft = bounds.Left + 7;
            int iconTop = bounds.Top + Math.Max(2, (bounds.Height - iconSize) / 2);
            DrawKindIcon(e.Graphics, new Rectangle(iconLeft, iconTop, iconSize, iconSize), item.Kind);
            int textLeft = iconLeft + iconSize + 6;
            var textBounds = new Rectangle(textLeft, bounds.Top, Math.Max(0, bounds.Right - textLeft - 7), bounds.Height);
            DrawItemText(e.Graphics, item.DisplayText ?? string.Empty, textBounds, primary, selected);
            if (item.Kind == CompletionItemKind.Table && item.ObjectSource?.HasTrigger == true)
                DrawTriggerIcon(e.Graphics, item.DisplayText ?? string.Empty, textBounds, selected);
            if (focusColor.HasValue && (e.State & DrawItemState.Focus) != 0 && bounds.Width > 1 && bounds.Height > 1)
            {
                using (var pen = new Pen(focusColor.Value) { DashStyle = DashStyle.Dot })
                    e.Graphics.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
            }
            else e.DrawFocusRectangle();
        }

        private void DrawTriggerIcon(Graphics graphics, string text, Rectangle textBounds, bool selected)
        {
            Size textSize = TextRenderer.MeasureText(graphics, text, list.Font,
                new Size(int.MaxValue, textBounds.Height), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            int left = textBounds.Left + textSize.Width + 5;
            if (left + 9 > textBounds.Right) return;

            int top = textBounds.Top + Math.Max(1, (textBounds.Height - 15) / 2);
            Point[] bolt =
            {
                new Point(left + 5, top), new Point(left, top + 8), new Point(left + 4, top + 8),
                new Point(left + 2, top + 15), new Point(left + 9, top + 6), new Point(left + 5, top + 6)
            };
            graphics.FillPolygon(GetKindBrush(selected ? selectedTriggerColor : triggerColor), bolt);
        }

        private void DrawItemText(Graphics graphics, string text, Rectangle bounds, Color color, bool selected)
        {
            int hit = FindHighlight(text, lastFilterPrefix, out int hitLength);
            if (hit < 0)
            {
                TextRenderer.DrawText(graphics, text, list.Font, bounds, color, ItemTextFlags);
                return;
            }

            if (matchFont == null) matchFont = new Font(list.Font, FontStyle.Bold);
            int x = bounds.Left;
            if (hit > 0)
            {
                string before = text.Substring(0, hit);
                DrawSegment(graphics, before, ref x, bounds, color, list.Font);
            }

            string match = text.Substring(hit, hitLength);
            DrawSegment(graphics, match, ref x, bounds, GetMatchColor(selected, color), matchFont);

            string after = text.Substring(hit + hitLength);
            if (after.Length > 0)
                DrawSegment(graphics, after, ref x, bounds, color, list.Font);
        }

        private static void DrawSegment(Graphics graphics, string text, ref int x, Rectangle bounds, Color color, Font font)
        {
            Size measured = TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, bounds.Height),
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            var segment = new Rectangle(x, bounds.Top, measured.Width, bounds.Height);
            TextRenderer.DrawText(graphics, text, font, segment, color,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            x += measured.Width;
        }

        private static int FindHighlight(string text, string prefix, out int length)
        {
            length = 0;
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(prefix)) return -1;
            string needle = prefix.TrimStart('@');
            if (needle.Length == 0) return -1;
            int index = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return -1;
            length = needle.Length;
            return index;
        }

        private Color GetMatchColor(bool selected, Color primary)
        {
            // A user-picked accent applies to the selected row too.  Previously the selected row
            // always returned its ordinary foreground, which made the setting appear broken when
            // the popup contained one match (or while inspecting its initially selected result).
            if (ColorSettingsRuntime.TryGetCustomColor(ColorSettingsCatalog.CompletionMatchAccentId,
                    out System.Windows.Media.Color accent))
            {
                return Color.FromArgb(accent.A, accent.R, accent.G, accent.B);
            }

            return selected ? primary : Color.FromArgb(0x0A, 0x5C, 0xB0);
        }

        private void DrawKindIcon(Graphics graphics, Rectangle bounds, CompletionItemKind kind)
        {
            Color background = KindColor(kind);
            SmoothingMode oldMode = graphics.SmoothingMode;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                graphics.FillEllipse(GetKindBrush(background), bounds);
                TextRenderer.DrawText(graphics, KindGlyph(kind), iconFont, bounds, iconTextColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
            finally { graphics.SmoothingMode = oldMode; }
        }

        private static Color KindColor(CompletionItemKind kind)
        {
            // Every icon colour goes through the Colors settings page; switching an entry off
            // falls back to the built-in palette value below.
            switch (kind)
            {
                case CompletionItemKind.Table: return Configured(ColorSettingsCatalog.CompletionTableId, Color.FromArgb(40, 126, 166));
                case CompletionItemKind.View: return Configured(ColorSettingsCatalog.CompletionViewId, Color.FromArgb(37, 145, 115));
                case CompletionItemKind.Procedure: return Configured(ColorSettingsCatalog.CompletionProcedureId, Color.FromArgb(112, 85, 170));
                case CompletionItemKind.Function: return Configured(ColorSettingsCatalog.CompletionFunctionId, Color.FromArgb(190, 108, 35));
                case CompletionItemKind.Column: return Configured(ColorSettingsCatalog.CompletionColumnId, Color.FromArgb(60, 130, 65));
                case CompletionItemKind.Database: return Configured(ColorSettingsCatalog.CompletionDatabaseId, Color.FromArgb(38, 110, 190));
                case CompletionItemKind.Server: return Configured(ColorSettingsCatalog.CompletionServerId, Color.FromArgb(76, 99, 120));
                case CompletionItemKind.Schema: return Configured(ColorSettingsCatalog.CompletionSchemaId, Color.FromArgb(75, 125, 145));
                case CompletionItemKind.Parameter: return Configured(ColorSettingsCatalog.CompletionParameterId, Color.FromArgb(165, 82, 118));
                case CompletionItemKind.Snippet: return Configured(ColorSettingsCatalog.CompletionSnippetId, Color.FromArgb(180, 137, 20));
                case CompletionItemKind.Keyword: return Configured(ColorSettingsCatalog.CompletionKeywordId, Color.FromArgb(85, 85, 85));
                case CompletionItemKind.Join: return Configured(ColorSettingsCatalog.CompletionJoinId, Color.FromArgb(0, 130, 145));
                default: return Configured(ColorSettingsCatalog.CompletionOtherId, Color.FromArgb(105, 105, 105));
            }
        }

        /// <summary>The colour configured for an entry, or the built-in one when it is off.</summary>
        private static Color Configured(string id, Color fallback)
        {
            if (ColorSettingsRuntime.TryGetCustomColor(id, out System.Windows.Media.Color color))
                return Color.FromArgb(color.A, color.R, color.G, color.B);

            return fallback;
        }

        private static string KindGlyph(CompletionItemKind kind)
        {
            switch (kind)
            {
                case CompletionItemKind.Table: return "T";
                case CompletionItemKind.View: return "V";
                case CompletionItemKind.Procedure: return "P";
                case CompletionItemKind.Function: return "ƒ";
                case CompletionItemKind.Column: return "C";
                case CompletionItemKind.Database: return "D";
                case CompletionItemKind.Server: return "S";
                case CompletionItemKind.Schema: return "□";
                case CompletionItemKind.Parameter: return "@";
                case CompletionItemKind.Synonym: return "↗";
                case CompletionItemKind.Sequence: return "#";
                case CompletionItemKind.Type: return "{}";
                case CompletionItemKind.Snippet: return "‹›";
                case CompletionItemKind.Join: return "⋈";
                default: return "K";
            }
        }

        private void ApplySsmsTheme()
        {
            if (!themeEventSubscribed)
            {
                // Subscribing requires the VS shell, which is absent when the
                // presenter is constructed outside SSMS (regression tests).
                try
                {
                    VSColorTheme.ThemeChanged += OnVsThemeChanged;
                    themeEventSubscribed = true;
                }
                catch (Exception ex)
                {
                    FeatureDiagnostics.Report("SQL Completion", "Theme change notifications unavailable", ex);
                    themeEventSubscribed = true;
                }
            }
            System.Windows.Media.Brush background = VsThemeBrushResolver.ResolveBrush(null, EnvironmentColors.ToolWindowBackgroundBrushKey);
            System.Windows.Media.Brush foreground = VsThemeBrushResolver.ResolveBrush(null, EnvironmentColors.ToolWindowTextBrushKey);
            System.Windows.Media.Brush selected = VsThemeBrushResolver.ResolveEnvironmentBrushByName(null, "SystemHighlightBrushKey");
            System.Windows.Media.Brush selectedText = VsThemeBrushResolver.ResolveEnvironmentBrushByName(null, "SystemHighlightTextBrushKey");
            Color themeBack = ToDrawingColor(background, SystemColors.Window);
            Color back = Configured(ColorSettingsCatalog.CompletionBackgroundId, themeBack);
            Color fore = Configured(ColorSettingsCatalog.CompletionForegroundId, ToDrawingColor(foreground, SystemColors.WindowText));
            selectionBackColor = Configured(ColorSettingsCatalog.CompletionSelectionBackgroundId, ToDrawingColor(selected, SystemColors.Highlight));
            selectionForeColor = Configured(ColorSettingsCatalog.CompletionSelectionTextId, ToDrawingColor(selectedText, SystemColors.HighlightText));
            triggerColor = Configured(ColorSettingsCatalog.CompletionTriggerId, Color.FromArgb(235, 169, 28));
            selectedTriggerColor = Configured(ColorSettingsCatalog.CompletionSelectedTriggerId, Color.FromArgb(255, 218, 92));
            iconTextColor = Configured(ColorSettingsCatalog.CompletionIconTextId, Color.White);
            focusColor = ColorSettingsRuntime.TryGetCustomColor(ColorSettingsCatalog.CompletionFocusId, out var outline)
                ? Color.FromArgb(outline.R, outline.G, outline.B) : (Color?)null;
            var border = VsThemeBrushResolver.ResolveEnvironmentBrushByName(null, "ToolWindowBorderBrushKey");
            Color borderColor = ToDrawingColor(border, SystemColors.ActiveBorder);
            uint frameColor = uint.MaxValue; // DWMWA_COLOR_DEFAULT
            if (ColorSettingsRuntime.TryGetCustomColor(ColorSettingsCatalog.CompletionBorderId, out var customBorder))
            {
                borderColor = Color.FromArgb(customBorder.R, customBorder.G, customBorder.B);
                frameColor = (uint)(borderColor.R | (borderColor.G << 8) | (borderColor.B << 16));
            }
            window.BackColor = borderColor;
            window.FrameColor = frameColor;
            window.Opacity = SettingsManager.GetColorSettings().completionOpacityPercent / 100.0;
            contentSplit.BackColor = Configured(ColorSettingsCatalog.CompletionDividerId, back);
            window.ForeColor = fore;
            list.BackColor = back;
            list.ForeColor = fore;
            details.BackColor = Configured(ColorSettingsCatalog.CompletionDetailsBackgroundId, back);
            details.ForeColor = Configured(ColorSettingsCatalog.CompletionDetailsTextId, fore);
            parameterInfo.BackColor = Configured(ColorSettingsCatalog.CompletionParametersBackgroundId, back);
            parameterInfo.ForeColor = Configured(ColorSettingsCatalog.CompletionParametersTextId, fore);
            footer.BackColor = Configured(ColorSettingsCatalog.CompletionFooterBackgroundId, back);
            footer.ForeColor = Configured(ColorSettingsCatalog.CompletionFooterTextId, fore);
            themeResolved = true;
        }

        private SolidBrush GetSelectionBackBrush()
        {
            if (selectionBackBrush == null || selectionBackBrush.Color != selectionBackColor)
            {
                selectionBackBrush?.Dispose();
                selectionBackBrush = new SolidBrush(selectionBackColor);
            }
            return selectionBackBrush;
        }

        private SolidBrush GetKindBrush(Color color)
        {
            int key = color.ToArgb();
            if (!kindBrushCache.TryGetValue(key, out SolidBrush brush)) kindBrushCache[key] = brush = new SolidBrush(color);
            return brush;
        }

        private static Color ToDrawingColor(System.Windows.Media.Brush brush, Color fallback)
        {
            var solid = brush as System.Windows.Media.SolidColorBrush;
            return solid == null ? fallback : Color.FromArgb(solid.Color.A, solid.Color.R, solid.Color.G, solid.Color.B);
        }

        internal static string BuildParameterInfo(MetadataSnapshot metadata, CompletionContext context)
        {
            if (metadata == null || context == null || string.IsNullOrWhiteSpace(context.TargetObject)) return null;
            string target = DatabaseIdentifier.NormalizeSqlServer(context.TargetObject);
            if (context.Kind == CompletionContextKind.InsertValues)
            {
                var column = SqlCompletionAnalyzer.InsertValueColumn(context, metadata);
                return column == null ? null : "VALUES  " + target + Environment.NewLine
                    + "> " + column.Name + " " + column.TypeDisplay
                    + (string.IsNullOrWhiteSpace(column.DefaultDefinition) ? "" : "  DEFAULT " + column.DefaultDefinition);
            }
            if (context.Kind == CompletionContextKind.FunctionArguments && target.IndexOf('.') < 0
                && SqlCompletionAnalyzer.HasUsageNotes(target))
                return SqlCompletionAnalyzer.BuiltInParameterInfo(target, context.ArgumentIndex);
            var allParameters = metadata.ParametersFor(target)
                .Where(p => NameMatches(p.ObjectName, target))
                .OrderBy(p => p.Ordinal)
                .ToList();
            if (context.Kind == CompletionContextKind.ExecuteArguments
                && context.ArgumentIndex >= allParameters.Count)
                return null;
            var parameters = allParameters.Select((p, index) =>
                (IsActiveParameter(p, index, context) ? "> " : "  ") + p.Name + " " + p.TypeDisplay
                + (p.HasDefaultValue ? " = default" : string.Empty) + (p.IsOutput ? " OUTPUT" : string.Empty)).ToList();
            if (parameters.Count == 0) return null;
            // The strip used to be an unlabelled object name over one long parameter line; a
            // "Parameters" header says what the area is, and the arguments wrap on their own.
            return LocalizationManager.T("Parameters") + "  " + target
                + Environment.NewLine + string.Join("    ", parameters);
        }

        /// <summary>Length of the header line ([Parameters]  object), which is drawn in bold.</summary>
        internal static int ParameterHeaderLength(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int breakIndex = text.IndexOf('\r');
            if (breakIndex < 0) breakIndex = text.IndexOf('\n');
            return breakIndex < 0 ? text.Length : breakIndex;
        }

        internal static bool HasParameterInfo(MetadataSnapshot metadata, CompletionContext context)
            => !string.IsNullOrWhiteSpace(BuildParameterInfo(metadata, context));

        private string[] parameterSignatures = Array.Empty<string>();
        private int parameterSignatureIndex;
        private string parameterTarget;

        private void UpdateParameterInfo(MetadataSnapshot metadata, CompletionContext context, bool themeChanged)
        {
            string target = context?.Kind + "|" + context?.TargetObject;
            if (parameterTarget != target) parameterSignatureIndex = 0;
            parameterTarget = target;
            parameterSignatures = context?.Kind == CompletionContextKind.FunctionArguments
                ? SqlLanguageService.Instance.SignatureHelp(context.TargetObject, context.ArgumentIndex)
                : Array.Empty<string>();
            if (parameterSignatures.Length == 0) parameterSignatures = new[] { BuildParameterInfo(metadata, context) };
            parameterSignatureIndex %= parameterSignatures.Length;
            ShowParameterSignature(themeChanged);
        }

        private void ShowParameterSignature(bool themeChanged = false)
        {
            string value = parameterSignatures[parameterSignatureIndex];
            if (parameterSignatures.Length > 1)
                value = $"[{parameterSignatureIndex + 1}/{parameterSignatures.Length}]  " + value;
            value = value ?? string.Empty;
            bool textChanged = !string.Equals(parameterInfo.Text, value, StringComparison.Ordinal);
            TraceFocus(textChanged ? "signature.update.before" : "signature.same.before");
            parameterInfo.Visible = !string.IsNullOrWhiteSpace(value);
            if (textChanged) parameterInfo.Text = value;
            if (parameterInfo.Visible)
            {
                if (textChanged || themeChanged) ApplyParameterColors();
                if (textChanged) UpdateParameterInfoHeight();
            }
            TraceFocus("signature.update.after");
        }

        private void ApplyParameterColors()
        {
            if (parameterInfo.TextLength == 0) return;
            parameterInfo.SelectAll();
            parameterInfo.SelectionColor = parameterInfo.ForeColor;

            // Header: "Parameters  dbo.Proc" in bold, so the strip explains itself.
            int header = ParameterHeaderLength(parameterInfo.Text);
            if (header > 0)
            {
                parameterInfo.Select(0, header);
                parameterInfo.SelectionFont = GetParameterBoldFont();
            }

            int marker = parameterInfo.Text.IndexOf("> ", StringComparison.Ordinal);
            if (marker >= 0)
            {
                int end = parameterInfo.Text.IndexOf("    ", marker, StringComparison.Ordinal);
                if (end < 0) end = parameterInfo.Text.Length;
                parameterInfo.Select(marker, end - marker);
                parameterInfo.SelectionBackColor = selectionBackColor;
                parameterInfo.SelectionColor = selectionForeColor;
                parameterInfo.SelectionFont = GetParameterBoldFont();
            }

            parameterInfo.Select(0, 0);
        }

        private Font GetParameterBoldFont()
            => parameterBoldFont ?? (parameterBoldFont = new Font(parameterInfo.Font, FontStyle.Bold));

        /// <summary>
        /// Fits the strip to the wrapped arguments, up to about 40% of the popup so the list keeps
        /// the rest; anything longer scrolls vertically instead of disappearing to the right.
        /// </summary>
        private void UpdateParameterInfoHeight()
        {
            if (!parameterInfo.Visible) return;
            int height = parameterMinHeight;
            try
            {
                // Where the last character ended up: with word wrap on, that is the number of
                // lines the arguments really need at the current width.
                Point last = parameterInfo.GetPositionFromCharIndex(parameterInfo.TextLength);
                height = last.Y + textLineHeight + 12;
            }
            catch
            {
            }

            int maximum = Math.Max(parameterMinHeight, (int)(window.ClientSize.Height * 0.4));
            parameterInfo.Height = Math.Max(parameterMinHeight, Math.Min(maximum, height));
        }

        private static bool IsActiveParameter(RoutineParameterMetadata parameter, int index, CompletionContext context)
            => !string.IsNullOrWhiteSpace(context.ActiveParameter)
                ? string.Equals(parameter.Name, context.ActiveParameter, StringComparison.OrdinalIgnoreCase)
                : index == context.ArgumentIndex;

        private static bool NameMatches(string left, string right)
        {
            left = DatabaseIdentifier.NormalizeSqlServer(left);
            right = DatabaseIdentifier.NormalizeSqlServer(right);
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
                || left.EndsWith("." + right, StringComparison.OrdinalIgnoreCase)
                || right.EndsWith("." + left, StringComparison.OrdinalIgnoreCase);
        }

        public void Hide(string reason = null)
        {
            userMovedSelection = false;
            if (!window.Visible) return;
            CompletionTrace.Write("HIDE reason=" + (reason ?? "unspecified") + " " + CompletionTrace.State(window.IsHandleCreated ? window.Handle : IntPtr.Zero));
            if (CompletionTrace.FocusEnabled) TraceFocus("hide.before reason=" + (reason ?? "unspecified"));
            window.Hide();
            TraceFocus("hide.after");
        }

        /// <summary>
        /// Re-anchors a visible popup after the editor scrolled, was resized or switched to a
        /// split view.  The caret has not moved, but the screen position it maps to has.
        /// </summary>
        public void Reposition(IVsTextView textView)
        {
            try
            {
                if (window == null || !window.Visible) return;
                IVsTextView target = textView ?? lastTextView;
                if (target == null) return;
                if (IsAnchorCurrent(target)) return;
                PositionAndShow(target);
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("SQL Completion", "The completion popup could not be repositioned", ex);
                try { window.Hide(); } catch { }
            }
        }

        private bool IsAnchorCurrent(IVsTextView textView)
        {
            int line = -1, column = 0, firstVisible = 0;
            try
            {
                if (textView.GetCaretPos(out line, out column) != VSConstants.S_OK) return false;
                if (textView.GetScrollInfo(1, out _, out _, out _, out firstVisible) != VSConstants.S_OK) firstVisible = 0;
            }
            catch (Exception) { return false; }
            return line == anchorLine && column == anchorColumn && firstVisible == anchorFirstVisible && anchorLine >= 0;
        }

        private void CaptureAnchor(IVsTextView textView)
        {
            try
            {
                if (textView.GetCaretPos(out int line, out int column) == VSConstants.S_OK)
                {
                    anchorLine = line;
                    anchorColumn = column;
                    anchorFirstVisible = textView.GetScrollInfo(1, out _, out _, out _, out int firstVisible) == VSConstants.S_OK ? firstVisible : 0;
                }
            }
            catch (Exception) { }
        }
        public void Dispose()
        {
            try { Application.RemoveMessageFilter(pointerFilter); } catch (Exception) { }
            ColorSettingsRuntime.Changed -= OnColorSettingsChanged;
            if (themeEventSubscribed)
            {
                try { VSColorTheme.ThemeChanged -= OnVsThemeChanged; } catch { }
                themeEventSubscribed = false;
            }
            iconFont.Dispose();
            parameterBoldFont?.Dispose();
            parameterBoldFont = null;
            selectionBackBrush?.Dispose();
            foreach (SolidBrush brush in kindBrushCache.Values) brush.Dispose();
            kindBrushCache.Clear();
            window.Dispose();
        }

        private sealed class NativeWindowOwner : IWin32Window
        {
            public NativeWindowOwner(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; }
        }

        /// <summary>
        /// Watches the UI thread's input queue for clicks that land inside the completion popup and
        /// hands the keyboard back to the editor afterwards.  It never consumes a message.
        /// </summary>
        private sealed class PopupPointerFilter : IMessageFilter
        {
            private const int WmNcLButtonDown = 0x00A1;
            private const int WmNcLButtonUp = 0x00A2;
            private const int WmLButtonDown = 0x0201;
            private const int WmLButtonUp = 0x0202;
            private const int WmLButtonDblClk = 0x0203;

            private readonly CompletionPresenter owner;

            public PopupPointerFilter(CompletionPresenter owner) { this.owner = owner; }

            public bool PreFilterMessage(ref Message m)
            {
                switch (m.Msg)
                {
                    case WmLButtonDown:
                    case WmLButtonUp:
                    case WmLButtonDblClk:
                    case WmNcLButtonDown:
                    case WmNcLButtonUp:
                        owner.OnPopupPointerMessage(m.HWnd);
                        break;
                }
                // The click must still reach the list, the splitter or the resize border.
                return false;
            }
        }

        private sealed class CompletionForm : Form
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct MinMaxInfo
            {
                public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
            }

            public Size MinimumTrackSize { get; set; }
            private const int WmGetMinMaxInfo = 0x0024;
            private const int DwmBorderColorAttribute = 34;
            private uint frameColor = uint.MaxValue;

            public uint FrameColor
            {
                set
                {
                    frameColor = value;
                    if (IsHandleCreated) ApplyFrameColor();
                }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                ApplyFrameColor();
            }

            private void ApplyFrameColor()
            {
                // Older Windows versions reject this attribute. The client border still paints.
                DwmSetWindowAttribute(Handle, DwmBorderColorAttribute, ref frameColor, sizeof(uint));
            }
            private const int WmMouseActivate = 0x0021;
            private const int WmEnterSizeMove = 0x0231;
            private const int WmExitSizeMove = 0x0232;
            private const int MaNoActivate = 3;

            /// <summary>Raised when a move/resize gesture starts or ends.</summary>
            public event Action SizeMoveFinished;

            /// <summary>True between WM_ENTERSIZEMOVE and WM_EXITSIZEMOVE, i.e. while the user
            /// drags the border to move or resize the popup.</summary>
            public bool IsInSizeMove { get; private set; }

            protected override bool ShowWithoutActivation => true;

            // WS_EX_NOACTIVATE: clicking the popup (list, details pane, resize
            // border) must not move keyboard focus away from the SQL editor.
            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.Style = (cp.Style & ~0x00C00000) | 0x00040000; // Remove WS_CAPTION, keep WS_THICKFRAME.
                    cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                    return cp;
                }
            }

            protected override void WndProc(ref Message m)
            {
                // The style alone is not enough: WinForms still lets the clicked window activate
                // itself.  Answering "activate nothing" keeps the SSMS frame in front, so the
                // session poll does not read the click as a lost foreground.
                if (m.Msg == WmMouseActivate)
                {
                    CompletionTrace.Write("WM_MOUSEACTIVATE answered MA_NOACTIVATE");
                    m.Result = (IntPtr)MaNoActivate;
                    return;
                }

                base.WndProc(ref m);

                if (m.Msg == WmGetMinMaxInfo && m.LParam != IntPtr.Zero && !MinimumTrackSize.IsEmpty)
                {
                    var info = Marshal.PtrToStructure<MinMaxInfo>(m.LParam);
                    info.MinTrackSize.X = MinimumTrackSize.Width;
                    info.MinTrackSize.Y = MinimumTrackSize.Height;
                    Marshal.StructureToPtr(info, m.LParam, false);
                }

                if (m.Msg == WmEnterSizeMove)
                {
                    IsInSizeMove = true;
                    CompletionTrace.Write("size/move gesture started");
                }
                else if (m.Msg == WmExitSizeMove)
                {
                    IsInSizeMove = false;
                    CompletionTrace.Write("size/move gesture finished size=" + Width + "x" + Height);
                    try { SizeMoveFinished?.Invoke(); } catch (Exception) { }
                }
            }
        }
    }
}
