using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MSSQLTool.Editor;
using MSSQLTool.Model;

namespace MSSQLTool.Completion
{
    /// <summary>Everything the hover preview shows about one object.</summary>
    internal sealed class SqlObjectPreview
    {
        /// <summary>Language-neutral resource key, translated when the popup is rendered.</summary>
        public string KindLabel { get; set; }
        public string QualifiedName { get; set; }
        public string Description { get; set; }
        public string Definition { get; set; }
        public string Usage { get; set; }
        public string Example { get; set; }
        /// <summary>Column summary, used when the object has no source of its own.</summary>
        public List<string> Columns { get; set; }
        /// <summary>True when the catalog says the object is a module but the text is not readable.</summary>
        public bool SourceUnavailable { get; set; }
    }

    /// <summary>
    /// Reads what a hovered object is: the module source for procedures, views, triggers and
    /// functions, the object description (MS_Description) for everything else.
    ///
    /// The lookup is one short catalog query per hovered name, cached for a few minutes and
    /// dropped when the metadata cache notices a schema change, so moving the pointer along a
    /// statement does not issue a query per character.
    /// </summary>
    internal static class SqlObjectPreviewService
    {
        private const int QueryTimeoutSeconds = 5;
        private const int MaxCacheEntries = 200;
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

        /// <summary>How long the editor waits for the catalog before it shows nothing.</summary>
        private static readonly TimeSpan HoverTimeout = TimeSpan.FromSeconds(2);

        private sealed class CacheEntry
        {
            public Task<SqlObjectPreview> Task;
            public DateTime ExpiresUtc;
        }

        private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
            new ConcurrentDictionary<string, CacheEntry>(StringComparer.Ordinal);

        private static int reportedFailure;

        static SqlObjectPreviewService()
        {
            try
            {
                SqlMetadataCache.Invalidated += ClearCache;
                SqlMetadataCache.SnapshotPublished += _ => ClearCache();
            }
            catch (Exception)
            {
                // Tests construct this type without the package loaded.
            }
        }

