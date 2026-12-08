using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace RevitFilterLibrary.Updater
{
    internal static class Program
    {
        private const string Repository = "Horwen/RevitFilterLibrary";
        private const string AssetName = "RevitFilterLibrary-2024.zip";
        private const string AssemblyName = "RevitFilterLibrary";
        private const string DllName = AssemblyName + ".dll";
        private const int MaxDownloadSize = 50 * 1024 * 1024;

        private static void Main(string[] args)
        {
            int processId;
            if (args.Length != 2 || !int.TryParse(args[0], out processId)) return;
            string target = args[1];
            if (!Path.IsPathRooted(target) || !string.Equals(Path.GetFileName(target), DllName, StringComparison.OrdinalIgnoreCase)) return;
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            FileStream updateLock;
            try { updateLock = new FileStream(Path.Combine(directory, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }

            using (updateLock)
            {
                try { CheckAndInstall(processId, target, directory); }
                catch (Exception ex) { WriteStatus(directory, "更新未完成：" + ex.GetBaseException().Message); }
            }
        }

        private static void CheckAndInstall(int processId, string target, string directory)
        {
            using (Process revit = FindProcess(processId))
            {
                WriteStatus(directory, "正在检查 GitHub 更新…");
                Version current = ReadAssemblyVersion(target);
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }))
                {
                    client.Timeout = TimeSpan.FromSeconds(20);
                    client.MaxResponseContentBufferSize = MaxDownloadSize;
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("RevitFilterLibrary/" + current.ToString(3));
                    using (var response = client.GetAsync("https://api.github.com/repos/" + Repository + "/releases/latest").GetAwaiter().GetResult())
                    {
                        if (response.StatusCode == HttpStatusCode.NotFound)
                        {
                            WriteStatus(directory, "GitHub 暂无可用的正式版本。");
                            return;
                        }
                        response.EnsureSuccessStatusCode();
                        string json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        var release = new JavaScriptSerializer().Deserialize<Release>(json);
                        Version latest = ReadTag(release);
                        if (latest == null) throw new InvalidDataException("GitHub 发布标签应为 v主版本.次版本.修订号。");
                        if (latest <= current)
                        {
                            WriteStatus(directory, "当前已是最新版本。");
                            return;
                        }

                        Asset asset = GetAsset(release);
                        WriteStatus(directory, "正在下载 " + release.tag_name + "…");
                        byte[] bytes = Download(client, release.tag_name);
                        string staged = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".dll");
                        try
                        {
                            StageAssembly(bytes, asset, latest, staged);
                            WriteStatus(directory, release.tag_name + " 已下载，关闭 Revit 后自动安装。");
                            if (revit != null) revit.WaitForExit();
                            bool installed = Install(staged, target, Path.Combine(directory, "previous.dll"), latest);
                            WriteStatus(directory, installed ? "已安装 " + release.tag_name + "。" : "当前已是最新版本。");
                        }
                        finally { File.Delete(staged); }
                    }
                }
            }
        }

        private static Process FindProcess(int id)
        {
            Process process = null;
            try
            {
                process = Process.GetProcessById(id);
                if (process.Handle != IntPtr.Zero) return process;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            if (process != null) process.Dispose();
            return null;
        }

        internal static Version ReadTag(Release release)
        {
            if (release == null || release.draft || release.prerelease ||
                !Regex.IsMatch(release.tag_name ?? "", @"\Av[0-9]+\.[0-9]+\.[0-9]+\z")) return null;
            Version version;
            return Version.TryParse(release.tag_name.Substring(1) + ".0", out version) ? version : null;
        }

        internal static Asset GetAsset(Release release)
        {
            Asset asset = (release.assets ?? new Asset[0]).SingleOrDefault(item => item.name == AssetName);
            if (asset == null || asset.state != "uploaded" || asset.size <= 0 || asset.size > MaxDownloadSize ||
                !Regex.IsMatch(asset.digest ?? "", @"\Asha256:[0-9a-fA-F]{64}\z"))
                throw new InvalidDataException("正式版本缺少可校验的 " + AssetName + "。");
            return asset;
        }

        private static byte[] Download(HttpClient client, string tag)
        {
            var address = new Uri("https://github.com/" + Repository + "/releases/download/" + tag + "/" + AssetName);
            for (int redirect = 0; redirect < 5; redirect++)
            {
                if (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort ||
                    !(address.Host == "github.com" || address.Host == "release-assets.githubusercontent.com" ||
                        address.Host == "objects.githubusercontent.com" || address.Host == "github-releases.githubusercontent.com"))
                    throw new InvalidDataException("下载地址不属于 GitHub Releases。");

                using (var response = client.GetAsync(address).GetAwaiter().GetResult())
                {
                    int code = (int)response.StatusCode;
                    if (code >= 300 && code < 400 && response.Headers.Location != null)
                    {
                        address = new Uri(address, response.Headers.Location);
                        continue;
                    }
                    response.EnsureSuccessStatusCode();
                    return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                }
            }
            throw new InvalidDataException("GitHub 下载重定向次数过多。");
        }

        internal static void StageAssembly(byte[] bytes, Asset asset, Version latest, string staged)
        {
            string digest;
            using (var sha = SHA256.Create())
                digest = "sha256:" + BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            if (bytes.Length != asset.size || !string.Equals(digest, asset.digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载的更新包校验失败。");

            using (var stream = new MemoryStream(bytes))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var entry = archive.Entries.SingleOrDefault(item => item.FullName == DllName);
                if (entry == null || entry.Length <= 0 || entry.Length > MaxDownloadSize)
                    throw new InvalidDataException("更新包中缺少有效的插件 DLL。");
                using (var source = entry.Open())
                using (var output = new FileStream(staged, FileMode.CreateNew))
                    source.CopyTo(output);
            }
            if (ReadAssemblyVersion(staged) != latest)
                throw new InvalidDataException("更新包中的插件版本与发布标签不一致。");
        }

        private static Version ReadAssemblyVersion(string path)
        {
            var identity = System.Reflection.AssemblyName.GetAssemblyName(path);
            if (identity.Name != AssemblyName) throw new InvalidDataException("更新包中的程序集不是 RevitFilterLibrary。");
            return identity.Version;
        }

        internal static bool Install(string staged, string target, string backup, Version latest)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (ReadAssemblyVersion(target) >= latest) return false;
                    File.Replace(staged, target, backup);
                    return true;
                }
                catch (IOException)
                {
                    if (attempt >= 15 || !File.Exists(target) || !File.Exists(staged)) throw;
                    Thread.Sleep(1000);
                }
            }
        }

        private static void WriteStatus(string directory, string message)
        {
            string file = Path.Combine(directory, "status.txt");
            string temporary = file + ".new";
            try
            {
                File.WriteAllText(temporary, message.Replace('\n', ' ').Replace('\r', ' '));
                if (File.Exists(file)) File.Replace(temporary, file, null);
                else File.Move(temporary, file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public sealed class Release
    {
        public string tag_name { get; set; }
        public bool draft { get; set; }
        public bool prerelease { get; set; }
        public Asset[] assets { get; set; }
    }

    public sealed class Asset
    {
        public string name { get; set; }
        public string state { get; set; }
        public int size { get; set; }
        public string digest { get; set; }
    }
}
