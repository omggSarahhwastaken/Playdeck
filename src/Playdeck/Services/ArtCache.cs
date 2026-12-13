using System;
using System.Collections.Generic;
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

        // In-memory cache, bounded by decoded bytes, not count.
        // A hero at 1920 wide is about 8 MB decoded, so a count
        // limit let dozens of heroes pile up while switching
        // games. Heroes get their own tiny cache (current plus
        // previous), tiles share a byte budget. Art on disk stays
        // the source of truth, evicted art just decodes again.
        private class Entry
        {
            public BitmapImage Image;
            public long Bytes;
            public bool Hero;
        }

        private static readonly Dictionary<string, Entry> Cache =
            new Dictionary<string, Entry>();
        private static readonly LinkedList<string> CacheOrder =
            new LinkedList<string>();
        private const long HeroBudget = 18L * 1024 * 1024;
        private const long TileBudget = 24L * 1024 * 1024;
        private const int HeroLimit = 2;

        public static void Clear()
        {
            Cache.Clear();
            CacheOrder.Clear();
        }

        // After selection settles: keep only the settled hero and
        // shrink tile art to what is on screen.
        public static void Trim(string keepHeroFile)
        {
            var drop = new List<string>();
            foreach (var pair in Cache)
            {
                if (pair.Value.Hero
                    && (string.IsNullOrEmpty(keepHeroFile)
                        || pair.Key.IndexOf(keepHeroFile,
                            StringComparison.OrdinalIgnoreCase) < 0))
                    drop.Add(pair.Key);
            }
            foreach (string key in drop)
            {
                Cache.Remove(key);
                CacheOrder.Remove(key);
            }
            Evict(hero: false, budget: TileBudget / 2, limit: int.MaxValue);
        }

        private static void Evict(bool hero, long budget, int limit)
        {
            long total = 0;
            int count = 0;
            foreach (var entry in Cache.Values)
                if (entry.Hero == hero) { total += entry.Bytes; count++; }
            var node = CacheOrder.First;
            while (node != null && (total > budget || count > limit))
            {
                var next = node.Next;
                if (Cache.TryGetValue(node.Value, out var entry)
                    && entry.Hero == hero)
                {
                    total -= entry.Bytes;
                    count--;
                    Cache.Remove(node.Value);
                    CacheOrder.Remove(node);
                }
                node = next;
            }
        }

        // Decode at display size, never below it. The canvas is
        // 1920 wide and scaled to the screen, so a slot that takes
        // N canvas pixels needs N times the screen scale in real
        // pixels. Bigger source files get capped there, smaller
        // ones decode at their natural size. No quality loss.
        private static int DecodeWidthFor(string slot)
        {
            double scale = 1;
            try
            {
                var window = System.Windows.Application.Current?.MainWindow;
                double dpi = window != null
                    ? System.Windows.Media.VisualTreeHelper.GetDpi(window).DpiScaleX
                    : 1;
                scale = System.Windows.SystemParameters.PrimaryScreenWidth
                    * dpi / 1920.0;
            }
            catch { }
            if (scale < 1) scale = 1;
            double canvasPx = slot == "hero" ? 1920 : 680;
            return (int)Math.Ceiling(canvasPx * scale);
        }

        public static BitmapImage Load(string fileName, int decodeWidth = 0,
            bool hero = false)
        {
            if (string.IsNullOrEmpty(fileName)) return null;
            string path = Path.Combine(Store.ArtDir, fileName);
            return LoadPath(path, decodeWidth, hero);
        }

        public static BitmapImage LoadPath(string path, int decodeWidth = 0,
            bool hero = false)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            string key = path + "|" + decodeWidth;
            if (Cache.TryGetValue(key, out var cached))
            {
                CacheOrder.Remove(key);
                CacheOrder.AddLast(key);
                return cached.Image;
            }
            try
            {
                var uri = new Uri(path);
                int width = decodeWidth;
                if (width > 0)
                {
                    var decoder = BitmapDecoder.Create(uri,
                        BitmapCreateOptions.DelayCreation,
                        BitmapCacheOption.None);
                    if (decoder.Frames.Count > 0)
                        width = Math.Min(width, decoder.Frames[0].PixelWidth);
                }
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                if (width > 0) bmp.DecodePixelWidth = width;
                bmp.UriSource = uri;
                bmp.EndInit();
                bmp.Freeze();
                Cache[key] = new Entry
                {
                    Image = bmp,
                    Bytes = (long)bmp.PixelWidth * bmp.PixelHeight * 4,
                    Hero = hero,
                };
                CacheOrder.AddLast(key);
                if (hero) Evict(true, HeroBudget, HeroLimit);
                else Evict(false, TileBudget, int.MaxValue);
                return bmp;
            }
            catch { return null; }
        }

        // Best art we have for a slot, falls back so tiles aren't empty.
        public static BitmapImage For(GameEntry game, string slot)
        {
            if (game == null) return null;
            int width = DecodeWidthFor(slot);
            string first = slot == "portrait" ? game.ArtPortrait
                : slot == "hero" ? game.ArtHero : game.ArtWide;
            bool hero = slot == "hero";
            var img = Load(first, width, hero) ?? Load(game.ArtCustom, width, hero)
                ?? Load(game.ArtWide, width, hero)
                ?? Load(game.ArtPortrait, width, hero)
                ?? Load(game.ArtHero, width, hero);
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
