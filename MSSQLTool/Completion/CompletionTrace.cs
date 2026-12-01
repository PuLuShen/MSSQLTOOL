using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Microsoft.VisualStudio.Text.Editor;

namespace MSSQLTool.Completion
{
    /// <summary>
    /// Diagnostic channel for the completion popup, written to the extension log at Information
    /// level.  The popup deals with Win32 focus, the shell's z-order and the editor caret at the same
    /// time; when a click closes it, none of that can be reconstructed from a stack trace, so the
    /// decisions are logged with the state they were made from.
    /// </summary>
    internal static class CompletionTrace
    {
        [DllImport("user32.dll")] private static extern IntPtr GetFocus();
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
        [DllImport("user32.dll")] private static extern int GetClassName(IntPtr window, StringBuilder name, int count);
        [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int id, FocusHookCallback callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr target, IntPtr previous);
        private delegate IntPtr FocusHookCallback(int code, IntPtr target, IntPtr previous);

        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        public static void Write(string message)
        {
            if (!RuntimeLog.Enabled) return;
            RuntimeLog.Write("COMPLETE", Clock.ElapsedMilliseconds + "ms " + message);
        }

        /// <summary>
        /// True only while test mode and the detailed autocomplete switch are both on.  The call
        /// sites use it to skip building the detail text entirely when the switch is off; a
        /// keystroke must not pay for a dump nobody asked for.
        /// </summary>
        public static bool DetailEnabled => RuntimeLog.DetailedEnabled;
        public static bool FocusEnabled => RuntimeLog.Enabled && RuntimeLog.CompletionFocus;

        internal sealed class PopupFocusCapture : IDisposable
        {
            private const int WhCbt = 5;
            private const int HcbtSetFocus = 9;
            private readonly Func<IntPtr> popupHandle;
            private readonly FocusHookCallback callback;
            private readonly List<string> transfers = new List<string>(4);
            private IntPtr hook;

            public PopupFocusCapture(Func<IntPtr> popupHandle)
            {
                this.popupHandle = popupHandle;
                callback = Capture;
                hook = SetWindowsHookEx(WhCbt, callback, IntPtr.Zero, GetCurrentThreadId());
                if (hook == IntPtr.Zero)
                    RuntimeLog.Write("COMPLETE_FOCUS", "native.capture.unavailable win32=" + Marshal.GetLastWin32Error());
            }

            private IntPtr Capture(int code, IntPtr target, IntPtr previous)
            {
                if (code == HcbtSetFocus && transfers.Count < 4)
                {
                    try
                    {
                        IntPtr popup = popupHandle();
                        if (popup != IntPtr.Zero && target != IntPtr.Zero && (target == popup || IsChild(popup, target)))
                        {
                            string stack = new StackTrace(skipFrames: 1, fNeedFileInfo: false).ToString();
                            transfers.Add("native.focus-request at=" + Clock.ElapsedMilliseconds + "ms"
                                + " target=" + Describe(target, includeTitle: false)
                                + " previous=" + Describe(previous, includeTitle: false)
                                + " stack=" + Snippet(stack, 6000));
                        }
                    }
                    catch (Exception) { /* Diagnostics must never interrupt the native focus operation. */ }
                }
                return CallNextHookEx(hook, code, target, previous);
            }

            public void Dispose()
            {
                if (hook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(hook);
                    hook = IntPtr.Zero;
                }
                GC.KeepAlive(callback);
                foreach (string transfer in transfers) RuntimeLog.Write("COMPLETE_FOCUS", transfer);
            }
        }

