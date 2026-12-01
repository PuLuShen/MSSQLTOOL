using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using MSSQLTool.Model;

namespace MSSQLTool.Completion
{
    /// <summary>What produced a debug snapshot.  Shown in the panel and in the copied report.</summary>
    internal enum CompletionDebugOrigin
    {
        Popup,
        Cache,
        Refresh,
        Manual,
        Suppressed
    }

    /// <summary>One row of the completion list as the debug panel shows it.</summary>
    internal sealed class CompletionDebugItem
    {
        public int Rank { get; set; }
        public string Kind { get; set; }
        public string DisplayText { get; set; }
        public string InsertText { get; set; }
        public int Score { get; set; }
        public int MatchScore { get; set; }
        public int UsageBoost { get; set; }
        public string Source { get; set; }
        public string Description { get; set; }
        public bool IsSystem { get; set; }

        /// <summary>Total ranking score the filter used: item score + match + recent-use boost.</summary>
        public int TotalScore => Score + MatchScore + UsageBoost;

        public string MatchChannel => CompletionDebugText.MatchChannel(MatchScore);
    }

    internal sealed class CompletionDebugAlias
    {
        public string Alias { get; set; }
        public string Target { get; set; }
        /// <summary>Null when the snapshot has no such object (the interesting case).</summary>
        public DatabaseObjectMetadata Resolved { get; set; }
    }

    internal sealed class CompletionDebugLocal
    {
        public string Kind { get; set; }
        public string Name { get; set; }
        public int Columns { get; set; }
        public bool FromScript { get; set; }
    }

    internal sealed class CompletionDebugVariable
    {
        public string Name { get; set; }
        public string Type { get; set; }
        public string Scope { get; set; }
    }

