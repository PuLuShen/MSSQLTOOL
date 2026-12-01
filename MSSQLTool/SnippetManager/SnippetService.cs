using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace MSSQLTool
{
    public static class SnippetService
    {
        private static readonly object _lock = new object();
        private static List<SnippetItem> _snippets = new List<SnippetItem>();
        private static Dictionary<string, SnippetItem> _snippetDictionary = new Dictionary<string, SnippetItem>(StringComparer.OrdinalIgnoreCase);
        private static bool _loaded = false;
        private static int _revision;
        internal static int Revision
        {
            get
            {
                EnsureLoaded();
                return System.Threading.Volatile.Read(ref _revision);
            }
        }

        public static string SnippetFilePath
        {
            get
            {
                // Snippets follow a configured data folder; otherwise they stay in the roaming
                // profile, which is where earlier releases kept them.
                return AppPaths.SnippetsFile;
            }
        }

        public static Dictionary<string, SnippetItem> SnippetDictionary
        {
            get
            {
                EnsureLoaded();
                lock (_lock)
                {
                    return new Dictionary<string, SnippetItem>(_snippetDictionary, StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        public static List<SnippetItem> GetAllSnippets()
        {
            EnsureLoaded();
            lock (_lock)
            {
                return new List<SnippetItem>(_snippets);
            }
        }

        public static void ReloadSnippets()
        {
            lock (_lock)
            {
                _snippets = LoadFromFile();
                RebuildDictionary();
                _loaded = true;
            }
        }

        public static void AddSnippet(SnippetItem snippet)
        {
            EnsureLoaded();
            lock (_lock)
            {
                _snippets.Add(snippet);
                SaveToFile(_snippets);
                RebuildDictionary();
            }
        }

        public static void UpdateSnippet(SnippetItem snippet)
        {
            EnsureLoaded();
            lock (_lock)
            {
                int index = _snippets.FindIndex(s => s.Id == snippet.Id);
                if (index >= 0)
                {
                    _snippets[index] = snippet;
                    SaveToFile(_snippets);
                    RebuildDictionary();
                }
            }
        }

        public static void DeleteSnippet(string id)
        {
            EnsureLoaded();
            lock (_lock)
            {
                _snippets.RemoveAll(s => s.Id == id);
                SaveToFile(_snippets);
                RebuildDictionary();
            }
        }

        public static void ImportFromLegacyFolder(string folderPath)
        {
            ImportFromLegacyFolder(folderPath, null);
        }

        internal static bool ImportFromLegacyFolder(string folderPath, Func<IReadOnlyList<SnippetItem>, IReadOnlyList<string>, bool> confirm)
        {
            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
                return false;

            EnsureLoaded();
            lock (_lock)
            {
                var existingPrefixes = new HashSet<string>(_snippets.Select(s => s.Prefix), StringComparer.OrdinalIgnoreCase);
                var files = Directory.EnumerateFiles(folderPath)
                    .Where(file => string.Equals(Path.GetExtension(file), ".sql", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Path.GetExtension(file), ".sqlpromptsnippet", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(file => file, StringComparer.OrdinalIgnoreCase);
                var imported = new List<SnippetItem>(_snippets);
                var conflicts = new List<string>();

                foreach (var file in files)
                {
                    var fi = new FileInfo(file);
                    if (fi.Length >= 1024 * 1024)
                        continue;

                    string prefix = Path.GetFileNameWithoutExtension(fi.Name);
                    string description = prefix;
                    string body;
                    if (string.Equals(fi.Extension, ".sqlpromptsnippet", StringComparison.OrdinalIgnoreCase))
                    {
                        var xml = new System.Xml.XmlDocument { XmlResolver = null };
                        using (var reader = System.Xml.XmlReader.Create(file, new System.Xml.XmlReaderSettings
                        {
                            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                            MaxCharactersInDocument = 1024 * 1024
                        }))
                            xml.Load(reader);
                        prefix = xml.DocumentElement?.SelectSingleNode("*[local-name()='Shortcut']")?.InnerText.Trim();
                        description = xml.DocumentElement?.SelectSingleNode("*[local-name()='Description']")?.InnerText;
                        body = xml.DocumentElement?.SelectSingleNode("*[local-name()='Code']")?.InnerText;
                        body = body?.Replace("$CURSOR$", "${0}");
                    }
                    else
                    {
                        body = File.ReadAllText(fi.FullName);
                    }
                    if (string.IsNullOrWhiteSpace(prefix) || string.IsNullOrWhiteSpace(body))
                        continue;
                    if (!existingPrefixes.Add(prefix))
                    {
                        conflicts.Add(prefix);
                        continue;
                    }
                    imported.Add(new SnippetItem(prefix, description ?? prefix, body) { ImportSource = fi.Name });
                }

                if (confirm != null && !confirm(imported.Skip(_snippets.Count).ToList(), conflicts)) return false;
                if (imported.Count == _snippets.Count) return false;
                SaveToFile(imported);
                _snippets = imported;
                RebuildDictionary();
                return true;
            }
        }

        public static void SaveAllSnippets(List<SnippetItem> snippets)
        {
            lock (_lock)
            {
                _snippets = new List<SnippetItem>(snippets);
                SaveToFile(_snippets);
                RebuildDictionary();
            }
        }

        private static void EnsureLoaded()
        {
            if (!_loaded)
            {
                ReloadSnippets();
            }
        }

        private static void RebuildDictionary()
        {
            _snippetDictionary = new Dictionary<string, SnippetItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var snippet in _snippets)
            {
                if (!string.IsNullOrEmpty(snippet.Prefix) && !_snippetDictionary.ContainsKey(snippet.Prefix))
                {
                    _snippetDictionary[snippet.Prefix] = snippet;
                }
            }
            System.Threading.Interlocked.Increment(ref _revision);
        }

        private static List<SnippetItem> LoadFromFile()
        {
            try
            {
                string filePath = SnippetFilePath;
                if (File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath);
                    var snippets = JsonConvert.DeserializeObject<List<SnippetItem>>(json);
                    if (snippets != null)
                        return snippets;
                }
            }
            catch
            {
            }

            return GetDefaultSnippets();
        }

        private static void SaveToFile(List<SnippetItem> snippets)
        {
            try
            {
                string filePath = SnippetFilePath;
                string folder = Path.GetDirectoryName(filePath);
                if (!Directory.Exists(folder))
                    Directory.CreateDirectory(folder);

                string json = JsonConvert.SerializeObject(snippets, Formatting.Indented);
                File.WriteAllText(filePath, json);
            }
            catch
            {
            }
        }

        private static List<SnippetItem> GetDefaultSnippets()
        {
            return new List<SnippetItem>
            {
                new SnippetItem("sel", "Select all from table", "SELECT *\r\nFROM #\r\nWHERE 1=1"),
                new SnippetItem("selc", "Select count", "SELECT COUNT(*)\r\nFROM #"),
                new SnippetItem("selt", "Select top 100", "SELECT TOP 100 *\r\nFROM #\r\nWHERE 1=1"),
                new SnippetItem("upd", "Update template", "UPDATE #\r\nSET \r\nWHERE 1=1"),
                new SnippetItem("del", "Delete template", "DELETE FROM #\r\nWHERE 1=1"),
                new SnippetItem("ins", "Insert template", "INSERT INTO # ()\r\nVALUES ()"),
                new SnippetItem("beg", "Begin/End block", "BEGIN\r\n    #\r\nEND"),
                new SnippetItem("iff", "If block", "IF #\r\nBEGIN\r\n    \r\nEND"),
                new SnippetItem("trycatch", "Try/Catch block", "BEGIN TRY\r\n    #\r\nEND TRY\r\nBEGIN CATCH\r\n    SELECT ERROR_MESSAGE() AS ErrorMessage\r\nEND CATCH"),
                new SnippetItem("cte", "Common Table Expression", "WITH CTE AS (\r\n    SELECT #\r\n)\r\nSELECT * FROM CTE"),
                new SnippetItem("tempt", "Temp table", "CREATE TABLE #TempTable (\r\n    Id INT,\r\n    #\r\n)"),
                new SnippetItem("header", "Script header", "-- =============================================\r\n-- Author:      $USER$\r\n-- Create date: $DATE$\r\n-- Description: #\r\n-- ============================================="),
            };
        }
    }
}