        public static void Focus(string stage, IWpfTextView editor = null, IntPtr popup = default, IntPtr previous = default)
        {
            if (!FocusEnabled) return;
            try
            {
                IntPtr focus = GetFocus();
                IntPtr foreground = GetForegroundWindow();
                uint foregroundThread = GetWindowThreadProcessId(foreground, out uint foregroundProcess);
                bool editorOpen = editor != null && !editor.IsClosed;
                RuntimeLog.Write("COMPLETE_FOCUS", stage
                    + " view=" + (editor == null ? "-" : RuntimeHelpers.GetHashCode(editor).ToString("X"))
                    + " aggregate=" + (editorOpen ? editor.HasAggregateFocus.ToString() : "-")
                    + " keyboardWithin=" + (editorOpen ? editor.VisualElement.IsKeyboardFocusWithin.ToString() : "-")
                    + " keyboardElement=" + (Keyboard.FocusedElement?.GetType().Name ?? "-")
                    + " focus=" + Describe(focus, includeTitle: false)
                    + " previous=" + Describe(previous, includeTitle: false)
                    + " foreground=" + Describe(foreground, includeTitle: false)
                    + " foregroundPid=" + foregroundProcess + " foregroundTid=" + foregroundThread
                    + " popup=" + Describe(popup, includeTitle: false)
                    + " popupOwnsFocus=" + (popup != IntPtr.Zero && focus != IntPtr.Zero && (focus == popup || IsChild(popup, focus))));
            }
            catch (Exception ex)
            {
                RuntimeLog.Write("COMPLETE_FOCUS", stage + " snapshotUnavailable=" + ex.GetType().Name);
            }
        }

        /// <summary>
        /// Writes one detailed autocomplete line.  Used for the four things the diagnostics page
        /// promises when "Detailed autocomplete" is checked: the statement context, the analyzed
        /// completion context (the structured data), the caret position and the popup contents.
        /// </summary>
        public static void Detail(string message) => RuntimeLog.Detail("COMPLETE", message);

        /// <summary>
        /// The analyzed context as one key=value line: what the completion pipeline decided the
        /// caret position means, which prefix and qualifier it read, and which aliases, locals,
        /// variables and diagnostics came with it.  Plain text on purpose — it is read next to the
        /// popup screenshot it explains.
        /// </summary>
        public static string Describe(CompletionContext context)
        {
            if (context == null) return "context=null";

            var text = new StringBuilder(640);
            text.Append("kind=").Append(context.Kind)
                .Append(" resolved=").Append(context.ResolvedKind)
                .Append(" byTree=").Append(context.PositionDecidedByTree)
                .Append(" positionResolved=").Append(context.PositionResolved)
                .Append(" clause=").Append(Quote(context.EnclosingClause))
                .Append(" statementKind=").Append(Quote(context.StatementKind))
                .Append(" prefix=").Append(Quote(context.Prefix))
                .Append(" qualifier=").Append(Quote(context.Qualifier))
                .Append(" target=").Append(Quote(context.TargetObject))
                .Append(" source=").Append(Quote(context.TableSourceName))
                .Append(" aliasWritten=").Append(context.TableAliasWritten)
                .Append(" awaitingJoin=").Append(context.AwaitingJoinPredicate)
                .Append(" omittedSchema=").Append(context.HasOmittedSchemaQualifier)
                .Append(" predicate=").Append(context.PredicateState).Append('/').Append(context.PredicateDepth)
                .Append(" argumentIndex=").Append(context.ArgumentIndex)
                .Append(" explicit=").Append(context.IsExplicitRequest)
                .Append(" suppress=").Append(context.Suppress)
                .Append(" parseErrors=").Append(context.HasParseErrors)
                .Append(" scope=").Append(Quote(ScopeText(context.MetadataScope)));

            text.Append(" aliases=[");
            int index = 0;
            foreach (KeyValuePair<string, string> alias in context.Aliases ?? new Dictionary<string, string>())
            {
                if (index++ > 0) text.Append(", ");
                text.Append(alias.Key).Append('=').Append(alias.Value);
            }
            text.Append(']');

            text.Append(" locals=[");
            index = 0;
            foreach (DatabaseObjectMetadata local in context.LocalObjects ?? new List<DatabaseObjectMetadata>())
            {
                if (index++ > 0) text.Append(", ");
                text.Append(local.Kind).Append(':').Append(local.Name)
                    .Append('(').Append(local.Columns.Count).Append(" cols)");
            }
            text.Append(']');

            text.Append(" variables=[");
            index = 0;
            foreach (DeclaredVariableInfo variable in context.DeclaredVariables ?? new List<DeclaredVariableInfo>())
            {
                if (index++ > 0) text.Append(", ");
                text.Append(variable.Name).Append(':').Append(variable.Type);
            }
            text.Append(']');

            text.Append(" diagnostics=[");
            index = 0;
            foreach (SqlEditorDiagnostic diagnostic in context.Diagnostics ?? new List<SqlEditorDiagnostic>())
            {
                if (index++ > 0) text.Append(", ");
                text.Append(diagnostic.Code).Append(':').Append(Snippet(LogRedaction.RedactSql(diagnostic.Message), 120));
            }
            text.Append(']');

            text.Append(" statementText=").Append(Quote(Snippet(LogRedaction.RedactSql(context.CurrentStatement), 400)));
            return text.ToString();
        }

