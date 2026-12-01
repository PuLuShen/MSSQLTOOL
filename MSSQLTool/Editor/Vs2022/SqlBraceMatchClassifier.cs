using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Utilities;
using MSSQLTool.Model;

namespace MSSQLTool.Editor.Vs2022
{
    /// <summary>Classification type of the matched-parenthesis marker.</summary>
    internal static class BraceMatchClassification
    {
        public const string Name = "MSSQLTool.BraceMatch";

        [Export(typeof(ClassificationTypeDefinition))]
        [Name(Name)]
        internal static readonly ClassificationTypeDefinition Definition = new ClassificationTypeDefinition();
    }

    /// <summary>
    /// Marker colour for the current shell theme, used only when the editor's own brace-matching
    /// colour cannot be reused.  The classifier pipeline paints the RGB values as they are, so the
    /// swatch has to be a solid colour that reads on both a light and a dark editor.
    /// </summary>
    internal static class BraceMatchPalette
    {
        private static readonly Color LightThemeBlock = Color.FromRgb(0xD2, 0xCC, 0xF0);
        private static readonly Color DarkAccent = Color.FromRgb(0x7F, 0x74, 0xD8);

        private const double DarkBlockBlend = 0.40;
        private const double DarkThemeLuminance = 0.45;

        private static bool cached;
        private static Color cachedColor;

        public static Color Block
        {
            get
            {
                if (!cached)
                {
                    cachedColor = Build();
                    cached = true;
                }
                return cachedColor;
            }
        }

        public static void Invalidate()
        {
            cached = false;
        }

        public static SolidColorBrush CreateBrush()
        {
            var brush = new SolidColorBrush(Block);
            brush.Freeze();
            return brush;
        }

        /// <summary>Brush that hides the marker when the user switched the highlight off.</summary>
        public static SolidColorBrush CreateTransparentBrush()
        {
            var brush = new SolidColorBrush(Colors.Transparent);
            brush.Freeze();
            return brush;
        }

        /// <summary>False when the Colors settings page switched the parenthesis marker off.</summary>
        public static bool IsFeatureEnabled
            => ColorSettingsRuntime.IsEnabled(ColorSettingsCatalog.BraceMatchId);

        /// <summary>True when the user picked a colour on the Colors settings page.</summary>
        public static bool TryGetCustomColor(out Color color)
            => ColorSettingsRuntime.TryGetCustomColor(ColorSettingsCatalog.BraceMatchId, out color);

        private static Color Build()
        {
            // A colour picked on the Colors settings page wins over the theme-derived swatch.
            if (ColorSettingsRuntime.TryGetCustomColor(ColorSettingsCatalog.BraceMatchId, out Color custom))
                return custom;

            Color background;
            if (!TryGetThemeBackground(out background)) return LightThemeBlock;
            if (RelativeLuminance(background) >= DarkThemeLuminance) return LightThemeBlock;
            return Blend(background, DarkAccent, DarkBlockBlend);
        }

        private static bool TryGetThemeBackground(out Color color)
        {
            color = default(Color);
            try
            {
                System.Drawing.Color themed = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundBrushKey);
                if (themed.A == 0) return false;
                color = Color.FromRgb(themed.R, themed.G, themed.B);
                return true;
            }
            catch (Exception)
            {
                // No shell (unit tests) or the theme service is not up yet.
                return false;
            }
        }

        private static double RelativeLuminance(Color color)
            => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

        private static double Linear(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        private static Color Blend(Color from, Color to, double amount)
        {
            return Color.FromRgb(
                (byte)Math.Round(from.R + (to.R - from.R) * amount),
                (byte)Math.Round(from.G + (to.G - from.G) * amount),
                (byte)Math.Round(from.B + (to.B - from.B) * amount));
        }
    }

    [Export(typeof(EditorFormatDefinition))]
    [Name(BraceMatchClassification.Name)]
    [ClassificationType(ClassificationTypeNames = BraceMatchClassification.Name)]
    [UserVisible(true)]
    internal sealed class BraceMatchFormat : ClassificationFormatDefinition
    {
        public BraceMatchFormat()
        {
            DisplayName = "MSSQLTool matched parenthesis";
            BackgroundBrush = BraceMatchPalette.CreateBrush();
        }
    }

