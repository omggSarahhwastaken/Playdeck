using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Playdeck.Models;

namespace Playdeck.Services
{
    // Checks running processes once a minute and credits playtime.
    // Roblox time goes to the place in the newest player log.
    public class PlaytimeTracker
    {
        private readonly Func<List<GameEntry>> _games;
        private readonly Action _save;
        private readonly DispatcherTimer _timer;
        private readonly Dictionary<string, DateTime> _sessionStart = new Dictionary<string, DateTime>();
        private long _robloxPlaceId;

        public event Action<GameEntry> GameStarted;

        public PlaytimeTracker(Func<List<GameEntry>> games, Action save)
        {
            _games = games;
            _save = save;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += (s, e) => Tick();
        }

        public void Start()
        {
            Tick();
            _timer.Start();
        }

        private void Tick()
        {
            try
            {
                var games = _games();
                var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in Process.GetProcesses())
                {
                    try { running.Add(p.ProcessName); } catch { }
                    p.Dispose();
                }

                bool robloxRunning = running.Contains("RobloxPlayerBeta");
                if (robloxRunning) _robloxPlaceId = ReadRobloxPlaceId();
                else _robloxPlaceId = 0;

                bool changed = false;
                foreach (var game in games)
                {
                    string proc = game.ProcessName();
                    if (string.IsNullOrEmpty(proc)) continue;
                    bool isRunning = running.Contains(proc);
                    if (game.Kind == "roblox")
                    {
                        // No readable log, no credit. Don't guess.
                        isRunning = robloxRunning && _robloxPlaceId > 0
                            && game.RobloxPlaceId == _robloxPlaceId;
                    }

                    if (isRunning && !_sessionStart.ContainsKey(game.Id))
                    {
                        _sessionStart[game.Id] = DateTime.UtcNow;
                        game.LastPlayedUtc = DateTime.UtcNow;
                        changed = true;
                        GameStarted?.Invoke(game);
                    }
                    else if (!isRunning && _sessionStart.TryGetValue(game.Id, out var start))
                    {
                        Credit(game, start, DateTime.UtcNow);
                        _sessionStart.Remove(game.Id);
                        changed = true;
                    }
                    else if (isRunning && _sessionStart.TryGetValue(game.Id, out var since)
                        && (DateTime.UtcNow - since).TotalMinutes >= 5)
                    {
                        // Bank long sessions as we go so a crash loses little.
                        Credit(game, since, DateTime.UtcNow);
                        _sessionStart[game.Id] = DateTime.UtcNow;
                        changed = true;
                    }
                }
                if (changed) _save();
            }
            catch { }
        }

        private static void Credit(GameEntry game, DateTime start, DateTime end)
        {
            double minutes = (end - start).TotalMinutes;
            if (minutes <= 0 || minutes > 60 * 24) return;
            game.TotalMinutes += minutes;
            string day = end.ToString("yyyy-MM-dd");
            game.MinutesByDay.TryGetValue(day, out double existing);
            game.MinutesByDay[day] = existing + minutes;
            // Keep the day map from growing forever.
            var cutoff = DateTime.UtcNow.Date.AddDays(-60);
            foreach (string key in game.MinutesByDay.Keys.ToList())
            {
                if (DateTime.TryParse(key, out var d) && d.Date < cutoff)
                    game.MinutesByDay.Remove(key);
            }
        }

        private static long ReadRobloxPlaceId()
        {
            try
            {
                string[] dirs =
                {
                    Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs"),
                    Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData), "Bloxstrap", "Logs"),
                };
                FileInfo newest = null;
                foreach (string dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string file in Directory.GetFiles(dir, "*.log"))
                    {
                        var info = new FileInfo(file);
                        if (newest == null || info.LastWriteTimeUtc > newest.LastWriteTimeUtc)
                            newest = info;
                    }
                }
                if (newest == null) return 0;
                if ((DateTime.UtcNow - newest.LastWriteTimeUtc).TotalMinutes > 30) return 0;

                string text;
                using (var stream = new FileStream(newest.FullName, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream))
                {
                    // Only the tail matters, logs can be big.
                    if (stream.Length > 512 * 1024) stream.Seek(-512 * 1024, SeekOrigin.End);
                    text = reader.ReadToEnd();
                }
                long placeId = 0;
                foreach (Match m in Regex.Matches(text,
                    @"(?:placeId|PlaceId|placeid)[=:\s""']+(\d{4,})"))
                {
                    if (long.TryParse(m.Groups[1].Value, out long v)) placeId = v;
                }
                foreach (Match m in Regex.Matches(text, @"Joining game '[^']*' place (\d+)"))
                {
                    if (long.TryParse(m.Groups[1].Value, out long v)) placeId = v;
                }
                return placeId;
            }
            catch { return 0; }
        }
    }
}
