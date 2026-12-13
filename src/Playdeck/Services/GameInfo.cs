using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Playdeck.Models;

namespace Playdeck.Services
{
    public class GameInfoResult
    {
        public string Description = "";
        public string LiveLine = "";
    }

    public class RobloxServer
    {
        public string Id = "";
        public int Playing;
        public int MaxPlayers;
        public double Ping = -1;
    }

    // Short description and live player info for the selected game.
    // Descriptions are cached on disk for a week. Player counts and
    // server ping are fetched fresh and never cached. Roblox does
    // not publish server regions through its public API, so we show
    // the real playing count and best public server ping instead of
    // guessing a location.
    public static class GameInfo
    {
        private static readonly HttpClient Http = MakeClient();

        private static HttpClient MakeClient()
        {
            var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Playdeck");
            client.Timeout = TimeSpan.FromSeconds(12);
            return client;
        }

        private static string CacheDir =>
            Path.Combine(Store.DataDir, "Info");

        public static async Task<GameInfoResult> GetAsync(
            GameEntry game, CancellationToken cancel)
        {
            var result = new GameInfoResult();
            try
            {
                if (game.RobloxUniverseId > 0 || game.RobloxPlaceId > 0)
                    await RobloxAsync(game, result, cancel);
                else if (game.SteamAppId > 0)
                    result.Description = await SteamDescriptionAsync(
                        game.SteamAppId, cancel);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            return result;
        }

        private static async Task RobloxAsync(GameEntry game,
            GameInfoResult result, CancellationToken cancel)
        {
            long universe = game.RobloxUniverseId;
            if (universe <= 0 && game.RobloxPlaceId > 0)
            {
                using var doc = await GetJsonAsync(
                    "https://apis.roblox.com/universes/v1/places/"
                    + game.RobloxPlaceId + "/universe", cancel);
                universe = L(doc.RootElement, "universeId");
            }
            if (universe <= 0) return;

            string key = "roblox-" + universe;
            result.Description = ReadCache(key);
            long playing = -1;
            using (var doc = await GetJsonAsync(
                "https://games.roblox.com/v1/games?universeIds=" + universe,
                cancel))
            {
                var data = doc.RootElement.GetProperty("data");
                if (data.GetArrayLength() > 0)
                {
                    var g = data[0];
                    playing = L(g, "playing");
                    string desc = Clean(S(g, "description"));
                    if (!string.IsNullOrEmpty(desc))
                    {
                        result.Description = desc;
                        WriteCache(key, desc);
                    }
                }
            }

            string ping = "";
            if (game.RobloxPlaceId > 0)
            {
                try
                {
                    using var doc = await GetJsonAsync(
                        "https://games.roblox.com/v1/games/"
                        + game.RobloxPlaceId
                        + "/servers/Public?limit=10&sortOrder=2", cancel);
                    double best = double.MaxValue;
                    foreach (var server in doc.RootElement
                        .GetProperty("data").EnumerateArray())
                    {
                        if (server.TryGetProperty("ping", out var p)
                            && p.ValueKind == JsonValueKind.Number)
                            best = Math.Min(best, p.GetDouble());
                    }
                    if (best != double.MaxValue && best > 0)
                        ping = "best public server "
                            + Math.Round(best) + " ms ping";
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            string playingText = playing >= 0
                ? playing.ToString("N0") + " playing" : "";
            result.LiveLine = string.Join("  ·  ",
                new[] { playingText, ping }.Where(t => t.Length > 0));
        }

        private static async Task<string> SteamDescriptionAsync(
            long appId, CancellationToken cancel)
        {
            string key = "steam-" + appId;
            string cached = ReadCache(key);
            if (!string.IsNullOrEmpty(cached)) return cached;
            using var doc = await GetJsonAsync(
                "https://store.steampowered.com/api/appdetails?appids="
                + appId + "&filters=basic", cancel);
            if (!doc.RootElement.TryGetProperty(
                    appId.ToString(), out var entry)) return "";
            if (!entry.TryGetProperty("data", out var data)) return "";
            string desc = Clean(S(data, "short_description"));
            if (!string.IsNullOrEmpty(desc)) WriteCache(key, desc);
            return desc;
        }

        // Public servers for a place, fetched fresh on open.
        // sortOrder: 1 emptiest first, 2 fullest first.
        public static async Task<System.Collections.Generic.List<RobloxServer>>
            ServersAsync(long placeId, int sortOrder, CancellationToken cancel)
        {
            var list = new System.Collections.Generic.List<RobloxServer>();
            using var doc = await GetJsonAsync(
                "https://games.roblox.com/v1/games/" + placeId
                + "/servers/Public?limit=50&sortOrder=" + sortOrder, cancel);
            foreach (var server in doc.RootElement
                .GetProperty("data").EnumerateArray())
            {
                var entry = new RobloxServer
                {
                    Id = S(server, "id"),
                    Playing = (int)L(server, "playing"),
                    MaxPlayers = (int)L(server, "maxPlayers"),
                };
                if (server.TryGetProperty("ping", out var ping)
                    && ping.ValueKind == JsonValueKind.Number)
                    entry.Ping = ping.GetDouble();
                if (!string.IsNullOrEmpty(entry.Id)) list.Add(entry);
            }
            return list;
        }

        private static async Task<JsonDocument> GetJsonAsync(
            string url, CancellationToken cancel)
        {
            using var resp = await Http.GetAsync(url, cancel);
            resp.EnsureSuccessStatusCode();
            return JsonDocument.Parse(
                await resp.Content.ReadAsStringAsync(cancel));
        }

        private static string Clean(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            text = Regex.Replace(text, "<[^>]+>", " ");
            text = WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"\s+", " ").Trim();
            if (text.Length > 340) text = text.Substring(0, 340).Trim();
            return text;
        }

        private static string ReadCache(string key)
        {
            try
            {
                string path = Path.Combine(CacheDir, key + ".txt");
                if (!File.Exists(path)) return "";
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)
                    > TimeSpan.FromDays(7)) return "";
                return File.ReadAllText(path).Trim();
            }
            catch { return ""; }
        }

        private static void WriteCache(string key, string text)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(Path.Combine(CacheDir, key + ".txt"), text);
            }
            catch { }
        }

        private static string S(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";

        private static long L(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.Number
                && v.TryGetInt64(out long n) ? n : 0;
    }
}
