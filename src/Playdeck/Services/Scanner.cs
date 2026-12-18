using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Playdeck.Models;

namespace Playdeck.Services
{
    public class FoundGame
    {
        public CatalogEntry Catalog;
        public string ExePath = "";
        public long SteamAppId;
        public string SteamName = "";
    }

    public class SteamInstall
    {
        public long AppId;
        public string InstallDir = "";
        public string ManifestPath = "";
    }

    public class EpicInstall
    {
        public string Name = "";
        public string InstallLocation = "";
        public string LaunchExe = "";
    }

    public static class Scanner
    {
        private static readonly string[] SkipDirs =
        {
            "windows", "$recycle.bin", "system volume information", "recovery",
            "programdata", "appdata", "node_modules", ".git", "windowsapps",
            "perflogs", "msocache", "intel", "amd", "nvidia",
        };

        public static List<string> SteamLibraryFolders()
        {
            var folders = new List<string>();
            string steam = FindSteamRoot();
            if (string.IsNullOrEmpty(steam)) return folders;
            folders.Add(steam);
            try
            {
                string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    string text = File.ReadAllText(vdf);
                    foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string p = m.Groups[1].Value.Replace("\\\\", "\\");
                        if (Directory.Exists(p) && !folders.Contains(p, StringComparer.OrdinalIgnoreCase))
                            folders.Add(p);
                    }
                }
            }
            catch { }
            return folders;
        }

        private static string FindSteamRoot()
        {
            string[] guesses =
            {
                @"C:\Program Files (x86)\Steam",
                @"C:\Program Files\Steam",
            };
            foreach (string g in guesses)
                if (File.Exists(Path.Combine(g, "steam.exe"))) return g;
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    string p = key?.GetValue("SteamPath") as string;
                    if (!string.IsNullOrEmpty(p))
                    {
                        p = p.Replace('/', '\\');
                        if (Directory.Exists(p)) return p;
                    }
                }
            }
            catch { }
            return "";
        }

        private static bool IsUnder(string baseDir, string candidate)
        {
            try
            {
                string baseFull = Path.GetFullPath(baseDir)
                    .TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);
                string candFull = Path.GetFullPath(candidate);
                return candFull.Equals(baseFull, StringComparison.OrdinalIgnoreCase)
                    || candFull.StartsWith(baseFull + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool PlausibleInstallRoot(string location)
        {
            try
            {
                if (!Path.IsPathRooted(location)) return false;
                string full = Path.GetFullPath(location)
                    .TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);
                string root = Path.GetPathRoot(full)
                    .TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);
                if (full.Equals(root, StringComparison.OrdinalIgnoreCase))
                    return false;
                string windows = Environment.GetFolderPath(
                    Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(windows) && IsUnder(windows, full))
                    return false;
                return true;
            }
            catch { return false; }
        }

        public static List<FoundGame> ScanSteam()
        {
            var found = new List<FoundGame>();
            foreach (string lib in SteamLibraryFolders())
            {
                string steamapps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(steamapps)) continue;
                string[] manifests;
                try { manifests = Directory.GetFiles(steamapps, "appmanifest_*.acf"); }
                catch { continue; }
                foreach (string manifest in manifests)
                {
                    try
                    {
                        string text = File.ReadAllText(manifest);
                        long appId = ParseLong(text, "appid");
                        string name = ParseString(text, "name");
                        string installDir = ParseString(text, "installdir");
                        if (appId <= 0 || string.IsNullOrEmpty(name)) continue;
                        if (appId == 228980 || appId == 1070560 || appId == 1391110
                            || appId == 1628350 || appId == 2180100 || appId == 1493710)
                            continue;
                        string common = Path.Combine(steamapps, "common");
                        string dir = Path.Combine(common, installDir);
                        var entry = Catalog.BySteamAppId(appId);
                        string exe = entry != null
                            && !string.IsNullOrEmpty(installDir)
                            && IsUnder(common, dir)
                            ? FindExeIn(dir, entry.ExeNames, 3) : "";
                        found.Add(new FoundGame
                        {
                            Catalog = entry,
                            SteamAppId = appId,
                            SteamName = name,
                            ExePath = exe,
                        });
                    }
                    catch { }
                }
            }
            return found;
        }

        public static HashSet<long> SteamUpdatesPending()
        {
            var pending = new HashSet<long>();
            foreach (string lib in SteamLibraryFolders())
            {
                string steamapps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(steamapps)) continue;
                string[] manifests;
                try { manifests = Directory.GetFiles(steamapps, "appmanifest_*.acf"); }
                catch { continue; }
                foreach (string manifest in manifests)
                {
                    try
                    {
                        string text = File.ReadAllText(manifest);
                        long appId = ParseLong(text, "appid");
                        long flags = ParseLong(text, "StateFlags");
                        const long updateBits = 2 | 256 | 512 | 1024 | 131072 | 1048576;
                        if (appId > 0 && (flags & updateBits) != 0)
                            pending.Add(appId);
                    }
                    catch { }
                }
            }
            return pending;
        }

        public static bool DownloadActive()
        {
            try
            {
                const long activeBits = 256 | 1024 | 131072 | 262144
                    | 524288 | 1048576;
                foreach (string lib in SteamLibraryFolders())
                {
                    string steamapps = Path.Combine(lib, "steamapps");
                    string[] manifests;
                    try { manifests = Directory.GetFiles(steamapps, "appmanifest_*.acf"); }
                    catch { continue; }
                    foreach (string manifest in manifests)
                    {
                        try
                        {
                            long flags = ParseLong(
                                File.ReadAllText(manifest), "StateFlags");
                            if ((flags & activeBits) != 0) return true;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            try
            {
                string manifests = Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.CommonApplicationData),
                    "Epic", "EpicGamesLauncher", "Data", "Manifests");
                string pending = Path.Combine(manifests, "Pending");
                if (Directory.Exists(pending)
                    && Directory.GetFiles(pending, "*.item").Length > 0)
                    return true;
                foreach (string file in Directory.GetFiles(manifests, "*.item"))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(file));
                        if (doc.RootElement.TryGetProperty(
                                "bIsIncompleteInstall", out var v)
                            && v.ValueKind == JsonValueKind.True)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        public static Dictionary<long, SteamInstall> SteamInstalls()
        {
            var installs = new Dictionary<long, SteamInstall>();
            foreach (string lib in SteamLibraryFolders())
            {
                string steamapps = Path.Combine(lib, "steamapps");
                string[] manifests;
                try { manifests = Directory.GetFiles(steamapps, "appmanifest_*.acf"); }
                catch { continue; }
                foreach (string manifest in manifests)
                {
                    try
                    {
                        string text = File.ReadAllText(manifest);
                        long appId = ParseLong(text, "appid");
                        string installDir = ParseString(text, "installdir");
                        if (appId <= 0 || string.IsNullOrEmpty(installDir)) continue;
                        string common = Path.Combine(steamapps, "common");
                        string dir = Path.Combine(common, installDir);
                        if (!IsUnder(common, dir)) continue;
                        if (!Directory.Exists(dir)) continue;
                        installs[appId] = new SteamInstall
                        {
                            AppId = appId,
                            InstallDir = dir,
                            ManifestPath = manifest,
                        };
                    }
                    catch { }
                }
            }
            return installs;
        }

        public static List<EpicInstall> EpicInstalls()
        {
            var installs = new List<EpicInstall>();
            string manifests = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Epic", "EpicGamesLauncher", "Data", "Manifests");
            string[] files;
            try { files = Directory.GetFiles(manifests, "*.item"); }
            catch { return installs; }
            foreach (string file in files)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    string Text(string key) =>
                        root.TryGetProperty(key, out var v)
                            && v.ValueKind == JsonValueKind.String
                            ? v.GetString() ?? "" : "";
                    string location = Text("InstallLocation");
                    if (string.IsNullOrEmpty(location)
                        || !PlausibleInstallRoot(location)) continue;
                    string launch = Text("LaunchExecutable");
                    string launchExe = "";
                    if (!string.IsNullOrEmpty(launch))
                    {
                        string combined = Path.Combine(location, launch);
                        if (IsUnder(location, combined)) launchExe = combined;
                    }
                    installs.Add(new EpicInstall
                    {
                        Name = Text("DisplayName"),
                        InstallLocation = location,
                        LaunchExe = launchExe,
                    });
                }
                catch { }
            }
            return installs;
        }

        private static long ParseLong(string text, string key)
        {
            var m = Regex.Match(text, "\"" + key + "\"\\s+\"(\\d+)\"");
            return m.Success && long.TryParse(m.Groups[1].Value, out long v) ? v : 0;
        }

        private static string ParseString(string text, string key)
        {
            var m = Regex.Match(text, "\"" + key + "\"\\s+\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : "";
        }

        public static string FindExeIn(string dir, IEnumerable<string> exeNames, int maxDepth)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "";
            var names = new HashSet<string>(exeNames, StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((dir, 0));
            while (queue.Count > 0)
            {
                var (path, depth) = queue.Dequeue();
                try
                {
                    foreach (string file in Directory.GetFiles(path, "*.exe"))
                    {
                        if (names.Contains(Path.GetFileName(file))) return file;
                    }
                }
                catch { }
                if (depth >= maxDepth) continue;
                try
                {
                    foreach (string sub in Directory.GetDirectories(path))
                    {
                        string leaf = Path.GetFileName(sub).ToLowerInvariant();
                        if (SkipDirs.Contains(leaf)) continue;
                        queue.Enqueue((sub, depth + 1));
                    }
                }
                catch { }
            }
            return "";
        }

        private static IEnumerable<string> CommonRoots()
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var roots = new List<string>
            {
                pf, pf86,
                Path.Combine(local, "Roblox", "Versions"),
                Path.Combine(local, "Programs"),
                @"C:\XboxGames", @"D:\XboxGames",
                @"C:\Games", @"D:\Games", @"E:\Games",
                @"C:\Epic Games", @"D:\Epic Games",
            };
            foreach (var epic in EpicInstalls())
                if (Directory.Exists(epic.InstallLocation))
                    roots.Add(epic.InstallLocation);
            return roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        public static List<FoundGame> ScanCommon(CancellationToken cancel, Action<string> progress)
        {
            var found = new List<FoundGame>();
            var seenExe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in CommonRoots())
            {
                if (cancel.IsCancellationRequested) break;
                progress?.Invoke("Looking in " + root);
                ScanTree(root, root.Contains("Program Files") ? 4 : 5, cancel, found, seenExe);
            }
            return found;
        }

        public static List<FoundGame> ScanAllDrives(CancellationToken cancel, Action<string> progress)
        {
            var found = new List<FoundGame>();
            var seenExe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (cancel.IsCancellationRequested) break;
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                progress?.Invoke("Scanning " + drive.Name);
                ScanTree(drive.RootDirectory.FullName, 8, cancel, found, seenExe, progress);
            }
            return found;
        }

        private static void ScanTree(string root, int maxDepth, CancellationToken cancel,
            List<FoundGame> found, HashSet<string> seenExe, Action<string> progress = null)
        {
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0)
            {
                if (cancel.IsCancellationRequested) return;
                var (path, depth) = queue.Dequeue();
                visited++;
                if (progress != null && visited % 400 == 0) progress("Scanning " + path);
                try
                {
                    foreach (string file in Directory.GetFiles(path, "*.exe"))
                    {
                        string name = Path.GetFileName(file);
                        var entry = Catalog.ByExeName(name);
                        if (entry == null) continue;
                        if (!string.IsNullOrEmpty(entry.PathHint)
                            && file.IndexOf(entry.PathHint, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (!seenExe.Add(file)) continue;
                        if (found.Any(f => f.Catalog != null && f.Catalog.Key == entry.Key)) continue;
                        found.Add(new FoundGame { Catalog = entry, ExePath = file, SteamAppId = entry.SteamAppId });
                    }
                }
                catch { }
                if (depth >= maxDepth) continue;
                try
                {
                    foreach (string sub in Directory.GetDirectories(path))
                    {
                        string leaf = Path.GetFileName(sub).ToLowerInvariant();
                        if (SkipDirs.Contains(leaf)) continue;
                        if (leaf.StartsWith("$")) continue;
                        queue.Enqueue((sub, depth + 1));
                    }
                }
                catch { }
            }
        }

        public static async Task<List<FoundGame>> ScanCommonAsync(
            CancellationToken cancel, Action<string> progress)
        {
            return await Task.Run(() =>
            {
                var all = new List<FoundGame>();
                progress?.Invoke("Reading your Steam library");
                all.AddRange(ScanSteam());
                all.AddRange(ScanCommon(cancel, progress));
                return Merge(all);
            }, cancel);
        }

        public static async Task<List<FoundGame>> ScanAllAsync(
            CancellationToken cancel, Action<string> progress)
        {
            return await Task.Run(() =>
            {
                var all = new List<FoundGame>();
                progress?.Invoke("Reading your Steam library");
                all.AddRange(ScanSteam());
                all.AddRange(ScanAllDrives(cancel, progress));
                return Merge(all);
            }, cancel);
        }

        private static List<FoundGame> Merge(List<FoundGame> all)
        {
            var merged = new List<FoundGame>();
            foreach (var f in all)
            {
                var existing = merged.FirstOrDefault(m =>
                    (f.SteamAppId > 0 && m.SteamAppId == f.SteamAppId)
                    || (f.Catalog != null && m.Catalog != null && f.Catalog.Key == m.Catalog.Key));
                if (existing == null) merged.Add(f);
                else
                {
                    if (string.IsNullOrEmpty(existing.ExePath)) existing.ExePath = f.ExePath;
                    if (existing.Catalog == null) existing.Catalog = f.Catalog;
                    if (string.IsNullOrEmpty(existing.SteamName)) existing.SteamName = f.SteamName;
                }
            }
            return merged;
        }
    }
}
