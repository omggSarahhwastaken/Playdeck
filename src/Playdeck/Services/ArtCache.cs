using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Playdeck.Models;

namespace Playdeck.Services
{
    public static class ArtCache
    {
        private static readonly HttpClient Http = CreateHttp();

        private static HttpClient CreateHttp()
        {
            var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Playdeck/0.1");
            http.Timeout = TimeSpan.FromSeconds(20);
            return http;
        }

        public static string SteamArtUrl(long appId, string kind)
        {
            return "https://cdn.cloudflare.steamstatic.com/steam/apps/" + appId + "/" + kind + ".jpg";
        }

        public static async Task<string> DownloadAsync(string url, string fileName)
        {
            if (string.IsNullOrEmpty(url)) return "";
            try
            {
                Directory.CreateDirectory(Store.ArtDir);
                string path = Path.Combine(Store.ArtDir, fileName);
                if (File.Exists(path) && new FileInfo(path).Length > 0) return fileName;
                byte[] bytes = await Http.GetByteArrayAsync(url);
                if (bytes.Length < 500) return "";
                File.WriteAllBytes(path, bytes);
                return fileName;
            }
            catch { return ""; }
        }

        public static BitmapImage Load(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return null;
            try
            {
                string path = Path.Combine(Store.ArtDir, fileName);
                if (!File.Exists(path)) return null;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        public static BitmapImage LoadPath(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        // Best art we have for a slot, falls back so tiles aren't empty.
        public static BitmapImage For(GameEntry game, string slot)
        {
            if (game == null) return null;
            string first = slot == "portrait" ? game.ArtPortrait
                : slot == "hero" ? game.ArtHero : game.ArtWide;
            var img = Load(first) ?? Load(game.ArtCustom) ?? Load(game.ArtWide)
                ?? Load(game.ArtPortrait) ?? Load(game.ArtHero);
            return img;
        }

        public static string ExtractExeIcon(string exePath, string gameId)
        {
            try
            {
                Directory.CreateDirectory(Store.ArtDir);
                using (var icon = Icon.ExtractAssociatedIcon(exePath))
                {
                    if (icon == null) return "";
                    using (var bmp = icon.ToBitmap())
                    {
                        string name = gameId + "_icon.png";
                        bmp.Save(Path.Combine(Store.ArtDir, name), ImageFormat.Png);
                        return name;
                    }
                }
            }
            catch { return ""; }
        }

        public static async Task FetchSteamArtAsync(GameEntry game)
        {
            if (game.SteamAppId <= 0) return;
            string key = "steam" + game.SteamAppId;
            if (string.IsNullOrEmpty(game.ArtPortrait))
                game.ArtPortrait = await DownloadAsync(
                    SteamArtUrl(game.SteamAppId, "library_600x900"), key + "_portrait.jpg");
            if (string.IsNullOrEmpty(game.ArtWide))
                game.ArtWide = await DownloadAsync(
                    SteamArtUrl(game.SteamAppId, "capsule_616x353"), key + "_wide.jpg");
            if (string.IsNullOrEmpty(game.ArtHero))
            {
                game.ArtHero = await DownloadAsync(
                    SteamArtUrl(game.SteamAppId, "library_hero"), key + "_hero.jpg");
                if (string.IsNullOrEmpty(game.ArtHero)) game.ArtHero = game.ArtWide;
            }
        }
    }
}