        private static void ClearCache()
        {
            try
            {
                Cache.Clear();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>Preview for the name under the pointer, or null when there is nothing to show.</summary>
        internal static async Task<SqlObjectPreview> ResolveAsync(SqlObjectName name, ScriptFactoryAccess.ConnectionInfo info, CancellationToken token)
        {
            bool logging = ModuleLogSettings.IsEnabled(LogModule.Highlight);
            long started = logging ? Stopwatch.GetTimestamp() : 0;
            bool cacheHit = false;

            string target = name?.Name ?? string.Empty;
            if (!CanPreview(name) || token.IsCancellationRequested)
                return Complete(target, null, "invalid name", cacheHit, started, logging);

            if (info == null || string.IsNullOrWhiteSpace(info.FullConnectionString))
                return Complete(target, null, "no connection", cacheHit, started, logging);

            string database = string.IsNullOrWhiteSpace(name.Database) ? info.Database : name.Database;
            string key = CanShareConnectionCache(info) ? KeyOf(info, database, name.Schema, name.Name) : null;
            DatabaseObjectMetadata item = null;
            try
            {
                if (key != null && !string.IsNullOrWhiteSpace(name.Schema)
                    && string.Equals(database, info.Database, StringComparison.Ordinal)
                    && SqlMetadataCache.TryGetCached(info, out MetadataSnapshot metadata))
                {
                    item = metadata.Objects.FirstOrDefault(o => !o.IsExternal
                        && string.Equals(o.Schema, name.Schema, StringComparison.Ordinal)
                        && string.Equals(o.Name, name.Name, StringComparison.Ordinal));
                }
            }
            catch (Exception)
            {
                item = null;
            }

            SqlObjectPreview preview = null;
            string origin = "catalog";
            try
            {
                Task<SqlObjectPreview> load = LoadAsync(key, info, database, name.Schema, name.Name, out cacheHit);
                Task finished = await Task.WhenAny(load, Task.Delay(HoverTimeout, token)).ConfigureAwait(false);
                if (token.IsCancellationRequested) return null;
                if (finished == load) preview = await load.ConfigureAwait(false);
                else origin = "timeout";
            }
            catch (Exception)
            {
                origin = "error";
            }

            if (token.IsCancellationRequested) return null;
            preview = WithMetadata(preview, item);
            return Complete(target, preview, cacheHit ? "cache" : origin, cacheHit, started, logging);
        }

        internal static bool CanPreview(SqlObjectName name)
            => name != null && !string.IsNullOrWhiteSpace(name.Name) && string.IsNullOrEmpty(name.Server);

        private static bool CanShareConnectionCache(ScriptFactoryAccess.ConnectionInfo info)
            => string.IsNullOrEmpty(info.AccessToken) && info.AccessTokenCallback == null && info.Credential == null;

        /// <summary>
        /// Returns the preview when it has something to show, and writes the hover line for the
        /// highlight switch first.  Kept as a method (not a local function) so the module the line
        /// belongs to is read from this class.
        /// </summary>
        private static SqlObjectPreview Complete(string target, SqlObjectPreview preview, string origin,
            bool cacheHit, long started, bool logging)
        {
            if (logging) LogPreview(target, preview, origin, cacheHit, started);
            return HasBody(preview) ? preview : null;
        }

        private static void LogPreview(string target, SqlObjectPreview preview, string origin, bool cacheHit, long started)
        {
            try
            {
                double elapsed = started == 0 ? 0 : (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                string body = preview == null
                    ? "none"
                    : (preview.KindLabel ?? "?")
                        + " definition=" + (preview.Definition == null ? 0 : preview.Definition.Length)
                        + " description=" + (preview.Description == null ? 0 : preview.Description.Length)
                        + " columns=" + (preview.Columns == null ? 0 : preview.Columns.Count)
                        + (preview.SourceUnavailable ? " sourceUnavailable=yes" : string.Empty);

                MSSQLToolPackage._logger?.Info("object preview name='" + target + "' origin=" + origin
                    + " cache=" + (cacheHit ? "hit" : "miss")
                    + " shown=" + HasBody(preview)
                    + " result=" + body
                    + " elapsed=" + elapsed.ToString("0.0") + "ms");
            }
            catch (Exception)
            {
                // Logging must never break the preview.
            }
        }

        /// <summary>The first non-empty line, on one line and bounded, for the preview log.</summary>
        internal static SqlObjectPreview WithMetadata(SqlObjectPreview catalog, DatabaseObjectMetadata item)
        {
            if (item == null) return catalog;
            var preview = new SqlObjectPreview
            {
                KindLabel = catalog?.KindLabel ?? KindLabel(item.Kind),
                QualifiedName = catalog?.QualifiedName ?? item.QualifiedName,
                Description = catalog?.Description ?? item.Description,
                Definition = catalog?.Definition,
                Usage = catalog?.Usage,
                Example = catalog?.Example,
                SourceUnavailable = catalog?.SourceUnavailable ?? false,
                Columns = catalog?.Columns
            };

            List<ColumnMetadata> columns = item.Columns;
            if (preview.Columns != null || columns == null || columns.Count == 0
                || !string.IsNullOrWhiteSpace(preview.Definition) || !string.IsNullOrWhiteSpace(preview.Usage)) return preview;

            preview.Columns = columns
                .OrderBy(c => c.Ordinal)
                .Select(c => c.Name + "  " + c.TypeDisplay + (c.IsNullable ? " NULL" : " NOT NULL"))
                .ToList();
            return preview;
        }

        internal static string BuildReferenceText(SqlScopeTree scope, SqlObjectName name, int position,
            MetadataSnapshot metadata)
        {
            if (scope == null) return null;
            var visible = scope.ReferenceSourcesAt(name.Start);
            SqlSource declaration = visible.FirstOrDefault(source => source.Start == name.Start);
            if (declaration != null)
                return scope.CteNames.Contains(declaration.ObjectName, StringComparer.OrdinalIgnoreCase)
                    ? SourceName(scope, declaration) : null;

            bool qualified = name.Qualifier != null;
            string lookup = qualified ? name.Qualifier : name.Name;
            var matches = visible.Where(source => source.Matches(lookup))
                .GroupBy(source => source.Depth).OrderByDescending(group => group.Key).FirstOrDefault();
            SqlSource resolved = matches?.Count() == 1 ? matches.First() : null;
            if (resolved != null && (qualified || resolved.AliasLength > 0))
            {
                string owner = SourceName(scope, resolved);
                if (!qualified || position < name.MemberStart)
                    return LocalizationManager.T("Source") + "  " + owner;

                return BuildColumnText(name.Name, owner, FindColumn(metadata, resolved, name.Name));
            }
            if (qualified || matches != null) return null;

            var columns = visible.Select(source => new { Source = source, Column = FindColumn(metadata, source, name.Name) })
                .Where(candidate => candidate.Column != null)
                .GroupBy(candidate => candidate.Source.Depth).OrderByDescending(group => group.Key).FirstOrDefault();
            if (columns == null) return null;
            if (columns.Count() > 1)
                return LocalizationManager.T("Ambiguous column") + "  " + name.Name + Environment.NewLine
                    + string.Join(Environment.NewLine, columns.Select(candidate => SourceName(scope, candidate.Source)));
            var match = columns.First();
            return BuildColumnText(name.Name, SourceName(scope, match.Source), match.Column);
        }

        private static string SourceName(SqlScopeTree scope, SqlSource source)
        {
            if (source.IsDerived) return LocalizationManager.T("Derived table") + "  " + source.Alias;
            if (scope.CteNames.Contains(source.ObjectName, StringComparer.OrdinalIgnoreCase))
                return LocalizationManager.T("CTE") + "  " + source.ObjectName;
            return source.ObjectName;
        }

        private static ColumnMetadata FindColumn(MetadataSnapshot metadata, SqlSource source, string column)
        {
            if (metadata == null || string.IsNullOrEmpty(source.ObjectName)) return null;
            var owners = metadata.Objects.Where(item =>
                string.Equals(item.QualifiedName, source.ObjectName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Name, source.ObjectName, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (owners.Count != 1) return null;
            return owners[0].Columns.FirstOrDefault(item => string.Equals(item.Name, column, StringComparison.OrdinalIgnoreCase));
        }

        private static string BuildColumnText(string name, string source, ColumnMetadata column)
        {
            string text = LocalizationManager.T("Column") + "  " + name;
            if (column != null) text += "  " + column.TypeDisplay + (column.IsNullable ? " NULL" : " NOT NULL");
            text += Environment.NewLine + LocalizationManager.T("Source") + "  " + source;
            if (!string.IsNullOrWhiteSpace(column?.Description)) text += Environment.NewLine + column.Description.Trim();
            return text;
        }

        private static bool HasBody(SqlObjectPreview preview)
        {
            if (preview == null) return false;
            return !string.IsNullOrWhiteSpace(preview.Definition)
                || !string.IsNullOrWhiteSpace(preview.Usage)
                || !string.IsNullOrWhiteSpace(preview.Description)
                || (preview.Columns != null && preview.Columns.Count > 0)
                || preview.SourceUnavailable;
        }

        private static Task<SqlObjectPreview> LoadAsync(string key, ScriptFactoryAccess.ConnectionInfo info,
            string database, string schema, string name, out bool cacheHit)
        {
            cacheHit = false;
            if (key == null) return Task.Run(() => Query(info, database, schema, name));
            lock (Cache)
            {
                if (Cache.TryGetValue(key, out CacheEntry entry))
                {
                    if (!entry.Task.IsCompleted) return entry.Task;
                    if (DateTime.UtcNow < entry.ExpiresUtc && entry.Task.Status == TaskStatus.RanToCompletion
                        && entry.Task.Result != null)
                    {
                        cacheHit = true;
                        return entry.Task;
                    }
                }
                if (Cache.Count >= MaxCacheEntries) Cache.Clear();
                Task<SqlObjectPreview> load = Task.Run(() => Query(info, database, schema, name));
                Cache[key] = new CacheEntry { Task = load, ExpiresUtc = DateTime.UtcNow + CacheLifetime };
                return load;
            }
        }

        internal static string KeyOf(ScriptFactoryAccess.ConnectionInfo info, string database, string schema, string name)
        {
            string Part(string value) => (value?.Length ?? 0) + ":" + value;
            using (var hash = System.Security.Cryptography.SHA256.Create())
            {
                string connection = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(info.FullConnectionString)));
                return connection + Part(database) + Part(schema) + Part(name);
            }
        }

        private static SqlObjectPreview Query(ScriptFactoryAccess.ConnectionInfo info, string database, string schema, string name)
        {
            try
            {
                using (var connection = info.CreateSqlConnection(string.IsNullOrWhiteSpace(database) ? null : database,
                    SettingsManager.GetSqlCompletionSettings().trustServerCertificate))
                {
                    var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection.ConnectionString);
                    if (builder.ConnectTimeout <= 0 || builder.ConnectTimeout > QueryTimeoutSeconds)
                    {
                        builder.ConnectTimeout = QueryTimeoutSeconds;
                        connection.ConnectionString = builder.ConnectionString;
                    }

                    // A cross-database name is read through the three-part view so the same query
                    // works for a name qualified with another database.
                    string prefix = string.Empty;
                    if (!string.IsNullOrWhiteSpace(database)
                        && !string.Equals(builder.InitialCatalog, database, StringComparison.OrdinalIgnoreCase))
                    {
                        prefix = "[" + database.Replace("]", "]]") + "].";
                    }

                    connection.Open();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandTimeout = QueryTimeoutSeconds;
                        command.CommandText = BuildQuery(prefix);
                        command.Parameters.AddWithValue("@name", name);
                        command.Parameters.AddWithValue("@schema", string.IsNullOrWhiteSpace(schema) ? (object)DBNull.Value : schema);

                        using (var reader = command.ExecuteReader())
                        {
                            if (!reader.Read()) return null;
                            string kind = reader.GetString(1);
                            bool function = kind.IndexOf("FUNCTION", StringComparison.Ordinal) >= 0;
                            var preview = new SqlObjectPreview
                            {
                                QualifiedName = reader.IsDBNull(0) ? name : reader.GetString(0),
                                KindLabel = KindLabel(kind),
                                Definition = function || reader.IsDBNull(2) ? null : reader.GetString(2),
                                Description = reader.IsDBNull(3) ? null : reader.GetString(3),
                                SourceUnavailable = !function && reader.GetInt32(4) == 1
                            };
                            if (reader.NextResult() && (kind == "USER_TABLE" || kind == "EXTERNAL_TABLE" || kind == "SYSTEM_TABLE"))
                            {
                                preview.Columns = new List<string>();
                                while (reader.Read())
                                    preview.Columns.Add(reader.GetString(0) + "  " + ReadType(reader) +
                                        (reader.GetBoolean(5) ? " NULL" : " NOT NULL"));
                            }
                            if (reader.NextResult() && function)
                            {
                                var parameters = new List<string>();
                                var arguments = new List<string>();
                                string returnType = kind.IndexOf("TABLE", StringComparison.Ordinal) >= 0 ? "TABLE" : null;
                                while (reader.Read())
                                {
                                    if (reader.GetInt32(5) == 0) returnType = ReadType(reader);
                                    else
                                    {
                                        arguments.Add(reader.GetString(0));
                                        parameters.Add(reader.GetString(0) + " " + ReadType(reader));
                                    }
                                }
                                preview.Usage = preview.QualifiedName + "(" + string.Join(", ", parameters) + ")"
                                    + (returnType == null ? string.Empty : " RETURNS " + returnType);
                                preview.Example =
                                    (kind.IndexOf("TABLE", StringComparison.Ordinal) >= 0 ? "SELECT * FROM " : "SELECT ") +
                                    preview.QualifiedName + "(" + string.Join(", ", arguments) + ");";
                            }
                            return preview;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref reportedFailure, 1) == 0)
                {
                    MSSQLToolPackage._logger?.Warn("SQL object preview could not read the catalog: " + ex.GetType().Name);
                }
                return null;
            }
        }

        private static string ReadType(Microsoft.Data.SqlClient.SqlDataReader reader)
            => SqlTypeDisplay.Format(reader.GetString(1), reader.GetInt16(2), reader.GetByte(3), reader.GetByte(4));

        private static string BuildQuery(string prefix)
        {
            return @"
DECLARE @objectId int;
SELECT TOP (1) @objectId = o.object_id
FROM " + prefix + @"sys.objects o
JOIN " + prefix + @"sys.schemas s ON s.schema_id = o.schema_id
WHERE o.name = @name
  AND ((@schema IS NOT NULL AND s.name = @schema)
       OR (@schema IS NULL AND s.name IN (SCHEMA_NAME(), N'dbo')))
ORDER BY CASE WHEN s.name = SCHEMA_NAME() THEN 0 ELSE 1 END;

SELECT
       QUOTENAME(s.name) + '.' + QUOTENAME(o.name),
       o.type_desc,
       m.definition,
       CONVERT(nvarchar(4000), (SELECT TOP (1) ep.value FROM " + prefix + @"sys.extended_properties ep
              WHERE ep.class = 1 AND ep.major_id = o.object_id AND ep.minor_id = 0 AND ep.name = N'MS_Description')),
       CASE WHEN o.type IN ('P', 'V', 'TR') AND m.definition IS NULL THEN 1 ELSE 0 END
FROM " + prefix + @"sys.objects o
JOIN " + prefix + @"sys.schemas s ON s.schema_id = o.schema_id
LEFT JOIN " + prefix + @"sys.sql_modules m ON m.object_id = o.object_id
WHERE o.object_id = @objectId;

SELECT c.name, t.name, c.max_length, c.precision, c.scale, c.is_nullable
FROM " + prefix + @"sys.columns c
JOIN " + prefix + @"sys.types t ON t.user_type_id = c.user_type_id
WHERE c.object_id = @objectId
ORDER BY c.column_id;

SELECT p.name, t.name, p.max_length, p.precision, p.scale, p.parameter_id
FROM " + prefix + @"sys.parameters p
JOIN " + prefix + @"sys.types t ON t.user_type_id = p.user_type_id
WHERE p.object_id = @objectId
ORDER BY p.parameter_id;";
        }

        /// <summary>Popup text: what the object is, its description and its source.</summary>
        internal static string BuildText(SqlObjectPreview preview)
        {
            if (!HasBody(preview)) return null;

            var lines = new List<string>();
            string header = (LocalizationManager.T(preview.KindLabel ?? "Object") + "  " + (preview.QualifiedName ?? string.Empty)).Trim();
            lines.Add(header);

            if (!string.IsNullOrWhiteSpace(preview.Definition))
            {
                lines.Add(string.Empty);
                lines.Add(preview.Definition);
            }
            else if (!string.IsNullOrWhiteSpace(preview.Usage))
            {
                lines.Add(preview.Usage);
                if (!string.IsNullOrWhiteSpace(preview.Example))
                    lines.Add(LocalizationManager.T("Example:") + " " + preview.Example);
            }
            else if (preview.Columns != null && preview.Columns.Count > 0)
            {
                lines.Add(string.Empty);
                lines.Add(LocalizationManager.T("Columns:"));
                lines.AddRange(preview.Columns);
            }
            if (!string.IsNullOrWhiteSpace(preview.Description)) lines.Add(preview.Description.Trim());
            if (preview.SourceUnavailable && string.IsNullOrWhiteSpace(preview.Definition))
            {
                lines.Add(string.Empty);
                lines.Add(LocalizationManager.T("Source is unavailable. The object may be encrypted or you may lack VIEW DEFINITION permission."));
            }

            return string.Join(Environment.NewLine, lines);
        }

        internal static string KindLabel(string typeDescription)
        {
            if (string.IsNullOrWhiteSpace(typeDescription)) return null;

            if (typeDescription == "USER_TABLE" || typeDescription == "SYSTEM_TABLE") return "Table";
            if (typeDescription == "EXTERNAL_TABLE") return "External table";
            if (typeDescription == "VIEW") return "View";
            if (typeDescription == "SYNONYM") return "Synonym";
            if (typeDescription == "SEQUENCE_OBJECT") return "Sequence";
            if (typeDescription.IndexOf("PROCEDURE", StringComparison.Ordinal) >= 0) return "Procedure";
            if (typeDescription.IndexOf("TRIGGER", StringComparison.Ordinal) >= 0) return "Trigger";
            if (typeDescription.IndexOf("FUNCTION", StringComparison.Ordinal) >= 0) return "Function";
            return null;
        }

        private static string KindLabel(CompletionItemKind kind)
        {
            switch (kind)
            {
                case CompletionItemKind.Procedure: return "Procedure";
                case CompletionItemKind.View: return "View";
                case CompletionItemKind.Function: return "Function";
                case CompletionItemKind.Table: return "Table";
                case CompletionItemKind.Synonym: return "Synonym";
                case CompletionItemKind.Sequence: return "Sequence";
                case CompletionItemKind.Type: return "Type";
                default: return null;
            }
        }
    }
}
