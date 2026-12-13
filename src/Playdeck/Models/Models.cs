using System;
using System.Collections.Generic;

namespace Playdeck.Models
{
    public class GameEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        // exe, steam, roblox, manual
        public string Kind { get; set; } = "exe";
        public string ExePath { get; set; } = "";
        public string LaunchArgs { get; set; } = "";
        public long SteamAppId { get; set; }
        public long RobloxPlaceId { get; set; }
        public long RobloxUniverseId { get; set; }
        public string CatalogKey { get; set; } = "";
        // art file names inside the Art folder, empty until downloaded
        public string ArtPortrait { get; set; } = "";
        public string ArtWide { get; set; } = "";
        public string ArtHero { get; set; } = "";
        public string ArtCustom { get; set; } = "";
        public bool Favorite { get; set; }
        public bool Hidden { get; set; }
        public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastPlayedUtc { get; set; } = DateTime.MinValue;
        public double TotalMinutes { get; set; }
        // session minutes per day, key yyyy-MM-dd, for last two weeks
        public Dictionary<string, double> MinutesByDay { get; set; } = new Dictionary<string, double>();

        public double LastTwoWeeksMinutes()
        {
            double total = 0;
            var start = DateTime.UtcNow.Date.AddDays(-13);
            foreach (var kv in MinutesByDay)
            {
                if (DateTime.TryParse(kv.Key, out var day) && day.Date >= start)
                    total += kv.Value;
            }
            return total;
        }

        public string ProcessName()
        {
            if (Kind == "roblox") return "RobloxPlayerBeta";
            if (!string.IsNullOrEmpty(ExePath))
            {
                string file = System.IO.Path.GetFileNameWithoutExtension(ExePath);
                if (!string.IsNullOrEmpty(file)) return file;
            }
            return "";
        }
    }

    public class RowDef
    {
        public string Name { get; set; } = "";
        public List<string> GameIds { get; set; } = new List<string>();
        // favorites, roblox, steam rows fill themselves
        public string AutoKind { get; set; } = "";
    }

    public class AppSettings
    {
        public bool FirstRunDone { get; set; }
        public bool WatchbloxPromptDone { get; set; }
        public bool UseWatchbloxLogin { get; set; }
        public string EncryptedCookie { get; set; } = "";
        public string RobloxUsername { get; set; } = "";
        public long RobloxUserId { get; set; }
        public string ExpandedRow { get; set; } = "";
        public bool IntroOnLaunch { get; set; } = true;
        public bool CheckUpdatesOnLaunch { get; set; } = true;
        public bool ShowMusic { get; set; } = true;
        public bool ShowLyrics { get; set; } = true;
        public bool ShowRail { get; set; } = true;
        public bool Clock24 { get; set; }
        public string BackgroundDim { get; set; } = "Medium";
        public string TileSize { get; set; } = "Medium";
        public bool StartWithWindows { get; set; } = true;
        public bool KeepAwakeWhileDownloading { get; set; } = true;
        public string OnGameLaunch { get; set; } = "Minimize";
        public bool LaunchDefaultsMigrated { get; set; }
        public bool ShowVitals { get; set; } = true;
        public bool VitalsDefaultMigrated { get; set; }
        public string AccentColor { get; set; } = "Teal";
        public bool AccentDefaultMigrated { get; set; }
        public string SortOrder { get; set; } = "Recent";
        public string LastSeenVersion { get; set; } = "";
    }

    public class LibraryData
    {
        public List<GameEntry> Games { get; set; } = new List<GameEntry>();
        public List<RowDef> Rows { get; set; } = new List<RowDef>();
        public AppSettings Settings { get; set; } = new AppSettings();
    }
}
