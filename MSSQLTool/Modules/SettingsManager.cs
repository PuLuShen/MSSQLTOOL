using Microsoft.Win32;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace MSSQLTool
{


    public class SettingsManager
    {

        public class HealthDashboardServerQueryTexts
        {
            #region m_BlockingRequestsQuery
            private const string m_BlockingRequestsQuery = @"
WITH blocking
AS (SELECT [session_id] AS [spid],
           percent_complete,
           blocked,
           waittime,
           DB_NAME(sp.[dbid]) AS [Database],
           nt_username AS [User],
           er.[status] AS [Status],
           wait_type AS [Wait],
           SUBSTRING(qt.[text], 
				er.statement_start_offset / 2, 
				(CASE 
					WHEN er.statement_end_offset = -1 
						THEN LEN(CONVERT (NVARCHAR (MAX), qt.text)) * 2 
					ELSE er.statement_end_offset 
				END - er.statement_start_offset) / 2) AS [Individual Query],
           qt.[text] AS [Parent Query],
           [program_name] AS Program,
           hostname,
           cpu_time,
           reads,
           start_time,
           sp.login_time,
           sp.last_batch,
           sp.cmd
    FROM sys.dm_exec_requests AS er
         INNER JOIN sys.sysprocesses AS sp ON er.[session_id] = sp.spid 
         CROSS APPLY sys.dm_exec_sql_text(er.[sql_handle]) AS qt
    WHERE [session_id] > 50 AND [session_id] NOT IN (@@SPID))
SELECT * FROM blocking WHERE blocked <> 0
UNION ALL
SELECT * FROM blocking WHERE spid IN (SELECT blocked FROM blocking WHERE blocked <> 0);
";
            #endregion

            #region m_DatabaseLogUsageInfo
            private const string m_DatabaseLogUsageInfo = @"
SELECT db.[name] AS [Database Name],
       SUSER_SNAME(db.owner_sid) AS [Database Owner],
       db.[compatibility_level] AS [DB Compatibility Level],
       db.recovery_model_desc AS [Recovery Model],
       db.log_reuse_wait_desc AS [Log Reuse Wait Description],
       CONVERT (DECIMAL (18, 2), ds.cntr_value / 1024.0) AS [Total Data File Size on Disk (MB)],
       CONVERT (DECIMAL (18, 2), ls.cntr_value / 1024.0) AS [Total Log File Size on Disk (MB)],
       CONVERT (DECIMAL (18, 2), lu.cntr_value / 1024.0) AS [Log File Used (MB)],
       CAST (CAST (lu.cntr_value AS FLOAT) / CAST (ls.cntr_value AS FLOAT) AS DECIMAL (18, 2)) * 100 AS [Log Used %],
       db.page_verify_option_desc AS [Page Verify Option],
       db.user_access_desc,
       db.state_desc,
       db.containment_desc,
       db.is_auto_create_stats_on,
       db.is_auto_update_stats_on,
       db.is_auto_update_stats_async_on,
       db.is_parameterization_forced,
       db.snapshot_isolation_state_desc,
       db.is_read_committed_snapshot_on,
       db.is_auto_close_on,
       db.is_auto_shrink_on,
       db.target_recovery_time_in_seconds,
       db.is_cdc_enabled,
       db.is_published,
       db.is_distributor,
       db.is_sync_with_backup,
       db.group_database_id,
       db.replica_id,
       db.is_memory_optimized_elevate_to_snapshot_on,
       db.delayed_durability_desc,
       db.is_query_store_on,
       db.is_master_key_encrypted_by_server,
       db.is_encrypted,
       de.encryption_state,
       de.percent_complete,
       de.key_algorithm,
       de.key_length
FROM sys.databases AS db WITH (NOLOCK)
     LEFT OUTER JOIN sys.dm_os_performance_counters AS lu WITH (NOLOCK) ON db.name = lu.instance_name
     LEFT OUTER JOIN sys.dm_os_performance_counters AS ls WITH (NOLOCK) ON db.name = ls.instance_name
     LEFT OUTER JOIN sys.dm_os_performance_counters AS ds WITH (NOLOCK) ON db.name = ds.instance_name
     LEFT OUTER JOIN sys.dm_database_encryption_keys AS de WITH (NOLOCK) ON db.database_id = de.database_id
WHERE lu.counter_name LIKE N'Log File(s) Used Size (KB)%'
      AND ls.counter_name LIKE N'Log File(s) Size (KB)%'
      AND ds.counter_name LIKE N'Data File(s) Size (KB)%'
      AND ls.cntr_value > 0
ORDER BY db.[name]
OPTION (RECOMPILE);
";
            #endregion

            #region m_DatabaseInfo
            // TODO ??
            private const string m_DatabaseInfo = @"
SELECT * FROM sys.databases;
";
            #endregion

            #region m_AlwaysOnStatus
            private const string m_AlwaysOnStatus = @"
SELECT ag.[name] AS [AG Name],
       ar.replica_server_name,
       ar.availability_mode_desc,
       adc.[database_name],
       drs.is_local,
       drs.is_primary_replica,
       drs.synchronization_state_desc,
       drs.is_commit_participant,
       drs.synchronization_health_desc,
       drs.last_commit_time,
       drs.last_sent_time,
       drs.last_received_time,
       drs.last_hardened_time,
       drs.last_redone_time,
       drs.log_send_queue_size,
       drs.log_send_rate,
       drs.redo_queue_size,
       drs.redo_rate
FROM sys.dm_hadr_database_replica_states AS drs WITH (NOLOCK)
     INNER JOIN sys.availability_databases_cluster AS adc WITH (NOLOCK)
		ON drs.group_id = adc.group_id AND drs.group_database_id = adc.group_database_id
     INNER JOIN sys.availability_groups AS ag WITH (NOLOCK)
		ON ag.group_id = drs.group_id
     INNER JOIN sys.availability_replicas AS ar WITH (NOLOCK)
		ON drs.group_id = ar.group_id AND drs.replica_id = ar.replica_id
ORDER BY ag.[name], ar.replica_server_name, adc.[database_name]
OPTION (RECOMPILE);
";
            #endregion

            #region m_spWhoIsActive
            private const string m_spWhoIsActive = @"EXEC sp_WhoIsActive @show_sleeping_spids = 0
	--,@get_plans = 1
	--,@get_full_inner_text = 1
	--,@get_outer_command = 1
	--,@get_locks = 1
	--,@find_block_leaders = 1;";
            #endregion

            #region m_DatabaseBackupDetailedInfo
            private const string m_DatabaseBackupDetailedInfo = @"
WITH LastFullBackups
AS (SELECT s.[database_name] AS DatabaseName,
           MAX(s.backup_set_id) AS BackupSetId
    FROM msdb.dbo.backupset AS s
    WHERE s.[type] = 'D'
    GROUP BY s.[database_name]),
 LastDiffBackups
AS (SELECT s.[database_name] AS DatabaseName,
           MAX(s.backup_set_id) AS BackupSetId
    FROM msdb.dbo.backupset AS s
         INNER JOIN LastFullBackups AS f
             ON s.[database_name] = f.DatabaseName
            AND s.backup_set_id > f.BackupSetId
    WHERE s.[type] = 'I'
    GROUP BY s.[database_name]),
 LastLogBackups
AS (SELECT s.[database_name] AS DatabaseName,
           s.backup_set_id AS BackupSetId
    FROM msdb.dbo.backupset AS s
         INNER JOIN (SELECT DatabaseName,
                 MAX(BackupSetId) AS BackupSetId
          FROM (SELECT DatabaseName,
                       BackupSetId
                FROM LastFullBackups
                UNION ALL
                SELECT DatabaseName,
                       BackupSetId
                FROM LastDiffBackups) AS a
          GROUP BY DatabaseName) AS f
             ON s.[database_name] = f.DatabaseName
            AND s.backup_set_id > f.BackupSetId
    WHERE s.[type] = 'L')
SELECT sd.[name] AS DatabaseName,
       sd.recovery_model_desc,
       bsf.backup_finish_date AS FULL_lastFinishDate,
       CAST (bsf.compressed_backup_size / 1024 / 1024 / 1024. AS NUMERIC (15, 2)) AS FULL_sizeGb,
       bsd.backup_finish_date AS DIFF_lastFinishDate,
       CAST (bsd.compressed_backup_size / 1024 / 1024 / 1024. AS NUMERIC (15, 2)) AS DIFF_sizeGb,
       DATEDIFF(hour, COALESCE (bsd.backup_finish_date, bsf.backup_finish_date), GETDATE()) AS DATA_hoursSinceLastBackup,
       l.backup_finish_date AS LOG_lastFinishDate,
       DATEDIFF(minute, l.backup_finish_date, GETDATE()) AS LOG_minutesSinceLastBackup,
       l.LogBackupCount AS LOG_backupCount,
       CAST (l.compressed_backup_size / 1024 / 1024 / 1024. AS NUMERIC (15, 2)) AS LOG_sizeGb
FROM sys.databases AS sd
     LEFT OUTER JOIN LastFullBackups AS f
     INNER JOIN msdb.dbo.backupset AS bsf
         ON f.BackupSetId = bsf.backup_set_id
         ON f.DatabaseName = sd.[name]
     LEFT OUTER JOIN LastDiffBackups AS d
     INNER JOIN msdb.dbo.backupset AS bsd
         ON d.BackupSetId = bsd.backup_set_id
         ON sd.[name] = d.DatabaseName
     LEFT OUTER JOIN (SELECT l.DatabaseName,
                             COUNT(*) AS LogBackupCount,
                             MAX(bsl.backup_finish_date) AS backup_finish_date,
                             SUM(compressed_backup_size) AS compressed_backup_size
                      FROM LastLogBackups AS l
                           INNER JOIN msdb.dbo.backupset AS bsl
                               ON l.BackupSetId = bsl.backup_set_id
                      GROUP BY l.DatabaseName) AS l
         ON sd.[name] = l.DatabaseName
WHERE sd.[name] <> 'tempdb'
ORDER BY sd.[name];
";
            #endregion

            public string BlockingRequests;
            public string DatabaseLogUsageInfo;
            public string DatabaseInfo;
            public string AlwaysOnStatus;
            public string spWhoIsActive;
            public string DatabaseBackupDetailedInfo;

            public HealthDashboardServerQueryTexts()
            {
                BlockingRequests = m_BlockingRequestsQuery;
                DatabaseLogUsageInfo = m_DatabaseLogUsageInfo;
                DatabaseInfo = m_DatabaseInfo;
                AlwaysOnStatus = m_AlwaysOnStatus;
                spWhoIsActive = m_spWhoIsActive;
                DatabaseBackupDetailedInfo = m_DatabaseBackupDetailedInfo;
            }
        }

        public enum SnippetReplaceKey
        {
            Enter,
            ShiftEnter,
            Tab,
            CtrlSpace
        }

        /// <summary>Which key accepts the highlighted completion row.</summary>
        public enum CompletionCommitKey
        {
            Tab = 0,
            Enter = 1,
            TabOrEnter = 2
        }

        public class SnippetSettings
        {
            public bool useSnippets = false;
            public string snippetFolder = string.Empty;
            public SnippetReplaceKey replaceKey = SnippetReplaceKey.Tab;
            public string cursorMarker = "#";
        }

        public class AsteriskExpansionSettings
        {
            public bool useAsteriskExpansion = true;
            public SnippetReplaceKey triggerKey = SnippetReplaceKey.Tab;
        }

        /// <summary>
        /// The pre-profile formatting settings.  It is kept only so an installation that was
        /// configured before formatting profiles existed keeps its exact style: the JSON stored
        /// under the legacy registry value is migrated into a <see cref="FormatterOptions"/> the
        /// first time the new value is read.
        /// </summary>
        public class LegacyTSqlCodeFormatSettings
        {
            public bool removeNewLineAfterJoin = false;
            public bool addTabAfterJoinOn = false;
            public bool moveCrossJoinToNewLine = false;
            public bool formatCaseAsMultiline = false;
            public bool addNewLineBetweenStatementsInBlocks = false;
            public bool breakSprocParametersPerLine = false;
            public bool uppercaseBuiltInFunctions = false;
            public bool unindentBeginEndBlocks = false;
            public bool breakVariableDefinitionsPerLine = false;
            public bool breakSprocDefinitionParametersPerLine = false;

            // Options backed directly by SqlScriptGeneratorOptions.
            // Keyword casing: "Uppercase" | "Lowercase" | "PascalCase".
            public string keywordCasing = "Uppercase";
            public bool alignClauseBodies = false;
            public bool includeSemicolons = false;
            public int indentationSize = 4;
        }

        /// <summary>
        /// Conservative formatting for internal consumers (DDL exports, GitHub sync) so the
        /// user's personal style never leaks into generated artifacts.
        /// </summary>
        public static FormatterOptions GetNeutralFormatterOptions()
        {
            var options = new FormatterOptions { preset = nameof(FormatPreset.Custom) };
            options.casing.keywords = TokenCasing.Uppercase;
            options.casing.functions = TokenCasing.Uppercase;
            options.casing.dataTypes = TokenCasing.Uppercase;
            options.indent.indentSize = 4;
            return options;
        }

        public class FrequentlyUsedEmail
        {
            public string EmailAddress;
            public int UsedTimes;

            public FrequentlyUsedEmail(string emailAddress, int usedTimes)
            {
                EmailAddress = emailAddress;
                UsedTimes = usedTimes;
            }
        }

        public static byte[] Protect(byte[] data)
        {
            try
            {
                // Use the current user scope to encrypt the data.
                return ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException e)
            {
                Console.WriteLine($"A cryptographic error occurred: {e.Message}");
                return null;
            }
        }

        public static byte[] Unprotect(byte[] data)
        {
            try
            {
                // Decrypt the data using the current user scope.
                return ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException e)
            {
                Console.WriteLine($"A cryptographic error occurred: {e.Message}");
                return null;
            }
        }

        private static RegistryKey GetRoot()
        {
            var settingKeyRoot = Registry.CurrentUser.CreateSubKey(@"MSSQLTool");
            var settingsKey = settingKeyRoot.CreateSubKey("Settings");

            return settingsKey;
        }

        // Registry I/O sits on the completion hot path (settings are read several
        // times per keystroke and once per suggested item), so values are cached
        // in memory. SaveRegisterValue keeps the cache coherent. The persisted
        // store is the registry by default and a settings file inside the data
        // folder once the user configures one; SettingsStore picks between them.
        private static readonly ConcurrentDictionary<string, string> RegisterValueCache =
            new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        private static string GetRegisterValue(string parameter)
        {
            return RegisterValueCache.GetOrAdd(parameter ?? string.Empty, ReadRegisterValue);
        }

        private static string ReadRegisterValue(string parameter)
        {
            try
            {
                return SettingsStore.Read(parameter) ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static bool SaveRegisterValue(string parameterName, string parameterValue)
        {
            try
            {
                bool saved = SettingsStore.Write(parameterName, parameterValue);

                if (saved) RegisterValueCache[parameterName] = parameterValue;
                return saved;
            }
            catch (Exception)
            {
                RegisterValueCache.TryRemove(parameterName ?? string.Empty, out string _);
                return false;
            }
        }

        /// <summary>
        /// Drops every cached setting so the next read comes from the store again.  Called after the
        /// settings location changed (the data folder moved), where the cached values were read from
        /// the previous store.
        /// </summary>
        internal static void InvalidateSettingsCache()
        {
            RegisterValueCache.Clear();
            cachedFormatterOptions = null;
            lock (colorSettingsCacheLock)
            {
                colorSettingsCache = null;
                colorSettingsCacheUtc = DateTime.MinValue;
            }
        }

        /// <summary>
        /// Overrides one setting for this process only, without touching any store; a null value
        /// drops the override.  The regression tests use it to pin values they assert on, because a
        /// test that saved such a value would rewrite the settings of the machine it runs on.
        /// </summary>
        internal static void OverrideCachedValue(string name, string value)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (value == null) RegisterValueCache.TryRemove(name, out string _);
            else RegisterValueCache[name] = value;

            // The parsed colour settings are memoised separately, so an override of that value has
            // to drop the snapshot as well.
            if (string.Equals(name, "ColorSettings", StringComparison.OrdinalIgnoreCase))
            {
                lock (colorSettingsCacheLock)
                {
                    colorSettingsCache = null;
                    colorSettingsCacheUtc = DateTime.MinValue;
                }
            }
        }

        public class SqlCompletionSettings
        {
            public bool enabled = true;
            public bool automaticPopup = true;
            public bool autoRefreshMetadata = true;
            /// <summary>Start loading object/column names as soon as a query window opens, instead of
            /// waiting for the first suggestion. The load runs in the background.</summary>
            public bool prefetchMetadata = true;
            /// <summary>Minutes between catalog signature checks. 0 disables the periodic check; a
            /// manual refresh and DDL detection still apply.</summary>
            public int validateMetadataMinutes = 5;
            /// <summary>Keep a names/columns-only snapshot on disk so a cold SSMS start can serve
            /// completions before the live load finishes. Definitions are never written.</summary>
            public bool persistMetadataCache = false;
            /// <summary>How many database snapshots stay resident; the least recently used is dropped.</summary>
            public int metadataCacheMaxDatabases = 4;
            public bool trustServerCertificate = true;
            public bool useSquareBrackets = false;
            public bool showObjectDetails = true;
        public bool preferRecentlyUsed = true;
            public bool enableColumnPicker = true;
            public bool autoAddAliases = false;
            /// <summary>Test mode (Diagnostics page): while it is on, the extension records runtime
            /// diagnostics — timing, completion scope, metadata loads and popup decisions — and shows
            /// them live in the Diagnostics tab.  Off by default; switching it off stops all of it.</summary>
            public bool testMode = false;
            /// <summary>Detailed autocomplete log (Diagnostics page): only while this is on does the
            /// completion pipeline record the statement context, the analyzed completion context, the
            /// caret position and the popup contents.  Off by default; it produces a lot of text, so it
            /// is a second switch on top of test mode.</summary>
            public bool detailedCompletionLog = false;
            public bool completionFocusLog = false;
            public string aliasPrefixToIgnore = "tbl_,vw_";
            public string customAliases = string.Empty;
            /// <summary>Extra completion keywords, separated by ";" or new lines.  Lets a team add its own house style (for example "WITH (NOLOCK)" or internal prefixes) without a rebuild.</summary>
            public string additionalKeywords = string.Empty;
            public string joinColumnRules = string.Empty;
            /// <summary>Servers this extension has connected to, so the quick-search picker can offer them again while they are offline.</summary>
            public string knownServers = string.Empty;
            /// <summary>Last screen position of the result statistics panel ("left,top").</summary>
            public string resultsPanelPosition = string.Empty;
            /// <summary>Last size of the result statistics panel ("width,height").</summary>
            public string resultsPanelSize = string.Empty;
            /// <summary>Show the statistics panel automatically when the result grid is clicked.</summary>
            public bool resultsPanelAutoShow = false;
            public int delayMilliseconds = 100;
            /// <summary>How many rows the popup shows at once.  50 keeps the list readable and
            /// bounds the per-keystroke filtering cost; typing narrows it further.</summary>
            public int maximumItems = 50;
            public CompletionCommitKey completionCommitKey = CompletionCommitKey.Tab;

            /// <summary>Settings layout version; 0 means written before the commit key absorbed the Enter switch.</summary>
            public int settingsVersion;
            public const int CurrentSettingsVersion = 3;

            /// <summary>
            /// Legacy 5.545 switch, read to migrate old profiles and never written again.
            /// Null means the profile already went through the migration.
            /// </summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public bool? enterCommitsCompletion;

            public bool ShouldSerializeenterCommitsCompletion() => false;
        }

        /// <summary>
        /// Which modules write to the log file.  Every switch defaults to on, so an upgrade keeps the
        /// log exactly as it was; a module switched off here writes nothing, which makes it possible
        /// to capture one feature's lines without the rest of the extension's noise.
        /// </summary>
        public class LoggingSettings
        {
            /// <summary>Settings, commands, updates: everything the switches below do not cover.</summary>
            public bool logGeneral = true;
            /// <summary>Completion popup, IntelliSense and the analyzer behind it.</summary>
            public bool logCompletion = true;
            /// <summary>Query tab restore and the unclosed-tab snapshot.</summary>
            public bool logQueryTabs = true;
            /// <summary>Captured query texts (query history window).</summary>
            public bool logQueryTextHistory = true;
            /// <summary>Execution history window and its database.</summary>
            public bool logExecutionHistory = true;
            /// <summary>Completion metadata cache: load, merge and schema change refresh.</summary>
            public bool logMetadataCache = true;
            /// <summary>Result grid and the statistics panel.</summary>
            public bool logResultGrid = true;
            /// <summary>Query templates and snippet insertion.</summary>
            public bool logQueryTemplates = true;
            /// <summary>Editor decorations: related-token highlight, parenthesis matching and the
            /// object-name hover preview.</summary>
            public bool logHighlight = true;

            /// <summary>One switch per <see cref="LogModule"/>, in enum order.</summary>
            public bool[] ToArray()
            {
                return new[]
                {
                    logGeneral, logCompletion, logQueryTabs, logQueryTextHistory,
                    logExecutionHistory, logMetadataCache, logResultGrid, logQueryTemplates,
                    logHighlight
                };
            }

            public void Set(int module, bool enabled)
            {
                switch ((LogModule)module)
                {
                    case LogModule.General: logGeneral = enabled; break;
                    case LogModule.Completion: logCompletion = enabled; break;
                    case LogModule.QueryTabs: logQueryTabs = enabled; break;
                    case LogModule.QueryTextHistory: logQueryTextHistory = enabled; break;
                    case LogModule.ExecutionHistory: logExecutionHistory = enabled; break;
                    case LogModule.MetadataCache: logMetadataCache = enabled; break;
                    case LogModule.ResultGrid: logResultGrid = enabled; break;
                    case LogModule.QueryTemplates: logQueryTemplates = enabled; break;
                    case LogModule.Highlight: logHighlight = enabled; break;
                }
            }
        }

        public static string GetUiLanguage()
        {
            return LocalizationManager.NormalizeLanguage(GetRegisterValue("UiLanguage"));
        }

        public static bool SaveUiLanguage(string language)
        {
            return SaveRegisterValue("UiLanguage", language);
        }

        // ----------------------------------------------------------------------
        /// <summary>
        /// The folder holding the .sql query templates.  Unless the user picked one, it follows the
        /// configured data folder so templates travel with the rest of the data.
        /// </summary>
        public static string GetTemplatesFolder()
        {
            string folder = AppPaths.QueryTemplatesFolder;

            try
            {
                bool wasMissing = !Directory.Exists(folder);
                if (wasMissing)
                {
                    Directory.CreateDirectory(folder);
                }

                AdoptLegacyTemplates(folder, wasMissing);
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("Query Templates", "The templates folder could not be created", ex);
            }

            return folder;
        }

        private static bool legacyTemplatesAdoptionChecked;

        /// <summary>
        /// Copies the templates an earlier release kept in Documents into the configured data
        /// folder, so switching the data folder before this option existed does not strand them.
        /// Existing files in the data folder always win and nothing is ever deleted.
        /// </summary>
        private static void AdoptLegacyTemplates(string folder, bool wasMissing)
        {
            if (legacyTemplatesAdoptionChecked) return;
            legacyTemplatesAdoptionChecked = true;

            if (!wasMissing || !AppPaths.IsCustomRoot || HasExplicitTemplatesFolder) return;

            string legacy = AppPaths.LegacyTemplatesFolder;
            if (string.Equals(legacy, folder, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(legacy)) return;

            try
            {
                int copied = 0;
                foreach (string file in Directory.GetFiles(legacy, "*", SearchOption.AllDirectories))
                {
                    string relative = file.Substring(legacy.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string destination = Path.Combine(folder, relative);
                    if (File.Exists(destination)) continue;

                    string parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(file, destination, false);
                    copied++;
                }

                if (copied > 0)
                    FeatureDiagnostics.Report("Query Templates", "Copied " + copied + " template file(s) into the configured data folder: " + folder, null);
            }
            catch (Exception ex)
            {
                FeatureDiagnostics.Report("Query Templates", "The templates in the documents folder could not be copied", ex);
            }
        }

        /// <summary>True when the user chose the templates folder instead of following the data folder.</summary>
        public static bool HasExplicitTemplatesFolder => AppPaths.IsTemplatesFolderExplicit;

        public static bool SaveTemplatesFolder(string folder)
        {
            return SaveRegisterValue("ScriptTemplatesFolder", folder);
        }

        public static string GetQueryTemplateState()
        {
            return GetRegisterValue("QueryTemplateState");
        }

        public static bool SaveQueryTemplateState(string json)
        {
            return SaveRegisterValue("QueryTemplateState", json ?? string.Empty);
        }

        public static bool GetEnableUpdateChecks()
        {
            string value = GetRegisterValue("EnableUpdateChecks");
            if (bool.TryParse(value, out bool enabled))
            {
                return enabled;
            }

            return true;
        }

        public static bool SaveEnableUpdateChecks(bool enableUpdateChecks)
        {
            return SaveRegisterValue("EnableUpdateChecks", enableUpdateChecks.ToString());
        }

        public static List<FrequentlyUsedEmail> GetFrequentlyUsedEmails()
        {

            try
            {

                string JsonString = GetRegisterValue("FrequentlyUsedEmails");
                var deserializedEmailList = JsonConvert.DeserializeObject<List<FrequentlyUsedEmail>>(JsonString);

                if (deserializedEmailList == null)
                    return new List<FrequentlyUsedEmail>();

                return deserializedEmailList;

            } catch {}

            return new List<FrequentlyUsedEmail>();

        }

        public static void SaveFrequentlyUsedEmails(List<string> UsedEmails)
        {

            List<FrequentlyUsedEmail> existingEmails = GetFrequentlyUsedEmails();

            foreach (var email in UsedEmails)
            {
                var existingEmail = existingEmails.FirstOrDefault(e => e.EmailAddress == email);
                if (existingEmail != null)
                {
                    existingEmail.UsedTimes++;
                }
                else
                {
                    existingEmails.Add(new FrequentlyUsedEmail(email, 1));
                }
            }

            existingEmails.Sort((email1, email2) => email2.UsedTimes.CompareTo(email1.UsedTimes));

            // Keep only the top 30 most frequently used emails
            if (existingEmails.Count > 30)
                existingEmails = existingEmails.Take(30).ToList();

            string json = JsonConvert.SerializeObject(existingEmails);

            SaveRegisterValue("FrequentlyUsedEmails", json);

        }

        public static string GetOpenAiApiKey()
        {
            string key = "";
            try
            {
                string encKey = GetRegisterValue("OpenAI_ApiKeyEnc");
                byte[] decryptedData = Unprotect(Convert.FromBase64String(encKey));
                key = Encoding.UTF8.GetString(decryptedData);
            }
            catch
            {
            }

            return key;
        }
        public static bool SaveOpenAiApiKey(string ApiKey)
        {
            byte[] encKey = Protect(Encoding.UTF8.GetBytes(ApiKey));
            return SaveRegisterValue("OpenAI_ApiKeyEnc", Convert.ToBase64String(encKey));
        }


        public static SnippetSettings GetSnippetSettings()
        {
            try
            {
                string json = GetRegisterValue("SnippetSettings");
                if (!string.IsNullOrEmpty(json))
                {
                    var settings = JsonConvert.DeserializeObject<SnippetSettings>(json);
                    if (settings != null)
                    {
                        return NormalizeSnippetSettings(settings);
                    }
                }
            }
            catch
            {
            }

            return new SnippetSettings();
        }

        public static bool SaveSnippetSettings(SnippetSettings settings)
        {
            try
            {
                var normalized = NormalizeSnippetSettings(settings ?? new SnippetSettings());
                string json = JsonConvert.SerializeObject(normalized);
                return SaveRegisterValue("SnippetSettings", json);
            }
            catch
            {
                return false;
            }
        }

        private static SnippetSettings NormalizeSnippetSettings(SnippetSettings settings)
        {
            settings.snippetFolder = settings.snippetFolder ?? string.Empty;
            settings.cursorMarker = settings.cursorMarker ?? "#";
            return settings;
        }

        public static bool GetUseSnippets()
        {
            return GetSnippetSettings().useSnippets;
        }
        public static string GetSnippetFolder()
        {
            return GetSnippetSettings().snippetFolder;
        }
        public static bool SaveSnippetUse(bool UseSnippets, string SnippetFolder)
        {
            var settings = GetSnippetSettings();
            settings.useSnippets = UseSnippets;
            settings.snippetFolder = SnippetFolder;
            return SaveSnippetSettings(settings);
        }
        public static bool SaveUseSnippets(bool UseSnippets)
        {
            var settings = GetSnippetSettings();
            settings.useSnippets = UseSnippets;
            return SaveSnippetSettings(settings);
        }
        public static bool SaveSnippetFolder(string folder)
        {
            var settings = GetSnippetSettings();
            settings.snippetFolder = folder;
            return SaveSnippetSettings(settings);
        }

        public static AsteriskExpansionSettings GetAsteriskExpansionSettings()
        {
            try
            {
                string json = GetRegisterValue("AsteriskExpansionSettings");
                if (!string.IsNullOrEmpty(json))
                {
                    var settings = JsonConvert.DeserializeObject<AsteriskExpansionSettings>(json);
                    if (settings != null)
                    {
                        return settings;
                    }
                }
            }
            catch
            {
            }

            return new AsteriskExpansionSettings();
        }

        public static bool SaveAsteriskExpansionSettings(AsteriskExpansionSettings settings)
        {
            try
            {
                string json = JsonConvert.SerializeObject(settings ?? new AsteriskExpansionSettings());
                return SaveRegisterValue("AsteriskExpansionSettings", json);
            }
            catch
            {
                return false;
            }
        }


        public static string GetQueryHistoryConnectionString()
        {
            string key = "";
            try
            {
                string encKey = GetRegisterValue("QueryHistoryConnectionString");
                byte[] decryptedData = Unprotect(Convert.FromBase64String(encKey));
                key = Encoding.UTF8.GetString(decryptedData);
            }
            catch
            {
            }

            return key;
        }
        public static bool SaveQueryHistoryConnectionString(string connectionString)
        {
            byte[] encKey = Protect(Encoding.UTF8.GetBytes(connectionString));
            return SaveRegisterValue("QueryHistoryConnectionString", Convert.ToBase64String(encKey));
        }

        public static string GetQueryHistoryTableNameOrDefault()
        {
            string qhTable = GetRegisterValue("QueryHistoryTableName");

            if (string.IsNullOrEmpty(qhTable))
            {
                qhTable = "QueryHistory";
            }
            return qhTable;
        }

        public static string GetQueryHistoryTableName()
        {
            return GetRegisterValue("QueryHistoryTableName");
        }
        public static bool SaveQueryHistoryTableName(string qhTableName)
        {
            return SaveRegisterValue("QueryHistoryTableName", qhTableName);
        }

        /// <summary>History kept in a standalone SQLite database under the local app data folder.</summary>
        public const string QueryHistoryStorageModeSqlite = "Sqlite";
        /// <summary>History appended to local JSONL text files (one file per day).</summary>
        public const string QueryHistoryStorageModeTextFiles = "TextFiles";
        /// <summary>History recording turned off.</summary>
        public const string QueryHistoryStorageModeDisabled = "Disabled";

        public static string GetQueryHistoryStorageMode()
        {
            string mode = GetRegisterValue("QueryHistoryStorageMode");

            // The standalone SQLite store is the default: it needs no server connection and never
            // creates objects in the database the user happens to be connected to.
            if (string.IsNullOrWhiteSpace(mode)) return QueryHistoryStorageModeSqlite;

            // Installations configured before the SQLite store existed may still point at a table
            // in one of their databases. That storage is gone, so fall back to the local store
            // instead of silently recording nothing.
            if (string.Equals(mode, "Database", StringComparison.OrdinalIgnoreCase))
                return QueryHistoryStorageModeSqlite;

            return mode;
        }

        public static bool SaveQueryHistoryStorageMode(string storageMode)
        {
            if (string.IsNullOrWhiteSpace(storageMode))
            {
                storageMode = QueryHistoryStorageModeSqlite;
            }

            return SaveRegisterValue("QueryHistoryStorageMode", storageMode);
        }

        internal static bool IsToolMenuEntryVisible(int id)
            => GetRegisterValue("ToolMenuHidden." + id) != "1";

        internal static bool SaveToolMenuEntryVisibility(int id, bool visible)
            => SaveRegisterValue("ToolMenuHidden." + id, visible ? "0" : "1");

        public static string GetQueryHistoryShortcut()
        {
            string shortcut = GetRegisterValue("QueryHistoryShortcut");
            return string.IsNullOrWhiteSpace(shortcut) ? "Ctrl+Alt+H" : shortcut;
        }

        public static bool SaveQueryHistoryShortcut(string shortcut)
        {
            return SaveRegisterValue("QueryHistoryShortcut", string.IsNullOrWhiteSpace(shortcut) ? "None" : shortcut);
        }

        public static string GetScriptObjectShortcut()
        {
            string shortcut = GetRegisterValue("ScriptObjectShortcut");
            return string.IsNullOrWhiteSpace(shortcut) ? "F12" : shortcut;
        }

        public static bool SaveScriptObjectShortcut(string shortcut)
        {
            return SaveRegisterValue("ScriptObjectShortcut", string.IsNullOrWhiteSpace(shortcut) ? "None" : shortcut);
        }

        public static string GetQueryHistoryTextFileFolder()
        {
            return AppPaths.QueryHistoryFolder;
        }


        // A clone is handed to every caller so they may freely mutate it; the cached copy is
        // only replaced by SaveFormatterOptions.
        private const string FormatterOptionsValueName = "FormatterOptions";
        private const string FormatterOptionsLegacyValueName = "TSqlCodeFormatSettings";
        private static FormatterOptions cachedFormatterOptions;

        /// <summary>
        /// Loads the formatting profile, migrating the legacy settings blob on first use so an
        /// already-configured installation keeps its current style.
        /// </summary>
        public static FormatterOptions GetFormatterOptions()
        {
            try
            {
                if (cachedFormatterOptions == null)
                {
                    string json = GetRegisterValue(FormatterOptionsValueName);
                    cachedFormatterOptions = string.IsNullOrEmpty(json)
                        ? MigrateLegacyFormatSettings()
                        : FormatterOptions.FromJson(json);
                }

                return cachedFormatterOptions.Clone();
            }
            catch
            {
                return new FormatterOptions();
            }
        }

        public static bool SaveFormatterOptions(FormatterOptions options)
        {
            try
            {
                if (options == null) return false;
                string json = options.ToJson();
                if (!SaveRegisterValue(FormatterOptionsValueName, json)) return false;
                cachedFormatterOptions = options.Clone();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static FormatterOptions MigrateLegacyFormatSettings()
        {
            string legacyJson = GetRegisterValue(FormatterOptionsLegacyValueName);
            if (string.IsNullOrEmpty(legacyJson)) return new FormatterOptions();

            LegacyTSqlCodeFormatSettings legacy;
            try
            {
                legacy = JsonConvert.DeserializeObject<LegacyTSqlCodeFormatSettings>(legacyJson);
            }
            catch
            {
                return new FormatterOptions();
            }

            if (legacy == null) return new FormatterOptions();

            var options = new FormatterOptions { preset = nameof(FormatPreset.Custom) };
            options.removeNewLineAfterJoin = legacy.removeNewLineAfterJoin;
            options.addTabAfterJoinOn = legacy.addTabAfterJoinOn;
            options.moveCrossJoinToNewLine = legacy.moveCrossJoinToNewLine;
            options.formatCaseAsMultiline = legacy.formatCaseAsMultiline;
            options.addNewLineBetweenStatementsInBlocks = legacy.addNewLineBetweenStatementsInBlocks;
            options.breakSprocParametersPerLine = legacy.breakSprocParametersPerLine;
            options.uppercaseBuiltInFunctions = legacy.uppercaseBuiltInFunctions;
            options.unindentBeginEndBlocks = legacy.unindentBeginEndBlocks;
            options.breakVariableDefinitionsPerLine = legacy.breakVariableDefinitionsPerLine;
            options.breakSprocDefinitionParametersPerLine = legacy.breakSprocDefinitionParametersPerLine;
            options.indent.indentSize = legacy.indentationSize >= 1 && legacy.indentationSize <= 16 ? legacy.indentationSize : 4;
            options.select.stackSelectColumns = legacy.alignClauseBodies ? options.select.stackSelectColumns : options.select.stackSelectColumns;
            options.indent.indentSubquery = legacy.alignClauseBodies || options.indent.indentSubquery;

            if (!string.IsNullOrWhiteSpace(legacy.keywordCasing)
                && Enum.TryParse(legacy.keywordCasing, true, out TokenCasing casing))
            {
                options.casing.keywords = casing;
                options.casing.functions = casing == TokenCasing.PascalCase ? TokenCasing.Uppercase : casing;
            }

            return options;
        }


        public class ConnectionColorRule
        {
            public string ServerNamePattern { get; set; } = string.Empty;
            public string DatabaseNamePattern { get; set; } = string.Empty;
            // persisted name kept for compatibility; the color now applies to both status bars and tabs.
            public string StatusBarColor { get; set; } = "#FF0000";
            public bool IsEnabled { get; set; } = true;
        }

        public static List<ConnectionColorRule> GetConnectionColorRules()
        {
            try
            {
                string json = GetRegisterValue("ConnectionColorRules");
                if (!string.IsNullOrEmpty(json))
                {
                    var rules = JsonConvert.DeserializeObject<List<ConnectionColorRule>>(json);
                    if (rules != null)
                        return rules;
                }
            }
            catch { }

            return new List<ConnectionColorRule>();
        }

        public static bool SaveConnectionColorRules(List<ConnectionColorRule> rules)
        {
            try
            {
                string json = JsonConvert.SerializeObject(rules ?? new List<ConnectionColorRule>());
                return SaveRegisterValue("ConnectionColorRules", json);
            }
            catch
            {
                return false;
            }
        }

        // ------------------------------------------------------------------
        // Colours (Colors settings page)
        // ------------------------------------------------------------------

        /// <summary>One colour entry: the user's colour plus its own switch.</summary>
        public class ColorSettingEntry
        {
            public bool enabled = true;
            /// <summary>"#RRGGBB", or empty to keep the built-in colour.</summary>
            public string color = string.Empty;
        }

        /// <summary>
        /// The colours picked on the Colors settings page, keyed by
        /// <see cref="ColorSettingsCatalog"/> id.  Stored as one JSON value so an older build that
        /// does not know a newer entry never leaves a profile half configured.
        /// </summary>
        public class ColorSettings
        {
            public int completionOpacityPercent = 100;

            public Dictionary<string, ColorSettingEntry> entries =
                new Dictionary<string, ColorSettingEntry>(StringComparer.OrdinalIgnoreCase);

            public ColorSettingEntry Find(string id)
            {
                if (string.IsNullOrEmpty(id)) return null;
                return entries != null && entries.TryGetValue(id, out ColorSettingEntry entry) ? entry : null;
            }

            /// <summary>Every catalog entry with its shipped colour and switch state.</summary>
            public static ColorSettings CreateDefault()
            {
                var settings = new ColorSettings();
                foreach (ColorSettingDefinition definition in ColorSettingsCatalog.All)
                {
                    settings.entries[definition.Id] = new ColorSettingEntry
                    {
                        enabled = definition.DefaultEnabled,
                        color = definition.DefaultColor
                    };
                }
                return settings;
            }

            /// <summary>
            /// Adds entries a profile does not have yet, drops ids this build does not know and
            /// turns unreadable colours into the default.  Safe to call more than once.
            /// </summary>
            public ColorSettings Normalize()
            {
                completionOpacityPercent = Math.Max(20, Math.Min(100, completionOpacityPercent));
                if (entries == null)
                    entries = new Dictionary<string, ColorSettingEntry>(StringComparer.OrdinalIgnoreCase);

                var normalized = new Dictionary<string, ColorSettingEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (ColorSettingDefinition definition in ColorSettingsCatalog.All)
                {
                    entries.TryGetValue(definition.Id, out ColorSettingEntry saved);
                    normalized[definition.Id] = new ColorSettingEntry
                    {
                        enabled = saved == null ? definition.DefaultEnabled : saved.enabled,
                        color = saved == null
                            ? definition.DefaultColor
                            : ColorSettingsCatalog.NormalizeColor(saved.color)
                    };
                }

                entries = normalized;
                return this;
            }
        }

        private static readonly object colorSettingsCacheLock = new object();
        private static ColorSettings colorSettingsCache;
        private static DateTime colorSettingsCacheUtc;

        public static ColorSettings GetColorSettings()
        {
            lock (colorSettingsCacheLock)
            {
                if (colorSettingsCache != null && (DateTime.UtcNow - colorSettingsCacheUtc).TotalMilliseconds < CompletionCacheMilliseconds)
                    return colorSettingsCache;
            }

            try
            {
                var parsed = JsonConvert.DeserializeObject<ColorSettings>(GetRegisterValue("ColorSettings"));
                if (parsed != null)
                {
                    parsed.Normalize();
                    lock (colorSettingsCacheLock) { colorSettingsCache = parsed; colorSettingsCacheUtc = DateTime.UtcNow; }
                    return parsed;
                }
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "Could not read the colour settings.");
            }

            var fallback = ColorSettings.CreateDefault();
            lock (colorSettingsCacheLock) { colorSettingsCache = fallback; colorSettingsCacheUtc = DateTime.UtcNow; }
            return fallback;
        }

        public static bool SaveColorSettings(ColorSettings settings)
        {
            try
            {
                settings = (settings ?? ColorSettings.CreateDefault()).Normalize();
                if (!SaveRegisterValue("ColorSettings", JsonConvert.SerializeObject(settings))) return false;

                lock (colorSettingsCacheLock) { colorSettingsCache = settings; colorSettingsCacheUtc = DateTime.UtcNow; }
                ColorSettingsRuntime.NotifyChanged();
                return true;
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "The colour settings could not be saved.");
                return false;
            }
        }

        public static int GetQueryHistoryRetentionDays()
        {
            return int.TryParse(GetRegisterValue("QueryHistoryRetentionDays"), out int days)
                ? Math.Max(0, Math.Min(3650, days))
                : 90;
        }

        public static bool SaveQueryHistoryRetentionDays(int days)
        {
            return SaveRegisterValue("QueryHistoryRetentionDays", Math.Max(0, Math.Min(3650, days)).ToString());
        }

        public static bool GetQueryHistoryRedactSensitiveText()
        {
            string value = GetRegisterValue("QueryHistoryRedactSensitiveText");
            return string.IsNullOrWhiteSpace(value) || !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
        }

        public static bool SaveQueryHistoryRedactSensitiveText(bool enabled)
        {
            return SaveRegisterValue("QueryHistoryRedactSensitiveText", enabled.ToString());
        }

        public static System.Drawing.Size GetCompletionWindowSize()
        {
            const int defaultWidth = 780;
            const int defaultHeight = 600;
            string value = GetRegisterValue("CompletionWindowSize");
            string[] parts = (value ?? string.Empty).Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out int width) && int.TryParse(parts[1], out int height))
            {
                // Migrate the first popup default to the taller layout.
                if (width == 560)
                {
                    width = defaultWidth;
                    if (height == 320 || height == 400) height = defaultHeight;
                }

                return new System.Drawing.Size(
                    Math.Max(360, Math.Min(1200, width)),
                    Math.Max(220, Math.Min(900, height)));
            }

            return new System.Drawing.Size(defaultWidth, defaultHeight);
        }

        public static bool SaveCompletionWindowSize(System.Drawing.Size size)
        {
            int width = Math.Max(360, Math.Min(1200, size.Width));
            int height = Math.Max(220, Math.Min(900, size.Height));
            return SaveRegisterValue("CompletionWindowSize", width + "x" + height);
        }

        public static int GetCompletionDetailsWidth()
        {
            return int.TryParse(GetRegisterValue("CompletionDetailsWidth"), out int width)
                ? Math.Max(220, Math.Min(900, width))
                : 400;
        }

        public static bool SaveCompletionDetailsWidth(int width)
        {
            return SaveRegisterValue("CompletionDetailsWidth", Math.Max(220, Math.Min(900, width)).ToString());
        }

        /// <summary>Servers remembered from earlier sessions (see <see cref="RememberCompletionServer"/>).</summary>
        public static IEnumerable<string> GetKnownCompletionServers()
        {
            var settings = GetSqlCompletionSettings();
            if (settings == null || string.IsNullOrWhiteSpace(settings.knownServers)) yield break;

            foreach (string name in settings.knownServers.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = name.Trim();
                if (trimmed.Length > 0) yield return trimmed;
            }
        }

        /// <summary>Remembers a server so the picker can list it even when it is not connected.</summary>
        public static void RememberCompletionServer(string serverName)
        {
            if (string.IsNullOrWhiteSpace(serverName)) return;
            try
            {
                var settings = GetSqlCompletionSettings() ?? new SqlCompletionSettings();
                var names = (settings.knownServers ?? string.Empty)
                    .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(n => n.Trim()).Where(n => n.Length > 0).ToList();

                if (names.Any(n => string.Equals(n, serverName.Trim(), StringComparison.OrdinalIgnoreCase))) return;
                names.Add(serverName.Trim());
                // Keep the list bounded; the oldest entries fall out first.
                if (names.Count > 32) names.RemoveRange(0, names.Count - 32);

                settings.knownServers = string.Join(";", names);
                SaveSqlCompletionSettings(settings);
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "Could not remember the completion server.");
            }
        }
        public static SqlCompletionSettings GetSqlCompletionSettings()
        {
            lock (completionCacheLock)
            {
                if (completionCache != null && (DateTime.UtcNow - completionCacheUtc).TotalMilliseconds < CompletionCacheMilliseconds)
                    return completionCache;
            }

            try
            {
                var value = JsonConvert.DeserializeObject<SqlCompletionSettings>(GetRegisterValue("SqlCompletionSettings"));
                if (value != null)
                {
                    value.delayMilliseconds = Math.Max(0, Math.Min(1000, value.delayMilliseconds));
                    value.maximumItems = Math.Max(20, Math.Min(1000, value.maximumItems));
                    value.validateMetadataMinutes = Math.Max(0, Math.Min(1440, value.validateMetadataMinutes));
                    value.metadataCacheMaxDatabases = Math.Max(1, Math.Min(12, value.metadataCacheMaxDatabases));
                    MigrateCompletionSettings(value);
                    lock (completionCacheLock) { completionCache = value; completionCacheUtc = DateTime.UtcNow; }
                    return value;
                }
            }
            catch { }

            var fallback = new SqlCompletionSettings();
            lock (completionCacheLock) { completionCache = fallback; completionCacheUtc = DateTime.UtcNow; }
            return fallback;
        }

        public static bool SaveSqlCompletionSettings(SqlCompletionSettings settings)
        {
            settings = settings ?? new SqlCompletionSettings();
            MigrateCompletionSettings(settings);
            bool saved = SaveRegisterValue("SqlCompletionSettings", JsonConvert.SerializeObject(settings));
            lock (completionCacheLock) { completionCache = null; completionCacheUtc = DateTime.MinValue; }
            return saved;
        }

        /// <summary>
        /// 5.545 had a separate "Enter also accepts the suggestion" switch that was on by default.
        /// It duplicated the "Insert with" choice, so it now lives only in the commit key: a profile
        /// that had Enter enabled (or never touched the switch) becomes "Tab or Enter", while an
        /// explicitly unchecked switch stays Tab-only.  Runs once per profile.
        /// </summary>
        internal static void MigrateCompletionSettings(SqlCompletionSettings settings)
        {
            if (settings == null || settings.settingsVersion >= SqlCompletionSettings.CurrentSettingsVersion) return;

            if (settings.completionCommitKey == CompletionCommitKey.Tab && settings.enterCommitsCompletion == true)
                settings.completionCommitKey = CompletionCommitKey.TabOrEnter;

            // 3: the shipped list length dropped from 200 rows to 50.  A profile still holding the
            // old default is moved over; a deliberately chosen other value is left alone.
            if (settings.maximumItems == 200) settings.maximumItems = 50;

            settings.enterCommitsCompletion = null;
            settings.settingsVersion = SqlCompletionSettings.CurrentSettingsVersion;
        }

        /// <summary>
        /// Editor background image options.  Stored as a single JSON value so an older build that
        /// does not know a newer field can never leave the editor half configured.
        /// </summary>
        public class EditorBackgroundSettings
        {
            public const string BuiltInPrefix = "builtin:";
            public const string DefaultImage = BuiltInPrefix + "sage-breeze";

            public const int MinOpacityPercent = 5;
            public const int MaxOpacityPercent = 100;

            public bool enabled;
            public string image = DefaultImage;
            public int opacityPercent = 16;
            public string fit = "UniformToFill";
            public bool dimOnDarkTheme = true;

            /// <summary>
            /// Draw the picture as one layer behind the editor (the ClaudiaIDE architecture) instead of
            /// composing it into the text format map.  Kept in the settings file so a shell where the
            /// text surface stays opaque can be switched back without a rebuild.
            /// </summary>
            public bool useBackdrop = true;

            public EditorBackgroundSettings Normalize()
            {
                opacityPercent = Math.Max(MinOpacityPercent, Math.Min(MaxOpacityPercent, opacityPercent));
                image = string.IsNullOrWhiteSpace(image) ? DefaultImage : image.Trim();
                fit = NormalizeFit(fit);
                return this;
            }

            /// <summary>Accepts the four supported fill modes and falls back to the safe crop.</summary>
            public static string NormalizeFit(string value)
            {
                switch ((value ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "fill": return "Fill";
                    case "uniform": return "Uniform";
                    case "tile": return "Tile";
                    default: return "UniformToFill";
                }
            }
        }

        private static readonly object editorBackgroundCacheLock = new object();
        private static EditorBackgroundSettings editorBackgroundCache;
        private static DateTime editorBackgroundCacheUtc;

        public static EditorBackgroundSettings GetEditorBackgroundSettings()
        {
            lock (editorBackgroundCacheLock)
            {
                if (editorBackgroundCache != null && (DateTime.UtcNow - editorBackgroundCacheUtc).TotalMilliseconds < CompletionCacheMilliseconds)
                    return editorBackgroundCache;
            }

            try
            {
                var parsed = JsonConvert.DeserializeObject<EditorBackgroundSettings>(GetRegisterValue("EditorBackgroundSettings"));
                if (parsed != null)
                {
                    parsed.Normalize();
                    lock (editorBackgroundCacheLock) { editorBackgroundCache = parsed; editorBackgroundCacheUtc = DateTime.UtcNow; }
                    return parsed;
                }
            }
            catch { }

            var fallback = new EditorBackgroundSettings();
            lock (editorBackgroundCacheLock) { editorBackgroundCache = fallback; editorBackgroundCacheUtc = DateTime.UtcNow; }
            return fallback;
        }

        public static bool SaveEditorBackgroundSettings(EditorBackgroundSettings settings)
        {
            bool saved = SaveRegisterValue("EditorBackgroundSettings",
                JsonConvert.SerializeObject((settings ?? new EditorBackgroundSettings()).Normalize()));
            lock (editorBackgroundCacheLock) { editorBackgroundCache = null; editorBackgroundCacheUtc = DateTime.MinValue; }
            return saved;
        }

        // The completion path reads these settings several times per keystroke; deserializing the
        // registry value every time costs more than the rest of the filter.  A short-lived snapshot
        // is invalidated explicitly by SaveSqlCompletionSettings (and expires so an external edit
        // is still picked up).
        private const int CompletionCacheMilliseconds = 3000;
        private static readonly object completionCacheLock = new object();
        private static SqlCompletionSettings completionCache;
        private static DateTime completionCacheUtc = DateTime.MinValue;

        /// <summary>
        /// Code analysis settings are stored next to the completion settings so an upgrade keeps
        /// the user's rule severities.  A missing or unreadable value falls back to the defaults
        /// (A/B/C rules on, style rules off, Info diagnostics only in the tool window).
        /// </summary>
        internal static MSSQLTool.Analysis.AnalysisSettings GetAnalysisSettings()
        {
            try
            {
                var value = JsonConvert.DeserializeObject<MSSQLTool.Analysis.AnalysisSettings>(GetRegisterValue("AnalysisSettings"));
                if (value != null)
                {
                    value.ruleSeverity = value.ruleSeverity ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    return value;
                }
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "Could not read the code analysis settings.");
            }
            return new MSSQLTool.Analysis.AnalysisSettings();
        }

        internal static bool SaveAnalysisSettings(MSSQLTool.Analysis.AnalysisSettings settings)
        {
            bool saved = SaveRegisterValue("AnalysisSettings", JsonConvert.SerializeObject(settings ?? new MSSQLTool.Analysis.AnalysisSettings()));
            if (saved) AnalysisSettingsVersion++;
            return saved;
        }

        /// <summary>
        /// Per-module log switches (Diagnostics page).  A missing value means "log everything", so
        /// the first read after an upgrade never silences a module.
        /// </summary>
        public static LoggingSettings GetLoggingSettings()
        {
            try
            {
                var value = JsonConvert.DeserializeObject<LoggingSettings>(GetRegisterValue("LoggingSettings"));
                if (value != null) return value;
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Debug(ex, "Could not read the module log switches.");
            }

            return new LoggingSettings();
        }

        public static bool SaveLoggingSettings(LoggingSettings settings)
        {
            bool saved = SaveRegisterValue("LoggingSettings", JsonConvert.SerializeObject(settings ?? new LoggingSettings()));
            if (saved) ModuleLogSettings.Apply(settings);
            return saved;
        }

        /// <summary>Bumped on every successful save so open editors know to reload the rules.</summary>
        internal static int AnalysisSettingsVersion { get; private set; }

    }
}
