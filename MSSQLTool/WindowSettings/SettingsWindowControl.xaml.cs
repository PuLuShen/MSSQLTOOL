namespace MSSQLTool
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Windows;
    using System.Windows.Controls;
    using System.Windows.Input;
    using System.Windows.Media;
    using System.Windows.Navigation;
    using System.Windows.Threading;
    using MSSQLTool.Analysis;
    using MSSQLTool.Completion;
    using MSSQLTool.Editor;
    using static MSSQLTool.MSSQLToolPackage;

    /// <summary>
    /// Interaction logic for SettingsWindowControl.
    /// </summary>
    public partial class SettingsWindowControl : UserControl
    {
        private const string FormatStatusSaved = "Saved";
        private const string FormatStatusUnsaved = "Unsaved changes";
        private const string FormatStatusClean = "No unsaved changes";

        private readonly ToolWindowThemeController _themeController;
        private bool updateResultSubscribed;
        private ObservableCollection<SettingsManager.ConnectionColorRule> _connectionColorRules;
        private SettingsManager.ConnectionColorRule _editingConnectionColorRule;
        private ObservableCollection<ColorSettingRow> _colorSettingRows;
        private readonly Dictionary<TabItem, Visibility> _defaultTabVisibilities = new Dictionary<TabItem, Visibility>();

        /// <summary>The formatting profile currently edited by the Code Format page.</summary>
        private FormatterOptions formatOptions = new FormatterOptions();

        /// <summary>Picture chosen on the Editor page: "builtin:name" or an absolute file path.</summary>
        private string editorBackgroundImage = SettingsManager.EditorBackgroundSettings.DefaultImage;
        private readonly Dictionary<Border, string> editorBackgroundTileFrames = new Dictionary<Border, string>();

        /// <summary>Localization keys of the built-in pictures, in tile order.</summary>
        private static readonly Dictionary<string, string> EditorBackgroundPresetLabels =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "sage-breeze", "Sage breeze (default)" },
                { "crimson-horizon", "Crimson horizon" },
                { "noir-gold", "Noir gold" },
                { "violet-starlight", "Violet starlight" },
                { "spark-notebook", "Spark notebook" },
                { "rose-dawn", "Rose dawn" }
            };
        private readonly DispatcherTimer formatPreviewTimer;
        private readonly DispatcherTimer formatSaveStatusTimer;

        /// <summary>Set while pushing model values into the controls, so the change handlers stay quiet.</summary>
        private bool suppressFormatEvents;

        private string tsqlFormatExample = @"while (1=0) 
begin 
select top 10
    c.CustomerID, getDate(),
    CASE WHEN o.TotalAmount > 1000 THEN 'High' ELSE 'Low' END AS OrderSize
FROM Customers c
JOIN Orders o ON c.CustomerID = o.CustomerID CROSS JOIN Regions r
WHERE c.IsActive = 1;