        /// <summary>
        /// The rows the popup shows, in display order, so a report can be checked against what the
        /// user saw.  Bounded: candidate lists can hold thousands of rows.
        /// </summary>
        public static string DescribeItems(IReadOnlyList<CompletionItem> items, int maximum = 40)
        {
            if (items == null || items.Count == 0) return "items=0[]";

            int shown = Math.Max(0, Math.Min(items.Count, maximum));
            var text = new StringBuilder(64 + (shown * 32));
            text.Append("items=").Append(items.Count).Append('[');
            for (int i = 0; i < shown; i++)
            {
                if (i > 0) text.Append(", ");
                CompletionItem item = items[i];
                if (item == null) { text.Append("null"); continue; }
                text.Append(item.Kind).Append(':').Append(item.DisplayText);
                if (item.Score != 0) text.Append('#').Append(item.Score.ToString(CultureInfo.InvariantCulture));
                if (item.IsSystem) text.Append('*');
            }
            if (items.Count > shown) text.Append(", +").Append(items.Count - shown).Append(" more");
            return text.Append(']').ToString();
        }

        /// <summary>One log line, so an excerpt never breaks the entry it belongs to.</summary>
        public static string Snippet(string text, int maximum)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string singleLine = text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
            if (maximum <= 0 || singleLine.Length <= maximum) return singleLine;
            return singleLine.Substring(0, maximum) + "…";
        }

        public static string Quote(string value) => "'" + (value ?? string.Empty) + "'";

        /// <summary>The cache scope is "server|database"; log it as "server/database" so the log
        /// redaction can keep both names as separate tokens.</summary>
        private static string ScopeText(string scope)
            => string.IsNullOrEmpty(scope) ? string.Empty : scope.Replace('|', '/');

        public static void Failure(string message, Exception exception)
        {
            if (RuntimeLog.Enabled)
            {
                RuntimeLog.Warn("COMPLETE", Clock.ElapsedMilliseconds + "ms " + message
                    + (exception == null ? string.Empty : ": " + exception.Message));
                return;
            }
            // Failures are worth keeping outside test mode; the informational decisions are not.
            try { MSSQLToolPackage._logger?.Warn("COMPLETE " + Clock.ElapsedMilliseconds + "ms " + message + ": " + exception?.Message); }
            catch (Exception) { }
        }

        /// <summary>Focus, foreground and the popup handle in one line, for gesture logs.</summary>
        public static string State(IntPtr popup)
        {
            try
            {
                IntPtr focus = GetFocus();
                IntPtr foreground = GetForegroundWindow();
                return "focus=" + Describe(focus) + " foreground=" + Describe(foreground) + " popup=" + Describe(popup)
                    + " popupHasFocus=" + (focus != IntPtr.Zero && focus == popup);
            }
            catch (Exception)
            {
                return "focus=unavailable";
            }
        }

        public static string Describe(IntPtr window, bool includeTitle = true)
        {
            if (window == IntPtr.Zero) return "0";
            try
            {
                var cls = new StringBuilder(120);
                GetClassName(window, cls, cls.Capacity);
                if (!includeTitle) return "0x" + window.ToInt64().ToString("X") + "(" + cls + ")";
                var title = new StringBuilder(120);
                GetWindowText(window, title, title.Capacity);
                return "0x" + window.ToInt64().ToString("X") + "(" + cls + ":'" + Shorten(title.ToString()) + "')";
            }
            catch (Exception)
            {
                return "0x" + window.ToInt64().ToString("X");
            }
        }

        private static string Shorten(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Length <= 40 ? text : text.Substring(0, 40) + "…";
        }
    }
}
