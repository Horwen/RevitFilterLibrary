using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;

namespace RevitFilterLibrary
{
    internal enum ConflictAction { Cancel, KeepCopy, Replace }

    internal static class LibrarySharing
    {
        public const string MetadataSuffix = ".metadata.xml";
        const string FormatEntry = "revit-filter-library-v1";

        public static void Export(IEnumerable<string> packagePaths, string destination)
        {
            if (!destination.EndsWith(".rflib", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("分享包文件名必须以 .rflib 结尾。");
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = File.Open(temporary, FileMode.CreateNew))
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
                {
                    archive.CreateEntry(FormatEntry);
                    foreach (string project in packagePaths)
                    {
                        AddFile(archive, project);
                        string metadata = project + MetadataSuffix;
                        if (File.Exists(metadata)) AddFile(archive, metadata);
                    }
                }
                if (File.Exists(destination)) File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
            }
            finally { File.Delete(temporary); }
        }

        static void AddFile(ZipArchive archive, string path)
        {
            using (var source = File.OpenRead(path))
            using (var entry = archive.CreateEntry(Path.GetFileName(path)).Open())
                source.CopyTo(entry);
        }

        public static List<string> Import(string source, string libraryFolder, Func<IList<string>, ConflictAction> choose)
        {
            var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var changes = new LibraryFileChange(libraryFolder);
            var imported = new List<string>();
            Directory.CreateDirectory(libraryFolder);
            try
            {
                using (var input = File.OpenRead(source))
                using (var archive = new ZipArchive(input, ZipArchiveMode.Read))
                {
                    var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (!ValidEntryName(entry.FullName) || entries.ContainsKey(entry.FullName))
                            throw new InvalidDataException("分享包中有无效或重复的文件名。");
                        entries.Add(entry.FullName, entry);
                    }
                    if (!entries.Remove(FormatEntry))
                        throw new InvalidDataException("请选择由本插件导出的 Revit 2024 过滤器库分享包。");
                    var projects = entries.Keys.Where(x => x.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (projects.Count == 0 || entries.Keys.Any(x => !projects.Contains(x, StringComparer.OrdinalIgnoreCase) &&
                        !(x.EndsWith(MetadataSuffix, StringComparison.OrdinalIgnoreCase) &&
                          projects.Contains(x.Substring(0, x.Length - MetadataSuffix.Length), StringComparer.OrdinalIgnoreCase))))
                        throw new InvalidDataException("分享包缺少过滤器组，或包含未配对的注释文件。");

                    foreach (var entry in entries)
                    {
                        string path = Path.Combine(libraryFolder, Guid.NewGuid().ToString("N") + ".tmp");
                        staged.Add(entry.Key, path);
                        using (var content = entry.Value.Open())
                        using (var output = File.Open(path, FileMode.CreateNew))
                            content.CopyTo(output);
                        if (entry.Key.EndsWith(MetadataSuffix, StringComparison.OrdinalIgnoreCase) &&
                            XElement.Load(path).Name != "FilterLibrary")
                            throw new InvalidDataException("分享包中包含无法读取的注释文件。");
                    }

                    var existing = projects.ToDictionary(project => project, project =>
                    {
                        ZipArchiveEntry metadata;
                        string name = Path.GetFileNameWithoutExtension(project);
                        if (entries.TryGetValue(project + MetadataSuffix, out metadata))
                            name = ReadGroupName(staged[project + MetadataSuffix], name);
                        return FindMatches(libraryFolder, project, name);
                    }, StringComparer.OrdinalIgnoreCase);
                    var conflicts = projects.Where(project => existing[project].Count != 0)
                        .Select(project => project + " → " + string.Join("、", existing[project].Select(Path.GetFileName))).ToList();
                    ConflictAction action = conflicts.Count == 0 ? ConflictAction.KeepCopy : choose(conflicts);
                    if (action == ConflictAction.Cancel) return imported;
                    if (action == ConflictAction.Replace)
                    {
                        var targets = existing.Values.SelectMany(x => x).ToList();
                        if (existing.Values.Any(x => x.Count > 1) ||
                            targets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Count)
                            throw new InvalidOperationException("多组匹配到同名库，无法确定覆盖目标。请先重命名或选择保留副本。");
                    }

                    foreach (string project in projects.OrderByDescending(x => action == ConflictAction.Replace && existing[x].Count > 0))
                    {
                        bool replace = action == ConflictAction.Replace && existing[project].Count == 1;
                        string destination = replace ? existing[project][0] : AvailablePath(libraryFolder, project, existing[project].Count > 0);
                        string metadata;
                        staged.TryGetValue(project + MetadataSuffix, out metadata);
                        if (metadata == null && replace && Path.GetFileName(destination) != project)
                            metadata = StageGroupName(staged, libraryFolder, project);
                        changes.Publish(staged[project], metadata, destination, replace);
                        imported.Add(destination);
                    }
                }
                return imported;
            }
            catch
            {
                changes.Rollback();
                throw;
            }
            finally
            {
                foreach (string path in staged.Values) File.Delete(path);
            }
        }