SELECT dbo.func(p.ProductID), p.ProductName FROM Products p; EXEC dbo.test @a = 0, @b = 1;
end
if 1=0 begin select 1; declare @a int, @b varchar(10) = ''
end
go
create procedure dbo.test @a int, @b int = 0
as select 1;
";
        /// <summary>
        /// Initializes a new instance of the <see cref="SettingsWindowControl"/> class.
        /// </summary>
        public SettingsWindowControl()
        {
            this.InitializeComponent();
            AnalysisRulesHost.Child = new MSSQLTool.Rendering.AnalysisRulesControl(showEditorOptions: false);

            _connectionColorRules = new ObservableCollection<SettingsManager.ConnectionColorRule>();
            ConnectionColorRulesListView.ItemsSource = _connectionColorRules;
            UpdateConnectionColorRuleButtons();
            SetConnectionColorRulesDirty(false);

            InitializeColorSettings();

            _themeController = new ToolWindowThemeController(this, ApplyThemeBrushResources);

            this.Loaded += UserControl_Loaded;
            this.Unloaded += UserControl_Unloaded;

            // The preview is refreshed with a short delay so typing in the threshold box does not
            // re-run the formatter on every keystroke.
            formatPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            formatPreviewTimer.Tick += (s, e) =>
            {
                formatPreviewTimer.Stop();
                UpdateFormattedQueryPreview();
            };

            // "Saved" is shown for a few seconds, then the page returns to its idle caption.
            formatSaveStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            formatSaveStatusTimer.Tick += (s, e) =>
            {
                formatSaveStatusTimer.Stop();
                SetFormatSaveStatus(FormatStatusClean);
            };

            // The source query box is part of the page markup, so its change notification is
            // hooked up here instead of in the XAML.
            SourceQueryPreview.TextChanged += (s, e) => ScheduleFormatPreviewUpdate();

            formatOptions = SettingsManager.GetFormatterOptions();
            SourceQueryPreview.Text = tsqlFormatExample;
            RefreshFormatUiFromOptions();
            UpdateFormattedQueryPreview();
        }

        private void UserControl_Loaded(object sender, System.Windows.RoutedEventArgs e)
        {
            SubscribeToUpdateResultChanges();
            LoadSavedSettings();
            InitializeRuntimeLog();
            InitializeLoggingModules();
        }

        private void UserControl_Unloaded(object sender, System.Windows.RoutedEventArgs e)
        {
            UnsubscribeFromUpdateResultChanges();
            RuntimeLog.Logged -= RuntimeLog_Logged;
            formatPreviewTimer?.Stop();
            formatSaveStatusTimer?.Stop();
        }

        private void SubscribeToUpdateResultChanges()
        {
            if (updateResultSubscribed)
            {
                return;
            }

            UpdateChecker.LastUpdateResultChanged += UpdateChecker_LastUpdateResultChanged;
            updateResultSubscribed = true;
        }

        private void UnsubscribeFromUpdateResultChanges()
        {
            if (!updateResultSubscribed)
            {
                return;
            }

            UpdateChecker.LastUpdateResultChanged -= UpdateChecker_LastUpdateResultChanged;
            updateResultSubscribed = false;
        }

        private void ApplyThemeBrushResources()
        {
            ToolWindowThemeResources.ApplySharedTheme(this);
        }

        private void Button_ApplyLanguage_Click(object sender, RoutedEventArgs e)
        {
            string language = UiLanguageSelector.SelectedValue as string;
            LocalizationManager.SetLanguage(language);
            LocalizationManager.Apply(this);
            ShellLocalization.Apply();
            PopulateToolMenuTable();
            LoadRecentCompletions();
            var previousRules = (MSSQLTool.Rendering.AnalysisRulesControl)AnalysisRulesHost.Child;
            var rules = new MSSQLTool.Rendering.AnalysisRulesControl(showEditorOptions: false);
            rules.LoadFrom(previousRules.Collect());
            AnalysisRulesHost.Child = rules;
            previousRules.Dispose();

            // The row captions are bound values, so they are translated by hand.
            if (_colorSettingRows != null)
            {
                foreach (ColorSettingRow row in _colorSettingRows) row.RaiseAll();
            }
        }

        private void LoadSavedSettings()
        {
            try
            {

                UiLanguageSelector.SelectedValue = SettingsManager.GetUiLanguage();
                PopulateToolMenuTable();

                var completionSettings = SettingsManager.GetSqlCompletionSettings();
                UseSqlCompletion.IsChecked = completionSettings.enabled;
                AutomaticSqlCompletion.IsChecked = completionSettings.automaticPopup;
                CompletionTrustServerCertificate.IsChecked = completionSettings.trustServerCertificate;
                CompletionSquareBrackets.IsChecked = completionSettings.useSquareBrackets;
                CompletionAutoRefreshMetadata.IsChecked = completionSettings.autoRefreshMetadata;
                CompletionPrefetchMetadata.IsChecked = completionSettings.prefetchMetadata;
                CompletionPersistMetadata.IsChecked = completionSettings.persistMetadataCache;
                CompletionValidateMinutes.Text = completionSettings.validateMetadataMinutes.ToString();
                CompletionCacheDatabases.Text = completionSettings.metadataCacheMaxDatabases.ToString();
                CompletionShowObjectDetails.IsChecked = completionSettings.showObjectDetails;
                CompletionPreferRecent.IsChecked = completionSettings.preferRecentlyUsed;
                LoadRecentCompletions();
                CompletionColumnPicker.IsChecked = completionSettings.enableColumnPicker;
                CompletionAutoAliases.IsChecked = completionSettings.autoAddAliases;
                CompletionAliasPrefixes.Text = completionSettings.aliasPrefixToIgnore;
                CompletionCustomAliases.Text = completionSettings.customAliases;
                CompletionJoinRules.Text = completionSettings.joinColumnRules;
            CompletionAdditionalKeywords.Text = completionSettings.additionalKeywords;
                CompletionDelay.Text = completionSettings.delayMilliseconds.ToString();
                CompletionMaximumItems.Text = completionSettings.maximumItems.ToString();
                CompletionCommitKey.SelectedIndex = Math.Max(0, Math.Min(2, (int)completionSettings.completionCommitKey));
                ResultsPanelAutoShow.IsChecked = completionSettings.resultsPanelAutoShow;

                // Code Analysis page: one settings object drives the squiggles and the hover tips.
                LoadAnalysisSettings();

                // Code Format page: the whole profile is loaded from a single FormatterOptions instance.
                formatOptions = SettingsManager.GetFormatterOptions();
                RefreshFormatUiFromOptions();
                SetFormatSaveStatus(FormatStatusClean);
                UpdateFormattedQueryPreview();

                OpenAiApiKey.Password = SettingsManager.GetOpenAiApiKey();

                EnableUpdateChecks.IsChecked = SettingsManager.GetEnableUpdateChecks();
                UpdateUpdateStatus();

                LoadConnectionColorRules();
                LoadColorSettings();

                RefreshStoragePage();
                LoadEditorBackgroundSettings();

            }
            catch (Exception ex)
            {
                _logger.Error(ex, "An exception occurred while loading settings");

                string msg = $"Error message: {ex.Message} \nInnerException: {ex.InnerException}";
                LocalizedMessageBox.Show(msg, "Error");
            }

        }

        private void Button_SaveSqlCompletion_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(CompletionDelay.Text, out int delay) || delay < 0 || delay > 1000
                || !int.TryParse(CompletionMaximumItems.Text, out int maximumItems) || maximumItems < 20 || maximumItems > 1000)
            {
                LocalizedMessageBox.Show("Popup delay must be between 0 and 1000 ms, and maximum matches between 20 and 1000.",
                    "SQL Completion", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!int.TryParse(CompletionValidateMinutes.Text, out int validateMinutes) || validateMinutes < 0 || validateMinutes > 1440
                || !int.TryParse(CompletionCacheDatabases.Text, out int cacheDatabases) || cacheDatabases < 1 || cacheDatabases > 12)
            {
                LocalizedMessageBox.Show("The schema check interval must be between 0 and 1440 minutes, and cached databases between 1 and 12.",
                    "SQL Completion", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var completionSettings = SettingsManager.GetSqlCompletionSettings();
            // Only changes that affect how metadata is loaded invalidate it. Saving an unrelated
            // option (popup delay, aliases) used to make the next suggestion reload the database.
            bool metadataLoadingChanged =
                completionSettings.trustServerCertificate != CompletionTrustServerCertificate.IsChecked.GetValueOrDefault()
                || completionSettings.persistMetadataCache != CompletionPersistMetadata.IsChecked.GetValueOrDefault()
                || completionSettings.metadataCacheMaxDatabases != cacheDatabases;
            completionSettings.enabled = UseSqlCompletion.IsChecked.GetValueOrDefault();
            completionSettings.automaticPopup = AutomaticSqlCompletion.IsChecked.GetValueOrDefault();
            completionSettings.trustServerCertificate = CompletionTrustServerCertificate.IsChecked.GetValueOrDefault();
            completionSettings.useSquareBrackets = CompletionSquareBrackets.IsChecked.GetValueOrDefault();
            completionSettings.autoRefreshMetadata = CompletionAutoRefreshMetadata.IsChecked.GetValueOrDefault();
            completionSettings.showObjectDetails = CompletionShowObjectDetails.IsChecked.GetValueOrDefault();
            completionSettings.enableColumnPicker = CompletionColumnPicker.IsChecked.GetValueOrDefault();
            completionSettings.autoAddAliases = CompletionAutoAliases.IsChecked.GetValueOrDefault();
            completionSettings.aliasPrefixToIgnore = CompletionAliasPrefixes.Text ?? string.Empty;
            completionSettings.customAliases = CompletionCustomAliases.Text ?? string.Empty;
            completionSettings.joinColumnRules = CompletionJoinRules.Text ?? string.Empty;
            completionSettings.additionalKeywords = CompletionAdditionalKeywords.Text ?? string.Empty;
            completionSettings.delayMilliseconds = delay;
            completionSettings.maximumItems = maximumItems;
            completionSettings.prefetchMetadata = CompletionPrefetchMetadata.IsChecked.GetValueOrDefault();
            completionSettings.persistMetadataCache = CompletionPersistMetadata.IsChecked.GetValueOrDefault();
            completionSettings.validateMetadataMinutes = validateMinutes;
            completionSettings.metadataCacheMaxDatabases = cacheDatabases;
            completionSettings.completionCommitKey = (SettingsManager.CompletionCommitKey)Math.Max(0, Math.Min(2, CompletionCommitKey.SelectedIndex));
            completionSettings.preferRecentlyUsed = CompletionPreferRecent.IsChecked.GetValueOrDefault();
            if (!SettingsManager.SaveSqlCompletionSettings(completionSettings))
            {
                LocalizedMessageBox.Show("The SQL completion setting could not be saved.",
                    "SQL Completion", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // Only a change that affects loading invalidates the cache; editing the popup delay or an
            // alias used to force a full database reload on the next keystroke.
            if (metadataLoadingChanged) Completion.SqlMetadataCache.InvalidateAll();

            SavedMessage();
        }


        private IReadOnlyList<CompletionUsageEntry> recentCompletions = Array.Empty<CompletionUsageEntry>();

        private void LoadRecentCompletions()
        {
            try
            {
                recentCompletions = CompletionUsageStore.Snapshot();
            }
            catch (Exception)
            {
                recentCompletions = Array.Empty<CompletionUsageEntry>();
            }

            PopulateRecentCompletionFilter(RecentCompletionKind, "All types", recentCompletions.Select(entry => entry.Kind));
            PopulateRecentCompletionFilter(RecentCompletionScope, "All scopes", recentCompletions.Select(entry => entry.Scope));
            RecentSuggestionColumn.Header = LocalizationManager.T("Suggestion");
            RecentKindColumn.Header = LocalizationManager.T("Type");
            RecentScopeColumn.Header = LocalizationManager.T("Scope");
            RecentCountColumn.Header = LocalizationManager.T("Uses");
            RecentTimeColumn.Header = LocalizationManager.T("Last used");
            RecentCompletionFilter_Changed(this, null);
        }

        private static void PopulateRecentCompletionFilter(ComboBox filter, string allLabel, IEnumerable<string> values)
        {
            string selected = (filter.SelectedItem as ComboBoxItem)?.Tag as string;
            filter.Items.Clear();
            filter.Items.Add(new ComboBoxItem { Content = LocalizationManager.T(allLabel) });
            int selectedIndex = 0;
            foreach (string value in values.Where(value => !string.IsNullOrWhiteSpace(value))
                         .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase))
            {
                int index = filter.Items.Add(new ComboBoxItem { Content = value, Tag = value });
                if (string.Equals(value, selected, StringComparison.OrdinalIgnoreCase)) selectedIndex = index;
            }
            filter.SelectedIndex = selectedIndex;
        }

        private void RecentCompletionFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (RecentCompletionStatus == null) return;
            string kind = (RecentCompletionKind.SelectedItem as ComboBoxItem)?.Tag as string;
            string scope = (RecentCompletionScope.SelectedItem as ComboBoxItem)?.Tag as string;
            string[] terms = RecentCompletionSearch.Text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            var matches = recentCompletions.Where(entry =>
                (kind == null || string.Equals(kind, entry.Kind, StringComparison.OrdinalIgnoreCase))
                && (scope == null || string.Equals(scope, entry.Scope, StringComparison.OrdinalIgnoreCase))
                && terms.All(term => ContainsRecentCompletionTerm(entry.Display, term)
                    || ContainsRecentCompletionTerm(entry.Kind, term) || ContainsRecentCompletionTerm(entry.Scope, term)));
            var sorted = RecentCompletionSort.SelectedIndex == 1
                ? matches.OrderByDescending(entry => entry.Count).ThenByDescending(entry => entry.LastUsedUtc)
                : matches.OrderByDescending(entry => entry.LastUsedUtc).ThenByDescending(entry => entry.Count);
            var rows = sorted.ToList();
            var previousSelection = CompletionRecentList.SelectedItem;
            CompletionRecentList.ItemsSource = rows;
            CompletionRecentList.SelectedItem = previousSelection;
            RecentCompletionStatus.Text = LocalizationManager.Format("{0} of {1} suggestions", rows.Count, recentCompletions.Count);
        }

        private static bool ContainsRecentCompletionTerm(string value, string term)
            => value?.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;

        private void ClearRecentCompletionFilters_Click(object sender, RoutedEventArgs e)
        {
            RecentCompletionSearch.Clear();
            RecentCompletionKind.SelectedIndex = 0;
            RecentCompletionScope.SelectedIndex = 0;
            RecentCompletionSort.SelectedIndex = 0;
        }

        private void Button_RemoveRecentCompletion_Click(object sender, RoutedEventArgs e)
        {
            if (CompletionRecentList.SelectedItem is CompletionUsageEntry entry)
            {
                CompletionUsageStore.Remove(entry.Scope, entry.Kind, entry.Display);
                LoadRecentCompletions();
            }
        }

        private void Button_ClearRecentCompletions_Click(object sender, RoutedEventArgs e)
        {
            if (LocalizedMessageBox.Show("Clear all suggestion history, including entries hidden by filters?",
                    "Recently used suggestions", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            CompletionUsageStore.Clear();
            LoadRecentCompletions();
        }

        private void Button_SaveResultsPanel_Click(object sender, RoutedEventArgs e)
        {
            var settings = SettingsManager.GetSqlCompletionSettings();
            settings.resultsPanelAutoShow = ResultsPanelAutoShow.IsChecked.GetValueOrDefault();
            if (!SettingsManager.SaveSqlCompletionSettings(settings))
            {
                LocalizedMessageBox.Show("The result panel setting could not be saved.",
                    "Result panel", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            SavedMessage();
        }

        private void LoadAnalysisSettings()
        {
            AnalysisSettings settings = SettingsManager.GetAnalysisSettings();
            AnalysisEnabled.IsChecked = settings.enabled;
            AnalysisSquiggles.IsChecked = settings.showSquiggles;
            AnalysisInfoSquiggles.IsChecked = settings.showInfoSquiggles;
            AnalysisHover.IsChecked = settings.showHover;
            ((MSSQLTool.Rendering.AnalysisRulesControl)AnalysisRulesHost.Child).LoadFrom(settings);
            UpdateAnalysisDependencies();
        }

        private void UpdateAnalysisDependencies()
        {
            bool on = AnalysisEnabled.IsChecked.GetValueOrDefault(true);
            bool squiggles = AnalysisSquiggles.IsChecked.GetValueOrDefault(true);
            AnalysisSquiggles.IsEnabled = on;
            AnalysisInfoSquiggles.IsEnabled = on && squiggles;
            AnalysisHover.IsEnabled = on;
        }

        private void AnalysisFlag_Changed(object sender, RoutedEventArgs e) => UpdateAnalysisDependencies();

        private void Button_SaveAnalysisSettings_Click(object sender, RoutedEventArgs e)
        {
            AnalysisSettings settings = ((MSSQLTool.Rendering.AnalysisRulesControl)AnalysisRulesHost.Child).Collect();
            settings.enabled = AnalysisEnabled.IsChecked.GetValueOrDefault(true);
            settings.showSquiggles = AnalysisSquiggles.IsChecked.GetValueOrDefault(true);
            settings.showInfoSquiggles = AnalysisInfoSquiggles.IsChecked.GetValueOrDefault();
            settings.showHover = AnalysisHover.IsChecked.GetValueOrDefault(true);

            if (!SettingsManager.SaveAnalysisSettings(settings))
            {
                LocalizedMessageBox.Show("The code analysis settings could not be saved.",
                    "Code Analysis", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            SavedMessage();
        }


        private void RestoreAnalysisDefaults()
        {
            var defaults = new AnalysisSettings();
            SettingsManager.SaveAnalysisSettings(defaults);
            LoadAnalysisSettings();
        }


        private void LoadEditorBackgroundSettings()
        {
            SettingsManager.EditorBackgroundSettings settings = SettingsManager.GetEditorBackgroundSettings();

            BuildEditorBackgroundPresetTiles();

            EditorBackgroundEnabled.IsChecked = settings.enabled;
            int transparency = EditorBackgroundRules.OpacityToTransparency(settings.opacityPercent);
            EditorBackgroundTransparency.Value = transparency;
            EditorBackgroundTransparencyText.Text = transparency.ToString() + "%";
            EditorBackgroundDimOnDark.IsChecked = settings.dimOnDarkTheme;
            EditorBackgroundBackdrop.IsChecked = settings.useBackdrop;
            SelectEditorBackgroundFit(settings.fit);
            SelectEditorBackgroundPreset(settings.image);
            RefreshEditorBackgroundPreview();
        }

        private void SelectEditorBackgroundFit(string fit)
        {
            string wanted = SettingsManager.EditorBackgroundSettings.NormalizeFit(fit);
            foreach (object item in EditorBackgroundFit.Items)
            {
                var comboItem = item as ComboBoxItem;
                if (comboItem != null && string.Equals(Convert.ToString(comboItem.Tag), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    EditorBackgroundFit.SelectedItem = comboItem;
                    return;
                }
            }

            if (EditorBackgroundFit.Items.Count > 0) EditorBackgroundFit.SelectedIndex = 0;
        }

        /// <summary>
        /// Builds one clickable thumbnail per bundled picture.  Rebuilt on every load so a language
        /// switch is picked up and the tiles never drift from <see cref="EditorBackgroundRules.BuiltInImages"/>.
        /// </summary>
        private void BuildEditorBackgroundPresetTiles()
        {
            if (EditorBackgroundPresetPanel == null) return;

            EditorBackgroundPresetPanel.Children.Clear();
            editorBackgroundTileFrames.Clear();

            Brush normalBorder = TryFindResource("ToolThemeBorderBrush") as Brush ?? SystemColors.ControlBrush;

            foreach (string name in EditorBackgroundRules.BuiltInImages)
            {
                string tag = SettingsManager.EditorBackgroundSettings.BuiltInPrefix + name;
                string key;
                string label = EditorBackgroundPresetLabels.TryGetValue(name, out key) ? LocalizationManager.T(key) : name;

                var frame = new Border
                {
                    Width = 158,
                    Height = 89,
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1),
                    BorderBrush = normalBorder,
                    ClipToBounds = true,
                    SnapsToDevicePixels = true,
                    Child = new Image
                    {
                        Source = EditorBackground.LoadThumbnail(tag, 320),
                        Stretch = Stretch.UniformToFill
                    }
                };

                var caption = new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    MaxWidth = 158,
                    Margin = new Thickness(0, 3, 0, 0),
                    Opacity = 0.85,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };

                var tile = new Border
                {
                    Tag = tag,
                    Margin = new Thickness(0, 0, 10, 10),
                    Padding = new Thickness(3),
                    Background = Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    ToolTip = label,
                    Child = new StackPanel { Children = { frame, caption } }
                };
                tile.MouseLeftButtonUp += EditorBackgroundTile_Click;

                editorBackgroundTileFrames[frame] = tag;
                EditorBackgroundPresetPanel.Children.Add(tile);
            }

            UpdateEditorBackgroundSelection();
        }

        private void UpdateEditorBackgroundSelection()
        {
            Brush accent = TryFindResource("ToolThemeAccentBrush") as Brush ?? SystemColors.HighlightBrush;
            Brush normal = TryFindResource("ToolThemeBorderBrush") as Brush ?? SystemColors.ControlBrush;

            foreach (KeyValuePair<Border, string> pair in editorBackgroundTileFrames)
            {
                bool selected = string.Equals(pair.Value, editorBackgroundImage, StringComparison.OrdinalIgnoreCase);
                pair.Key.BorderBrush = selected ? accent : normal;
                pair.Key.BorderThickness = new Thickness(selected ? 2 : 1);
            }
        }

        private void EditorBackgroundTile_Click(object sender, MouseButtonEventArgs e)
        {
            var element = sender as FrameworkElement;
            string tag = element == null ? null : Convert.ToString(element.Tag);
            if (string.IsNullOrEmpty(tag)) return;

            editorBackgroundImage = tag;
            EditorBackgroundEnabled.IsChecked = true;
            UpdateEditorBackgroundSelection();
            UpdateEditorBackgroundPathText();
            RefreshEditorBackgroundPreview();
        }

        private void SelectEditorBackgroundPreset(string image)
        {
            editorBackgroundImage = string.IsNullOrWhiteSpace(image)
                ? SettingsManager.EditorBackgroundSettings.DefaultImage
                : image.Trim();

            UpdateEditorBackgroundSelection();
            UpdateEditorBackgroundPathText();
        }

        private static void SelectComboTag(ComboBox box, string tag)
        {
            if (box == null) return;
            foreach (object item in box.Items)
            {
                var comboItem = item as ComboBoxItem;
                if (comboItem != null && string.Equals(Convert.ToString(comboItem.Tag), tag, StringComparison.OrdinalIgnoreCase))
                {
                    box.SelectedItem = comboItem;
                    return;
                }
            }
        }

        private static string SelectedComboTag(ComboBox box, string fallback)
        {
            var item = box == null ? null : box.SelectedItem as ComboBoxItem;
            string tag = item == null ? null : Convert.ToString(item.Tag);
            return string.IsNullOrEmpty(tag) ? fallback : tag;
        }

        private void UpdateEditorBackgroundPathText()
        {
            bool builtIn = editorBackgroundImage.StartsWith(
                SettingsManager.EditorBackgroundSettings.BuiltInPrefix, StringComparison.OrdinalIgnoreCase);
            EditorBackgroundPath.Text = builtIn ? string.Empty : editorBackgroundImage;
        }

        private void RefreshEditorBackgroundPreview()
        {
            try
            {
                EditorBackgroundPreview.Source = EditorBackground.LoadThumbnail(editorBackgroundImage, 800);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Could not preview the editor background image.");
            }

            EditorBackgroundTransparencyText.Text = ((int)Math.Round(EditorBackgroundTransparency.Value)).ToString() + "%";
        }

        private void EditorBackgroundFit_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RefreshEditorBackgroundPreview();
        }

        private void EditorBackgroundTransparency_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (EditorBackgroundTransparencyText != null)
                EditorBackgroundTransparencyText.Text = ((int)Math.Round(EditorBackgroundTransparency.Value)).ToString() + "%";
        }

        private void EditorBackgroundPreviewOption_Changed(object sender, RoutedEventArgs e)
        {
            RefreshEditorBackgroundPreview();
        }

        private void Button_ChooseEditorBackground_Click(object sender, RoutedEventArgs e)
        {
            ChooseEditorBackgroundFile();
        }

        private void ChooseEditorBackgroundFile()
        {
            string previous = editorBackgroundImage;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = LocalizationManager.T("Choose a background picture"),
                Filter = "Pictures (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|All files (*.*)|*.*",
                CheckFileExists = true
            };

            if (dialog.ShowDialog() != true)
            {
                SelectEditorBackgroundPreset(previous);
                RefreshEditorBackgroundPreview();
                return;
            }

            editorBackgroundImage = dialog.FileName;
            EditorBackgroundEnabled.IsChecked = true;
            SelectEditorBackgroundPreset(editorBackgroundImage);
            UpdateEditorBackgroundPathText();
            RefreshEditorBackgroundPreview();
        }

        private void Button_ClearEditorBackground_Click(object sender, RoutedEventArgs e)
        {
            editorBackgroundImage = SettingsManager.EditorBackgroundSettings.DefaultImage;
            SelectEditorBackgroundPreset(editorBackgroundImage);
            EditorBackgroundEnabled.IsChecked = false;
            RefreshEditorBackgroundPreview();
        }

        private void Button_SaveEditorBackground_Click(object sender, RoutedEventArgs e)
        {
            SettingsManager.EditorBackgroundSettings settings = SettingsManager.GetEditorBackgroundSettings();
            settings.enabled = EditorBackgroundEnabled.IsChecked.GetValueOrDefault();
            settings.image = editorBackgroundImage;
            settings.opacityPercent = EditorBackgroundRules.TransparencyToOpacity((int)Math.Round(EditorBackgroundTransparency.Value));
            settings.fit = SelectedComboTag(EditorBackgroundFit, "UniformToFill");
            settings.dimOnDarkTheme = EditorBackgroundDimOnDark.IsChecked.GetValueOrDefault();
            settings.useBackdrop = EditorBackgroundBackdrop.IsChecked.GetValueOrDefault();

            if (!SettingsManager.SaveEditorBackgroundSettings(settings))
            {
                LocalizedMessageBox.Show("The editor background setting could not be saved.", "Editor",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // The same path may now hold a different picture; drop the decoded copy and repaint.
            EditorBackground.ClearImageCache();
            EditorBackground.RefreshAll();
            SavedMessage();
        }

        private void Button_DefaultEditorBackground_Click(object sender, RoutedEventArgs e)
        {
            var defaults = new SettingsManager.EditorBackgroundSettings();
            defaults.Normalize();

            if (!SettingsManager.SaveEditorBackgroundSettings(defaults))
            {
                LocalizedMessageBox.Show("The editor background setting could not be saved.", "Editor",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            EditorBackground.ClearImageCache();
            EditorBackground.RefreshAll();
            LoadEditorBackgroundSettings();
            SavedMessage();
        }

        private void SavedMessage()
        {
            LocalizedMessageBox.Show(
                string.Format(System.Globalization.CultureInfo.CurrentUICulture, "The change has been saved", this.ToString()),
                "Setting saved");
        }

        private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            FilterSettingsTabs();
        }

        private void FilterSettingsTabs()
        {
            if (SettingsTabs == null)
            {
                return;
            }

            string filter = (SettingsSearchBox.Text ?? string.Empty).Trim();
            TabItem firstVisible = null;
            TabItem selected = SettingsTabs.SelectedItem as TabItem;

            foreach (object item in SettingsTabs.Items)
            {
                if (!(item is TabItem tab))
                {
                    continue;
                }

                if (!_defaultTabVisibilities.ContainsKey(tab))
                {
                    _defaultTabVisibilities[tab] = tab.Visibility;
                }

                bool matches = filter.Length == 0
                    || (tab.Header as string)?.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
                    || (tab.Tag as string)?.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

                tab.Visibility = matches && _defaultTabVisibilities[tab] == Visibility.Visible
                    ? Visibility.Visible
                    : Visibility.Collapsed;

                if (tab.Visibility == Visibility.Visible && firstVisible == null)
                {
                    firstVisible = tab;
                }
            }

            if (selected != null && selected.Visibility != Visibility.Visible && firstVisible != null)
            {
                SettingsTabs.SelectedItem = firstVisible;
            }
        }

        private void QuerySessionRecoveryContent_Loaded(object sender, RoutedEventArgs e)
        {
            QuerySessionRecoveryContent.Content = QueryTabSessionService.CreateRecoverySettings();
        }

        private void Button_RestoreDefaults_Click(object sender, RoutedEventArgs e)
        {
            if (!(SettingsTabs.SelectedItem is TabItem selectedTab))
            {
                return;
            }

            // The tab header is the page identifier; the optional Tag is honoured as well so a
            // page may override the header it is matched by.
            string page = (selectedTab.Tag as string) ?? (selectedTab.Header as string);
            switch (page)
            {
                case "SQL Completion":
                    RestoreSqlCompletionDefaults();
                    break;
                case "Code Format":
                    RestoreCodeFormatDefaults();
                    break;
                case "Code Analysis":
                    RestoreAnalysisDefaults();
                    break;
                case "Colors":
                    RestoreColorSettingsDefaults();
                    break;
                default:
                    LocalizedMessageBox.Show("Default values are not available for this page.",
                        "Restore defaults", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
            }

            SavedMessage();
        }

        private void RestoreSqlCompletionDefaults()
        {
            var defaults = new SettingsManager.SqlCompletionSettings();
            UseSqlCompletion.IsChecked = defaults.enabled;
            AutomaticSqlCompletion.IsChecked = defaults.automaticPopup;
            CompletionTrustServerCertificate.IsChecked = defaults.trustServerCertificate;
            CompletionSquareBrackets.IsChecked = defaults.useSquareBrackets;
            CompletionAutoRefreshMetadata.IsChecked = defaults.autoRefreshMetadata;
            CompletionPrefetchMetadata.IsChecked = defaults.prefetchMetadata;
            CompletionPersistMetadata.IsChecked = defaults.persistMetadataCache;
            CompletionValidateMinutes.Text = defaults.validateMetadataMinutes.ToString();
            CompletionCacheDatabases.Text = defaults.metadataCacheMaxDatabases.ToString();
            CompletionShowObjectDetails.IsChecked = defaults.showObjectDetails;
            CompletionColumnPicker.IsChecked = defaults.enableColumnPicker;
            CompletionAutoAliases.IsChecked = defaults.autoAddAliases;
            CompletionAliasPrefixes.Text = defaults.aliasPrefixToIgnore;
            CompletionCustomAliases.Text = defaults.customAliases;
            CompletionJoinRules.Text = defaults.joinColumnRules;
            CompletionDelay.Text = defaults.delayMilliseconds.ToString();
            CompletionMaximumItems.Text = defaults.maximumItems.ToString();
            CompletionCommitKey.SelectedIndex = (int)defaults.completionCommitKey;
            CompletionPreferRecent.IsChecked = defaults.preferRecentlyUsed;
            ResultsPanelAutoShow.IsChecked = defaults.resultsPanelAutoShow;
            SettingsManager.SaveSqlCompletionSettings(defaults);
            Completion.SqlMetadataCache.InvalidateAll();
        }

        private void RestoreCodeFormatDefaults()
        {
            formatOptions.ApplyPreset(FormatPreset.Standard);
            RefreshFormatUiFromOptions();
            UpdateFormattedQueryPreview();
            SettingsManager.SaveFormatterOptions(formatOptions);
            SetFormatSaveStatus(FormatStatusClean);
        }

        private void buttonWikiPage_Click(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }

        private void button_SaveUpdateSettings_Click(object sender, RoutedEventArgs e)
        {
            SettingsManager.SaveEnableUpdateChecks(EnableUpdateChecks.IsChecked.GetValueOrDefault(true));
            SavedMessage();
        }

        private void button_CheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            UpdateChecker.CheckNow(MSSQLToolPackage.PackageInstance, ignoreSettings: true);
            UpdateUpdateStatus();
        }

        /// <summary>
        /// Schedules the install for the moment SSMS closes.  Without this the user had to find the
        /// InfoBar action, so downloading from this page looked like it should install by itself.
        /// </summary>
        private void button_UpdateOnClose_Click(object sender, RoutedEventArgs e)
        {
            UpdateChecker.ArmDeferredUpdate();
            UpdateUpdateStatus();
        }

        private void UpdateChecker_LastUpdateResultChanged()
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(UpdateUpdateStatus));
            }
            catch
            {
            }
        }

        private void UpdateUpdateStatus()
        {
            if (UpdateCheckStatus != null)
            {
                UpdateCheckStatus.Text = UpdateChecker.LastUpdateResult;
            }

            // The download reports its own progress; a bar next to the status text shows how far it is.
            if (UpdateProgressBar != null)
            {
                UpdateChecker.DownloadProgress progress = UpdateChecker.CurrentDownloadProgress;
                bool active = progress != null && progress.IsActive;
                UpdateProgressBar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                if (!active)
                {
                    UpdateProgressBar.IsIndeterminate = false;
                    UpdateProgressBar.Value = 0;
                }
                else if (progress.Percent >= 0)
                {
                    UpdateProgressBar.IsIndeterminate = false;
                    UpdateProgressBar.Value = progress.Percent;
                }
                else
                {
                    // No Content-Length: keep the bar moving instead of pretending to know.
                    UpdateProgressBar.IsIndeterminate = true;
                }
            }

            // The page answers "which version am I on, and is there a newer one?" before any check.
            if (CurrentVersionText != null)
            {
                CurrentVersionText.Text = UpdateChecker.FormatVersion(UpdateChecker.GetCurrentVersion());
            }

            // The close-time install can also be scheduled from here, so it is offered right next to
            // the download it belongs to.
            if (button_UpdateOnClose != null)
            {
                bool armed = UpdateChecker.IsDeferredUpdateArmed;
                button_UpdateOnClose.IsEnabled = !armed && UpdateChecker.IsUpdateAvailable;
            }

            if (LatestVersionPanel != null && LatestVersionText != null)
            {
                Version latest = UpdateChecker.LastLatestVersion;
                LatestVersionText.Text = latest == null ? string.Empty : UpdateChecker.FormatVersion(latest);
                LatestVersionPanel.Visibility = latest == null ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void Hyperlink_RequestNavigateFormatQueryWiki(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }

        private void Button_SaveOpenAi_Click(object sender, RoutedEventArgs e)
        {
            SettingsManager.SaveOpenAiApiKey(OpenAiApiKey.Password);

            SavedMessage();
        }

        private void Button_ShowCompletionCacheStatus_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                IReadOnlyList<MetadataCacheDiagnostic> entries = Completion.SqlMetadataCache.GetDiagnostics();
                CompletionCacheDiagnostics.Text = MetadataDiagnosticsFormatter.Format(entries, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                CompletionCacheDiagnostics.Text = "Cache status unavailable: " + ex.Message;
            }
        }

        private async void Button_RefreshCompletionMetadata_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null) button.IsEnabled = false;
            try
            {
                var connection = ScriptFactoryAccess.GetCurrentOrLastConnectionInfo();
                if (connection == null || string.IsNullOrWhiteSpace(connection.FullConnectionString))
                    throw new InvalidOperationException("Open a connected SQL editor before refreshing metadata.");
                var snapshot = await Completion.SqlMetadataCache.RefreshAsync(connection, System.Threading.CancellationToken.None);
                string detail = snapshot.StatusText + Environment.NewLine
                    + $"Objects: {snapshot.Objects.Count}; procedures: {snapshot.Objects.Count(x => x.Kind == Completion.CompletionItemKind.Procedure)}; tables/views: {snapshot.Objects.Count(x => x.Kind == Completion.CompletionItemKind.Table || x.Kind == Completion.CompletionItemKind.View)}";
                if (!string.IsNullOrWhiteSpace(snapshot.ErrorMessage)) detail += Environment.NewLine + snapshot.ErrorMessage;
                CompletionMetadataStatus.Text = detail;
                LocalizedMessageBox.Show(detail, "SQL Completion Metadata");
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("SQL Completion Metadata", "Manual refresh failed", ex);
                CompletionMetadataStatus.Text = "Refresh failed: " + UnwrapExceptionMessage(ex);
                LocalizedMessageBox.Show("Refresh failed: " + UnwrapExceptionMessage(ex), "SQL Completion Metadata");
            }
            finally { if (button != null) button.IsEnabled = true; }
        }

        private static string UnwrapExceptionMessage(Exception exception)
        {
            Exception current = exception;
            while (current?.InnerException != null) current = current.InnerException;
            return current?.Message ?? string.Empty;
        }

        // ---------------------------------------------------------------- Storage page

        /// <summary>Shows where the extension currently keeps its data and configuration.</summary>
        private void RefreshStoragePage()
        {
            AppPathResolution resolution = AppPaths.Resolution;
            DataFolderPath.Text = resolution.Root;
            DataFolderStorage.Text = DescribeStorage(resolution);
            DataFolderStatus.Text = resolution.UnavailableReason ?? string.Empty;
            DataFolderStatus.Visibility = string.IsNullOrEmpty(resolution.UnavailableReason)
                ? Visibility.Collapsed : Visibility.Visible;

            var report = new StringBuilder();
            foreach (KeyValuePair<string, string> location in AppPaths.DescribeLocations())
                report.AppendLine(LocalizationManager.T(location.Key) + ": " + location.Value);
            DataFolderLocations.Text = report.ToString().TrimEnd();
        }

        private static string DescribeStorage(AppPathResolution resolution)
        {
            string source = resolution.Source == AppPaths.SourceEnvironment
                ? LocalizationManager.T("set by the MSSQLTOOL_DATA_ROOT environment variable")
                : resolution.Source == AppPaths.SourceSettings
                    ? LocalizationManager.T("chosen in this window")
                    : LocalizationManager.T("the default location");

            string store = SettingsStore.IsFileBacked
                ? LocalizationManager.T("Settings are written to settings.json in this folder and mirrored into the Windows registry.")
                : LocalizationManager.T("Settings are kept in the Windows registry.");

            return LocalizationManager.Format("Location: {0}. {1}", source, store);
        }

        private void Button_BrowseDataFolder_Click(object sender, RoutedEventArgs e)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
            {
                dialog.Description = LocalizationManager.T("Select the folder MSSQL Tool should keep its data in");
                dialog.ShowNewFolderButton = true;
                try { dialog.SelectedPath = AppPaths.Root; } catch { }
                if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                ApplyDataFolder(dialog.SelectedPath);
            }
        }

        private void Button_OpenDataFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Root);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + AppPaths.Root + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LocalizedMessageBox.Show(LocalizationManager.Format("The folder could not be opened: {0}", ex.Message),
                    "Storage", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Button_ResetDataFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!AppPaths.IsCustomRoot)
            {
                RefreshStoragePage();
                return;
            }

            MessageBoxResult answer = LocalizedMessageBox.Show(
                LocalizationManager.T("Use the default data folder again? The files in the current folder are kept."),
                "Storage", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;

            string previousRoot = AppPaths.Root;
            AppPaths.ClearDataRoot();
            ReloadAfterDataFolderChange();
            RefreshStoragePage();

            LocalizedMessageBox.Show(
                LocalizationManager.Format("The default folder is used again: {0}", AppPaths.Root)
                    + Environment.NewLine + Environment.NewLine
                    + LocalizationManager.Format("The files in the previous folder were left untouched: {0}", previousRoot),
                "Storage", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>Points the extension at another folder, copying the existing data on request.</summary>
        private void ApplyDataFolder(string folder)
        {
            string normalized = AppPaths.Normalize(folder);
            if (normalized == null)
            {
                LocalizedMessageBox.Show(LocalizationManager.T("Enter a valid absolute folder path, for example D:\\MSSQLToolData."),
                    "Storage", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.Equals(normalized, AppPaths.Root, StringComparison.OrdinalIgnoreCase))
            {
                RefreshStoragePage();
                return;
            }

            string previousRoot = AppPaths.Root;
            string error;
            if (!AppPaths.TrySetDataRoot(normalized, out error))
            {
                LocalizedMessageBox.Show(error, "Storage", MessageBoxButton.OK, MessageBoxImage.Error);
                RefreshStoragePage();
                return;
            }

            string copied = string.Empty;
            if (DataFolderMoveExisting.IsChecked == true)
            {
                try
                {
                    copied = DataFolderMigration.CopyData(previousRoot, AppPaths.Root);
                }
                catch (Exception ex)
                {
                    copied = LocalizationManager.Format("Existing data could not be copied: {0}", ex.Message);
                }
            }

            ReloadAfterDataFolderChange();
            LoadSavedSettings();
            RefreshStoragePage();

            var message = new StringBuilder();
            message.AppendLine(LocalizationManager.Format("Data folder: {0}", AppPaths.Root));
            if (!string.IsNullOrWhiteSpace(copied))
            {
                message.AppendLine();
                message.AppendLine(copied);
            }

            message.AppendLine();
            message.AppendLine(LocalizationManager.T("The log file follows after the next SSMS start; everything else uses the new folder immediately."));

            LocalizedMessageBox.Show(message.ToString(), "Storage", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>
        /// Drops the in-memory copies of everything that is read from the data folder, so the new
        /// location takes effect without restarting SSMS.
        /// </summary>
        private static void ReloadAfterDataFolderChange()
        {
            SettingsManager.InvalidateSettingsCache();
            SnippetService.ReloadSnippets();
            QueryHistorySqliteStore.ResetForDataFolderChange();
            LoggingSetup.Apply(AppPaths.LogsFolder);

            // Templates follow the data folder unless the user picked one, so the library has to
            // re-point its folder and its file watcher.
            try { QueryTemplateLibrary.Instance.Initialize(); }
            catch (Exception ex) { FeatureDiagnostics.Report("Storage", "The query template library could not be reloaded", ex); }
        }

        private void Button_RefreshDiagnostics_Click(object sender, RoutedEventArgs e) => RefreshDiagnostics();

        private void Button_CopyDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            RefreshDiagnostics();
            if (!string.IsNullOrWhiteSpace(DiagnosticsText.Text)) Clipboard.SetText(DiagnosticsText.Text);
        }

        private void RefreshDiagnostics()
        {
            var report = new StringBuilder();
            report.AppendLine("MSSQL Tool diagnostics");
            report.AppendLine("Assembly: " + typeof(SettingsWindowControl).Assembly.GetName().Version);
            var connection = ScriptFactoryAccess.GetCurrentOrLastConnectionInfo();
            // Support reports leave the machine: mask the server, instance, database and login.
            report.AppendLine("Connection: " + LogRedaction.Redact(connection?.DisplayName ?? "<none>"));
            report.AppendLine("Storage: " + AppPaths.RootSource + " | " + AppPaths.Root
                + " | settings store: " + (SettingsStore.IsFileBacked ? "file" : "registry"));
            if (!string.IsNullOrEmpty(AppPaths.UnavailableReason))
                report.AppendLine("Storage warning: " + AppPaths.UnavailableReason);
            foreach (KeyValuePair<string, string> location in AppPaths.DescribeLocations())
                report.AppendLine("  " + location.Key + ": " + location.Value);
            foreach (FeatureDiagnostic item in FeatureDiagnostics.Snapshot())
                report.AppendLine($"{item.TimestampUtc:u} [{item.Feature}] {item.Message}{(item.Detail == null ? string.Empty : " | " + item.Detail)}");
            DiagnosticsText.Text = report.ToString();
        }

        // ------------------------------------------------------------------
        // Test mode: the switch lives on the Diagnostics page, is remembered with
        // the SQL completion settings and is applied immediately.  While it is on
        // the extension records runtime diagnostics (completion scope, metadata
        // load, timing, popup decisions) and this page shows them as they arrive.
        // ------------------------------------------------------------------
        // ------------------------------------------------------------------
        // Log modules: one switch per feature, applied the moment it is
        // clicked and remembered with the other settings, so a test session can
        // capture only the module under investigation.  All switches default to
        // on, which is exactly the log an earlier version wrote.
        // ------------------------------------------------------------------
        private CheckBox[] logModuleCheckBoxes;
        private bool logModulesInitializing;

        private void InitializeLoggingModules()
        {
            logModuleCheckBoxes = new[]
            {
                LogModuleCompletion, LogModuleQueryTextHistory, LogModuleExecutionHistory,
                LogModuleMetadataCache, LogModuleResultGrid, LogModuleQueryTemplates,
                LogModuleHighlight, LogModuleGeneral
            };

            bool[] values;
            try { values = SettingsManager.GetLoggingSettings().ToArray(); }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                values = new[] { true, true, true, true, true, true, true, true, true };
            }

            logModulesInitializing = true;
            try
            {
                // ToArray() is in enum order: General first, so map by name instead of index.
                for (int index = 0; index < logModuleCheckBoxes.Length; index++)
                {
                    LogModule module = ModuleOfCheckBox(logModuleCheckBoxes[index]);
                    logModuleCheckBoxes[index].IsChecked = values[(int)module];
                }
            }
            finally { logModulesInitializing = false; }

            UpdateLogModulesStatus();
        }

        /// <summary>Enum order, not the visual order: General is last on screen.</summary>
        private static LogModule ModuleOfCheckBox(CheckBox box)
        {
            if (box == null) return LogModule.General;
            switch (box.Name)
            {
                case "LogModuleCompletion": return LogModule.Completion;
                case "LogModuleQueryTextHistory": return LogModule.QueryTextHistory;
                case "LogModuleExecutionHistory": return LogModule.ExecutionHistory;
                case "LogModuleMetadataCache": return LogModule.MetadataCache;
                case "LogModuleResultGrid": return LogModule.ResultGrid;
                case "LogModuleQueryTemplates": return LogModule.QueryTemplates;
                case "LogModuleHighlight": return LogModule.Highlight;
                default: return LogModule.General;
            }
        }

        private void LogModuleCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (logModulesInitializing) return;
            SaveLoggingModules();
        }

        private void Button_AllLogModules_Click(object sender, RoutedEventArgs e) => SetAllLogModules(true);

        private void Button_NoLogModules_Click(object sender, RoutedEventArgs e) => SetAllLogModules(false);

        private void SetAllLogModules(bool enabled)
        {
            if (logModuleCheckBoxes == null) return;
            logModulesInitializing = true;
            try
            {
                foreach (CheckBox box in logModuleCheckBoxes) box.IsChecked = enabled;
            }
            finally { logModulesInitializing = false; }
            SaveLoggingModules();
        }

        private void SaveLoggingModules()
        {
            try
            {
                var settings = new SettingsManager.LoggingSettings();
                foreach (CheckBox box in logModuleCheckBoxes ?? new CheckBox[0])
                {
                    settings.Set((int)ModuleOfCheckBox(box), box.IsChecked.GetValueOrDefault());
                }

                // SaveLoggingSettings applies the mask as well, so the change is live.
                SettingsManager.SaveLoggingSettings(settings);
            }
            catch (Exception ex)
            {
                RuntimeLog.Error("SETTINGS", "log modules could not be saved", ex);
            }

            UpdateLogModulesStatus();
            try
            {
                if (RuntimeLog.Enabled) RuntimeLog.Write("SETTINGS", "log modules mask=" + ModuleLogSettings.CurrentMask);
            }
            catch (Exception) { }
        }

        private void UpdateLogModulesStatus()
        {
            try
            {
                if (logModuleCheckBoxes == null) return;
                int enabled = logModuleCheckBoxes.Count(box => box.IsChecked.GetValueOrDefault());
                LogModulesStatus.Text = LocalizationManager.Format("recording {0} of {1} modules",
                    enabled, logModuleCheckBoxes.Length);
            }
            catch (Exception) { }
        }

        private bool runtimeLogInitializing;

        private void InitializeRuntimeLog()
        {
            runtimeLogInitializing = true;
            try
            {
                TestModeCheckBox.IsChecked = RuntimeLog.Enabled;
                DetailedCompletionCheckBox.IsChecked = RuntimeLog.Detailed;
                CompletionFocusCheckBox.IsChecked = RuntimeLog.CompletionFocus;
                // The detailed switch has no effect without test mode, so it stays disabled
                // until test mode is on instead of looking active and writing nothing.
                DetailedCompletionCheckBox.IsEnabled = RuntimeLog.Enabled;
                CompletionFocusCheckBox.IsEnabled = RuntimeLog.Enabled;
            }
            finally { runtimeLogInitializing = false; }

            RuntimeLog.Logged -= RuntimeLog_Logged;
            RuntimeLog.Logged += RuntimeLog_Logged;
            RuntimeLogText.Text = RuntimeLog.FormatAll();
            UpdateRuntimeLogStatus();
            ScrollRuntimeLogToEnd();
        }

        private void TestModeCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (runtimeLogInitializing) return;
            bool enabled = TestModeCheckBox.IsChecked.GetValueOrDefault();
            RuntimeLog.Enabled = enabled;
            try
            {
                var completionSettings = SettingsManager.GetSqlCompletionSettings();
                if (completionSettings.testMode != enabled)
                {
                    completionSettings.testMode = enabled;
                    SettingsManager.SaveSqlCompletionSettings(completionSettings);
                }
            }
            catch (Exception ex) { RuntimeLog.Error("SETTINGS", "test mode could not be saved", ex); }
            DetailedCompletionCheckBox.IsEnabled = enabled;
            CompletionFocusCheckBox.IsEnabled = enabled;

            if (enabled)
            {
                // Everything a report needs to be read: the connection the completion runs
                // against and the switches that decide what the pipeline does.
                try
                {
                    var connection = ScriptFactoryAccess.GetCurrentOrLastConnectionInfo();
                    RuntimeLog.Write("SESSION", "connection='" + (connection?.DisplayName ?? "<none>")
                        + "' server='" + (connection?.ServerName ?? string.Empty)
                        + "' database='" + (connection?.Database ?? string.Empty) + "'");
                    var settings = SettingsManager.GetSqlCompletionSettings();
                    RuntimeLog.Write("SESSION", "settings enabled=" + settings.enabled
                        + " automaticPopup=" + settings.automaticPopup + " prefetch=" + settings.prefetchMetadata
                        + " persistCache=" + settings.persistMetadataCache + " delay=" + settings.delayMilliseconds
                        + " maxItems=" + settings.maximumItems + " details=" + settings.showObjectDetails
                        + " columnPicker=" + settings.enableColumnPicker + " commit=" + settings.completionCommitKey
                        + " detailedCompletion=" + settings.detailedCompletionLog);
                }
                catch (Exception ex) { RuntimeLog.Error("SESSION", "test mode could not describe the session", ex); }
            }
            UpdateRuntimeLogStatus();
        }

        /// <summary>
        /// Detailed autocomplete switch: while it (and test mode) is on, every completion request
        /// records the statement context, the analyzed context, the caret position and the popup
        /// contents.  Saved with the SQL completion settings so a diagnosis session survives a
        /// restart; the runtime switch is applied immediately.
        /// </summary>
        private void DetailedCompletionCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (runtimeLogInitializing) return;
            bool enabled = DetailedCompletionCheckBox.IsChecked.GetValueOrDefault();
            RuntimeLog.Detailed = enabled;
            try
            {
                var completionSettings = SettingsManager.GetSqlCompletionSettings();
                if (completionSettings.detailedCompletionLog != enabled)
                {
                    completionSettings.detailedCompletionLog = enabled;
                    SettingsManager.SaveSqlCompletionSettings(completionSettings);
                }
            }
            catch (Exception ex) { RuntimeLog.Error("SETTINGS", "detailed autocomplete could not be saved", ex); }
            UpdateRuntimeLogStatus();
        }

        private void CompletionFocusCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (runtimeLogInitializing) return;
            bool enabled = CompletionFocusCheckBox.IsChecked.GetValueOrDefault();
            RuntimeLog.CompletionFocus = enabled;
            try
            {
                var settings = SettingsManager.GetSqlCompletionSettings();
                settings.completionFocusLog = enabled;
                SettingsManager.SaveSqlCompletionSettings(settings);
            }
            catch (Exception ex) { RuntimeLog.Error("SETTINGS", "autocomplete focus trace could not be saved", ex); }
        }

        private void RuntimeLog_Logged(RuntimeLogEntry entry)
        {
            if (entry == null) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        // Bounded: a long session must not turn the box into a memory hog.
                        if (RuntimeLogText.Text.Length > 500000) RuntimeLogText.Text = RuntimeLog.FormatAll();
                        RuntimeLogText.AppendText(entry.Format() + Environment.NewLine);
                        ScrollRuntimeLogToEnd();
                        UpdateRuntimeLogStatus();
                    }
                    catch (Exception) { }
                }));
            }
            catch (Exception) { }
        }

        private void ScrollRuntimeLogToEnd()
        {
            try { RuntimeLogText.ScrollToEnd(); } catch (Exception) { }
        }

        private void UpdateRuntimeLogStatus()
        {
            try
            {
                int count = RuntimeLog.Snapshot().Length;
                RuntimeLogStatus.Text = RuntimeLog.Enabled
                    ? LocalizationManager.Format("recording — {0} entries", count)
                    : LocalizationManager.T("off — enable Test mode to record");
            }
            catch (Exception) { }
        }

        private void Button_ClearRuntimeLog_Click(object sender, RoutedEventArgs e)
        {
            RuntimeLog.Clear();
            RuntimeLogText.Clear();
            UpdateRuntimeLogStatus();
        }

        private void Button_CopyRuntimeLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(RuntimeLogText.Text)) Clipboard.SetText(RuntimeLogText.Text);
            }
            catch (Exception ex)
            {
                LocalizedMessageBox.Show("The runtime log could not be copied: " + ex.Message,
                    "Diagnostics", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Button_OpenRuntimeLogFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string folder = LoggingSetup.CurrentLogFolder;
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) folder = AppPaths.Root;
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LocalizedMessageBox.Show(LocalizationManager.Format("The folder could not be opened: {0}", ex.Message),
                    "Diagnostics", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private sealed class ToolMenuRow : System.ComponentModel.INotifyPropertyChanged
        {
            public ShortcutManager.ToolMenuEntry Entry { get; set; }
            public string Caption { get; set; }
            public string ApplyCaption => LocalizationManager.T("Apply");
            public bool CanHide => Entry.CanHide && ShortcutManager.FindMenuCommand(Entry) != null;
            public bool Visible => !Entry.CanHide || SettingsManager.IsToolMenuEntryVisible(Entry.Id);
            public string NewShortcut { get; set; }
            public string CurrentShortcut { get; private set; }

            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

            public void RefreshVisibility()
                => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Visible)));

            public void RefreshShortcut()
            {
                try
                {
                    string shortcut = ShortcutManager.ReadToolShortcut(Entry);
                    CurrentShortcut = shortcut == "None" ? LocalizationManager.T("No shortcut") : shortcut;
                }
                catch (Exception ex) { CurrentShortcut = ex.Message; }
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CurrentShortcut)));
            }

            public void ClearNewShortcut()
            {
                NewShortcut = string.Empty;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(NewShortcut)));
            }
        }

        private void PopulateToolMenuTable()
        {
            var columns = ((GridView)ToolMenuTable.View).Columns;
            columns[0].Header = LocalizationManager.T("Tools menu command");
            columns[1].Header = LocalizationManager.T("Visible");
            columns[2].Header = LocalizationManager.T("Current shortcut");
            columns[3].Header = LocalizationManager.T("New shortcut");
            var rows = new List<ToolMenuRow>();
            foreach (var entry in ShortcutManager.ToolMenuEntries)
            {
                var row = new ToolMenuRow { Entry = entry, Caption = ShellLocalization.TranslateCommandCaption(entry.Caption) };
                row.RefreshShortcut();
                rows.Add(row);
            }
            ToolMenuTable.ItemsSource = rows;
        }

        private void ToolMenuTable_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.WidthChanged || !(ToolMenuTable?.View is GridView view)) return;
            double extra = Math.Max(0, e.NewSize.Width - 730);
            view.Columns[0].Width = 220 + extra * 0.45;
            view.Columns[1].Width = 90;
            view.Columns[2].Width = 210 + extra * 0.30;
            view.Columns[3].Width = 185 + extra * 0.25;
        }

        private void ToolMenuVisible_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is CheckBox checkBox) || !(checkBox.DataContext is ToolMenuRow row) || !row.CanHide)
                return;
            var command = ShortcutManager.FindMenuCommand(row.Entry);
            bool visible = checkBox.IsChecked == true;
            if (SettingsManager.SaveToolMenuEntryVisibility(row.Entry.Id, visible))
                command.Visible = visible;
            else
                LocalizedMessageBox.Show("The menu visibility setting could not be saved.", "Tools and shortcuts",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            row.RefreshVisibility();
        }

        private void ApplyToolMenuShortcut_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is ToolMenuRow row)) return;
            string shortcut = NormalizeShortcut(row.NewShortcut);
            if (shortcut == null)
            {
                LocalizedMessageBox.Show("Enter a shortcut such as F12, Ctrl+F12, or Ctrl+Shift+O. Enter None to remove it.",
                    "Keyboard shortcuts", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!ShortcutManager.ApplyToolShortcut(row.Entry, shortcut, out string error))
            {
                LocalizedMessageBox.Show("The shortcut could not be applied: " + error,
                    "Keyboard shortcuts", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            row.ClearNewShortcut();
            foreach (ToolMenuRow item in ToolMenuTable.Items)
                item.RefreshShortcut();
            SavedMessage();
        }

        private static string NormalizeShortcut(string value)
        {
            value = (value ?? string.Empty).Trim();
            if (string.Equals(value, "None", StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string[] parts = value.Replace(" ", string.Empty).Split('+');
            if (parts.Length == 0 || parts.Length > 4)
                return null;

            var modifiers = new System.Collections.Generic.List<string>();
            string key = null;
            foreach (string rawPart in parts)
            {
                string part = rawPart.Trim();
                if (string.Equals(part, "Ctrl", StringComparison.OrdinalIgnoreCase) || string.Equals(part, "Control", StringComparison.OrdinalIgnoreCase))
                    AddShortcutModifier(modifiers, "Ctrl");
                else if (string.Equals(part, "Shift", StringComparison.OrdinalIgnoreCase))
                    AddShortcutModifier(modifiers, "Shift");
                else if (string.Equals(part, "Alt", StringComparison.OrdinalIgnoreCase))
                    AddShortcutModifier(modifiers, "Alt");
                else if (key == null && IsValidShortcutKey(part))
                    key = part.ToUpperInvariant();
                else
                    return null;
            }

            if (key == null || (key.Length == 1 && modifiers.Count == 0))
                return null;
            modifiers.Add(key);
            return string.Join("+", modifiers);
        }

        private static void AddShortcutModifier(System.Collections.Generic.List<string> modifiers, string modifier)
        {
            if (!modifiers.Contains(modifier))
                modifiers.Add(modifier);
        }

        private static bool IsValidShortcutKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            if (key.Length == 1 && char.IsLetterOrDigit(key[0])) return true;
            if (key.Length > 1 && char.ToUpperInvariant(key[0]) == 'F' && int.TryParse(key.Substring(1), out int functionKey))
                return functionKey >= 1 && functionKey <= 24;
            return string.Equals(key, "Insert", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Delete", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Home", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "End", StringComparison.OrdinalIgnoreCase);
        }

        // ---------------------------------------------------------------------------------
        // Code Format page
        // ---------------------------------------------------------------------------------

        /// <summary>Pushes <see cref="formatOptions"/> into the Code Format controls.</summary>
        private void RefreshFormatUiFromOptions()
        {
            if (formatOptions == null)
                return;

            bool previous = suppressFormatEvents;
            suppressFormatEvents = true;
            try
            {
                SelectFormatComboByTag(FormatPresetSelector, formatOptions.preset);
                SelectFormatComboByTag(FormatIndentSizeSelector, formatOptions.indent.indentSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
                SelectFormatComboByTag(FormatKeywordCasingSelector, formatOptions.casing.keywords.ToString());
                SelectFormatComboByTag(FormatFunctionCasingSelector, formatOptions.casing.functions.ToString());
                SelectFormatComboByTag(FormatDataTypeCasingSelector, formatOptions.casing.dataTypes.ToString());
                SelectFormatComboByTag(FormatIdentifierCasingSelector, formatOptions.casing.identifiers.ToString());

                FormatAlignClauseBodies.IsChecked = formatOptions.alignClauseBodies;
                FormatIncludeSemicolons.IsChecked = formatOptions.includeSemicolons;
                FormatKeepShortQuerySingleLine.IsChecked = formatOptions.compact.keepShortQuerySingleLine;
                FormatStackSelectColumns.IsChecked = formatOptions.select.stackSelectColumns;
                FormatNewLineBeforeJoin.IsChecked = formatOptions.lineBreaks.newLineBeforeJoin || formatOptions.select.newLineBeforeJoin;
                FormatNewLinePerCondition.IsChecked = formatOptions.lineBreaks.newLinePerCondition;
                FormatIndentSubquery.IsChecked = formatOptions.indent.indentSubquery || formatOptions.subquery.indentSubquery;
                FormatIndentCase.IsChecked = formatOptions.indent.indentCase;
                FormatStatementPerLine.IsChecked = formatOptions.block.statementPerLine;

                if (FormatSingleLineThreshold != null)
                    FormatSingleLineThreshold.Text = formatOptions.compact.singleLineThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            finally
            {
                suppressFormatEvents = previous;
            }
        }

        /// <summary>Reads the casing / indent selectors back into <see cref="formatOptions"/>.</summary>
        private void ApplyFormatSelectorsFromUi()
        {
            if (int.TryParse(GetSelectedComboTag(FormatIndentSizeSelector), out int indentSize))
                formatOptions.indent.indentSize = Math.Min(Math.Max(indentSize, 1), 16);

            if (Enum.TryParse(GetSelectedComboTag(FormatKeywordCasingSelector), true, out TokenCasing keywords))
                formatOptions.casing.keywords = keywords;
            if (Enum.TryParse(GetSelectedComboTag(FormatFunctionCasingSelector), true, out TokenCasing functions))
                formatOptions.casing.functions = functions;
            if (Enum.TryParse(GetSelectedComboTag(FormatDataTypeCasingSelector), true, out TokenCasing dataTypes))
                formatOptions.casing.dataTypes = dataTypes;
            if (Enum.TryParse(GetSelectedComboTag(FormatIdentifierCasingSelector), true, out TokenCasing identifiers))
                formatOptions.casing.identifiers = identifiers;
        }

        /// <summary>Reads the check boxes back into <see cref="formatOptions"/>.</summary>
        private void ApplyFormatCheckBoxesFromUi()
        {
            formatOptions.alignClauseBodies = FormatAlignClauseBodies.IsChecked == true;
            formatOptions.includeSemicolons = FormatIncludeSemicolons.IsChecked == true;
            formatOptions.compact.keepShortQuerySingleLine = FormatKeepShortQuerySingleLine.IsChecked == true;
            formatOptions.select.stackSelectColumns = FormatStackSelectColumns.IsChecked == true;
            formatOptions.lineBreaks.newLinePerSelectColumn = FormatStackSelectColumns.IsChecked == true;
            formatOptions.lineBreaks.newLineBeforeJoin = FormatNewLineBeforeJoin.IsChecked == true;
            formatOptions.select.newLineBeforeJoin = FormatNewLineBeforeJoin.IsChecked == true;
            formatOptions.lineBreaks.newLinePerCondition = FormatNewLinePerCondition.IsChecked == true;
            formatOptions.select.indentOnCondition = FormatNewLinePerCondition.IsChecked == true;
            formatOptions.indent.indentSubquery = FormatIndentSubquery.IsChecked == true;
            formatOptions.subquery.indentSubquery = FormatIndentSubquery.IsChecked == true;
            formatOptions.indent.indentCase = FormatIndentCase.IsChecked == true;
            formatOptions.block.statementPerLine = FormatStatementPerLine.IsChecked == true;
        }

        /// <summary>Any manual change makes the edited profile a custom one.</summary>
        private void MarkFormatOptionsAsCustom()
        {
            if (formatOptions == null)
                return;

            formatOptions.preset = nameof(FormatPreset.Custom);

            bool previous = suppressFormatEvents;
            suppressFormatEvents = true;
            try
            {
                SelectFormatComboByTag(FormatPresetSelector, nameof(FormatPreset.Custom));
            }
            finally
            {
                suppressFormatEvents = previous;
            }
        }

        private void SetFormatSaveStatus(string status)
        {
            if (FormatSaveStatus != null)
                FormatSaveStatus.Text = status;
        }

        private void ScheduleFormatPreviewUpdate()
        {
            if (formatPreviewTimer == null)
            {
                UpdateFormattedQueryPreview();
                return;
            }

            formatPreviewTimer.Stop();
            formatPreviewTimer.Start();
        }

        private void UpdateFormattedQueryPreview()
        {
            if (FormattedQueryPreview == null || formatOptions == null)
                return;

            string source = SourceQueryPreview?.Text;
            if (string.IsNullOrWhiteSpace(source))
                source = tsqlFormatExample;

            try
            {
                FormattedQueryPreview.Text = TSqlFormatter.FormatCode(source, formatOptions);
            }
            catch (TSqlFormatException ex)
            {
                // A syntax error in the sample must never break the settings page.
                FormattedQueryPreview.Text = ex.Message;
            }
            catch (Exception ex)
            {
                FormattedQueryPreview.Text = ex.Message;
            }
        }

        private static string GetSelectedComboTag(ComboBox combo)
        {
            return (combo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
        }

        private static void SelectFormatComboByTag(ComboBox combo, string tag)
        {
            if (combo == null)
                return;

            string wanted = tag ?? string.Empty;
            foreach (object entry in combo.Items)
            {
                if (entry is ComboBoxItem item
                    && string.Equals(item.Tag?.ToString() ?? string.Empty, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
        }

        private void FormatPresetSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (suppressFormatEvents || formatOptions == null)
                return;

            string tag = GetSelectedComboTag(FormatPresetSelector);
            if (!Enum.TryParse(tag, true, out FormatPreset preset))
                return;

            if (preset == FormatPreset.Custom)
                formatOptions.preset = nameof(FormatPreset.Custom);
            else
                formatOptions.ApplyPreset(preset);

            RefreshFormatUiFromOptions();
            ScheduleFormatPreviewUpdate();
            SetFormatSaveStatus(FormatStatusUnsaved);
        }

        private void FormatSetting_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (suppressFormatEvents || formatOptions == null)
                return;

            ApplyFormatSelectorsFromUi();
            MarkFormatOptionsAsCustom();
            ScheduleFormatPreviewUpdate();
            SetFormatSaveStatus(FormatStatusUnsaved);
        }

        private void formatSetting_Checked(object sender, RoutedEventArgs e)
        {
            if (suppressFormatEvents || formatOptions == null)
                return;

            ApplyFormatCheckBoxesFromUi();
            MarkFormatOptionsAsCustom();
            ScheduleFormatPreviewUpdate();
            SetFormatSaveStatus(FormatStatusUnsaved);
        }

        private void formatSetting_Unchecked(object sender, RoutedEventArgs e)
        {
            if (suppressFormatEvents || formatOptions == null)
                return;

            ApplyFormatCheckBoxesFromUi();
            MarkFormatOptionsAsCustom();
            ScheduleFormatPreviewUpdate();
            SetFormatSaveStatus(FormatStatusUnsaved);
        }

        private void formatSetting_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (suppressFormatEvents || formatOptions == null)
                return;

            if (int.TryParse(FormatSingleLineThreshold.Text, out int threshold))
                formatOptions.compact.singleLineThreshold = Math.Min(Math.Max(threshold, 1), 10000);

            MarkFormatOptionsAsCustom();
            ScheduleFormatPreviewUpdate();
            SetFormatSaveStatus(FormatStatusUnsaved);
        }

        private void Button_SaveApplyAdditionalFormat_Click(object sender, RoutedEventArgs e)
        {
            if (formatOptions == null)
                return;

            if (!SettingsManager.SaveFormatterOptions(formatOptions))
            {
                LocalizedMessageBox.Show("The formatting settings could not be saved. Please try again.",
                    "Code Format", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            SetFormatSaveStatus(FormatStatusSaved);
            if (formatSaveStatusTimer != null)
            {
                formatSaveStatusTimer.Stop();
                formatSaveStatusTimer.Start();
            }
        }

        private void Button_OpenAdvancedFormatOptions_Click(object sender, RoutedEventArgs e)
        {
            if (formatOptions == null)
                return;

            try
            {
                var dialog = new FormatOptionsDialog(formatOptions.Clone());
                Window owner = Window.GetWindow(this);
                if (owner != null)
                    dialog.Owner = owner;

                if (dialog.ShowDialog() != true)
                    return;

                formatOptions.CopyFrom(dialog.Settings);

                if (dialog.SaveAsDefault && !SettingsManager.SaveFormatterOptions(formatOptions))
                {
                    LocalizedMessageBox.Show("The formatting settings could not be saved. Please try again.",
                        "Code Format", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                RefreshFormatUiFromOptions();
                UpdateFormattedQueryPreview();

                if (dialog.SaveAsDefault)
                {
                    SetFormatSaveStatus(FormatStatusSaved);
                    if (formatSaveStatusTimer != null)
                    {
                        formatSaveStatusTimer.Stop();
                        formatSaveStatusTimer.Start();
                    }
                }
                else
                {
                    SetFormatSaveStatus(FormatStatusUnsaved);
                }
            }
            catch (Exception ex)
            {
                LocalizedMessageBox.Show("The advanced formatting options could not be opened: " + UnwrapExceptionMessage(ex),
                    "Code Format", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Button_ImportFormatProfile_Click(object sender, RoutedEventArgs e)
        {
            if (formatOptions == null)
                return;

            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Import format profile",
                Filter = "MSSQL Tool format profile (*.mssqltoolformat.json)|*.mssqltoolformat.json|JSON files (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = FormatterOptions.ProfileExtension.TrimStart('.'),
                CheckFileExists = true
            };

            Window owner = Window.GetWindow(this);
            if (owner != null ? dialog.ShowDialog(owner) != true : dialog.ShowDialog() != true)
                return;

            try
            {
                FormatterOptions imported = FormatterOptions.ImportFromFile(dialog.FileName);
                formatOptions.CopyFrom(imported);
                RefreshFormatUiFromOptions();
                UpdateFormattedQueryPreview();
                SetFormatSaveStatus(FormatStatusUnsaved);
            }
            catch (Exception ex)
            {
                LocalizedMessageBox.Show("The profile could not be imported: " + UnwrapExceptionMessage(ex),
                    "Code Format", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Button_ExportFormatProfile_Click(object sender, RoutedEventArgs e)
        {
            if (formatOptions == null)
                return;

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export format profile",
                Filter = "MSSQL Tool format profile (*.mssqltoolformat.json)|*.mssqltoolformat.json|JSON files (*.json)|*.json",
                DefaultExt = "mssqltoolformat.json",
                FileName = "MSSQLToolFormat" + FormatterOptions.ProfileExtension,
                AddExtension = true,
                OverwritePrompt = true
            };

            Window owner = Window.GetWindow(this);
            if (owner != null ? dialog.ShowDialog(owner) != true : dialog.ShowDialog() != true)
                return;

            try
            {
                formatOptions.ExportToFile(dialog.FileName);
            }
            catch (Exception ex)
            {
                LocalizedMessageBox.Show("The profile could not be exported: " + UnwrapExceptionMessage(ex),
                    "Code Format", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Button_RestoreFormatDefaults_Click(object sender, RoutedEventArgs e)
        {
            if (formatOptions == null)
                return;

            formatOptions.ApplyPreset(FormatPreset.Standard);
            RefreshFormatUiFromOptions();
            UpdateFormattedQueryPreview();
            SetFormatSaveStatus(FormatStatusUnsaved);
        }

        // ---------------------------------------------------------------------------------
        // Connection Colors page
        // ---------------------------------------------------------------------------------

        private void LoadConnectionColorRules()
        {
            _connectionColorRules = new ObservableCollection<SettingsManager.ConnectionColorRule>(SettingsManager.GetConnectionColorRules());
            ConnectionColorRulesListView.ItemsSource = _connectionColorRules;
            CancelConnectionColorRuleEdit();
            SetConnectionColorRulesDirty(false);
            UpdateConnectionColorRuleButtons();
        }

        private void EnsureConnectionColorRulesLoaded()
        {
            if (_connectionColorRules == null)
            {
                _connectionColorRules = new ObservableCollection<SettingsManager.ConnectionColorRule>();
                ConnectionColorRulesListView.ItemsSource = _connectionColorRules;
            }
        }

        private string PickColor(string currentHex)
        {
            var dialog = new System.Windows.Forms.ColorDialog();
            try
            {
                dialog.Color = System.Drawing.ColorTranslator.FromHtml(currentHex);
            }
            catch { }
            dialog.FullOpen = true;

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                return System.Drawing.ColorTranslator.ToHtml(dialog.Color);
            }
            return null;
        }

        private void NewRuleColorPreview_Click(object sender, RoutedEventArgs e)
        {
            var currentBrush = NewRuleColorPreview.Background as SolidColorBrush;
            string currentHex = currentBrush != null
                ? string.Format("#{0:X2}{1:X2}{2:X2}", currentBrush.Color.R, currentBrush.Color.G, currentBrush.Color.B)
                : "#FF4444";

            string picked = PickColor(currentHex);
            if (picked != null)
            {
                try
                {
                    var color = System.Drawing.ColorTranslator.FromHtml(picked);
                    NewRuleColorPreview.Background = new SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(color.R, color.G, color.B));
                }
                catch { }
            }
        }

        private void NewRuleColorPreview_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            NewRuleColorPreview_Click(sender, (RoutedEventArgs)e);
        }

        private void RuleColorPreview_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is SettingsManager.ConnectionColorRule rule)
            {
                string picked = PickColor(rule.StatusBarColor);
                if (picked != null)
                {
                    rule.StatusBarColor = picked;
                    ConnectionColorRulesListView.Items.Refresh();
                    SetConnectionColorRulesDirty(true);
                }
            }
        }

        private void ButtonAddColorRule_Click(object sender, RoutedEventArgs e)
        {
            EnsureConnectionColorRulesLoaded();

            string serverPattern = NewRuleServerPattern.Text?.Trim();
            string databasePattern = NewRuleDatabasePattern.Text?.Trim();

            if (string.IsNullOrEmpty(serverPattern) && string.IsNullOrEmpty(databasePattern))
            {
                LocalizedMessageBox.Show("Fill in at least the server name or the database name.", "Connection Colors");
                return;
            }

            var brush = NewRuleColorPreview.Background as SolidColorBrush;
            string hex = "#FF4444";
            if (brush != null)
            {
                hex = string.Format("#{0:X2}{1:X2}{2:X2}", brush.Color.R, brush.Color.G, brush.Color.B);
            }

            if (_editingConnectionColorRule != null)
            {
                _editingConnectionColorRule.ServerNamePattern = serverPattern ?? string.Empty;
                _editingConnectionColorRule.DatabaseNamePattern = databasePattern ?? string.Empty;
                _editingConnectionColorRule.StatusBarColor = hex;
                ConnectionColorRulesListView.Items.Refresh();
                ConnectionColorRulesListView.SelectedItem = _editingConnectionColorRule;
            }
            else
            {
                var newRule = new SettingsManager.ConnectionColorRule
                {
                    ServerNamePattern = serverPattern ?? string.Empty,
                    DatabaseNamePattern = databasePattern ?? string.Empty,
                    StatusBarColor = hex,
                    IsEnabled = true
                };
                _connectionColorRules.Add(newRule);
                ConnectionColorRulesListView.SelectedItem = newRule;
            }

            SetConnectionColorRulesDirty(true);
            CancelConnectionColorRuleEdit();
            UpdateConnectionColorRuleButtons();
        }

        private void ButtonEditColorRule_Click(object sender, RoutedEventArgs e)
        {
            if (ConnectionColorRulesListView.SelectedItem is SettingsManager.ConnectionColorRule selectedRule)
            {
                NewRuleServerPattern.Text = selectedRule.ServerNamePattern;
                NewRuleDatabasePattern.Text = selectedRule.DatabaseNamePattern;

                try
                {
                    var color = System.Drawing.ColorTranslator.FromHtml(selectedRule.StatusBarColor);
                    NewRuleColorPreview.Background = new SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(color.R, color.G, color.B));
                }
                catch { }

                _editingConnectionColorRule = selectedRule;
                ConnectionColorRuleEditor.Header = LocalizationManager.T("Edit rule");
                button_CommitColorRule.Content = LocalizationManager.T("Save changes");
                button_CancelColorRuleEdit.Visibility = Visibility.Visible;
                NewRuleServerPattern.Focus();
            }
        }

        private void ButtonRemoveColorRule_Click(object sender, RoutedEventArgs e)
        {
            if (ConnectionColorRulesListView.SelectedItem is SettingsManager.ConnectionColorRule selectedRule)
            {
                _connectionColorRules.Remove(selectedRule);
                SetConnectionColorRulesDirty(true);
                CancelConnectionColorRuleEdit();
                UpdateConnectionColorRuleButtons();
            }
        }

        private void ButtonCancelColorRuleEdit_Click(object sender, RoutedEventArgs e) => CancelConnectionColorRuleEdit();

        private void CancelConnectionColorRuleEdit()
        {
            _editingConnectionColorRule = null;
            if (ConnectionColorRuleEditor == null)
                return;

            ConnectionColorRuleEditor.Header = LocalizationManager.T("Add new rule");
            button_CommitColorRule.Content = LocalizationManager.T("+ Add");
            button_CancelColorRuleEdit.Visibility = Visibility.Collapsed;
            NewRuleServerPattern.Text = string.Empty;
            NewRuleDatabasePattern.Text = string.Empty;
        }

        private void ButtonMoveColorRuleUp_Click(object sender, RoutedEventArgs e) => MoveSelectedConnectionColorRule(-1);

        private void ButtonMoveColorRuleDown_Click(object sender, RoutedEventArgs e) => MoveSelectedConnectionColorRule(1);

        private void MoveSelectedConnectionColorRule(int offset)
        {
            int oldIndex = ConnectionColorRulesListView.SelectedIndex;
            int newIndex = oldIndex + offset;
            if (oldIndex < 0 || newIndex < 0 || newIndex >= _connectionColorRules.Count)
                return;

            var selectedRule = _connectionColorRules[oldIndex];
            _connectionColorRules.Move(oldIndex, newIndex);
            ConnectionColorRulesListView.SelectedItem = selectedRule;
            SetConnectionColorRulesDirty(true);
            UpdateConnectionColorRuleButtons();
        }

        private void ConnectionColorRulesListView_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateConnectionColorRuleButtons();

        private void ConnectionColorRulesListView_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (ConnectionColorRulesListView.SelectedItem != null)
                ButtonEditColorRule_Click(sender, e);
        }

        private void ConnectionColorRuleEnabled_Click(object sender, RoutedEventArgs e)
        {
            SetConnectionColorRulesDirty(true);
        }

        private void UpdateConnectionColorRuleButtons()
        {
            if (button_EditColorRule == null)
                return;

            int index = ConnectionColorRulesListView.SelectedIndex;
            bool hasSelection = index >= 0;
            button_EditColorRule.IsEnabled = hasSelection;
            button_RemoveColorRule.IsEnabled = hasSelection;
            button_MoveColorRuleUp.IsEnabled = hasSelection && index > 0;
            button_MoveColorRuleDown.IsEnabled = hasSelection && index < _connectionColorRules.Count - 1;
        }

        private void SetConnectionColorRulesDirty(bool dirty)
        {
            if (button_SaveConnectionColorRules == null)
                return;

            button_SaveConnectionColorRules.IsEnabled = dirty;
            ConnectionColorSaveStatus.Text = LocalizationManager.T(dirty ? "Unsaved changes" : "No unsaved changes");
        }

        private void Button_SaveConnectionColorRules_Click(object sender, RoutedEventArgs e)
        {
            var rules = new System.Collections.Generic.List<SettingsManager.ConnectionColorRule>(_connectionColorRules);
            if (!SettingsManager.SaveConnectionColorRules(rules))
            {
                LocalizedMessageBox.Show("The connection color rules could not be saved. Please try again.", "Connection Colors",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            SetConnectionColorRulesDirty(false);
            SavedMessage();
        }

        // ---------------------------------------------------------------------------------
        // Colors page
        // ---------------------------------------------------------------------------------

        private void InitializeColorSettings()
        {
            _colorSettingRows = new ObservableCollection<ColorSettingRow>();
            ColorSettingsListView.ItemsSource = _colorSettingRows;
            LoadColorSettings();
        }

        /// <summary>
        /// Rebuilds the rows from the stored colours.  The order always follows the catalog, so a
        /// newer build that adds an entry lists it without any change to this page.
        /// </summary>
        private void LoadColorSettings()
        {
            if (ColorSettingsListView == null || _colorSettingRows == null) return;

            SettingsManager.ColorSettings settings = SettingsManager.GetColorSettings();
            _colorSettingRows.Clear();
            foreach (ColorSettingDefinition definition in ColorSettingsCatalog.All)
            {
                var row = new ColorSettingRow(definition, settings.Find(definition.Id));
                if (row.OpacityVisibility == Visibility.Visible)
                {
                    row.OpacityPercent = settings.completionOpacityPercent;
                    row.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(ColorSettingRow.OpacityPercent)) SetColorSettingsDirty(true);
                    };
                }
                _colorSettingRows.Add(row);
            }

            SetColorSettingsDirty(false);
        }

        private void SetColorSettingsDirty(bool dirty)
        {
            if (button_SaveColorSettings == null || ColorSettingsSaveStatus == null) return;

            button_SaveColorSettings.IsEnabled = dirty;
            ColorSettingsSaveStatus.Text = LocalizationManager.T(dirty ? "Unsaved changes" : "No unsaved changes");
        }

        /// <summary>Writes the rows as they stand; false when the store rejected the value.</summary>
        private bool SaveColorSettingsFromRows()
        {
            if (_colorSettingRows == null) return false;

            var settings = new SettingsManager.ColorSettings();
            foreach (ColorSettingRow row in _colorSettingRows)
            {
                if (row.OpacityVisibility == Visibility.Visible)
                    settings.completionOpacityPercent = row.OpacityPercent;
                settings.entries[row.Definition.Id] = new SettingsManager.ColorSettingEntry
                {
                    enabled = row.IsEnabled,
                    color = row.ColorHex ?? string.Empty
                };
            }

            if (!SettingsManager.SaveColorSettings(settings))
            {
                LocalizedMessageBox.Show("The color settings could not be saved.", "Colors",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            return true;
        }

        private void Button_SaveColorSettings_Click(object sender, RoutedEventArgs e)
        {
            if (!SaveColorSettingsFromRows()) return;

            SetColorSettingsDirty(false);
            SavedMessage();
        }

        private void Button_ResetAllColors_Click(object sender, RoutedEventArgs e)
        {
            RestoreColorSettingsDefaults();
            SavedMessage();
        }

        /// <summary>Every entry returns to the colour and switch state it ships with, and that is saved.</summary>
        private void RestoreColorSettingsDefaults()
        {
            if (_colorSettingRows == null) return;

            foreach (ColorSettingRow row in _colorSettingRows) row.ResetToDefault();
            if (!SaveColorSettingsFromRows()) return;

            SetColorSettingsDirty(false);
        }

        private void ColorSettingEnabled_Click(object sender, RoutedEventArgs e)
        {
            SetColorSettingsDirty(true);
        }

        private void ColorSettingSwatch_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!(sender is FrameworkElement element) || !(element.DataContext is ColorSettingRow row)) return;

            string picked = PickColor(row.ColorHex);
            if (string.IsNullOrEmpty(picked)) return;

            row.SetColor(ColorSettingsCatalog.NormalizeColor(picked));
            // Choosing a colour is a request to use it, so the switch turns on with the pick.
            row.IsEnabled = true;
            SetColorSettingsDirty(true);
        }

        private void ColorSettingReset_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is FrameworkElement element) || !(element.DataContext is ColorSettingRow row)) return;

            row.ResetToDefault();
            SetColorSettingsDirty(true);
        }

        /// <summary>
        /// One row of the Colors page: the definition it stands for, the values being edited and
        /// the swatch brush the list draws.  Values are only written to the store by Save.
        /// </summary>
        public sealed class ColorSettingRow : System.ComponentModel.INotifyPropertyChanged
        {
            private bool isEnabled;
            private string colorHex;
            private Brush swatch;
            private int opacityPercent = 100;

            public ColorSettingRow(ColorSettingDefinition definition, SettingsManager.ColorSettingEntry entry)
            {
                Definition = definition;
                isEnabled = entry == null ? definition.DefaultEnabled : entry.enabled;
                colorHex = entry == null
                    ? definition.DefaultColor
                    : ColorSettingsCatalog.NormalizeColor(entry.color);
                if (colorHex.Length == 0) colorHex = definition.DefaultColor;
            }

            public ColorSettingDefinition Definition { get; }

            public Visibility OpacityVisibility => Definition.Id == ColorSettingsCatalog.CompletionBackgroundId
                ? Visibility.Visible : Visibility.Collapsed;

            public string OpacityLabel => LocalizationManager.T("Popup opacity");

            public int OpacityPercent
            {
                get => opacityPercent;
                set
                {
                    if (opacityPercent == value) return;
                    opacityPercent = value;
                    Raise(nameof(OpacityPercent));
                }
            }

            public bool IsEnabled
            {
                get => isEnabled;
                set
                {
                    if (isEnabled == value) return;
                    isEnabled = value;
                    Raise(nameof(IsEnabled));
                }
            }

            public string ColorHex => colorHex ?? string.Empty;

            public Brush SwatchBrush => swatch ?? (swatch = BuildSwatch());

            public string DisplayName => LocalizationManager.T(Definition.Group)
                + "  ·  " + LocalizationManager.T(Definition.Label);

            public string Description => LocalizationManager.T(Definition.Description);

            public string DefaultText => string.IsNullOrEmpty(Definition.DefaultColor)
                ? LocalizationManager.T("Automatic (follow theme)")
                : Definition.DefaultColor;

            public string SwatchToolTip => SwatchBrush is SolidColorBrush solid
                ? LocalizationManager.T("Click to pick a color") + " " + ColorSettingsCatalog.ToHex(solid.Color)
                : LocalizationManager.T("Click to pick a color");

            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

            public void SetColor(string hex)
            {
                colorHex = hex ?? string.Empty;
                swatch = null;
                Raise(nameof(ColorHex));
                Raise(nameof(SwatchBrush));
                Raise(nameof(SwatchToolTip));
            }

            public void ResetToDefault()
            {
                OpacityPercent = 100;
                IsEnabled = Definition.DefaultEnabled;
                SetColor(Definition.DefaultColor);
            }

            /// <summary>Re-reads every bound caption after an interface-language change.</summary>
            public void RaiseAll()
            {
                Raise(nameof(DisplayName));
                Raise(nameof(Description));
                Raise(nameof(DefaultText));
                Raise(nameof(OpacityLabel));
                Raise(nameof(SwatchToolTip));
            }

            private Brush BuildSwatch()
            {
                System.Windows.Media.Color color;
                if (!ColorSettingsCatalog.TryParseColor(colorHex, out color))
                {
                    if (Definition.Group == ColorSettingsCatalog.CompletionGroup)
                        return Brushes.Transparent;
                    // The editor entries follow the theme until the user picks a colour, so the
                    // swatch shows what the highlight looks like right now.
                    color = string.Equals(Definition.Id, ColorSettingsCatalog.BraceMatchId, StringComparison.Ordinal)
                        ? Editor.Vs2022.BraceMatchPalette.Block
                        : Editor.Vs2022.RelatedHighlightPalette.Block;
                }

                var brush = new SolidColorBrush(color);
                brush.Freeze();
                return brush;
            }

            private void Raise(string propertyName)
            {
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
            }
        }

    }
}