    [Export(typeof(IClassifierProvider))]
    [ContentType("SQL Server Tools")]
    [ContentType("SQL")]
    internal sealed class BraceMatchClassifierProvider : IClassifierProvider
    {
        [Import(AllowDefault = true)]
        public IClassificationTypeRegistryService Registry { get; set; }

        [Import(AllowDefault = true)]
        public IClassificationFormatMapService FormatMapService { get; set; }

        public IClassifier GetClassifier(ITextBuffer buffer)
        {
            if (buffer == null) return null;

            try
            {
                if (Registry == null) return null;

                IClassificationType classification = Registry.GetClassificationType(BraceMatchClassification.Name);
                if (classification == null) return null;

                return buffer.Properties.GetOrCreateSingletonProperty(
                    () => new BraceMatchClassifier(buffer, classification, FormatMapService, Registry));
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("SQL Highlight", "The brace-matching classifier could not be created", ex);
                return null;
            }
        }
    }

    /// <summary>
    /// Highlights the parenthesis the caret stands next to and its partner.  The pair is found
    /// over the tokenizer's output (so a parenthesis in a string or a comment never matches) and
    /// only the two single-character spans are invalidated when the caret moves.
    /// </summary>
    internal sealed class BraceMatchClassifier : IClassifier, IDisposable
    {
        private const int DebounceMilliseconds = 60;
        private const int AttachIntervalMilliseconds = 250;
        private const int AttachAttemptsBeforeBackoff = 40;
        private static readonly TimeSpan AttachBackoff = TimeSpan.FromSeconds(5);

        private readonly ITextBuffer buffer;
        private readonly IClassificationType classification;
        private readonly IClassificationType shellBraceType;
        private readonly IClassificationFormatMapService formatMapService;
        private readonly Dispatcher dispatcher;
        private readonly DispatcherTimer debounce;
        private readonly DispatcherTimer attach;
        private readonly object tokenGate = new object();
        private ITextView view;
        private IClassificationFormatMap formatMap;
        private Color? appliedColor;
        private bool themeSubscribed;
        private List<ClassificationSpan> spans = new List<ClassificationSpan>();
        private ITextSnapshot spanSnapshot;
        private int lastVersion = -1;
        private int lastCaret = -1;
        private int requestId;
        private int attachAttempts;
        private DateTime attachRetryAfterUtc = DateTime.MinValue;
        private ITextSnapshot tokenSnapshot;
        private List<SqlToken> tokenList;
        private bool disposed;

        public BraceMatchClassifier(ITextBuffer buffer, IClassificationType classification,
            IClassificationFormatMapService formatMapService = null, IClassificationTypeRegistryService registry = null)
        {
            this.buffer = buffer;
            this.classification = classification;
            this.formatMapService = formatMapService;
            shellBraceType = ResolveShellBraceType(registry);
            dispatcher = Dispatcher.CurrentDispatcher;

            debounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(DebounceMilliseconds)
            };
            debounce.Tick += OnDebounceTick;

            attach = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(AttachIntervalMilliseconds)
            };
            attach.Tick += OnAttachTick;
            attach.Start();