    internal sealed class CompletionDebugDiagnostic
    {
        public string Code { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// One independent cross-check: the candidate list is compared with something that is not the
    /// candidate list (the columns of the resolved table, the variables in scope, the objects in the
    /// snapshot).  A gap here is what "the suggestion list is incomplete" looks like as data.
    /// </summary>
    internal sealed class CompletionDebugCheck
    {
        public string Label { get; set; }
        public string Expected { get; set; }
        public string Offered { get; set; }
        public string Detail { get; set; }

        /// <summary>True when the check found a gap, so the panel can flag it without parsing text.</summary>
        public bool HasGap { get; set; }
    }

    /// <summary>
    /// Immutable snapshot of one completion request: the caret, what the T-SQL parser/analyzer
    /// decided about it, which metadata the list was built from and the rows the popup showed.
    /// <para>
    /// It is published by <see cref="CompletionController"/> for the debug panel, and deliberately
    /// copies every value out of <see cref="CompletionContext"/>: the analyzer reuses cached
    /// contexts across keystrokes, so holding the reference would let a report show a mix of two
    /// requests.
    /// </para>
    /// </summary>
    internal sealed class CompletionDebugReport
    {
        public DateTime TimestampLocal { get; set; }
        public CompletionDebugOrigin Origin { get; set; }
        public bool ExplicitRequest { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public string Note { get; set; }

        // Caret and document, in the editor's coordinates.
        public int CaretLine { get; set; }
        public int CaretColumn { get; set; }
        public int DocumentLength { get; set; }
        public int DocumentLastLine { get; set; }
        public int DocumentLastColumn { get; set; }
        public int DocumentVersion { get; set; }
        public string ConnectionName { get; set; }
        public string MetadataScope { get; set; }

        // The analyzer's structured result.
        public string ContextKind { get; set; }
        public string ResolvedKind { get; set; }
        public bool PositionResolved { get; set; }
        public bool PositionDecidedByTree { get; set; }
        public string EnclosingClause { get; set; }
        public string StatementKind { get; set; }
        public string PredicateState { get; set; }
        public int PredicateDepth { get; set; }
        public string PredicateOwner { get; set; }
        public string Prefix { get; set; }
        public string Qualifier { get; set; }
        public string TargetObject { get; set; }
        public string TableSourceName { get; set; }
        public bool TableAliasWritten { get; set; }
        public bool AwaitingJoinPredicate { get; set; }
        public bool OmittedSchemaQualifier { get; set; }
        public int ReplacementStartColumn { get; set; }
        public bool InsertNeedsLeadingSpace { get; set; }
        public bool IsJoinSource { get; set; }
        public bool IsDataSourceMember { get; set; }
        public bool Suppress { get; set; }
        public bool HasParseErrors { get; set; }
        public int ArgumentIndex { get; set; }
        public string ExactSnippetPrefix { get; set; }
        public bool SnippetsEnabled { get; set; }
        public string StatementText { get; set; }
        public int CaretInStatement { get; set; }
        /// <summary>
        /// The whole text the request saw (everything before the caret plus the semantic suffix),
        /// as opposed to <see cref="StatementText"/>, which is the one statement the parser ran on.
        /// </summary>
        public string DocumentText { get; set; }
        public int CaretInDocument { get; set; }
        public int StatementStartInDocument { get; set; }
        public string MaskedStatement { get; set; }
        public int BatchLength { get; set; }

        public List<CompletionDebugAlias> Aliases { get; } = new List<CompletionDebugAlias>();
        public List<CompletionDebugLocal> LocalObjects { get; } = new List<CompletionDebugLocal>();
        public List<CompletionDebugVariable> Variables { get; } = new List<CompletionDebugVariable>();
        public List<string> SelectAliases { get; } = new List<string>();
        public List<string> GroupByColumns { get; } = new List<string>();
        public List<string> ReferencedColumns { get; } = new List<string>();
        public List<CompletionDebugDiagnostic> Diagnostics { get; } = new List<CompletionDebugDiagnostic>();

        // Data source: the metadata snapshot the candidates were built from.
        public string MetadataScopeKey { get; set; }
        public string MetadataSource { get; set; }
        public string MetadataError { get; set; }
        public int MetadataObjects { get; set; }
        public int MetadataColumns { get; set; }
        public int MetadataParameters { get; set; }
        public int MetadataDatabases { get; set; }
        public int MetadataLinkedServers { get; set; }
        public int MetadataCompatibility { get; set; }
        public int MetadataRevision { get; set; }
        public DateTime? MetadataLoadedUtc { get; set; }
        public DateTime? MetadataPublishedUtc { get; set; }
        public bool MetadataStale { get; set; }
        public bool MetadataPartial { get; set; }

        public int CandidateCount { get; set; }
        public int VisibleCount { get; set; }
        public int VisibleLimit { get; set; }
        /// <summary>Candidates the prefix filter dropped; 0 means everything generated is listed.</summary>
        public int FilteredOutCount { get; set; }
        /// <summary>Rows above the configured display limit (the popup shows only the first N).</summary>
        public int TruncatedCount { get; set; }
        public bool AnalysisCacheHit { get; set; }
        public List<CompletionDebugCheck> Checks { get; } = new List<CompletionDebugCheck>();

        public List<KeyValuePair<string, int>> SourceDistribution { get; } = new List<KeyValuePair<string, int>>();
        public List<CompletionDebugItem> Items { get; } = new List<CompletionDebugItem>();
        public List<CompletionDebugItem> SampleCandidates { get; } = new List<CompletionDebugItem>();
        public List<string> SettingsSummary { get; } = new List<string>();

        public string OriginText
        {
            get
            {
                switch (Origin)
                {
                    case CompletionDebugOrigin.Cache: return LocalizationManager.T("typing (cached candidate list)");
                    case CompletionDebugOrigin.Refresh: return LocalizationManager.T("metadata refresh re-render");
                    case CompletionDebugOrigin.Manual: return LocalizationManager.T("manual re-analysis");
                    case CompletionDebugOrigin.Suppressed: return LocalizationManager.T("suppressed request");
                    default: return LocalizationManager.T("automatic completion");
                }
            }
        }

        private const int MaximumRows = 250;
        private const int MaximumSampleRows = 40;

        /// <summary>
        /// Copies everything the panel displays out of the live context, candidates and snapshot.
        /// Always returns a report; a failure here must never disturb completion.
        /// </summary>
        internal static CompletionDebugReport Create(CompletionDebugOrigin origin, CompletionContext context,
            IReadOnlyList<CompletionItem> candidates, IReadOnlyList<CompletionItem> visible,
            MetadataSnapshot metadata, string note, long elapsedMilliseconds,
            int caretLine, int caretColumn, int documentLength, int documentLastLine, int documentLastColumn,
            int documentVersion, string connectionName, bool explicitRequest)
        {
            var report = new CompletionDebugReport
            {
                TimestampLocal = DateTime.Now,
                Origin = origin,
                ExplicitRequest = explicitRequest,
                ElapsedMilliseconds = elapsedMilliseconds,
                Note = note,
                CaretLine = caretLine,
                CaretColumn = caretColumn,
                DocumentLength = documentLength,
                DocumentLastLine = documentLastLine,
                DocumentLastColumn = documentLastColumn,
                DocumentVersion = documentVersion,
                ConnectionName = connectionName ?? string.Empty,
                // The panel and the copied report read this without a null check.
                MetadataScope = string.Empty,
                DocumentText = string.Empty,
                StatementText = string.Empty,
                MaskedStatement = string.Empty
            };

            if (context == null) return report;

            report.MetadataScope = context.MetadataScope;
            report.ContextKind = context.Kind.ToString();
            report.ResolvedKind = context.ResolvedKind.ToString();
            report.PositionResolved = context.PositionResolved;
            report.PositionDecidedByTree = context.PositionDecidedByTree;
            report.EnclosingClause = context.EnclosingClause ?? string.Empty;
            report.StatementKind = context.StatementKind ?? string.Empty;
            report.PredicateState = context.PredicateState.ToString();
            report.PredicateDepth = context.PredicateDepth;
            report.PredicateOwner = context.PredicateOwner ?? string.Empty;
            report.Prefix = context.Prefix ?? string.Empty;
            report.Qualifier = context.Qualifier ?? string.Empty;
            report.TargetObject = context.TargetObject ?? string.Empty;
            report.TableSourceName = context.TableSourceName ?? string.Empty;
            report.TableAliasWritten = context.TableAliasWritten;
            report.AwaitingJoinPredicate = context.AwaitingJoinPredicate;
            report.OmittedSchemaQualifier = context.HasOmittedSchemaQualifier;
            report.ReplacementStartColumn = context.ReplacementStartColumn;
            report.InsertNeedsLeadingSpace = context.InsertNeedsLeadingSpace;
            report.IsJoinSource = context.IsJoinSource;
            report.IsDataSourceMember = context.IsDataSourceMember;
            report.Suppress = context.Suppress;
            report.HasParseErrors = context.HasParseErrors;
            report.AnalysisCacheHit = context.AnalysisCacheHit;
            report.ArgumentIndex = context.ArgumentIndex;
            report.ExactSnippetPrefix = context.ExactSnippetPrefix ?? string.Empty;
            report.SnippetsEnabled = context.SnippetsEnabled;
            report.StatementText = context.CurrentStatement ?? string.Empty;
            report.CaretInStatement = Math.Max(0, Math.Min(context.CaretInStatement, report.StatementText.Length));
            // The statement is parsed on its own, but the panel shows the whole text the request saw
            // so it is visible what was *not* parsed.  The statement ends at the caret, so the
            // document offset is caret - offset-inside-statement.
            string document = context.DocumentText;
            if (string.IsNullOrEmpty(document))
            {
                document = report.StatementText;
                report.CaretInDocument = report.CaretInStatement;
            }
            else
            {
                int caret = context.CaretOffset >= 0 ? context.CaretOffset : document.Length;
                report.CaretInDocument = Math.Max(0, Math.Min(caret, document.Length));
            }
            report.DocumentText = document;
            report.StatementStartInDocument = Math.Max(0, report.CaretInDocument - report.CaretInStatement);
            report.MaskedStatement = context.MaskedStatement ?? string.Empty;
            report.BatchLength = (context.CurrentBatch ?? string.Empty).Length;

            foreach (KeyValuePair<string, string> alias in context.Aliases)
                report.Aliases.Add(new CompletionDebugAlias
                {
                    Alias = alias.Key,
                    Target = alias.Value,
                    Resolved = FindObject(metadata, alias.Value)
                });

            foreach (DatabaseObjectMetadata local in context.LocalObjects)
                report.LocalObjects.Add(new CompletionDebugLocal
                {
                    Kind = local.Kind.ToString(),
                    Name = string.IsNullOrWhiteSpace(local.QualifiedName) ? local.Name : local.QualifiedName,
                    Columns = local.Columns.Count,
                    FromScript = true
                });

            var seenVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DeclaredVariableInfo variable in context.DeclaredVariables ?? (IEnumerable<DeclaredVariableInfo>)Array.Empty<DeclaredVariableInfo>())
                if (variable != null && seenVariables.Add(variable.Name ?? string.Empty))
                    report.Variables.Add(new CompletionDebugVariable { Name = variable.Name, Type = variable.Type, Scope = LocalizationManager.T("statement") });
            foreach (DeclaredVariableInfo variable in context.BatchVariables ?? (IEnumerable<DeclaredVariableInfo>)Array.Empty<DeclaredVariableInfo>())
                if (variable != null && seenVariables.Add(variable.Name ?? string.Empty))
                    report.Variables.Add(new CompletionDebugVariable { Name = variable.Name, Type = variable.Type, Scope = LocalizationManager.T("batch") });

            report.SelectAliases.AddRange(context.SelectAliases);
            report.GroupByColumns.AddRange(context.GroupByColumns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
            report.ReferencedColumns.AddRange(context.ReferencedColumns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
            foreach (SqlEditorDiagnostic diagnostic in context.Diagnostics)
                report.Diagnostics.Add(new CompletionDebugDiagnostic
                {
                    Code = diagnostic.Code,
                    Message = diagnostic.Message
                });

            FillMetadata(report, metadata);
            FillSettings(report);
            FillItems(report, context, candidates, visible, metadata);
            FillCompleteness(report, context, candidates, visible, metadata);
            return report;
        }

        private static void FillMetadata(CompletionDebugReport report, MetadataSnapshot metadata)
        {
            if (metadata == null) return;
            report.MetadataScopeKey = metadata.Scope ?? string.Empty;
            report.MetadataSource = metadata.Source ?? string.Empty;
            report.MetadataError = metadata.ErrorMessage ?? string.Empty;
            report.MetadataObjects = metadata.Objects.Count;
            report.MetadataColumns = metadata.Objects.Sum(o => o.Columns.Count);
            report.MetadataParameters = metadata.Parameters.Count;
            report.MetadataDatabases = metadata.Databases.Count;
            report.MetadataLinkedServers = metadata.LinkedServers.Count;
            report.MetadataCompatibility = metadata.CompatibilityLevel;
            report.MetadataRevision = metadata.Revision;
            report.MetadataLoadedUtc = metadata.LoadedUtc == default(DateTime) ? (DateTime?)null : metadata.LoadedUtc;
            report.MetadataPublishedUtc = metadata.PublishedUtc == default(DateTime) ? (DateTime?)null : metadata.PublishedUtc;
            report.MetadataStale = metadata.IsStale;
            report.MetadataPartial = metadata.IsPartial;
        }

        private static void FillSettings(CompletionDebugReport report)
        {
            try
            {
                SettingsManager.SqlCompletionSettings settings = SettingsManager.GetSqlCompletionSettings();
                report.VisibleLimit = settings.maximumItems;
                report.SettingsSummary.Add(LocalizationManager.Format("commit key: {0}", settings.completionCommitKey));
                report.SettingsSummary.Add(LocalizationManager.Format("delay: {0} ms", settings.delayMilliseconds));
                report.SettingsSummary.Add(LocalizationManager.Format("maximum items: {0}", settings.maximumItems));
                report.SettingsSummary.Add(LocalizationManager.Format("object details: {0}", settings.showObjectDetails));
                report.SettingsSummary.Add(LocalizationManager.Format("column picker: {0}", settings.enableColumnPicker));
                report.SettingsSummary.Add(LocalizationManager.Format("recent-use ranking: {0}", settings.preferRecentlyUsed));
            }
            catch (Exception)
            {
                // Settings are a diagnostic detail, never a reason to lose the report.
            }
        }

        private static void FillItems(CompletionDebugReport report, CompletionContext context,
            IReadOnlyList<CompletionItem> candidates, IReadOnlyList<CompletionItem> visible, MetadataSnapshot metadata)
        {
            report.CandidateCount = candidates?.Count ?? 0;
            report.VisibleCount = visible?.Count ?? 0;

            var localNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DatabaseObjectMetadata local in context.LocalObjects)
            {
                if (!string.IsNullOrEmpty(local.QualifiedName)) localNames.Add(local.QualifiedName);
                if (!string.IsNullOrEmpty(local.Name)) localNames.Add(local.Name);
            }

            // The filter's ranking inputs are reproduced here so a surprising row can be explained:
            // item score, the match channel and the recent-use boost all show separately.
            Dictionary<string, int> boosts = null;
            try { boosts = CompletionUsageStore.BoostMap(); } catch (Exception) { }
            bool allowFuzzy = report.CandidateCount <= 4000;
            string prefix = context.Prefix ?? string.Empty;

            var distribution = new Dictionary<string, int>(StringComparer.Ordinal);
            int shown = Math.Min(report.VisibleCount, MaximumRows);
            for (int i = 0; i < shown; i++)
            {
                CompletionItem item = visible[i];
                if (item == null) continue;
                CompletionDebugItem row = Describe(item, i + 1, prefix, allowFuzzy, boosts, localNames);
                report.Items.Add(row);
                int count;
                distribution.TryGetValue(row.Source ?? string.Empty, out count);
                distribution[row.Source ?? string.Empty] = count + 1;
            }
            foreach (KeyValuePair<string, int> pair in distribution.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal))
                report.SourceDistribution.Add(pair);

            // When nothing matched, the rows that were filtered out explain the empty popup.
            if (report.VisibleCount == 0 && candidates != null)
            {
                int sample = Math.Min(candidates.Count, MaximumSampleRows);
                for (int i = 0; i < sample; i++)
                {
                    CompletionItem item = candidates[i];
                    if (item == null) continue;
                    report.SampleCandidates.Add(Describe(item, i + 1, prefix, allowFuzzy, boosts, localNames));
                }
            }
        }

        private static CompletionDebugItem Describe(CompletionItem item, int rank, string prefix,
            bool allowFuzzy, Dictionary<string, int> boosts, HashSet<string> localNames)
        {
            string insertText;
            try { insertText = item.InsertText ?? string.Empty; }
            catch (Exception) { insertText = string.Empty; }
            string description;
            try { description = item.Description ?? string.Empty; }
            catch (Exception) { description = string.Empty; }
            int match = -1;
            int boost = 0;
            try
            {
                match = SqlCompletionAnalyzer.MatchItem(item, prefix, allowFuzzy);
                boost = CompletionUsageStore.Boost(boosts, item);
            }
            catch (Exception)
            {
            }

            return new CompletionDebugItem
            {
                Rank = rank,
                Kind = item.Kind.ToString(),
                DisplayText = item.DisplayText ?? string.Empty,
                InsertText = insertText,
                Score = item.Score,
                MatchScore = match,
                UsageBoost = boost,
                Source = CompletionDebugText.DescribeItemSource(item, localNames),
                Description = description,
                IsSystem = item.IsSystem
            };
        }

        /// <summary>
        /// Cross-checks the list against sources that are not the list itself: the prefix/limit
        /// counts, the columns of the table the caret is on, the variables in scope and the table
        /// sources in the snapshot.  A gap here is what "the suggestions are incomplete" looks like
        /// as data, and it is reported before the popup ever shows a row.
        /// </summary>
        private static void FillCompleteness(CompletionDebugReport report, CompletionContext context,
            IReadOnlyList<CompletionItem> candidates, IReadOnlyList<CompletionItem> visible, MetadataSnapshot metadata)
        {
            int generated = candidates?.Count ?? 0;
            int matched = visible?.Count ?? 0;
            int limit = report.VisibleLimit;
            report.FilteredOutCount = Math.Max(0, generated - matched);
            report.TruncatedCount = limit > 0 ? Math.Max(0, matched - limit) : 0;

            report.Checks.Add(new CompletionDebugCheck
            {
                Label = LocalizationManager.T("candidate pipeline"),
                Expected = LocalizationManager.Format("generated {0}", generated),
                Offered = LocalizationManager.Format("matched {0} · shown {1}", matched,
                    limit > 0 ? Math.Min(matched, limit) : matched),
                Detail = LocalizationManager.Format("filtered out by the prefix: {0} · over the display limit: {1}",
                    report.FilteredOutCount, report.TruncatedCount)
            });

            DatabaseObjectMetadata target = ResolveTargetObject(context, metadata);
            if (target != null && target.Columns.Count > 0)
            {
                var expected = new List<string>();
                var seenColumn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ColumnMetadata column in target.Columns)
                    if (column != null && !string.IsNullOrEmpty(column.Name) && seenColumn.Add(column.Name))
                        expected.Add(column.Name);

                var offered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (CompletionItem item in candidates ?? (IReadOnlyList<CompletionItem>)Array.Empty<CompletionItem>())
                    if (item != null && item.Kind == CompletionItemKind.Column && !string.IsNullOrEmpty(item.DisplayText))
                        offered.Add(item.DisplayText);

                var missing = expected.Where(name => !offered.Contains(name)).ToList();
                var extra = offered
                    .Where(name => expected.All(e => !string.Equals(e, name, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                string detail = missing.Count == 0
                    ? LocalizationManager.T("every column of the source is offered")
                    : LocalizationManager.Format("missing: {0}", string.Join(", ", missing.Take(20)));
                if (extra.Count > 0)
                    detail += " · " + LocalizationManager.Format("unexpected columns: {0}", string.Join(", ", extra.Take(20)));

                report.Checks.Add(new CompletionDebugCheck
                {
                    Label = LocalizationManager.T("column coverage"),
                    Expected = LocalizationManager.Format("{0} columns of {1}", expected.Count,
                        string.IsNullOrEmpty(target.QualifiedName) ? target.Name : target.QualifiedName),
                    Offered = LocalizationManager.Format("{0} offered", offered.Count),
                    Detail = detail,
                    HasGap = missing.Count > 0 || extra.Count > 0
                });
            }

            var expectedVariables = new List<string>();
            var seenVariable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DeclaredVariableInfo variable in context.DeclaredVariables ?? (IEnumerable<DeclaredVariableInfo>)Array.Empty<DeclaredVariableInfo>())
                AddVariable(expectedVariables, seenVariable, variable);
            foreach (DeclaredVariableInfo variable in context.BatchVariables ?? (IEnumerable<DeclaredVariableInfo>)Array.Empty<DeclaredVariableInfo>())
                AddVariable(expectedVariables, seenVariable, variable);

            if (expectedVariables.Count > 0)
            {
                var offeredVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (CompletionItem item in candidates ?? (IReadOnlyList<CompletionItem>)Array.Empty<CompletionItem>())
                    if (item != null && !string.IsNullOrEmpty(item.DisplayText) && item.DisplayText[0] == '@')
                        offeredVariables.Add(item.DisplayText);

                var missing = expectedVariables.Where(name => !offeredVariables.Contains(name)).ToList();
                report.Checks.Add(new CompletionDebugCheck
                {
                    Label = LocalizationManager.T("variable coverage"),
                    Expected = LocalizationManager.Format("{0} variables in scope", expectedVariables.Count),
                    Offered = LocalizationManager.Format("{0} offered", offeredVariables.Count),
                    Detail = missing.Count == 0
                        ? LocalizationManager.T("every variable in scope is offered")
                        : LocalizationManager.Format("missing: {0}", string.Join(", ", missing.Take(20))),
                    HasGap = missing.Count > 0
                });
            }

            if (metadata != null && metadata.Objects.Count > 0
                && (context.Kind == CompletionContextKind.DataSource || context.Kind == CompletionContextKind.Join))
            {
                var expectedObjects = metadata.Objects
                    .Where(o => o != null && IsSourceObject(o.Kind) && !string.IsNullOrEmpty(o.Name))
                    .Select(o => o.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (expectedObjects.Count > 0)
                {
                    var offeredObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (CompletionItem item in candidates ?? (IReadOnlyList<CompletionItem>)Array.Empty<CompletionItem>())
                        if (item != null && IsSourceObject(item.Kind) && !string.IsNullOrEmpty(item.DisplayText))
                            offeredObjects.Add(item.DisplayText);

                    // Counts only: BuildCandidates may scope kinds or schemas, so a name diff here
                    // would be a false alarm.  "Nothing offered from a snapshot full of tables" is not.
                    report.Checks.Add(new CompletionDebugCheck
                    {
                        Label = LocalizationManager.T("table source coverage"),
                        Expected = LocalizationManager.Format("{0} tables/views in the snapshot", expectedObjects.Count),
                        Offered = LocalizationManager.Format("{0} offered before the prefix filter", offeredObjects.Count),
                        Detail = offeredObjects.Count == 0
                            ? LocalizationManager.T("the snapshot has table sources but none reached the list")
                            : LocalizationManager.T("table sources reached the list; the prefix filter decides what is shown"),
                        HasGap = offeredObjects.Count == 0
                    });
                }
            }
        }

        private static bool IsSourceObject(CompletionItemKind kind)
        {
            return kind == CompletionItemKind.Table || kind == CompletionItemKind.View
                || kind == CompletionItemKind.Synonym;
        }

        private static void AddVariable(List<string> names, HashSet<string> seen, DeclaredVariableInfo variable)
        {
            if (variable == null || string.IsNullOrEmpty(variable.Name)) return;
            string name = variable.Name[0] == '@' ? variable.Name : "@" + variable.Name;
            if (seen.Add(name)) names.Add(name);
        }

        /// <summary>
        /// The table this request is completing members of: the target object, the written
        /// qualifier's alias, or a script-local object (table variable / #temp table).
        /// </summary>
        private static DatabaseObjectMetadata ResolveTargetObject(CompletionContext context, MetadataSnapshot metadata)
        {
            DatabaseObjectMetadata target = FindObject(metadata, context.TargetObject);
            if (target == null && !string.IsNullOrWhiteSpace(context.Qualifier) && context.Aliases != null)
            {
                string name;
                if (context.Aliases.TryGetValue(context.Qualifier, out name)) target = FindObject(metadata, name);
            }
            if (target == null && !string.IsNullOrWhiteSpace(context.TargetObject))
            {
                foreach (DatabaseObjectMetadata local in context.LocalObjects)
                    if (local != null
                        && (string.Equals(local.Name, context.TargetObject, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(local.QualifiedName, context.TargetObject, StringComparison.OrdinalIgnoreCase)))
                        return local;
            }
            return target;
        }

        private static DatabaseObjectMetadata FindObject(MetadataSnapshot metadata, string target)
        {
            if (metadata == null || string.IsNullOrWhiteSpace(target)) return null;
            try
            {
                string cleaned = DatabaseIdentifier.NormalizeSqlServer(target);
                DatabaseObjectMetadata match = metadata.GetIndex().Find(cleaned,
                    (o, t) => SqlCompletionAnalyzer.ObjectMatches(o.QualifiedName, t) || SqlCompletionAnalyzer.ObjectMatches(o.Name, t));
                return match;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Full human-readable report: the panel's plain text and the copied text.</summary>
        public string BuildPlainText() => CompletionDebugText.BuildPlainText(this);

        /// <summary>Markdown report addressed to an agent, with the data needed to fix the ranking.</summary>
        public string BuildAgentPrompt() => CompletionDebugText.BuildAgentPrompt(this);
    }
}