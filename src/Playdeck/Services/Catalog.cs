using System;
using System.Collections.Generic;
using System.Linq;

namespace Playdeck.Services
{
    public class CatalogEntry
    {
        public string Key = "";
        public string Name = "";
        public string[] ExeNames = Array.Empty<string>();
        public long SteamAppId;
        // When set, the exe only counts if its full path contains this.
        // For generic exe names that other games also use.
        public string PathHint = "";
        public string ArtWideUrl = "";
        public string ArtPortraitUrl = "";
    }

    // Games the scanner knows by exe name.
    public static class Catalog
    {
        public static readonly List<CatalogEntry> All = new List<CatalogEntry>
        {
            new CatalogEntry { Key = "roblox", Name = "Roblox",
                ExeNames = new[] { "RobloxPlayerBeta.exe" } },
            new CatalogEntry { Key = "vrchat", Name = "VRChat", SteamAppId = 438100,
                ExeNames = new[] { "VRChat.exe" } },
            new CatalogEntry { Key = "ats", Name = "American Truck Simulator", SteamAppId = 270880,
                ExeNames = new[] { "amtrucks.exe" } },
            new CatalogEntry { Key = "ets2", Name = "Euro Truck Simulator 2", SteamAppId = 227300,
                ExeNames = new[] { "eurotrucks2.exe" } },
            new CatalogEntry { Key = "carx", Name = "CarX Drift Racing Online", SteamAppId = 635260,
                ExeNames = new[] { "Drift Racing Online.exe" } },
            new CatalogEntry { Key = "cms2018", Name = "Car Mechanic Simulator 2018", SteamAppId = 645630,
                ExeNames = new[] { "cms2018.exe" } },
            new CatalogEntry { Key = "schedule1", Name = "Schedule I", SteamAppId = 3164500,
                ExeNames = new[] { "Schedule I.exe" } },
            new CatalogEntry { Key = "gtav", Name = "GTA V", SteamAppId = 271590,
                ExeNames = new[] { "GTA5.exe" } },
            new CatalogEntry { Key = "gtav-enhanced", Name = "GTA V Enhanced", SteamAppId = 3240220,
                ExeNames = new[] { "GTA5_Enhanced.exe" } },
            new CatalogEntry { Key = "dcs", Name = "DCS World", SteamAppId = 223750,
                ExeNames = new[] { "DCS.exe" }, PathHint = "DCS" },
            new CatalogEntry { Key = "fortnite", Name = "Fortnite",
                ExeNames = new[] { "FortniteClient-Win64-Shipping.exe" },
                ArtWideUrl = "https://www.gamerevolution.com/wp-content/uploads/sites/2/2017/07/Fortnite_KeyArt_1080p.0.jpg?w=640&h=360&crop=1" },
            new CatalogEntry { Key = "minecraft", Name = "Minecraft",
                ExeNames = new[] { "MinecraftLauncher.exe", "Minecraft.exe" },
                PathHint = "Minecraft",
                ArtWideUrl = "https://images.igdb.com/igdb/image/upload/t_1080p/ar10fy.jpg" },
            new CatalogEntry { Key = "minecraft-bedrock", Name = "Minecraft for Windows",
                ExeNames = new[] { "Minecraft.Windows.exe" },
                ArtWideUrl = "https://images.igdb.com/igdb/image/upload/t_1080p/ar10fy.jpg" },
            new CatalogEntry { Key = "openttd", Name = "OpenTTD", SteamAppId = 1536610,
                ExeNames = new[] { "openttd.exe" } },
            new CatalogEntry { Key = "abi", Name = "Arena Breakout Infinite", SteamAppId = 2073620,
                ExeNames = new[] { "UAGame.exe", "ABInfinite.exe" }, PathHint = "ABInfinite" },
            new CatalogEntry { Key = "cs2", Name = "Counter-Strike 2", SteamAppId = 730,
                ExeNames = new[] { "cs2.exe" } },
            new CatalogEntry { Key = "dota2", Name = "Dota 2", SteamAppId = 570,
                ExeNames = new[] { "dota2.exe" } },
            new CatalogEntry { Key = "apex", Name = "Apex Legends", SteamAppId = 1172470,
                ExeNames = new[] { "r5apex_dx12.exe", "r5apex.exe" } },
            new CatalogEntry { Key = "rocketleague", Name = "Rocket League", SteamAppId = 252950,
                ExeNames = new[] { "RocketLeague.exe" } },
            new CatalogEntry { Key = "terraria", Name = "Terraria", SteamAppId = 105600,
                ExeNames = new[] { "Terraria.exe" } },
            new CatalogEntry { Key = "stardew", Name = "Stardew Valley", SteamAppId = 413150,
                ExeNames = new[] { "Stardew Valley.exe" } },
            new CatalogEntry { Key = "eldenring", Name = "Elden Ring", SteamAppId = 1245620,
                ExeNames = new[] { "eldenring.exe" } },
            new CatalogEntry { Key = "bg3", Name = "Baldur's Gate 3", SteamAppId = 1086940,
                ExeNames = new[] { "bg3.exe", "bg3_dx11.exe" } },
            new CatalogEntry { Key = "cyberpunk", Name = "Cyberpunk 2077", SteamAppId = 1091500,
                ExeNames = new[] { "Cyberpunk2077.exe" } },
            new CatalogEntry { Key = "rdr2", Name = "Red Dead Redemption 2", SteamAppId = 1174180,
                ExeNames = new[] { "RDR2.exe" } },
            new CatalogEntry { Key = "warframe", Name = "Warframe", SteamAppId = 230410,
                ExeNames = new[] { "Warframe.x64.exe" } },
            new CatalogEntry { Key = "destiny2", Name = "Destiny 2", SteamAppId = 1085660,
                ExeNames = new[] { "destiny2.exe" } },
            new CatalogEntry { Key = "tf2", Name = "Team Fortress 2", SteamAppId = 440,
                ExeNames = new[] { "tf_win64.exe" } },
            new CatalogEntry { Key = "gmod", Name = "Garry's Mod", SteamAppId = 4000,
                ExeNames = new[] { "gmod.exe", "gmod_win64.exe" } },
            new CatalogEntry { Key = "rust", Name = "Rust", SteamAppId = 252490,
                ExeNames = new[] { "RustClient.exe", "Rust.exe" } },
            new CatalogEntry { Key = "beamng", Name = "BeamNG.drive", SteamAppId = 284160,
                ExeNames = new[] { "BeamNG.drive.x64.exe", "BeamNG.drive.exe" } },
            new CatalogEntry { Key = "valorant", Name = "Valorant",
                ExeNames = new[] { "VALORANT-Win64-Shipping.exe" } },
            new CatalogEntry { Key = "league", Name = "League of Legends",
                ExeNames = new[] { "League of Legends.exe" } },
        };

        public static CatalogEntry BySteamAppId(long appId)
        {
            return All.FirstOrDefault(e => e.SteamAppId == appId && appId > 0);
        }

        public static CatalogEntry ByExeName(string exeName)
        {
            return All.FirstOrDefault(e => e.ExeNames.Contains(
                exeName, StringComparer.OrdinalIgnoreCase));
        }

        public static CatalogEntry ByKey(string key)
        {
            return All.FirstOrDefault(e => e.Key == key);
        }
    }
}
