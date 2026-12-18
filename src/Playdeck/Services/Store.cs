using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Playdeck.Models;

namespace Playdeck.Services
{
    public static class Store
    {
        public static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Playdeck");
        public static readonly string ArtDir = Path.Combine(DataDir, "Art");
        private static readonly string LibraryPath = Path.Combine(DataDir, "library.json");

        public static LibraryData Load()
        {
            try
            {
                Directory.CreateDirectory(ArtDir);
                if (File.Exists(LibraryPath))
                {
                    var data = JsonSerializer.Deserialize<LibraryData>(File.ReadAllText(LibraryPath));
                    if (data != null)
                    {
                        data.Games ??= new List<GameEntry>();
                        data.Rows ??= new List<RowDef>();
                        data.Settings ??= new AppSettings();
                        foreach (var g in data.Games)
                            g.MinutesByDay ??= new Dictionary<string, double>();
                        if (data.Rows.Count == 0) data.Rows = DefaultRows();
                        return data;
                    }
                }
            }
            catch { }
            return new LibraryData { Rows = DefaultRows() };
        }

        public static List<RowDef> DefaultRows()
        {
            return new List<RowDef>
            {
                new RowDef { Name = "Favorites", AutoKind = "favorites" },
                new RowDef { Name = "Chill" },
                new RowDef { Name = "Racing + VR" },
                new RowDef { Name = "Roblox", AutoKind = "roblox" },
                new RowDef { Name = "Steam", AutoKind = "steam" },
            };
        }

        public static void Save(LibraryData data)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                string tmp = LibraryPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(data,
                    new JsonSerializerOptions { WriteIndented = true }));
                if (File.Exists(LibraryPath)) File.Replace(tmp, LibraryPath, LibraryPath + ".bak");
                else File.Move(tmp, LibraryPath);
            }
            catch { }
        }

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] bytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(bytes);
        }

        public static string Unprotect(string blob)
        {
            if (string.IsNullOrEmpty(blob)) return "";
            try
            {
                byte[] bytes = ProtectedData.Unprotect(
                    Convert.FromBase64String(blob), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch { return ""; }
        }

    }
}
