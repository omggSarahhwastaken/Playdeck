using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Playdeck.Services
{
    public class RobloxUser
    {
        public long Id;
        public string Username = "";
        public string DisplayName = "";
    }

    public class RobloxGameInfo
    {
        public long UniverseId;
        public long PlaceId;
        public string Name = "";
        public long Playing;
        public string IconUrl = "";
        public string ThumbUrl = "";
    }

    public class RobloxFriend
    {
        public long Id;
        public string Username = "";
        public string DisplayName = "";
        public int PresenceType;
        public string LastLocation = "";
        public long PlaceId;
        public long UniverseId;
        public string GameId = "";
        public string AvatarUrl = "";
    }

    public class RobloxService
    {
        private readonly HttpClient _http;
        private readonly CookieContainer _cookies = new CookieContainer();

        public bool IsLoggedIn { get; private set; }
        public RobloxUser CurrentUser { get; private set; }

        public RobloxService()
        {
            var handler = new HttpClientHandler { CookieContainer = _cookies, UseCookies = true };
            _http = new HttpClient(handler);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Playdeck/0.1");
            _http.Timeout = TimeSpan.FromSeconds(25);
        }

        public void SetCookie(string cookie)
        {
            if (string.IsNullOrEmpty(cookie)) return;
            _cookies.Add(new Cookie(".ROBLOSECURITY", cookie, "/", ".roblox.com"));
            IsLoggedIn = true;
        }

        public void ClearCookie()
        {
            _cookies.SetCookies(new Uri("https://www.roblox.com"),
                ".ROBLOSECURITY=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/");
            IsLoggedIn = false;
            CurrentUser = null;
        }

        private static string S(JsonElement e, string name)
        {
            return e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
        }

        private static long L(JsonElement e, string name)
        {
            return e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                && v.TryGetInt64(out long n) ? n : 0;
        }

        private async Task<JsonDocument> GetJsonAsync(string url)
        {
            var resp = await _http.GetAsync(url);
            resp.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        }

        private async Task<JsonDocument> PostJsonAsync(string url, object body)
        {
            var resp = await _http.PostAsync(url, new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
            resp.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        }

        public async Task<RobloxUser> GetAuthenticatedUserAsync()
        {
            using var doc = await GetJsonAsync("https://users.roblox.com/v1/users/authenticated");
            var root = doc.RootElement;
            CurrentUser = new RobloxUser
            {
                Id = L(root, "id"),
                Username = S(root, "name"),
                DisplayName = S(root, "displayName"),
            };
            return CurrentUser;
        }

        public static long ParsePlaceId(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            text = text.Trim();
            if (long.TryParse(text, out long direct)) return direct;
            var m = Regex.Match(text, @"roblox\.com/games/(\d+)");
            if (m.Success) return long.Parse(m.Groups[1].Value);
            m = Regex.Match(text, @"placeId=(\d+)");
            if (m.Success) return long.Parse(m.Groups[1].Value);
            return 0;
        }

        public async Task<long> UniverseFromPlaceAsync(long placeId)
        {
            using var doc = await GetJsonAsync(
                "https://apis.roblox.com/universes/v1/places/" + placeId + "/universe");
            return L(doc.RootElement, "universeId");
        }

        public async Task<List<RobloxGameInfo>> GetGamesAsync(IEnumerable<long> universeIds)
        {
            var result = new List<RobloxGameInfo>();
            var list = universeIds.Distinct().Where(u => u > 0).ToList();
            for (int i = 0; i < list.Count; i += 50)
            {
                string q = string.Join(",", list.Skip(i).Take(50));
                using var doc = await GetJsonAsync("https://games.roblox.com/v1/games?universeIds=" + q);
                foreach (var g in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    result.Add(new RobloxGameInfo
                    {
                        UniverseId = L(g, "id"),
                        PlaceId = L(g, "rootPlaceId"),
                        Name = S(g, "name"),
                        Playing = L(g, "playing"),
                    });
                }
            }
            await FillThumbnailsAsync(result);
            return result;
        }

        public async Task FillThumbnailsAsync(List<RobloxGameInfo> games, int attempt = 0)
        {
            var ids = games.Select(g => g.UniverseId).Where(u => u > 0).Distinct().ToList();
            if (ids.Count == 0) return;
            try
            {
                for (int i = 0; i < ids.Count; i += 50)
                {
                    string q = string.Join(",", ids.Skip(i).Take(50));
                    using var icons = await GetJsonAsync(
                        "https://thumbnails.roblox.com/v1/games/icons?universeIds=" + q
                        + "&size=512x512&format=Png&isCircular=false");
                    foreach (var t in icons.RootElement.GetProperty("data").EnumerateArray())
                    {
                        if (S(t, "state") != "Completed") continue;
                        long id = L(t, "targetId");
                        foreach (var g in games.Where(g => g.UniverseId == id))
                            g.IconUrl = S(t, "imageUrl");
                    }
                }
            }
            catch { }
            try
            {
                for (int i = 0; i < ids.Count; i += 50)
                {
                    string q = string.Join(",", ids.Skip(i).Take(50));
                    using var thumbs = await GetJsonAsync(
                        "https://thumbnails.roblox.com/v1/games/multiget/thumbnails?universeIds=" + q
                        + "&size=768x432&format=Png&isCircular=false");
                    foreach (var t in thumbs.RootElement.GetProperty("data").EnumerateArray())
                    {
                        long id = L(t, "universeId");
                        if (!t.TryGetProperty("thumbnails", out var arr)
                            || arr.ValueKind != JsonValueKind.Array) continue;
                        foreach (var th in arr.EnumerateArray())
                        {
                            if (S(th, "state") != "Completed") continue;
                            foreach (var g in games.Where(g => g.UniverseId == id))
                                g.ThumbUrl = S(th, "imageUrl");
                            break;
                        }
                    }
                }
            }
            catch { }
            foreach (var g in games)
            {
                if (string.IsNullOrEmpty(g.ThumbUrl)) g.ThumbUrl = g.IconUrl;
                if (string.IsNullOrEmpty(g.IconUrl)) g.IconUrl = g.ThumbUrl;
            }
            // Thumbnails can come back Pending while Roblox renders them.
            if (attempt == 0 && games.Any(g => string.IsNullOrEmpty(g.ThumbUrl)))
            {
                await Task.Delay(1500);
                await FillThumbnailsAsync(games, 1);
            }
        }

        public async Task<List<RobloxGameInfo>> SearchGamesAsync(string query)
        {
            var result = new List<RobloxGameInfo>();
            string session = Guid.NewGuid().ToString("N");
            string url = "https://apis.roblox.com/search-api/omni-search?searchQuery="
                + Uri.EscapeDataString(query) + "&sessionId=" + session
                + "&pageType=all&verticalType=Game";
            using var doc = await GetJsonAsync(url);
            if (!doc.RootElement.TryGetProperty("searchResults", out var groups))
                return result;
            var universeIds = new List<long>();
            foreach (var group in groups.EnumerateArray())
            {
                if (S(group, "contentGroupType") != "Game") continue;
                if (!group.TryGetProperty("contents", out var contents)) continue;
                foreach (var c in contents.EnumerateArray())
                {
                    long uid = L(c, "universeId");
                    if (uid > 0 && !universeIds.Contains(uid)) universeIds.Add(uid);
                }
            }
            if (universeIds.Count == 0) return result;
            var games = await GetGamesAsync(universeIds.Take(24));
            // Keep search order, the details endpoint does not promise it.
            foreach (long uid in universeIds)
            {
                var g = games.FirstOrDefault(x => x.UniverseId == uid);
                if (g != null) result.Add(g);
            }
            return result;
        }

        public async Task<List<RobloxGameInfo>> GetFavoritesAsync(long userId)
        {
            var universeIds = new List<long>();
            string cursor = "";
            do
            {
                string url = "https://games.roblox.com/v2/users/" + userId
                    + "/favorite/games?limit=50&sortOrder=Desc"
                    + (string.IsNullOrEmpty(cursor) ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                using var doc = await GetJsonAsync(url);
                foreach (var g in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    long id = L(g, "id");
                    if (id > 0) universeIds.Add(id);
                }
                cursor = S(doc.RootElement, "nextPageCursor");
            } while (!string.IsNullOrEmpty(cursor) && universeIds.Count < 200);
            return await GetGamesAsync(universeIds);
        }

        // Recently played comes from the home feed's Continue row. If
        // Roblox changes that call this just returns nothing.
        public async Task<List<RobloxGameInfo>> GetRecentlyPlayedAsync()
        {
            var universeIds = new List<long>();
            try
            {
                var body = new
                {
                    pageType = "Home",
                    sessionId = Guid.NewGuid().ToString("N"),
                };
                using var doc = await PostJsonAsync(
                    "https://apis.roblox.com/discovery-api/omni-recommendation", body);
                if (doc.RootElement.TryGetProperty("sorts", out var sorts))
                {
                    foreach (var sort in sorts.EnumerateArray())
                    {
                        string topic = S(sort, "topic");
                        string sortId = S(sort, "sortId");
                        bool isContinue = topic.IndexOf("Continue", StringComparison.OrdinalIgnoreCase) >= 0
                            || topic.IndexOf("Recent", StringComparison.OrdinalIgnoreCase) >= 0
                            || sortId.IndexOf("Continue", StringComparison.OrdinalIgnoreCase) >= 0
                            || sortId == "100000003";
                        if (!isContinue) continue;
                        if (!sort.TryGetProperty("recommendationList", out var list)) continue;
                        foreach (var item in list.EnumerateArray())
                        {
                            if (S(item, "contentType") != "Game") continue;
                            long uid = L(item, "contentId");
                            if (uid > 0 && !universeIds.Contains(uid)) universeIds.Add(uid);
                        }
                    }
                }
            }
            catch { }
            if (universeIds.Count == 0) return new List<RobloxGameInfo>();
            var games = await GetGamesAsync(universeIds.Take(50));
            var ordered = new List<RobloxGameInfo>();
            foreach (long uid in universeIds)
            {
                var g = games.FirstOrDefault(x => x.UniverseId == uid);
                if (g != null) ordered.Add(g);
            }
            return ordered;
        }

        public async Task<List<RobloxFriend>> GetFriendsAsync(long userId)
        {
            var ids = new List<long>();
            string cursor = "";
            do
            {
                string url = "https://friends.roblox.com/v1/users/" + userId + "/friends?limit=100"
                    + (string.IsNullOrEmpty(cursor) ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                using var doc = await GetJsonAsync(url);
                foreach (var f in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    long id = L(f, "id");
                    if (id > 0) ids.Add(id);
                }
                cursor = S(doc.RootElement, "nextPageCursor");
                if (!string.IsNullOrEmpty(cursor)) await Task.Delay(250);
            } while (!string.IsNullOrEmpty(cursor) && ids.Count < 1000);

            var friends = new Dictionary<long, RobloxFriend>();
            foreach (long id in ids) friends[id] = new RobloxFriend { Id = id };

            for (int i = 0; i < ids.Count; i += 100)
            {
                var chunk = ids.Skip(i).Take(100).ToList();
                using var doc = await PostJsonAsync("https://users.roblox.com/v1/users",
                    new { userIds = chunk });
                foreach (var u in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    long id = L(u, "id");
                    if (!friends.TryGetValue(id, out var f)) continue;
                    f.Username = S(u, "name");
                    f.DisplayName = S(u, "displayName");
                }
            }

            for (int i = 0; i < ids.Count; i += 100)
            {
                var chunk = ids.Skip(i).Take(100).ToList();
                using var doc = await PostJsonAsync("https://presence.roblox.com/v1/presence/users",
                    new { userIds = chunk });
                foreach (var p in doc.RootElement.GetProperty("userPresences").EnumerateArray())
                {
                    long id = L(p, "userId");
                    if (!friends.TryGetValue(id, out var f)) continue;
                    f.PresenceType = (int)L(p, "userPresenceType");
                    f.LastLocation = S(p, "lastLocation");
                    f.PlaceId = L(p, "placeId");
                    f.UniverseId = L(p, "universeId");
                    f.GameId = S(p, "gameId");
                }
            }

            try
            {
                for (int i = 0; i < ids.Count; i += 100)
                {
                    string q = string.Join(",", ids.Skip(i).Take(100));
                    using var doc = await GetJsonAsync(
                        "https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds=" + q
                        + "&size=150x150&format=Png&isCircular=false");
                    foreach (var t in doc.RootElement.GetProperty("data").EnumerateArray())
                    {
                        if (S(t, "state") != "Completed") continue;
                        long id = L(t, "targetId");
                        if (friends.TryGetValue(id, out var f)) f.AvatarUrl = S(t, "imageUrl");
                    }
                }
            }
            catch { }

            return friends.Values
                .OrderByDescending(f => f.PresenceType)
                .ThenBy(f => f.DisplayName)
                .ToList();
        }
    }
}