            buffer.Changed += OnBufferChanged;
            ColorSettingsRuntime.Changed += OnColorSettingsChanged;
        }

        public event EventHandler<ClassificationChangedEventArgs> ClassificationChanged;

        public IList<ClassificationSpan> GetClassificationSpans(SnapshotSpan span)
        {
            if (disposed) return new List<ClassificationSpan>();

            EnsureViewAttach();

            List<ClassificationSpan> current = spans;
            ITextSnapshot snapshot = spanSnapshot;
            if (current == null || current.Count == 0 || snapshot == null) return new List<ClassificationSpan>();
            if (snapshot != span.Snapshot) return new List<ClassificationSpan>();

            var result = new List<ClassificationSpan>(2);
            foreach (ClassificationSpan candidate in current)
            {
                if (candidate.Span.IntersectsWith(span)) result.Add(candidate);
            }
            return result;
        }

        /// <summary>
        /// The editor's own "Brace Matching (Rectangle)" colour, so the marker matches what the
        /// user already configured in Fonts and Colors.
        /// </summary>
        private static IClassificationType ResolveShellBraceType(IClassificationTypeRegistryService registry)
        {
            if (registry == null) return null;
            foreach (string name in new[] { "brace matching (rectangle)", "brace matching" })
            {
                try
                {
                    IClassificationType type = registry.GetClassificationType(name);
                    if (type != null) return type;
                }
                catch (Exception)
                {
                }
            }
            return null;
        }

        private void OnAttachTick(object sender, EventArgs e)
        {
            if (disposed || view != null)
            {
                attach.Stop();
                return;
            }

            if (++attachAttempts > AttachAttemptsBeforeBackoff)
            {
                attach.Stop();
                attachRetryAfterUtc = DateTime.UtcNow + AttachBackoff;
                return;
            }

            ITextView found;
            if (!SqlEditorServices.TryGetView(buffer, out found) || found == null) return;

            view = found;
            attachAttempts = 0;
            attach.Stop();
            view.Caret.PositionChanged += OnCaretPositionChanged;
            view.Closed += OnViewClosed;
            BraceMatchPalette.Invalidate();
            SubscribeTheme();
            ApplyThemeColor();
            Schedule();
        }

        private void EnsureViewAttach()
        {
            if (disposed || view != null || attach.IsEnabled) return;
            if (DateTime.UtcNow < attachRetryAfterUtc) return;

            attachAttempts = 0;
            attach.Start();
        }

        private void Schedule()
        {
            if (disposed) return;
            EnsureViewAttach();
            debounce.Stop();
            debounce.Start();
        }

        private void OnDebounceTick(object sender, EventArgs e)
        {
            debounce.Stop();
            Analyze();
        }

        private void Analyze()
        {
            if (disposed) return;

            ITextSnapshot snapshot = buffer.CurrentSnapshot;
            ITextView currentView = view;
            if (snapshot == null || currentView == null)
            {
                EnsureViewAttach();
                return;
            }

            int caret;
            try
            {
                caret = currentView.Caret.Position.BufferPosition.Position;
            }
            catch (Exception)
            {
                return;
            }

            if (snapshot.Version.VersionNumber == lastVersion && caret == lastCaret) return;
            lastVersion = snapshot.Version.VersionNumber;
            lastCaret = caret;

            int id = Interlocked.Increment(ref requestId);
            Task.Run(() =>
            {
                bool found = false;
                SqlBracketPair pair = default(SqlBracketPair);
                try
                {
                    if (disposed) return;
                    found = SqlBracketMatcher.TryFind(ParenthesesFor(snapshot), caret, out pair);
                }
                catch (Exception)
                {
                    found = false;
                }

                if (!found) pair = new SqlBracketPair { OpenStart = -1, CloseStart = -1 };
                try
                {
                    dispatcher.BeginInvoke(new Action(() => Apply(id, snapshot, pair)));
                }
                catch (Exception)
                {
                    // The document was closed while the analysis was running.
                }
            });
        }

        /// <summary>
        /// Parenthesis tokens of the snapshot, so the caret moves that follow an edit reuse the
        /// scan.  Only parentheses are kept: the cache stays a few kilobytes for a large script.
        /// </summary>
        private List<SqlToken> ParenthesesFor(ITextSnapshot snapshot)
        {
            lock (tokenGate)
            {
                if (tokenSnapshot != null && tokenSnapshot.Version.VersionNumber == snapshot.Version.VersionNumber)
                    return tokenList;
            }

            var parentheses = new List<SqlToken>();
            foreach (SqlToken token in SqlTokenizer.Tokenize(snapshot.GetText()))
            {
                if (token.Kind != SqlTokenKind.Punctuation || token.Length != 1) continue;
                if (token.Text != "(" && token.Text != ")") continue;
                parentheses.Add(token);
            }

            lock (tokenGate)
            {
                tokenSnapshot = snapshot;
                tokenList = parentheses;
            }
            return parentheses;
        }

        private void Apply(int id, ITextSnapshot snapshot, SqlBracketPair pair)
        {
            if (disposed || id != Volatile.Read(ref requestId)) return;
            if (snapshot != buffer.CurrentSnapshot) return;

            var next = new List<ClassificationSpan>(2);
            if (BraceMatchPalette.IsFeatureEnabled
                && pair.IsValid && pair.CloseStart < snapshot.Length && pair.OpenStart < snapshot.Length)
            {
                next.Add(new ClassificationSpan(new SnapshotSpan(snapshot, pair.OpenStart, 1), classification));
                next.Add(new ClassificationSpan(new SnapshotSpan(snapshot, pair.CloseStart, 1), classification));
            }

            if (spanSnapshot == snapshot && SameSpans(spans, next)) return;

            SnapshotSpan changed = ChangedSpan(spanSnapshot, spans, snapshot, next);
            spans = next;
            spanSnapshot = snapshot;

            LogBraceMatch(snapshot, pair);

            ClassificationChanged?.Invoke(this, new ClassificationChangedEventArgs(changed));
        }

        /// <summary>
        /// Written only when the pair changed, so it follows the caret instead of the repaint.
        /// The content is the parenthesised text, which is what makes a log useful after the fact.
        /// </summary>
        private void LogBraceMatch(ITextSnapshot snapshot, SqlBracketPair pair)
        {
            try
            {
                if (!ModuleLogSettings.IsEnabled(LogModule.Highlight)) return;

                if (!pair.IsValid)
                {
                    MSSQLToolPackage._logger?.Info("brace match cleared caret=" + lastCaret + " color=" + ColorText());
                    return;
                }

                int length = Math.Min(pair.CloseStart - pair.OpenStart + 1, snapshot.Length - pair.OpenStart);
                string content = snapshot.GetText(pair.OpenStart, length)
                    .Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
                if (content.Length > 80) content = content.Substring(0, 80) + "…";

                MSSQLToolPackage._logger?.Info("brace match caret=" + lastCaret
                    + " pair=(" + pair.OpenStart + "," + pair.CloseStart + ")"
                    + " content='" + content + "' color=" + ColorText());
            }
            catch (Exception)
            {
                // Logging must never break the highlight.
            }
        }

        private string ColorText()
        {
            Color color = appliedColor ?? BraceMatchPalette.Block;
            return "#" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2");
        }

        private static SnapshotSpan ChangedSpan(ITextSnapshot previousSnapshot, List<ClassificationSpan> previous,
            ITextSnapshot snapshot, List<ClassificationSpan> next)
        {
            int start = int.MaxValue;
            int end = -1;
            if (previousSnapshot != null && previous != null)
            {
                foreach (ClassificationSpan item in previous)
                {
                    SnapshotSpan translated;
                    try { translated = item.Span.TranslateTo(snapshot, SpanTrackingMode.EdgeInclusive); }
                    catch (Exception) { return new SnapshotSpan(snapshot, 0, snapshot.Length); }
                    if (translated.Start.Position < start) start = translated.Start.Position;
                    if (translated.End.Position > end) end = translated.End.Position;
                }
            }
            foreach (ClassificationSpan item in next)
            {
                if (item.Span.Start.Position < start) start = item.Span.Start.Position;
                if (item.Span.End.Position > end) end = item.Span.End.Position;
            }

            if (end <= start)
                return new SnapshotSpan(snapshot, Math.Min(Math.Max(start, 0), snapshot.Length), 0);
            return new SnapshotSpan(snapshot, start, Math.Min(end, snapshot.Length) - start);
        }

        private static bool SameSpans(List<ClassificationSpan> left, List<ClassificationSpan> right)
        {
            if (left == null || right == null) return ReferenceEquals(left, right);
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i].Span.Start != right[i].Span.Start) return false;
                if (left[i].Span.Length != right[i].Span.Length) return false;
            }
            return true;
        }

        private void OnCaretPositionChanged(object sender, CaretPositionChangedEventArgs e) => Schedule();

        private void SubscribeTheme()
        {
            if (themeSubscribed) return;
            themeSubscribed = true;
            try
            {
                VSColorTheme.ThemeChanged += OnThemeChanged;
            }
            catch (Exception)
            {
                // Regression tests construct the classifier without a shell.
            }
        }

        private void OnThemeChanged(ThemeChangedEventArgs e)
        {
            BraceMatchPalette.Invalidate();
            ApplyThemeColor();
        }

        /// <summary>
        /// The Colors settings page saved new colours.  The swatch is pushed into the view's
        /// format map again, and the pair is recomputed so switching the marker off clears it.
        /// </summary>
        private void OnColorSettingsChanged(object sender, EventArgs e)
        {
            try
            {
                if (disposed) return;
                Action apply = () =>
                {
                    BraceMatchPalette.Invalidate();
                    ApplyThemeColor();
                    lastVersion = -1;
                    lastCaret = -1;
                    ClearSpansWhenDisabled();
                    Schedule();
                };

                if (dispatcher.CheckAccess()) apply();
                else dispatcher.BeginInvoke(apply);
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("SQL Highlight", "The parenthesis colour could not be refreshed", ex);
            }
        }

        private void ApplyThemeColor()
        {
            if (disposed) return;

            try
            {
                if (formatMap == null)
                {
                    if (formatMapService == null || view == null) return;
                    formatMap = formatMapService.GetClassificationFormatMap(view);
                }
                if (formatMap == null) return;

                TextFormattingRunProperties properties = formatMap.GetTextProperties(classification);
                Brush brush = null;

                // A colour picked on the Colors settings page has priority over the editor's own
                // brace colour; switching the marker off paints nothing at all.
                if (!BraceMatchPalette.IsFeatureEnabled)
                {
                    brush = BraceMatchPalette.CreateTransparentBrush();
                }
                else if (BraceMatchPalette.TryGetCustomColor(out Color custom))
                {
                    var customBrush = new SolidColorBrush(custom);
                    customBrush.Freeze();
                    brush = customBrush;
                }
                else if (shellBraceType != null)
                {
                    try
                    {
                        TextFormattingRunProperties shell = formatMap.GetTextProperties(shellBraceType);
                        if (shell != null && IsVisible(shell.BackgroundBrush)) brush = shell.BackgroundBrush;
                    }
                    catch (Exception)
                    {
                        // The shell colour is a convenience; the palette is the fallback.
                    }
                }
                if (brush == null) brush = BraceMatchPalette.CreateBrush();

                var solidBrush = brush as SolidColorBrush;
                appliedColor = solidBrush == null ? (Color?)null : solidBrush.Color;

                formatMap.SetTextProperties(classification, properties.SetBackgroundBrush(brush));
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("SQL Highlight", "The brace-matching colour could not be applied", ex);
            }
        }

        /// <summary>True when the brush paints something other than the editor background.</summary>
        private bool IsVisible(Brush brush)
        {
            var solid = brush as SolidColorBrush;
            if (solid == null || solid.Color.A < 0x20) return false;

            // A brace colour that is the editor background paints nothing; using it would make
            // the feature silently do nothing on a custom theme.
            var wpfView = view as IWpfTextView;
            var background = wpfView == null ? null : wpfView.Background as SolidColorBrush;
            if (background == null) return true;

            Color marker = solid.Color;
            Color editor = background.Color;
            return Math.Abs(marker.R - editor.R) + Math.Abs(marker.G - editor.G) + Math.Abs(marker.B - editor.B) >= 48;
        }

        /// <summary>
        /// Drops the painted pair as soon as the marker is switched off, instead of waiting for the
        /// debounced re-analysis.
        /// </summary>
        private void ClearSpansWhenDisabled()
        {
            if (BraceMatchPalette.IsFeatureEnabled) return;
            if (spans == null || spans.Count == 0) return;

            ITextSnapshot snapshot = buffer.CurrentSnapshot;
            if (snapshot == null) return;

            SnapshotSpan changed = ChangedSpan(spanSnapshot, spans, snapshot, new List<ClassificationSpan>(2));
            spans = new List<ClassificationSpan>();
            spanSnapshot = snapshot;
            ClassificationChanged?.Invoke(this, new ClassificationChangedEventArgs(changed));
        }

        private void OnBufferChanged(object sender, TextContentChangedEventArgs e) => Schedule();

        private void OnViewClosed(object sender, EventArgs e)
        {
            if (view == null) return;
            view.Caret.PositionChanged -= OnCaretPositionChanged;
            view.Closed -= OnViewClosed;
            view = null;

            debounce.Stop();
            attach.Stop();
            attachRetryAfterUtc = DateTime.UtcNow + AttachBackoff;
            lastVersion = -1;
            lastCaret = -1;
            Interlocked.Increment(ref requestId);

            spans = new List<ClassificationSpan>();
            spanSnapshot = null;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Interlocked.Increment(ref requestId);
            if (themeSubscribed)
            {
                try { VSColorTheme.ThemeChanged -= OnThemeChanged; } catch (Exception) { }
                themeSubscribed = false;
            }
            formatMap = null;
            debounce.Stop();
            debounce.Tick -= OnDebounceTick;
            attach.Stop();
            attach.Tick -= OnAttachTick;
            buffer.Changed -= OnBufferChanged;
            ColorSettingsRuntime.Changed -= OnColorSettingsChanged;
            if (view != null)
            {
                view.Caret.PositionChanged -= OnCaretPositionChanged;
                view.Closed -= OnViewClosed;
                view = null;
            }
            spans = new List<ClassificationSpan>();
        }
    }
}
