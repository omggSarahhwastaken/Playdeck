using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
        public string Encoding = "";
        public string Signature = "";
    }

    public static class Updater
    {
        private const string ManifestUrl =
            "https://gist.githubusercontent.com/omggSarahhwastaken/798dbc84ca3e9e85ee8c530b50a9ded9/raw/playdeck-version.json";
        private const string ManifestPublicKey =
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEI/6yF2+5KMhflgm51zMvEnh6hmV/8zzAZmx+zq9Emm08IM8otZ5sF8pTpDnQf/ph5i1YbpXW7SZ0GumkQDTCWA==";

        public static string CurrentVersion =>
            Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.1";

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
                    Encoding = Get(root, "encoding"),
                    Signature = Get(root, "signature"),
                };
                if (!IsTrusted(info) || !IsNewer(info.Version, CurrentVersion))
                    return null;
                return info;
            }
            catch
            {
                return null;
            }
        }

        public static async Task<bool> DownloadAndRunAsync(UpdateInfo info)
        {
            if (!IsTrusted(info)) return false;
            string dir = Path.Combine(Path.GetTempPath(),
                "playdeck-update-" + Guid.NewGuid().ToString("N"));
            string tmp = Path.Combine(dir, "PlaydeckSetup_update.exe");
            try
            {
                Directory.CreateDirectory(dir);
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
                if (!LooksRight(tmp, info.Sha256)) return false;
                Process.Start(new ProcessStartInfo(tmp) { UseShellExecute = true });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsTrusted(UpdateInfo info)
        {
            if (info == null) return false;
            if (string.IsNullOrWhiteSpace(info.Sha256)) return false;
            if (string.IsNullOrWhiteSpace(info.Signature)) return false;
            if (!IsPinnedUrl(info.Url)) return false;
            return VerifySignature(info);
        }

        private static bool IsPinnedUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                return false;
            return uri.AbsolutePath.StartsWith(
                "/omggSarahhwastaken/Playdeck/releases/",
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool VerifySignature(UpdateInfo info)
        {
            try
            {
                string canonical = string.Join("\n",
                    info.Version ?? "",
                    info.Url ?? "",
                    (info.Sha256 ?? "").ToLowerInvariant(),
                    info.Notes ?? "",
                    info.Encoding ?? "");
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(
                    Convert.FromBase64String(ManifestPublicKey), out _);
                return ecdsa.VerifyData(
                    Encoding.UTF8.GetBytes(canonical),
                    Convert.FromBase64String(info.Signature.Trim()),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence);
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
                if (string.IsNullOrWhiteSpace(sha256)) return false;
                var file = new FileInfo(path);
                if (!file.Exists || file.Length < 1024) return false;
                using (var fs = File.OpenRead(path))
                {
                    if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') return false;
                }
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
