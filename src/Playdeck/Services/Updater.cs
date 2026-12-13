using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace Playdeck.Services
{
    public class UpdateInfo
    {
        public string Version = "";
        public string Url = "";
        public string Sha256 = "";
        public string Notes = "";
    }

    public static class Updater
    {
        // playdeck-version.json in a gist. version, download url, sha256.
        private const string ManifestUrl =
            "https://gist.githubusercontent.com/omggSarahhwastaken/798dbc84ca3e9e85ee8c530b50a9ded9/raw/playdeck-version.json";

        public static string CurrentVersion =>
            Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.1";

        // Null when up to date or the check failed.
        public static async Task<UpdateInfo> CheckAsync()
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Playdeck");
                string json = await http.GetStringAsync(
                    ManifestUrl + "?t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var info = new UpdateInfo
                {
                    Version = Get(root, "version"),
                    Url = Get(root, "url"),
                    Sha256 = Get(root, "sha256"),
                    Notes = Get(root, "notes"),
                };
                if (info.Url == "" || !IsNewer(info.Version, CurrentVersion))
                    return null;
                return info;
            }
            catch
            {
                return null;
            }
        }

        // Downloads the installer, checks it, runs it. The _update in the
        // name tells the installer to reopen Playdeck when it is done.
        public static async Task<bool> DownloadAndRunAsync(UpdateInfo info)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "PlaydeckSetup_update.exe");
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Playdeck");
                using var resp = await http.GetAsync(info.Url,
                    HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                using (var file = File.Create(tmp))
                    await resp.Content.CopyToAsync(file);

                if (!LooksRight(tmp, info.Sha256))
                {
                    File.Delete(tmp);
                    return false;
                }
                Process.Start(new ProcessStartInfo(tmp) { UseShellExecute = true });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool LooksRight(string path, string sha256)
        {
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length < 1024) return false;
                using (var fs = File.OpenRead(path))
                {
                    if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') return false;
                }
                if (string.IsNullOrWhiteSpace(sha256)) return true;
                using var sha = SHA256.Create();
                using var stream = File.OpenRead(path);
                string actual = BitConverter.ToString(sha.ComputeHash(stream))
                    .Replace("-", "");
                return string.Equals(actual, sha256.Trim(),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string Get(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out var value)
                ? value.GetString() ?? "" : "";
        }

        private static bool IsNewer(string latest, string current)
        {
            try
            {
                return new Version(Clean(latest)) > new Version(Clean(current));
            }
            catch
            {
                return false;
            }
        }

        private static string Clean(string version)
        {
            var parts = version.Trim().TrimStart('v', 'V').Split('.');
            string[] three = { "0", "0", "0" };
            for (int i = 0; i < Math.Min(3, parts.Length); i++)
                three[i] = parts[i];
            return string.Join(".", three);
        }
    }
}
