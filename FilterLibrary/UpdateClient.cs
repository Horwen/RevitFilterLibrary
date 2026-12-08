using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace RevitFilterLibrary
{
    internal static class UpdateClient
    {
        private static readonly Assembly Plugin = typeof(UpdateClient).Assembly;
        private static readonly string UpdateDirectory = Path.Combine(Path.GetDirectoryName(Plugin.Location), ".updates");
        internal static string Version { get { return Plugin.GetName().Version.ToString(3); } }

        internal static bool Start()
        {
            try
            {
                Directory.CreateDirectory(UpdateDirectory);
                byte[] updater;
                using (var stream = Plugin.GetManifestResourceStream("RevitFilterLibrary.Updater.exe"))
                using (var buffer = new MemoryStream())
                {
                    stream.CopyTo(buffer);
                    updater = buffer.ToArray();
                }

                string key;
                using (var sha = SHA256.Create()) key = BitConverter.ToString(sha.ComputeHash(updater)).Replace("-", "");
                string executable = Path.Combine(UpdateDirectory, "Updater-" + key + ".exe");
                if (!File.Exists(executable))
                {
                    string temporary = executable + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.WriteAllBytes(temporary, updater);
                        try { File.Move(temporary, executable); }
                        catch (IOException) { if (!File.Exists(executable)) throw; }
                    }
                    finally { File.Delete(temporary); }
                }

                using (var revit = Process.GetCurrentProcess())
                using (var updaterProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = revit.Id.ToString(CultureInfo.InvariantCulture) + " \"" + Plugin.Location + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                    return updaterProcess != null;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("RevitFilterLibrary updater: " + ex.Message);
                return false;
            }
        }

        internal static string Status()
        {
            try
            {
                using (var stream = new FileStream(Path.Combine(UpdateDirectory, "status.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                    return reader.ReadToEnd();
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }
    }
}
