using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Playdeck.Services
{
    public class LyricWord
    {
        public double Time;
        public string Text = "";
    }

    public class LyricLine
    {
        public double Time;
        public string Text = "";
        // Only set when the LRC has <mm:ss.xx> word tags.
        public List<LyricWord> Words;
    }

    // Synced lyrics from LRCLIB, cached on disk per track.
    public static class LyricsService
    {
        private static readonly HttpClient Http = MakeClient();

        private static HttpClient MakeClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Playdeck");
            return client;
        }

        private static string CacheDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Playdeck", "Lyrics");

        public static async Task<List<LyricLine>> GetAsync(
            string title, string artist, string album, double duration)
        {
            string key = (artist + "|" + title + "|"
                + Math.Round(duration)).ToLowerInvariant();
            string file = Path.Combine(CacheDir, Hash(key) + ".lrc");
            try
            {
                if (File.Exists(file))
                    return Parse(await File.ReadAllTextAsync(file));
            }
            catch { }

            string lrc = null;
            try
            {
                if (!string.IsNullOrEmpty(album) && duration > 0)
                {
                    string url = "https://lrclib.net/api/get?artist_name="
                        + Uri.EscapeDataString(artist)
                        + "&track_name=" + Uri.EscapeDataString(title)
                        + "&album_name=" + Uri.EscapeDataString(album)
                        + "&duration=" + Math.Round(duration);
                    lrc = await FetchSyncedAsync(url, false, duration);
                }
                if (string.IsNullOrEmpty(lrc))
                {
                    string url = "https://lrclib.net/api/search?artist_name="
                        + Uri.EscapeDataString(artist)
                        + "&track_name=" + Uri.EscapeDataString(title);
                    lrc = await FetchSyncedAsync(url, true, duration);
                }
            }
            catch { }

            try
            {
                Directory.CreateDirectory(CacheDir);
                await File.WriteAllTextAsync(file, lrc ?? "");
            }
            catch { }
            return Parse(lrc ?? "");
        }

        private static async Task<string> FetchSyncedAsync(
            string url, bool isSearch, double duration)
        {
            using (var resp = await Http.GetAsync(url))
            {
                if (!resp.IsSuccessStatusCode) return null;
                string json = await resp.Content.ReadAsStringAsync();
                using (var doc = JsonDocument.Parse(json))
                {
                    if (!isSearch)
                        return SyncedOf(doc.RootElement);
                    string best = null;
                    double bestDiff = double.MaxValue;
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        string synced = SyncedOf(item);
                        if (string.IsNullOrEmpty(synced)) continue;
                        double diff = 0;
                        if (duration > 0
                            && item.TryGetProperty("duration", out var d)
                            && d.TryGetDouble(out double theirs))
                            diff = Math.Abs(theirs - duration);
                        if (diff < bestDiff)
                        {
                            bestDiff = diff;
                            best = synced;
                        }
                    }
                    return best;
                }
            }
        }

        private static string SyncedOf(JsonElement item)
        {
            if (item.TryGetProperty("instrumental", out var inst)
                && inst.ValueKind == JsonValueKind.True)
                return null;
            if (item.TryGetProperty("syncedLyrics", out var synced)
                && synced.ValueKind == JsonValueKind.String)
                return synced.GetString();
            return null;
        }

        private static string Hash(string text)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                var sb = new StringBuilder();
                foreach (byte b in bytes) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static List<LyricLine> Parse(string lrc)
        {
            var lines = new List<LyricLine>();
            if (string.IsNullOrEmpty(lrc)) return lines;
            var stamp = new Regex(@"\[(\d+):(\d+(?:\.\d+)?)\]");
            var wordStamp = new Regex(@"<(\d+):(\d+(?:\.\d+)?)>");
            foreach (string raw in lrc.Split('\n'))
            {
                var matches = stamp.Matches(raw);
                if (matches.Count == 0) continue;
                string body = stamp.Replace(raw, "");
                string text = wordStamp.Replace(body, "").Trim();
                var words = ParseWords(body, wordStamp);
                foreach (Match m in matches)
                {
                    double time = int.Parse(m.Groups[1].Value) * 60
                        + double.Parse(m.Groups[2].Value,
                            CultureInfo.InvariantCulture);
                    lines.Add(new LyricLine
                    {
                        Time = time,
                        Text = text,
                        Words = words,
                    });
                }
            }
            lines.Sort((a, b) => a.Time.CompareTo(b.Time));
            return lines;
        }

        // Enhanced LRC: <00:12.34>word <00:12.80>word ...
        private static List<LyricWord> ParseWords(string body, Regex stamp)
        {
            var matches = stamp.Matches(body);
            if (matches.Count == 0) return null;
            var words = new List<LyricWord>();
            for (int i = 0; i < matches.Count; i++)
            {
                int start = matches[i].Index + matches[i].Length;
                int end = i + 1 < matches.Count
                    ? matches[i + 1].Index : body.Length;
                string text = body.Substring(start, end - start);
                if (words.Count == 0) text = text.TrimStart();
                if (string.IsNullOrWhiteSpace(text)) continue;
                double time = int.Parse(matches[i].Groups[1].Value) * 60
                    + double.Parse(matches[i].Groups[2].Value,
                        CultureInfo.InvariantCulture);
                words.Add(new LyricWord { Time = time, Text = text });
            }
            if (words.Count > 0)
                words[words.Count - 1].Text =
                    words[words.Count - 1].Text.TrimEnd();
            return words.Count > 0 ? words : null;
        }
    }
}