        static string StageGroupName(Dictionary<string, string> staged, string folder, string project)
        {
            string metadata = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            staged.Add(project + MetadataSuffix, metadata);
            new XElement("FilterLibrary", new XElement("Name", Path.GetFileNameWithoutExtension(project))).Save(metadata);
            return metadata;
        }

        public static List<string> FindMatches(string folder, string fileName, string groupName)
        {
            string exact = Path.Combine(folder, fileName);
            if (File.Exists(exact)) return new List<string> { exact };
            return Directory.GetFiles(folder, "*.rvt")
                .Where(path => string.Equals(ReadGroupName(path + MetadataSuffix, Path.GetFileNameWithoutExtension(path)),
                    groupName, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        internal static string ProjectFileName(string groupName)
        {
            string candidate = groupName + ".rvt";
            if (groupName.Length <= 100 && !groupName.EndsWith(".", StringComparison.Ordinal) && ValidEntryName(candidate))
                return candidate;

            // The display name is stored in metadata when Windows cannot use it as a file name.
            return "FilterGroup_" + Guid.NewGuid().ToString("N") + ".rvt";
        }

        static string ReadGroupName(string file, string fallback)
        {
            return File.Exists(file) ? (string)XElement.Load(file).Element("Name") ?? fallback : fallback;
        }

        internal static bool ValidEntryName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name != Path.GetFileName(name) || name == "." || name == ".." ||
                name.EndsWith(".") || name.EndsWith(" ")) return false;
            string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return false;
            return !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                "0123456789¹²³".Contains(stem[3]));
        }

        internal static string AvailablePath(string folder, string project, bool numbered = false)
        {
            string name = Path.GetFileNameWithoutExtension(project);
            for (int suffix = numbered ? 2 : 1; ; suffix++)
            {
                string destination = Path.Combine(folder, suffix == 1 ? project : name + " (" + suffix + ").rvt");
                if (!File.Exists(destination) && !Directory.Exists(destination) &&
                    !File.Exists(destination + MetadataSuffix) && !Directory.Exists(destination + MetadataSuffix))
                    return destination;
            }
        }
    }

    internal sealed class LibraryFileChange
    {
        readonly List<KeyValuePair<string, string>> backups = new List<KeyValuePair<string, string>>();
        readonly List<string> added = new List<string>();
        public string RecoveryFolder { get; private set; }

        public LibraryFileChange(string folder)
        {
            RecoveryFolder = Path.Combine(folder, ".回收站", DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N"));
        }

        public void RemoveGroup(string project)
        {
            Directory.CreateDirectory(RecoveryFolder);
            MoveToRecovery(project);
            string note = project + LibrarySharing.MetadataSuffix;
            if (File.Exists(note)) MoveToRecovery(note);
        }

        void MoveToRecovery(string source)
        {
            string backup = Path.Combine(RecoveryFolder, Path.GetFileName(source));
            File.Move(source, backup);
            backups.Add(new KeyValuePair<string, string>(source, backup));
        }

        public void Publish(string project, string note, string destination, bool replace)
        {
            if (replace) RemoveGroup(destination);
            if (note != null)
            {
                File.Move(note, destination + LibrarySharing.MetadataSuffix);
                added.Add(destination + LibrarySharing.MetadataSuffix);
            }
            File.Move(project, destination);
            added.Add(destination);
        }

        public void Rollback()
        {
            try
            {
                foreach (string path in Enumerable.Reverse(added)) File.Delete(path);
                foreach (var entry in Enumerable.Reverse(backups)) File.Move(entry.Value, entry.Key);
            }
            catch (Exception ex)
            {
                throw new IOException("无法完整恢复库文件。请检查恢复目录：" + RecoveryFolder, ex);
            }
        }
    }
}
