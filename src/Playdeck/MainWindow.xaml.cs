using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Playdeck.Models;
using Playdeck.Services;

namespace Playdeck
{
    public partial class MainWindow : Window
    {
        private readonly LibraryData _data;
        private readonly RobloxService _roblox = new RobloxService();
        private readonly MediaService _media = new MediaService();
        private PlaytimeTracker _tracker;
        private GameEntry _selected;
        private bool _bgFlip;
        private bool _introDone;
        private bool _searchOpen;
        private CancellationTokenSource _scanCts;
        private DateTime _lastWheel = DateTime.MinValue;
        private int _stripOffset;
        private readonly Dictionary<GameEntry, Border> _tiles =
            new Dictionary<GameEntry, Border>();
        private readonly Dictionary<GameEntry, StackPanel> _cards =
            new Dictionary<GameEntry, StackPanel>();
        private readonly DispatcherTimer _toastTimer = new DispatcherTimer();
        private readonly DispatcherTimer _friendsTimer = new DispatcherTimer();
        private readonly DispatcherTimer _vitalsTimer = new DispatcherTimer();
        private long _cpuIdle, _cpuKernel, _cpuUser;
        private HashSet<long> _steamUpdates = new HashSet<long>();
        private GameEntry _menuGame;
        private string _gpuLuidKey;
        private bool _gpuChecked;
        private readonly Dictionary<string, PerformanceCounter> _gpuCounters =
            new Dictionary<string, PerformanceCounter>();
        private DateTime _gpuCountersAt = DateTime.MinValue;
        private string _diskWarning = "";
        private DateTime _diskCheckedAt = DateTime.MinValue;
        private readonly ScaleTransform _bgZoom = new ScaleTransform(1.03, 1.03);
        private readonly TranslateTransform _bgPan = new TranslateTransform();
        private readonly DispatcherTimer _panTimer = new DispatcherTimer();
        private double _panTargetX, _panTargetY;
        private BitmapSource _blurSource;
        private DispatcherTimer _clockTimer;
        private DispatcherTimer _mediaTimer;
        private DispatcherTimer _padTimer;
        private bool _artReleased;
        private bool _vitalsWired;
        private System.Windows.Forms.NotifyIcon _tray;
        private DateTime _lastTrim = DateTime.MinValue;
        private readonly DispatcherTimer _downloadTimer = new DispatcherTimer();
        private bool _keepAwakeHeld;
        private int _infoSeq;
        private CancellationTokenSource _infoCts;
        private List<RobloxFriend> _friends = new List<RobloxFriend>();
        private string _musicKey = "";
        private List<LyricLine> _lyrics = new List<LyricLine>();
        private string _lyricsKey = "";
        private int _lyricIndex = -2;
        private readonly List<Run> _lyricRuns = new List<Run>();
        private readonly List<double> _lyricWordStarts = new List<double>();
        private readonly List<double> _lyricWordEnds = new List<double>();
        private SolidColorBrush _karaokeBrush;
        private Color _karaokeColor;
        private double _musicPosition;
        private DateTime _musicPositionAt = DateTime.UtcNow;
        private bool _musicPlaying;
        private DispatcherTimer _lyricsTimer;
        private double _musicDuration;
        private bool _musicCanSeek;
        private readonly AudioEq _eq = new AudioEq();
        private readonly DispatcherTimer _heroTimer = new DispatcherTimer();
        private readonly DispatcherTimer _settleTimer = new DispatcherTimer();
        private GameEntry _heroPending;
        private int _crossfadeSeq;

        public MainWindow()
        {
            InitializeComponent();
            var bgGroup = new TransformGroup();
            bgGroup.Children.Add(_bgZoom);
            bgGroup.Children.Add(_bgPan);
            BgLayer.RenderTransform = bgGroup;
            BgLayer.RenderTransformOrigin = new Point(0.5, 0.5);
            _panTimer.Interval = TimeSpan.FromMilliseconds(33);
            _panTimer.Tick += (s2, e2) => StepParallax();
            // Rapid switching should not decode every hero it
            // passes. Only the game still picked after a beat
            // gets its background decoded.
            _heroTimer.Interval = TimeSpan.FromMilliseconds(120);
            _heroTimer.Tick += (s2, e2) =>
            {
                _heroTimer.Stop();
                if (_heroPending != null && _heroPending == _selected
                    && IsActive)
                {
                    _bgFlip = !_bgFlip;
                    Crossfade(BgA, BgB, ArtCache.For(_heroPending, "hero"));
                }
                _heroPending = null;
            };
            _settleTimer.Interval = TimeSpan.FromSeconds(2);
            _settleTimer.Tick += (s2, e2) =>
            {
                _settleTimer.Stop();
                if (!IsActive || _selected == null) return;
                ArtCache.Trim(_selected.ArtHero);
                TrimWorkingSet(force: true);
            };
            MouseMove += Window_MouseMove;
            OpenOnPrimaryMonitor();
            _data = Store.Load();
            _toastTimer.Interval = TimeSpan.FromSeconds(3.5);
            _toastTimer.Tick += (s, e) => { Toast.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };
            _friendsTimer.Interval = TimeSpan.FromMinutes(2);
            _friendsTimer.Tick += async (s, e) => await RefreshFriendsAsync();
            Loaded += async (s, e) => await InitAsync();
            Deactivated += (s, e) => GoIdle();
            Activated += (s, e) => WakeUp();
            StateChanged += (s, e) =>
            {
                if (WindowState == WindowState.Minimized) MinimizeToTray();
                else WakeUp();
            };
            SetupTray();
            Closed += (s, e) =>
            {
                ReleaseKeepAwake();
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.Dispose();
                    _tray = null;
                }
            };
        }

        // Always open fullscreen on the main monitor, wherever the
        // cursor is or wherever it was closed last time.
        private void OpenOnPrimaryMonitor()
        {
            WindowState = WindowState.Normal;
            Left = 0;
            Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
            WindowState = WindowState.Maximized;
        }

        private List<GameEntry> OrderedGames()
        {
            var visible = _data.Games.Where(g => !g.Hidden);
            if (_data.Settings.SortOrder == "Most played")
                return visible
                    .OrderByDescending(g => g.TotalMinutes)
                    .ThenByDescending(g => g.LastPlayedUtc)
                    .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            if (_data.Settings.SortOrder == "A to Z")
                return visible
                    .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            return visible
                .OrderByDescending(g => g.LastPlayedUtc)
                .ThenByDescending(g => g.Favorite)
                .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async Task InitAsync()
        {
            UpdateClock();
            _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _clockTimer.Tick += (s, e) => UpdateClock();
            _clockTimer.Start();

            _media.Changed += info => Dispatcher.Invoke(() => UpdateMusic(info));
            _eq.Levels += levels => Dispatcher.BeginInvoke(
                new Action(() => SetEqLevels(levels)));
            _ = _media.StartAsync();
            _mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _mediaTimer.Tick += async (s2, e2) =>
            {
                if (MusicPanel.Visibility == Visibility.Visible)
                    await _media.RefreshAsync();
            };
            _mediaTimer.Start();
            _lyricsTimer = new DispatcherTimer
                { Interval = TimeSpan.FromMilliseconds(100) };
            _lyricsTimer.Tick += (s3, e3) => UpdateLyrics();
            _lyricsTimer.Start();
            StartGamepadPolling();

            _tracker = new PlaytimeTracker(() => _data.Games, () =>
            {
                Store.Save(_data);
                if (_selected != null) UpdateMeta(_selected);
                RenderRail();
                RenderExpanded();
            });
            _tracker.Start();
            _downloadTimer.Interval = TimeSpan.FromSeconds(60);
            _downloadTimer.Tick += (s2, e2) => CheckDownloads();
            _downloadTimer.Start();
            CheckDownloads();

            if (!_data.Settings.VitalsDefaultMigrated)
            {
                // Vitals are on by default now, including old installs.
                _data.Settings.ShowVitals = true;
                _data.Settings.VitalsDefaultMigrated = true;
                Store.Save(_data);
            }
            if (!_data.Settings.AccentDefaultMigrated)
            {
                // Teal is the default accent now. Purple was only the
                // old default, nobody picked it, so move those over.
                if (_data.Settings.AccentColor == "Purple")
                    _data.Settings.AccentColor = "Teal";
                _data.Settings.AccentDefaultMigrated = true;
                Store.Save(_data);
            }
            if (!_data.Settings.LaunchDefaultsMigrated)
            {
                // Minimize on launch and start with Windows are the
                // defaults now, including old installs. One time only,
                // after this the Settings choices stick.
                _data.Settings.OnGameLaunch = "Minimize";
                _data.Settings.StartWithWindows = true;
                _data.Settings.LaunchDefaultsMigrated = true;
                Store.Save(_data);
                SetStartWithWindows(true);
            }
            _steamUpdates = Scanner.SteamUpdatesPending();
            var ordered = OrderedGames();
            if (ordered.Count > 0) _selected = ordered[0];
            ApplySettings();
            RenderAll();
            if (_data.Settings.IntroOnLaunch) PlayIntro();
            else EndIntro();
            MaybeShowWhatsNew();

            await RestoreLoginAsync();
            await FetchMissingArtAsync();
            RenderAll();

            if (!_data.Settings.FirstRunDone)
            {
                _data.Settings.FirstRunDone = true;
                Store.Save(_data);
                if (!_roblox.IsLoggedIn && Store.WatchbloxInstalled())
                    await OfferWatchbloxLoginAsync();
                if (_data.Games.Count == 0)
                {
                    bool scan = await PromptAsync("Find your games",
                        "Playdeck can scan this PC for games you already have installed. " +
                        "It only adds games it recognizes. Want to scan now?",
                        "Scan for games", "Not now");
                    if (scan) await RunScanAsync(false);
                }
            }
            else if (_data.Settings.UseWatchbloxLogin && !_roblox.IsLoggedIn)
            {
                await TryWatchbloxLoginAsync(prompt: false);
            }

            if (_roblox.IsLoggedIn)
            {
                _friendsTimer.Start();
                await RefreshFriendsAsync();
            }
            UpdateMenuStatus();
            if (_data.Settings.CheckUpdatesOnLaunch)
                _ = CheckForUpdateAsync(manual: false);
        }

        private async Task CheckForUpdateAsync(bool manual)
        {
            var update = await Updater.CheckAsync();
            if (update == null)
            {
                if (manual) ShowToast("Playdeck is up to date (v" + Updater.CurrentVersion + ").");
                return;
            }
            string body = "Playdeck v" + update.Version + " is out. You have v"
                + Updater.CurrentVersion + ".";
            if (!string.IsNullOrWhiteSpace(update.Notes))
                body += "\n\n" + update.Notes;
            bool yes = await PromptAsync("Update available", body,
                "Update now", "Later");
            if (!yes) return;
            ShowToast("Downloading update...");
            if (await Updater.DownloadAndRunAsync(update))
                Close();
            else
                ShowToast("The update download failed. Try again later.");
        }

        private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            await CheckForUpdateAsync(manual: true);
        }

        private void UpdateClock()
        {
            ClockText.Text = DateTime.Now.ToString(
                _data.Settings.Clock24 ? "HH:mm" : "h:mm tt");
        }


        private void PlayIntro()
        {
            IntroWordmark.Children.Clear();
            foreach (char letter in "Playdeck")
            {
                var text = new TextBlock
                {
                    Text = letter.ToString(),
                    FontSize = 84,
                    FontWeight = FontWeights.Bold,
                    Opacity = 0,
                    RenderTransform = new TranslateTransform(0, 26),
                };
                IntroWordmark.Children.Add(text);
            }
            var pieces = new (FrameworkElement El, double Dx, double Dy, double Rot, double Delay)[]
            {
                (IntroBody, -260, -170, -24, 0),
                (IntroGripL, -200, 190, 40, 0.08),
                (IntroGripR, 200, 190, -40, 0.08),
                (IntroDpadV, -150, 120, 90, 0.22),
                (IntroDpadH, -150, 120, 90, 0.22),
                (IntroBtn1, 170, -150, 0, 0.30),
                (IntroBtn2, 170, -150, 0, 0.38),
                (IntroBtn3, 170, -150, 0, 0.46),
                (IntroBtn4, 170, -150, 0, 0.54),
                (IntroStick1, 0, 220, 0, 0.40),
                (IntroStick2, 0, 220, 0, 0.48),
            };
            foreach (var (el, dx, dy, rot, delay) in pieces)
            {
                var group = new TransformGroup();
                var rotate = new RotateTransform(rot);
                var move = new TranslateTransform(dx, dy);
                group.Children.Add(rotate);
                group.Children.Add(move);
                el.RenderTransform = group;
                el.RenderTransformOrigin = new Point(0.5, 0.5);
                el.Opacity = 0;
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var begin = TimeSpan.FromSeconds(delay);
                var dur = TimeSpan.FromSeconds(0.85);
                el.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, dur) { BeginTime = begin, EasingFunction = ease });
                move.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(dx, 0, dur) { BeginTime = begin, EasingFunction = ease });
                move.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(dy, 0, dur) { BeginTime = begin, EasingFunction = ease });
                rotate.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(rot, 0, dur) { BeginTime = begin, EasingFunction = ease });
            }

            var padScale = new ScaleTransform(1, 1);
            IntroCanvas.RenderTransform = padScale;
            IntroCanvas.RenderTransformOrigin = new Point(0.5, 0.45);
            var shrink = new DoubleAnimation(1, 0.55, TimeSpan.FromSeconds(0.55))
            {
                BeginTime = TimeSpan.FromSeconds(1.75),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };
            padScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            padScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
            IntroCanvas.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, 0, TimeSpan.FromSeconds(0.55))
                { BeginTime = TimeSpan.FromSeconds(1.75) });
            int letterIndex = 0;
            foreach (var child in IntroWordmark.Children.OfType<TextBlock>())
            {
                var begin = TimeSpan.FromSeconds(1.95 + letterIndex * 0.07);
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                child.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.45))
                    { BeginTime = begin, EasingFunction = ease });
                ((TranslateTransform)child.RenderTransform).BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(26, 0, TimeSpan.FromSeconds(0.45))
                    { BeginTime = begin, EasingFunction = ease });
                letterIndex++;
            }
            var wordScale = (ScaleTransform)IntroWordmark.RenderTransform;
            IntroWordmark.RenderTransformOrigin = new Point(0.5, 0.5);
            var wordGrow = new DoubleAnimation(1, 1.06, TimeSpan.FromSeconds(0.7))
            {
                BeginTime = TimeSpan.FromSeconds(2.75),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };
            wordScale.BeginAnimation(ScaleTransform.ScaleXProperty, wordGrow);
            wordScale.BeginAnimation(ScaleTransform.ScaleYProperty, wordGrow);

            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(0.6))
            {
                BeginTime = TimeSpan.FromSeconds(2.85),
            };
            fadeOut.Completed += (s, e) => EndIntro();
            IntroOverlay.BeginAnimation(OpacityProperty, fadeOut);
        }

        private void EndIntro()
        {
            if (_introDone) return;
            _introDone = true;
            IntroOverlay.Visibility = Visibility.Collapsed;
        }


        private void RenderAll()
        {
            bool empty = OrderedGames().Count == 0;
            EmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            TileRow.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            MetaPanel.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            RailPanel.Visibility = empty || !_data.Settings.ShowRail
                ? Visibility.Collapsed : Visibility.Visible;
            if (empty) ExpandedPanel.Visibility = Visibility.Collapsed;

            if (!empty)
            {
                if (_selected == null || _selected.Hidden
                    || !_data.Games.Contains(_selected))
                    _selected = OrderedGames()[0];
                SelectGame(_selected);
                RenderCapsules();
            }
            RenderRail();
            RenderExpanded();
            UpdateMenuStatus();
        }

        private void SelectGame(GameEntry game)
        {
            if (game == null) return;
            _selected = game;
            _heroPending = game;
            _heroTimer.Stop();
            _heroTimer.Start();
            _settleTimer.Stop();
            _settleTimer.Start();
            UpdateMeta(game);
            ApplySelectionStyle();
        }

        // The selected tile grows where it sits. Origin is clamped so
        // the grown tile never runs off the edge of the screen.
        private void ApplySelectionStyle()
        {
            int i = 0;
            foreach (var pair in _tiles)
            {
                var tile = pair.Value;
                tile.BeginAnimation(OpacityProperty, new DoubleAnimation(
                    pair.Key == _selected ? 1 : 0.7,
                    TimeSpan.FromMilliseconds(220)));
                if (pair.Key == _selected)
                {
                    tile.BorderBrush = AccentBrush();
                    double left = 346 + i * (TileW + 20);
                    double grow = TileW * 0.38;
                    double lo = Math.Max(0, (left + TileW + grow - 1900) / grow);
                    double hi = Math.Min(1, (left - 346) / grow);
                    double origin = Math.Max(lo, Math.Min(hi, 0.5));
                    GrowTile(tile, 1.38, origin);
                }
                else
                {
                    tile.BorderBrush = Brushes.Transparent;
                    ShrinkTile(tile);
                }
                i++;
            }
            i = 0;
            foreach (var pair in _cards)
            {
                var card = pair.Value;
                var thumb = card.Children[0] as Border;
                card.BeginAnimation(OpacityProperty, new DoubleAnimation(
                    pair.Key == _selected ? 1 : 0.7,
                    TimeSpan.FromMilliseconds(220)));
                if (pair.Key == _selected)
                {
                    if (thumb != null)
                        thumb.BorderBrush = AccentBrush();
                    double left = 358 + i * 396;
                    double grow = 380 * 0.18;
                    double lo = Math.Max(0, (left + 380 + grow - 1900) / grow);
                    double hi = Math.Min(1, (left - 346) / grow);
                    double origin = Math.Max(lo, Math.Min(hi, 0.5));
                    GrowTile(card, 1.18, origin);
                }
                else
                {
                    if (thumb != null) thumb.BorderBrush = Brushes.Transparent;
                    ShrinkTile(card);
                }
                i++;
            }
        }

        // Hover only picks the game for the hero. The strip stays put,
        // scrolling is wheel, keys and controller only.
        private void HoverSelect(GameEntry game)
        {
            if (PanelOpen) return;
            if (_selected != game) SelectGame(game);
        }

        private bool PanelOpen =>
            MenuPanel.Visibility == Visibility.Visible
            || FriendsPanel.Visibility == Visibility.Visible
            || SettingsPanel.Visibility == Visibility.Visible
            || GameMenuPanel.Visibility == Visibility.Visible
            || WhatsNewPanel.Visibility == Visibility.Visible;

        private double TileW => _data.Settings.TileSize == "Small" ? 340
            : _data.Settings.TileSize == "Large" ? 460 : 400;

        private Color AccentValue()
        {
            switch (_data.Settings.AccentColor)
            {
                case "Purple": return Color.FromRgb(0x8B, 0x5C, 0xF6);
                case "Pink": return Color.FromRgb(0xEC, 0x48, 0x99);
                case "Blue": return Color.FromRgb(0x3B, 0x82, 0xF6);
                case "Red": return Color.FromRgb(0xEF, 0x44, 0x44);
                default: return Color.FromRgb(0x14, 0xB8, 0xA6);
            }
        }

        private SolidColorBrush AccentBrush(byte alpha = 0xFF)
        {
            var c = AccentValue();
            return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        }

        private void ApplyAccent()
        {
            // XAML resource brushes are frozen, so swap in fresh ones
            // instead of changing the color on the shared brush.
            try
            {
                SetAccentBrushes(AccentValue());
            }
            catch
            {
                // Never let a bad accent setting stop the app opening.
                try { SetAccentBrushes(Color.FromRgb(0x14, 0xB8, 0xA6)); }
                catch { }
            }
            SearchBox.BorderBrush = AccentBrush();
            SearchBox.CaretBrush = AccentBrush();
            MusicArtBorder.Effect = new DropShadowEffect
            {
                Color = AccentValue(),
                BlurRadius = 20,
                ShadowDepth = 0,
                Opacity = 0.55,
            };
            ApplySelectionStyle();
        }

        private void SetAccentBrushes(Color c)
        {
            Resources["AccentBrush"] = new SolidColorBrush(c);
            Resources["AccentSoftBrush"] = new SolidColorBrush(
                Color.FromArgb(0x2E, c.R, c.G, c.B));
            Resources["AccentPressedBrush"] = new SolidColorBrush(
                Color.FromArgb(0x4D, c.R, c.G, c.B));
            Application.Current.Resources["Accent"] =
                new SolidColorBrush(c);
        }

        // Grow the hovered tile in place. Transform only, so neighbors
        // never move and the strip never scrolls.
        private void GrowTile(FrameworkElement tile, double scale, double originX = 0.5)
        {
            var grow = new ScaleTransform(1, 1);
            tile.RenderTransform = grow;
            tile.RenderTransformOrigin = new Point(originX, 0.5);
            Panel.SetZIndex(tile, 5);
            tile.Effect = new DropShadowEffect
            {
                Color = AccentValue(),
                BlurRadius = 36,
                ShadowDepth = 10,
                Opacity = 0.45,
            };
            var anim = new DoubleAnimation(scale, TimeSpan.FromMilliseconds(140));
            grow.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            grow.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }

        private void ShrinkTile(FrameworkElement tile)
        {
            Panel.SetZIndex(tile, 0);
            tile.Effect = null;
            if (tile.RenderTransform is ScaleTransform grow)
            {
                var anim = new DoubleAnimation(1, TimeSpan.FromMilliseconds(140));
                grow.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
                grow.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            }
        }

        private void Crossfade(Image a, Image b, BitmapImage source)
        {
            var show = _bgFlip ? a : b;
            var hide = _bgFlip ? b : a;
            show.Source = source;
            show.BeginAnimation(OpacityProperty,
                new DoubleAnimation(show.Opacity, 1, TimeSpan.FromSeconds(0.5)));
            var fadeOut = new DoubleAnimation(hide.Opacity, 0,
                TimeSpan.FromSeconds(0.5));
            hide.BeginAnimation(OpacityProperty, fadeOut);
            int seq = ++_crossfadeSeq;
            var clear = new DispatcherTimer
                { Interval = TimeSpan.FromMilliseconds(560) };
            clear.Tick += (s, e) =>
            {
                clear.Stop();
                // Only the visible hero stays in memory. Timer, not
                // animation Completed, because a replaced animation
                // never raises Completed and kept the old bitmap.
                if (seq == _crossfadeSeq && hide.Opacity < 0.05)
                    hide.Source = null;
            };
            clear.Start();
            var zoom = new DoubleAnimation(1.03, 1.09, TimeSpan.FromSeconds(20))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            _bgZoom.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
            _bgZoom.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        }

        private void Window_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_introDone || PanelOpen)
            {
                _panTargetX = 0;
                _panTargetY = 0;
            }
            else
            {
                var pos = e.GetPosition(Root);
                _panTargetX = (0.5 - pos.X / 1920) * 20;
                _panTargetY = (0.5 - pos.Y / 1080) * 12;
            }
            if (!_panTimer.IsEnabled) _panTimer.Start();
        }

        private void StepParallax()
        {
            _bgPan.X += (_panTargetX - _bgPan.X) * 0.08;
            _bgPan.Y += (_panTargetY - _bgPan.Y) * 0.08;
            if (Math.Abs(_panTargetX - _bgPan.X) < 0.05
                && Math.Abs(_panTargetY - _bgPan.Y) < 0.05)
            {
                _bgPan.X = _panTargetX;
                _bgPan.Y = _panTargetY;
                _panTimer.Stop();
            }
        }

        // Frosted drawer backdrop. A tiny copy of the current art,
        // stretched back up, reads as blur and costs almost nothing.
        private void ShowDrawerBlur()
        {
            try
            {
                var source = (_bgFlip ? BgA : BgB).Source as BitmapSource;
                if (source == null) return;
                if (!ReferenceEquals(source, _blurSource))
                {
                    var small = new TransformedBitmap(source,
                        new ScaleTransform(0.08, 0.08));
                    small.Freeze();
                    BgBlur.Source = small;
                    _blurSource = source;
                }
                BgBlur.Visibility = Visibility.Visible;
                BgBlur.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(1, TimeSpan.FromMilliseconds(320)));
            }
            catch
            {
                // Dim shade alone still looks fine.
            }
        }

        private void HideDrawerBlur()
        {
            if (MenuPanel.Visibility == Visibility.Visible
                || FriendsPanel.Visibility == Visibility.Visible
                || SettingsPanel.Visibility == Visibility.Visible)
                return;
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260));
            fade.Completed += (s, e) =>
            {
                if (BgBlur.Opacity < 0.05)
                {
                    BgBlur.Visibility = Visibility.Collapsed;
                    BgBlur.Source = null;
                    _blurSource = null;
                }
            };
            BgBlur.BeginAnimation(OpacityProperty, fade);
        }

        // Playdeck sits in the background while a game runs, so it
        // should hold as little as possible then. Unfocused: timers
        // and animations stop, working set gets trimmed. Minimized:
        // all art is released too and reloads from the disk cache
        // when the window comes back. Playtime tracking keeps
        // running either way.
        private void GoIdle()
        {
            _heroTimer.Stop();
            _settleTimer.Stop();
            _eq.Stop();
            _panTimer.Stop();
            _clockTimer?.Stop();
            _mediaTimer?.Stop();
            _lyricsTimer?.Stop();
            _padTimer?.Stop();
            _vitalsTimer.Stop();
            _friendsTimer.Stop();
            StopEq();
            _bgZoom.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _bgZoom.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            TrimWorkingSet();
        }

        private void ReleaseArt()
        {
            GoIdle();
            if (_artReleased) return;
            _artReleased = true;
            BgA.Source = null;
            BgB.Source = null;
            BgBlur.Source = null;
            _blurSource = null;
            MusicArtBrush.ImageSource = null;
            MusicBackdrop.Source = null;
            _musicKey = "";
            CapsuleStrip.Children.Clear();
            ExpandedCards.Children.Clear();
            RailPanel.Children.Clear();
            _tiles.Clear();
            _cards.Clear();
            ArtCache.Clear();
            TrimWorkingSet();
        }

        private void WakeUp()
        {
            if (WindowState == WindowState.Minimized) return;
            _clockTimer?.Start();
            _mediaTimer?.Start();
            _lyricsTimer?.Start();
            _padTimer?.Start();
            if (_data.Settings.ShowVitals) _vitalsTimer.Start();
            if (_roblox.IsLoggedIn) _friendsTimer.Start();
            UpdateClock();
            if (MusicPanel.Visibility == Visibility.Visible)
                _ = _media.RefreshAsync();
            if (_artReleased)
            {
                _artReleased = false;
                RenderAll();
            }
        }

        private void SetupTray()
        {
            try
            {
                var menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("Open Playdeck", null,
                    (s, e) => RestoreFromTray());
                menu.Items.Add("Exit", null, (s, e) => Close());
                System.Drawing.Icon icon = null;
                try
                {
                    icon = System.Drawing.Icon.ExtractAssociatedIcon(
                        Environment.ProcessPath);
                }
                catch { }
                _tray = new System.Windows.Forms.NotifyIcon
                {
                    Icon = icon ?? System.Drawing.SystemIcons.Application,
                    Text = "Playdeck",
                    ContextMenuStrip = menu,
                    Visible = false,
                };
                _tray.MouseClick += (s, e) =>
                {
                    if (e.Button == System.Windows.Forms.MouseButtons.Left)
                        RestoreFromTray();
                };
                _tray.MouseDoubleClick += (s, e) => RestoreFromTray();
            }
            catch { _tray = null; }
        }

        private void MinimizeToTray()
        {
            ReleaseArt();
            if (_tray == null) return;
            _tray.Visible = true;
            ShowInTaskbar = false;
            Hide();
        }

        private void MinimizeToTray_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            WindowState = WindowState.Minimized;
        }

        public void RestoreFromTray()
        {
            if (_tray != null) _tray.Visible = false;
            ShowInTaskbar = true;
            Show();
            OpenOnPrimaryMonitor();
            Activate();
            WakeUp();
        }

        [DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr process);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        private void TrimWorkingSet(bool force = false)
        {
            if (!force
                && DateTime.UtcNow - _lastTrim < TimeSpan.FromSeconds(5))
                return;
            _lastTrim = DateTime.UtcNow;
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
                EmptyWorkingSet(GetCurrentProcess());
            }
            catch { }
        }

        private void UpdateMeta(GameEntry game)
        {
            HeroName.Text = game.Name;
            double minutes = game.LastTwoWeeksMinutes();
            string span = minutes < 1 ? "NOT PLAYED YET"
                : minutes < 60 ? "LAST TWO WEEKS: " + Math.Round(minutes) + " MIN"
                : "LAST TWO WEEKS: " + (minutes / 60).ToString("0.0") + " HRS";
            HeroSub.Text = string.Join("\u2009", span.ToCharArray());
            RenderHeroFriends(game);
            _ = LoadGameInfoAsync(game);
        }

        private async Task LoadGameInfoAsync(GameEntry game)
        {
            int seq = ++_infoSeq;
            _infoCts?.Cancel();
            _infoCts = new CancellationTokenSource();
            var cancel = _infoCts.Token;
            HeroDesc.Text = "";
            HeroLive.Text = "";
            HeroDesc.Visibility = Visibility.Collapsed;
            HeroLive.Visibility = Visibility.Collapsed;
            if (game.RobloxPlaceId <= 0 && game.RobloxUniverseId <= 0
                && game.SteamAppId <= 0)
                return;
            try
            {
                // Small pause so fast hovering does not spam requests.
                await Task.Delay(350, cancel);
                var info = await GameInfo.GetAsync(game, cancel);
                if (seq != _infoSeq || _selected != game || !IsActive)
                    return;
                HeroDesc.Text = info.Description;
                HeroLive.Text = info.LiveLine;
                bool expanded = ExpandedPanel.Visibility == Visibility.Visible;
                HeroDesc.Visibility = !expanded
                    && !string.IsNullOrEmpty(info.Description)
                    ? Visibility.Visible : Visibility.Collapsed;
                HeroLive.Visibility = !expanded
                    && !string.IsNullOrEmpty(info.LiveLine)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            catch { }
        }

        private void RenderHeroFriends(GameEntry game)
        {
            HeroFriends.Children.Clear();
            HeroFriends.Visibility = Visibility.Collapsed;
            if (!_roblox.IsLoggedIn || game.RobloxPlaceId <= 0
                && game.RobloxUniverseId <= 0)
                return;
            var here = _friends.Where(f => f.PresenceType == 2
                && ((game.RobloxPlaceId > 0 && f.PlaceId == game.RobloxPlaceId)
                    || (game.RobloxUniverseId > 0
                        && f.UniverseId == game.RobloxUniverseId)))
                .ToList();
            if (here.Count == 0) return;
            HeroFriends.Children.Add(new TextBlock
            {
                Text = "Friends here:",
                FontSize = 16,
                Foreground = new SolidColorBrush(
                    Color.FromRgb(0x9A, 0xA4, 0xAE)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 10, 0),
            });
            foreach (var friend in here.Take(4))
            {
                var captured = friend;
                var button = new Button
                {
                    Content = string.IsNullOrEmpty(friend.DisplayName)
                        ? friend.Username : friend.DisplayName,
                    Style = (Style)FindResource("GhostButton"),
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = AccentBrush(),
                    Padding = new Thickness(6, 3, 6, 3),
                    Margin = new Thickness(0, 0, 6, 0),
                    ToolTip = "Join their server",
                };
                button.Click += (s2, e2) =>
                {
                    if (!string.IsNullOrEmpty(captured.GameId))
                        LaunchRobloxPlace(game.RobloxPlaceId, captured.GameId);
                    else
                    {
                        ShowToast("Joining " + game.Name
                            + " (their exact server was not shared)");
                        LaunchGame(game);
                    }
                };
                HeroFriends.Children.Add(button);
            }
            if (here.Count > 4)
                HeroFriends.Children.Add(new TextBlock
                {
                    Text = "+" + (here.Count - 4) + " more",
                    FontSize = 16,
                    Foreground = new SolidColorBrush(
                        Color.FromRgb(0x9A, 0xA4, 0xAE)),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            if (ExpandedPanel.Visibility != Visibility.Visible)
                HeroFriends.Visibility = Visibility.Visible;
        }

        private void RenderCapsules()
        {
            CapsuleStrip.Children.Clear();
            _tiles.Clear();
            var ordered = OrderedGames();
            if (ordered.Count == 0) return;
            int start = ((_stripOffset % ordered.Count) + ordered.Count) % ordered.Count;
            _stripOffset = start;
            int shown = Math.Min((int)(1590 / (TileW + 20)) + 1, ordered.Count);
            for (int i = 0; i < shown; i++)
            {
                var game = ordered[(start + i) % ordered.Count];
                var tile = MakeCapsule(game);
                _tiles[game] = tile;
                CapsuleStrip.Children.Add(tile);
            }
            ApplySelectionStyle();
        }

        private void AddUpdateDot(Grid grid, GameEntry game)
        {
            if (game.SteamAppId <= 0 || !_steamUpdates.Contains(game.SteamAppId))
                return;
            grid.Children.Add(new Ellipse
            {
                Width = 16,
                Height = 16,
                Fill = AccentBrush(),
                Stroke = Brushes.White,
                StrokeThickness = 2,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 12, 12, 0),
                ToolTip = "Steam update waiting",
            });
        }

        private Border MakeCapsule(GameEntry game)
        {
            var border = new Border
            {
                Width = TileW,
                Height = TileW * 9 / 16,
                Margin = new Thickness(0, 0, 20, 0),
                Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1D, 0x25)),
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(3),
                Cursor = Cursors.Hand,
                Tag = game,
            };
            var grid = new Grid();
            var art = ArtCache.For(game, "wide");
            if (art != null)
                grid.Children.Add(new Image { Source = art, Stretch = Stretch.Uniform });
            else
                grid.Children.Add(new TextBlock
                {
                    Text = game.Name,
                    FontSize = 26,
                    FontWeight = FontWeights.Bold,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(18),
                });
            AddUpdateDot(grid, game);
            border.Child = grid;
            border.MouseEnter += (s, e) => HoverSelect(game);
            border.MouseLeftButtonUp += (s, e) => LaunchGame(game);
            border.MouseRightButtonUp += (s, e) =>
            { SelectGame(game); ShowGameMenu(game, e); e.Handled = true; };
            return border;
        }

        private List<GameEntry> RowGames(RowDef row)
        {
            if (row.AutoKind == "continue")
                return _data.Games
                    .Where(g => !g.Hidden
                        && (g.LastPlayedUtc > DateTime.MinValue || g.TotalMinutes > 0))
                    .OrderByDescending(g => g.LastPlayedUtc)
                    .ToList();
            if (row.AutoKind == "favorites")
                return OrderedGames().Where(g => g.Favorite).ToList();
            if (row.AutoKind == "roblox")
                return OrderedGames().Where(g => g.Kind == "roblox").ToList();
            if (row.AutoKind == "steam")
                return OrderedGames().Where(g => g.SteamAppId > 0).ToList();
            return row.GameIds
                .Select(id => _data.Games.FirstOrDefault(g => g.Id == id))
                .Where(g => g != null && !g.Hidden)
                .ToList();
        }

        private List<RowDef> AllRows()
        {
            var rows = new List<RowDef>();
            var cont = new RowDef { Name = "Continue", AutoKind = "continue" };
            if (RowGames(cont).Count > 0) rows.Add(cont);
            rows.AddRange(_data.Rows);
            return rows;
        }

        private void RenderRail()
        {
            RailPanel.Children.Clear();
            foreach (var row in AllRows())
            {
                bool active = _data.Settings.ExpandedRow == row.Name;
                var panel = new StackPanel
                {
                    Margin = new Thickness(0, 0, 0, 26),
                    Cursor = Cursors.Hand,
                    Tag = row,
                };
                var inner = new StackPanel { Margin = new Thickness(20, 0, 0, 0) };
                inner.Children.Add(new TextBlock
                {
                    Text = row.Name,
                    FontSize = 25,
                    FontWeight = active ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = active ? Brushes.White
                        : new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
                });
                var thumbs = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 8, 0, 0),
                };
                foreach (var game in RowGames(row).Take(3))
                {
                    var thumb = new Border
                    {
                        Width = 56,
                        Height = 32,
                        Margin = new Thickness(0, 0, 6, 0),
                        Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1D, 0x25)),
                    };
                    var art = ArtCache.For(game, "wide");
                    if (art != null)
                        thumb.Child = new Image { Source = art, Stretch = Stretch.Uniform };
                    thumbs.Children.Add(thumb);
                }
                inner.Children.Add(thumbs);

                var outer = new Grid();
                if (active)
                {
                    outer.Children.Add(new Border
                    {
                        Width = 4,
                        Background = new SolidColorBrush(Color.FromRgb(0xA4, 0xD0, 0x07)),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Stretch,
                    });
                }
                outer.Children.Add(inner);
                panel.Children.Add(outer);
                panel.MouseLeftButtonUp += (s, e) =>
                {
                    _data.Settings.ExpandedRow =
                        _data.Settings.ExpandedRow == row.Name ? "" : row.Name;
                    Store.Save(_data);
                    RenderRail();
                    RenderExpanded();
                };
                RailPanel.Children.Add(panel);
            }
        }

        // The scene is a fixed 1920x1080 canvas scaled by the Viewbox,
        // so these numbers hold at any screen size. Collapsed keeps the
        // original spots. Expanded shifts the tile row and name up so
        // the row label, cards and empty message all clear the name and
        // playtime line instead of landing on top of them.
        // Collapsed: tile row 110, name 538. Expanded, in canvas
        // pixels: grown large tile 101 to 459, name 490 to 554,
        // playtime 562 to 586, row label 614 to 643, cards 665 to
        // 931 (grown card 641 to 955), music 908 to 1056 at left,
        // vitals start around 1042. Nothing overlaps.
        private void LayoutScene(bool expanded)
        {
            MoveTo(TileRow, new Thickness(346, expanded ? 60 : 110, 0, 0));
            MoveTo(MetaPanel, new Thickness(346, expanded ? 490 : 538, 0, 0));
            MoveTo(ExpandedPanel, new Thickness(346, 614, 40, 0));
            if (expanded) LyricsPanel.Visibility = Visibility.Collapsed;
            // Description, live line and friends only fit with the
            // row collapsed. Expanded bands stay clear without them.
            var infoVis = expanded ? Visibility.Collapsed : Visibility.Visible;
            HeroDesc.Visibility = string.IsNullOrEmpty(HeroDesc.Text)
                ? Visibility.Collapsed : infoVis;
            HeroLive.Visibility = string.IsNullOrEmpty(HeroLive.Text)
                ? Visibility.Collapsed : infoVis;
            HeroFriends.Visibility = HeroFriends.Children.Count == 0
                ? Visibility.Collapsed : infoVis;
        }

        private void MoveTo(FrameworkElement el, Thickness target)
        {
            if (el.Margin == target) return;
            var anim = new ThicknessAnimation(el.Margin, target,
                TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            el.BeginAnimation(MarginProperty, anim);
        }

        private void RenderExpanded()
        {
            var row = AllRows().FirstOrDefault(r => r.Name == _data.Settings.ExpandedRow);
            if (row == null || OrderedGames().Count == 0)
            {
                ExpandedPanel.Visibility = Visibility.Collapsed;
                LayoutScene(false);
                return;
            }
            var games = RowGames(row);
            ExpandedLabel.Text = row.Name;
            ExpandedCards.Children.Clear();
            _cards.Clear();
            if (games.Count == 0)
            {
                ExpandedCards.Children.Add(new TextBlock
                {
                    Text = row.AutoKind == "favorites"
                        ? "No favorites yet. Right click a game and pick Favorite."
                        : "Nothing in this row yet. Right click a game to add it.",
                    FontSize = 17,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
                    Margin = new Thickness(0, 10, 0, 0),
                });
            }
            foreach (var game in games)
            {
                var card = MakeCard(game);
                _cards[game] = card;
                ExpandedCards.Children.Add(card);
            }
            ExpandedPanel.Visibility = Visibility.Visible;
            LayoutScene(true);
            ApplySelectionStyle();
        }

        private StackPanel MakeCard(GameEntry game)
        {
            var panel = new StackPanel
            {
                Width = 380,
                Margin = new Thickness(0, 0, 16, 0),
                Cursor = Cursors.Hand,
                Tag = game,
            };
            var thumb = new Border
            {
                Height = 214,
                Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1D, 0x25)),
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(3),
            };
            var art = ArtCache.For(game, "wide");
            var thumbGrid = new Grid();
            if (art != null)
                thumbGrid.Children.Add(new Image { Source = art, Stretch = Stretch.Uniform });
            else
                thumbGrid.Children.Add(new TextBlock
                {
                    Text = game.Name,
                    FontSize = 24,
                    FontWeight = FontWeights.Bold,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(16),
                });
            AddUpdateDot(thumbGrid, game);
            thumb.Child = thumbGrid;
            panel.Children.Add(thumb);
            panel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x23, 0x2B, 0x35)),
                Padding = new Thickness(16, 12, 16, 12),
                Child = new TextBlock
                {
                    Text = game.Name,
                    FontSize = 21,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            });
            panel.MouseEnter += (s, e) => HoverSelect(game);
            panel.MouseLeftButtonUp += (s, e) => LaunchGame(game);
            panel.MouseRightButtonUp += (s, e) =>
            { SelectGame(game); ShowGameMenu(game, e); e.Handled = true; };
            return panel;
        }

        // Right click menu in the same plain style as the drawers.
        private void ShowGameMenu(GameEntry game, MouseButtonEventArgs e)
        {
            _menuGame = game;
            var pos = e.GetPosition(Root);
            double x = Math.Min(pos.X, 1920 - 400);
            double y = Math.Min(pos.Y, 1080 - 560);
            GameMenuContent.Margin = new Thickness(Math.Max(16, x), Math.Max(16, y), 0, 0);
            BuildGameMenu(game, false);
            GameMenuPanel.Visibility = Visibility.Visible;
            GameMenuPanel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            PanelItems().FirstOrDefault()?.Focus();
        }

        private void HideGameMenu()
        {
            GameMenuPanel.Visibility = Visibility.Collapsed;
            _menuGame = null;
        }

        private Button GameMenuItem(string label, Action click)
        {
            var button = new Button
            {
                Content = label,
                Style = (Style)FindResource("SceneMenuButton"),
                FontSize = 25,
                Padding = new Thickness(18, 11, 18, 11),
            };
            button.Click += (s, e) => click();
            return button;
        }

        private void BuildGameMenu(GameEntry game, bool pickRow)
        {
            GameMenuContent.Children.Clear();
            GameMenuContent.Children.Add(new TextBlock
            {
                Text = pickRow ? "Add to row" : game.Name,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(18, 0, 0, 14),
            });
            if (pickRow)
            {
                foreach (var row in _data.Rows.Where(r => string.IsNullOrEmpty(r.AutoKind)))
                {
                    var captured = row;
                    bool inside = captured.GameIds.Contains(game.Id);
                    GameMenuContent.Children.Add(GameMenuItem(
                        captured.Name + (inside ? "  (in row)" : ""), () =>
                    {
                        if (inside) captured.GameIds.Remove(game.Id);
                        else captured.GameIds.Add(game.Id);
                        Store.Save(_data);
                        HideGameMenu();
                        RenderRail();
                        RenderExpanded();
                        ShowToast(inside
                            ? "Removed from " + captured.Name
                            : "Added to " + captured.Name);
                    }));
                }
                GameMenuContent.Children.Add(GameMenuItem("Back",
                    () => { BuildGameMenu(game, false); PanelItems().FirstOrDefault()?.Focus(); }));
                return;
            }
            GameMenuContent.Children.Add(GameMenuItem("Play", () =>
            { HideGameMenu(); LaunchGame(game); }));
            if (game.RobloxPlaceId > 0)
            {
                GameMenuContent.Children.Add(GameMenuItem("Servers", () =>
                { HideGameMenu(); ShowServers(game); }));
                GameMenuContent.Children.Add(GameMenuItem("Copy game link", () =>
                {
                    HideGameMenu();
                    CopyLink("https://www.roblox.com/games/"
                        + game.RobloxPlaceId);
                }));
            }
            else if (game.SteamAppId > 0)
            {
                GameMenuContent.Children.Add(GameMenuItem("Copy store link", () =>
                {
                    HideGameMenu();
                    CopyLink("https://store.steampowered.com/app/"
                        + game.SteamAppId + "/");
                }));
            }
            GameMenuContent.Children.Add(GameMenuItem(
                game.Favorite ? "Remove from Favorites" : "Favorite", () =>
            {
                game.Favorite = !game.Favorite;
                Store.Save(_data);
                HideGameMenu();
                RenderRail();
                RenderExpanded();
            }));
            if (_data.Rows.Any(r => string.IsNullOrEmpty(r.AutoKind)))
                GameMenuContent.Children.Add(GameMenuItem("Add to row", () =>
                { BuildGameMenu(game, true); PanelItems().FirstOrDefault()?.Focus(); }));
            GameMenuContent.Children.Add(GameMenuItem("Hide game", () =>
            {
                game.Hidden = true;
                if (_selected == game) _selected = null;
                Store.Save(_data);
                HideGameMenu();
                RenderAll();
                ShowToast("Hidden. Unhide it in Settings.");
            }));
            GameMenuContent.Children.Add(GameMenuItem("Edit game", () =>
            { HideGameMenu(); ShowEditGame(game); }));
            string folder = string.IsNullOrEmpty(game.ExePath)
                ? "" : Path.GetDirectoryName(game.ExePath);
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                GameMenuContent.Children.Add(GameMenuItem("Open folder", () =>
                {
                    HideGameMenu();
                    try
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe",
                            "\"" + folder + "\"") { UseShellExecute = true });
                    }
                    catch { ShowToast("Could not open that folder."); }
                }));
            GameMenuContent.Children.Add(GameMenuItem("Remove from library", async () =>
            {
                HideGameMenu();
                bool yes = await PromptAsync("Remove " + game.Name + "?",
                    "This only removes it from Playdeck. The game stays installed.",
                    "Remove", "Keep it");
                if (!yes) return;
                _data.Games.Remove(game);
                foreach (var row in _data.Rows) row.GameIds.Remove(game.Id);
                if (_selected == game) _selected = null;
                Store.Save(_data);
                RenderAll();
            }));
        }


        private static readonly Dictionary<string, string[]> WhatsNewNotes =
            new Dictionary<string, string[]>
        {
            ["0.3.1"] = new[]
            {
                "Lyrics light up word by word as they are sung",
            },
            ["0.3.0"] = new[]
            {
                "Synced lyrics next to the music player",
                "Main area moved up for more room at the bottom",
            },
            ["0.2.9"] = new[]
            {
                "Music player back in the bottom left.",
            },
            ["0.2.8"] = new[]
            {
                "Equalizer bars move to the real music now",
                "Ping removed from the vitals corner",
            },
            ["0.2.7"] = new[]
            {
                "Menu button stays visible while the menu is open",
            },
            ["0.2.6"] = new[]
            {
                "Menu fits on screen again, Exit included",
            },
            ["0.2.5"] = new[]
            {
                "PC stays awake while Steam or Epic is downloading",
                "Right click a game to copy its link",
                "Game description and player count under the name",
                "Friends playing the picked game show up, click to join them",
                "Servers list on Roblox games, join the exact server",
                "Equalizer bars move to the real music now",
                "Music player looks alive now, with seek and times",
                "Switching games uses way less memory now",
            },
            ["0.2.4"] = new[]
            {
                "bug fixes and optimization",
            },
            ["0.2.3"] = new[]
            {
                "bug fixes and optimization",
            },
            ["0.2.2"] = new[]
            {
                "Check for missing games in the menu, re-find or remove them",
                "Vitals corner warns when a drive is running low on space",
            },
            ["0.2.1"] = new[]
            {
                "Playdeck now minimizes when a game launches and starts with Windows by default. Both can be changed in Settings.",
            },
            ["0.2.0"] = new[]
            {
                "Unselected games dim down so the picked one stands out",
                "Background art slowly zooms and shifts with your mouse",
                "Bigger game name, playtime in your accent color",
                "Music player is glassy now",
                "Menu, settings and friends blur the background",
                "Intro letters land one by one",
            },
            ["0.1.9"] = new[]
            {
                "Fixed the far left tile getting cut off",
            },
            ["0.1.8"] = new[]
            {
                "Fixed a crash on launch",
            },
            ["0.1.7"] = new[]
            {
                "Controller support, full pad navigation",
                "Continue row with your recently played games",
                "Right click menu on games, with hide",
                "Accent colors in Settings",
                "Dot on Steam games with an update waiting",
                "Sort games by recent, most played, or A to Z",
                "Clean up duplicates in the menu",
                "Vitals corner is on by default",
                "Opens on your main monitor",
            },
        };

        private void MaybeShowWhatsNew()
        {
            string current = Updater.CurrentVersion;
            var st = _data.Settings;
            if (st.LastSeenVersion == current) return;
            if (!st.FirstRunDone)
            {
                // Fresh install, nothing to catch up on.
                st.LastSeenVersion = current;
                Store.Save(_data);
                return;
            }
            WhatsNewVersion.Text = "Playdeck v" + current;
            WhatsNewLines.Children.Clear();
            string[] lines = WhatsNewNotes.TryGetValue(current, out var notes)
                ? notes : new[] { "Small fixes and polish." };
            foreach (string line in lines)
                WhatsNewLines.Children.Add(new TextBlock
                {
                    Text = line,
                    FontSize = 26,
                    Foreground = new SolidColorBrush(
                        Color.FromRgb(0xC7, 0xD0, 0xD8)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(2, 0, 0, 18),
                });
            WhatsNewPanel.Visibility = Visibility.Visible;
            WhatsNewPanel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)));
            PanelItems().FirstOrDefault()?.Focus();
        }

        private void HideWhatsNew()
        {
            if (WhatsNewPanel.Visibility != Visibility.Visible) return;
            WhatsNewPanel.Visibility = Visibility.Collapsed;
            _data.Settings.LastSeenVersion = Updater.CurrentVersion;
            Store.Save(_data);
        }

        private void WhatsNewDone_Click(object sender, RoutedEventArgs e) =>
            HideWhatsNew();

        private List<List<GameEntry>> DuplicateGroups()
        {
            var games = _data.Games;
            var parent = Enumerable.Range(0, games.Count).ToArray();
            int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
            void Union(int a, int b) { parent[Find(a)] = Find(b); }
            string Norm(string s) => new string((s ?? "").ToLowerInvariant()
                .Where(char.IsLetterOrDigit).ToArray());
            for (int i = 0; i < games.Count; i++)
                for (int j = i + 1; j < games.Count; j++)
                {
                    var a = games[i];
                    var b = games[j];
                    bool same =
                        (!string.IsNullOrEmpty(a.ExePath)
                            && string.Equals(a.ExePath, b.ExePath,
                                StringComparison.OrdinalIgnoreCase))
                        || (a.SteamAppId > 0 && a.SteamAppId == b.SteamAppId)
                        || (a.RobloxPlaceId > 0
                            && a.RobloxPlaceId == b.RobloxPlaceId)
                        || (a.RobloxUniverseId > 0
                            && a.RobloxUniverseId == b.RobloxUniverseId)
                        || (a.Kind == b.Kind && Norm(a.Name) != ""
                            && Norm(a.Name) == Norm(b.Name));
                    if (same) Union(i, j);
                }
            return games.Select((g, i) => (g, root: Find(i)))
                .GroupBy(x => x.root)
                .Select(gr => gr.Select(x => x.g).ToList())
                .Where(gr => gr.Count > 1)
                .ToList();
        }

        private async void CleanDuplicates_Click(object sender, RoutedEventArgs e)
        {
            ClosePanel(MenuPanel);
            var groups = DuplicateGroups();
            if (groups.Count == 0)
            {
                ShowToast("No duplicates found.");
                return;
            }
            int extra = groups.Sum(g => g.Count - 1);
            string names = string.Join("\n",
                groups.Take(8).Select(g => g[0].Name
                    + " (" + g.Count + " copies)"));
            if (groups.Count > 8) names += "\nand more";
            bool yes = await PromptAsync("Clean up duplicates?",
                "Found " + extra + " duplicate "
                + (extra == 1 ? "entry" : "entries") + ":\n\n" + names
                + "\n\nPlaytime, favorites and rows get merged. "
                + "Nothing gets uninstalled.",
                "Merge them", "Cancel");
            if (!yes) return;
            foreach (var group in groups)
            {
                var keeper = group
                    .OrderByDescending(g => !string.IsNullOrEmpty(g.ArtCustom))
                    .ThenByDescending(g => g.Kind == "manual")
                    .ThenByDescending(g => g.TotalMinutes)
                    .ThenBy(g => g.AddedUtc)
                    .First();
                foreach (var dup in group.Where(g => g != keeper))
                {
                    keeper.TotalMinutes += dup.TotalMinutes;
                    foreach (var kv in dup.MinutesByDay)
                    {
                        keeper.MinutesByDay.TryGetValue(kv.Key, out double had);
                        keeper.MinutesByDay[kv.Key] = had + kv.Value;
                    }
                    if (dup.LastPlayedUtc > keeper.LastPlayedUtc)
                        keeper.LastPlayedUtc = dup.LastPlayedUtc;
                    keeper.Favorite = keeper.Favorite || dup.Favorite;
                    keeper.Hidden = keeper.Hidden && dup.Hidden;
                    if (string.IsNullOrEmpty(keeper.ExePath))
                        keeper.ExePath = dup.ExePath;
                    if (string.IsNullOrEmpty(keeper.LaunchArgs))
                        keeper.LaunchArgs = dup.LaunchArgs;
                    if (keeper.SteamAppId == 0) keeper.SteamAppId = dup.SteamAppId;
                    if (keeper.RobloxPlaceId == 0)
                        keeper.RobloxPlaceId = dup.RobloxPlaceId;
                    if (keeper.RobloxUniverseId == 0)
                        keeper.RobloxUniverseId = dup.RobloxUniverseId;
                    if (string.IsNullOrEmpty(keeper.ArtCustom))
                        keeper.ArtCustom = dup.ArtCustom;
                    if (string.IsNullOrEmpty(keeper.ArtWide))
                        keeper.ArtWide = dup.ArtWide;
                    if (string.IsNullOrEmpty(keeper.ArtHero))
                        keeper.ArtHero = dup.ArtHero;
                    if (string.IsNullOrEmpty(keeper.ArtPortrait))
                        keeper.ArtPortrait = dup.ArtPortrait;
                    if (string.IsNullOrEmpty(keeper.CatalogKey))
                        keeper.CatalogKey = dup.CatalogKey;
                    foreach (var row in _data.Rows)
                    {
                        if (!row.GameIds.Contains(dup.Id)) continue;
                        row.GameIds.Remove(dup.Id);
                        if (!row.GameIds.Contains(keeper.Id))
                            row.GameIds.Add(keeper.Id);
                    }
                    if (_selected == dup) _selected = keeper;
                    _data.Games.Remove(dup);
                }
            }
            Store.Save(_data);
            RenderAll();
            ShowToast("Merged " + extra + " duplicate "
                + (extra == 1 ? "entry." : "entries."));
        }

        private class MissingGame
        {
            public GameEntry Game;
            public string OldPath = "";
            public string Note = "";
        }

        // True when the file is there. Anything odd, a dead drive, no
        // permission, a path that makes no sense, counts as missing
        // and says why.
        private bool PathExists(string path, out string note)
        {
            note = "";
            try
            {
                if (File.Exists(path)) return true;
                string root = Path.GetPathRoot(path);
                if (!string.IsNullOrEmpty(root)
                    && !Directory.Exists(root))
                    note = "That drive is not available.";
                return false;
            }
            catch
            {
                note = "Could not check this path.";
                return false;
            }
        }

        private List<MissingGame> FindMissingGames()
        {
            var missing = new List<MissingGame>();
            var steam = Scanner.SteamInstalls();
            var epic = Scanner.EpicInstalls();
            foreach (var game in _data.Games)
            {
                if (game.Kind == "roblox") continue;
                if (game.Kind == "steam" && game.SteamAppId > 0)
                {
                    if (steam.TryGetValue(game.SteamAppId, out var install))
                    {
                        // Steam still has it. Quietly fix a stale exe
                        // path if the real one is easy to find.
                        if (!string.IsNullOrEmpty(game.ExePath)
                            && !PathExists(game.ExePath, out _))
                        {
                            var entry = Catalog.ByKey(game.CatalogKey)
                                ?? Catalog.BySteamAppId(game.SteamAppId);
                            string exe = entry != null
                                ? Scanner.FindExeIn(install.InstallDir,
                                    entry.ExeNames, 3) : "";
                            if (!string.IsNullOrEmpty(exe))
                            {
                                game.ExePath = exe;
                                Store.Save(_data);
                            }
                        }
                        continue;
                    }
                    missing.Add(new MissingGame
                    {
                        Game = game,
                        OldPath = !string.IsNullOrEmpty(game.ExePath)
                            ? game.ExePath
                            : "Steam app " + game.SteamAppId,
                        Note = "Steam does not have it installed anymore.",
                    });
                    continue;
                }
                if (string.IsNullOrEmpty(game.ExePath))
                {
                    missing.Add(new MissingGame
                    {
                        Game = game,
                        OldPath = "No file saved for this game.",
                    });
                    continue;
                }
                if (PathExists(game.ExePath, out string note)) continue;
                // Epic may have moved it. Say so, re-find can use it.
                var moved = epic.FirstOrDefault(e =>
                    !string.IsNullOrEmpty(e.LaunchExe)
                    && PathExists(e.LaunchExe, out _)
                    && (string.Equals(Path.GetFileName(e.LaunchExe),
                            Path.GetFileName(game.ExePath),
                            StringComparison.OrdinalIgnoreCase)
                        || string.Equals(e.Name, game.Name,
                            StringComparison.OrdinalIgnoreCase)));
                missing.Add(new MissingGame
                {
                    Game = game,
                    OldPath = game.ExePath,
                    Note = moved != null
                        ? "Epic has it at a new place. Re-find can fix it."
                        : note,
                });
            }
            return missing;
        }

        private void CheckMissing_Click(object sender, RoutedEventArgs e)
        {
            ClosePanel(MenuPanel);
            var missing = FindMissingGames();
            if (missing.Count == 0)
            {
                ShowToast("All games found.");
                return;
            }
            ShowMissingGames(missing, 0, 0);
        }

        private void ShowMissingGames(List<MissingGame> missing,
            int fixedCount, int removedCount)
        {
            if (missing.Count == 0)
            {
                CloseDialog(true);
                RenderAll();
                if (fixedCount + removedCount > 0)
                    ShowToast("Done. Fixed " + fixedCount + ", removed "
                        + removedCount + ".");
                return;
            }
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle("Missing games"));
                panel.Children.Add(DialogBody(
                    missing.Count + (missing.Count == 1
                        ? " game could" : " games could")
                    + " not be found where Playdeck expects. "
                    + "Re-find points it at the right file. "
                    + "Removing only takes it out of Playdeck, "
                    + "nothing gets uninstalled."));
                foreach (var item in missing.ToList())
                {
                    var game = item.Game;
                    panel.Children.Add(new TextBlock
                    {
                        Text = game.Name,
                        FontSize = 20,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, 14, 0, 2),
                    });
                    panel.Children.Add(new TextBlock
                    {
                        Text = item.OldPath
                            + (string.IsNullOrEmpty(item.Note)
                                ? "" : "\n" + item.Note),
                        FontSize = 14,
                        Foreground = new SolidColorBrush(
                            Color.FromRgb(0x9A, 0xA4, 0xAE)),
                        TextWrapping = TextWrapping.Wrap,
                    });
                    var row = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(0, 8, 0, 0),
                    };
                    Button Small(string text, Action click)
                    {
                        var button = new Button
                        {
                            Content = text,
                            Margin = new Thickness(0, 0, 10, 0),
                            Padding = new Thickness(16, 7, 16, 7),
                        };
                        button.Click += (s, ev) => click();
                        return button;
                    }
                    row.Children.Add(Small("Re-find", () =>
                    {
                        if (RefindGame(game))
                        {
                            missing.Remove(item);
                            Store.Save(_data);
                            RenderAll();
                            ShowMissingGames(missing,
                                fixedCount + 1, removedCount);
                        }
                    }));
                    row.Children.Add(Small("Remove from library", () =>
                    {
                        _data.Games.Remove(game);
                        foreach (var r in _data.Rows)
                            r.GameIds.Remove(game.Id);
                        if (_selected == game) _selected = null;
                        missing.Remove(item);
                        Store.Save(_data);
                        RenderAll();
                        ShowMissingGames(missing,
                            fixedCount, removedCount + 1);
                    }));
                    row.Children.Add(Small("Keep", () =>
                    {
                        missing.Remove(item);
                        ShowMissingGames(missing,
                            fixedCount, removedCount);
                    }));
                    panel.Children.Add(row);
                }
                panel.Children.Add(DialogButtons(
                    ("Done", true, () =>
                    {
                        CloseDialog(true);
                        RenderAll();
                        if (fixedCount + removedCount > 0)
                            ShowToast("Done. Fixed " + fixedCount
                                + ", removed " + removedCount + ".");
                    })));
            });
            var buttons = new List<Button>();
            CollectButtons(DialogContent, buttons);
            buttons.FirstOrDefault()?.Focus();
        }

        // Point a missing game at where it really is now. Playtime,
        // favorites, rows and art all stay as they are.
        private bool RefindGame(GameEntry game)
        {
            if (game.Kind == "steam" && game.SteamAppId > 0)
            {
                var steam = Scanner.SteamInstalls();
                if (!steam.TryGetValue(game.SteamAppId, out var install))
                {
                    ShowToast("Steam still does not have "
                        + game.Name + " installed.");
                    return false;
                }
                var entry = Catalog.ByKey(game.CatalogKey)
                    ?? Catalog.BySteamAppId(game.SteamAppId);
                string exe = entry != null
                    ? Scanner.FindExeIn(install.InstallDir,
                        entry.ExeNames, 3) : "";
                if (!string.IsNullOrEmpty(exe)) game.ExePath = exe;
                ShowToast("Found " + game.Name + " in Steam.");
                return true;
            }
            var epic = Scanner.EpicInstalls().FirstOrDefault(e =>
                !string.IsNullOrEmpty(e.LaunchExe)
                && PathExists(e.LaunchExe, out _)
                && (string.Equals(Path.GetFileName(e.LaunchExe),
                        Path.GetFileName(game.ExePath ?? ""),
                        StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Name, game.Name,
                        StringComparison.OrdinalIgnoreCase)));
            if (epic != null)
            {
                game.ExePath = epic.LaunchExe;
                if (string.IsNullOrEmpty(game.ArtCustom))
                    game.ArtCustom = ArtCache.ExtractExeIcon(
                        game.ExePath, game.Id);
                ShowToast("Found " + game.Name + " through Epic.");
                return true;
            }
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*",
                Title = "Pick the file for " + game.Name,
            };
            try
            {
                string folder = Path.GetDirectoryName(game.ExePath ?? "");
                if (!string.IsNullOrEmpty(folder)
                    && Directory.Exists(folder))
                    dlg.InitialDirectory = folder;
            }
            catch { }
            if (dlg.ShowDialog() != true) return false;
            if (!PathExists(dlg.FileName, out _))
            {
                ShowToast("That file could not be found either.");
                return false;
            }
            game.ExePath = dlg.FileName;
            if (game.Kind != "manual") game.Kind = "exe";
            if (string.IsNullOrEmpty(game.ArtCustom))
                game.ArtCustom = ArtCache.ExtractExeIcon(
                    game.ExePath, game.Id);
            ShowToast("Found " + game.Name + ".");
            return true;
        }

        private void LaunchGame(GameEntry game)
        {
            try
            {
                if (game.Kind == "roblox" && game.RobloxPlaceId > 0)
                {
                    Process.Start(new ProcessStartInfo(
                        "roblox://experiences/start?placeId=" + game.RobloxPlaceId)
                    { UseShellExecute = true });
                }
                else if (game.SteamAppId > 0 && game.Kind == "steam")
                {
                    Process.Start(new ProcessStartInfo(
                        "steam://rungameid/" + game.SteamAppId) { UseShellExecute = true });
                }
                else if (!string.IsNullOrEmpty(game.ExePath) && File.Exists(game.ExePath))
                {
                    Process.Start(new ProcessStartInfo(game.ExePath, game.LaunchArgs ?? "")
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(game.ExePath),
                    });
                }
                else
                {
                    ShowToast("Could not find " + game.Name + " on this PC.");
                    return;
                }
                game.LastPlayedUtc = DateTime.UtcNow;
                Store.Save(_data);
                ShowToast("Starting " + game.Name);
                AfterLaunch();
            }
            catch (Exception ex)
            {
                ShowToast("Could not start " + game.Name + ". " + ex.Message);
            }
        }

        private void LaunchRobloxPlace(long placeId, string gameInstanceId)
        {
            try
            {
                string url = "roblox://experiences/start?placeId=" + placeId;
                if (!string.IsNullOrEmpty(gameInstanceId))
                    url += "&gameInstanceId=" + gameInstanceId;
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                ShowToast("Joining game");
                AfterLaunch();
            }
            catch (Exception ex)
            {
                ShowToast("Could not join. " + ex.Message);
            }
        }


        // Keys and controller only move the selection. The strip
        // scrolls on mouse wheel and nothing else.
        private void MoveSelection(int dir, bool scrollStrip = false,
            bool ensureVisible = false)
        {
            var ordered = OrderedGames();
            if (ordered.Count == 0) return;
            int i = ordered.IndexOf(_selected);
            i = (i + dir + ordered.Count) % ordered.Count;
            SelectGame(ordered[i]);
            if (scrollStrip)
            {
                _stripOffset += dir;
                RenderCapsules();
            }
            else if (ensureVisible && !_tiles.ContainsKey(_selected))
            {
                _stripOffset = i;
                RenderCapsules();
            }
        }

        private void PageSelection(int dir)
        {
            var ordered = OrderedGames();
            if (ordered.Count == 0) return;
            int page = Math.Max(1, (int)(1590 / (TileW + 20)));
            int i = ordered.IndexOf(_selected);
            i = Math.Clamp(i + dir * page, 0, ordered.Count - 1);
            _stripOffset = i;
            SelectGame(ordered[i]);
            RenderCapsules();
        }

        private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!_introDone) { EndIntro(); return; }
            if (DialogOverlay.Visibility == Visibility.Visible) return;
            if (PanelOpen) return;
            if ((DateTime.UtcNow - _lastWheel).TotalMilliseconds < 280) return;
            _lastWheel = DateTime.UtcNow;
            MoveSelection(e.Delta < 0 ? 1 : -1, scrollStrip: true);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!_introDone)
            {
                EndIntro();
                e.Handled = true;
                return;
            }
            if (DialogOverlay.Visibility == Visibility.Visible) return;
            if (PanelOpen) return;
            if (SearchBox.IsKeyboardFocused) return;
            // Type anywhere to search.
            string text = e.Key.ToString();
            if (e.Key >= Key.A && e.Key <= Key.Z || e.Key >= Key.D0 && e.Key <= Key.D9
                || e.Key == Key.Space)
            {
                if (!_searchOpen) ToggleSearch(true);
                SearchBox.Focus();
                string ch = e.Key == Key.Space ? " "
                    : text.Length == 1 ? text.ToLowerInvariant()
                    : text.Substring(1);
                SearchBox.Text += ch;
                SearchBox.CaretIndex = SearchBox.Text.Length;
                e.Handled = true;
            }
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (DialogOverlay.Visibility == Visibility.Visible)
            {
                if (e.Key == Key.Escape) CloseDialog(false);
                else if ((e.Key == Key.Up || e.Key == Key.Down
                        || e.Key == Key.Left || e.Key == Key.Right)
                    && !(Keyboard.FocusedElement is TextBox))
                {
                    var items = new List<Button>();
                    CollectButtons(DialogContent, items);
                    items = items.Where(b => b.IsEnabled
                        && b.Visibility == Visibility.Visible).ToList();
                    PadMoveFocus(items,
                        e.Key == Key.Down || e.Key == Key.Right ? 1 : -1);
                    e.Handled = true;
                }
                return;
            }
            if (PanelOpen)
            {
                if (e.Key == Key.Escape)
                {
                    HideGameMenu();
                    HideWhatsNew();
                    ClosePanel(MenuPanel);
                    ClosePanel(FriendsPanel);
                    ClosePanel(SettingsPanel);
                }
                else if (e.Key == Key.Up || e.Key == Key.Down)
                {
                    MoveMenuFocus(e.Key == Key.Down ? 1 : -1);
                }
                else if (e.Key == Key.Enter)
                {
                    PanelItems().FirstOrDefault(b => b.IsKeyboardFocused)
                        ?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    e.Handled = true;
                }
                return;
            }
            switch (e.Key)
            {
                case Key.Left:
                    MoveSelection(-1);
                    break;
                case Key.Right:
                    MoveSelection(1);
                    break;
                case Key.Enter:
                    if (!SearchBox.IsKeyboardFocused && _selected != null)
                        LaunchGame(_selected);
                    break;
                case Key.F1:
                    TogglePanel(MenuPanel);
                    break;
                case Key.F11:
                    ToggleWindowed();
                    break;
                case Key.Escape:
                    if (MenuPanel.Visibility == Visibility.Visible
                        || FriendsPanel.Visibility == Visibility.Visible)
                    {
                        MenuPanel.Visibility = Visibility.Collapsed;
                        FriendsPanel.Visibility = Visibility.Collapsed;
                    }
                    else if (_searchOpen)
                    {
                        ToggleSearch(false);
                    }
                    else
                    {
                        Close();
                    }
                    break;
            }
        }

        private bool _windowed;
        private void ToggleWindowed()
        {
            _windowed = !_windowed;
            if (_windowed)
            {
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                Width = 1280;
                Height = 720;
            }
            else
            {
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                OpenOnPrimaryMonitor();
            }
        }

        private void TogglePanel(Grid panel)
        {
            bool show = panel.Visibility != Visibility.Visible
                || (string)panel.Tag == "closing";
            if (panel != MenuPanel) ClosePanel(MenuPanel);
            if (panel != FriendsPanel) ClosePanel(FriendsPanel);
            if (panel != SettingsPanel) ClosePanel(SettingsPanel);
            if (show) OpenPanel(panel);
            else ClosePanel(panel);
            if (show && panel == FriendsPanel) _ = RefreshFriendsAsync();
        }

        // Panels are drawers. The content slides out from its edge of
        // the screen while the shade dims the scene behind it.
        private (FrameworkElement Content, FrameworkElement Shade, double From)
            PanelParts(Grid panel)
        {
            if (panel == MenuPanel) return (MenuContent, MenuShade, -580);
            if (panel == SettingsPanel) return (SettingsContent, SettingsShade, 760);
            return (FriendsContent, FriendsShade, 560);
        }

        private void OpenPanel(Grid panel)
        {
            // Music player never moves or hides. The drawer shade
            // is strong enough on the left to cover it cleanly.
            ShowDrawerBlur();
            panel.Tag = null;
            panel.Visibility = Visibility.Visible;
            panel.Opacity = 1;
            var (content, shade, from) = PanelParts(panel);
            shade.Opacity = 0;
            shade.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)));
            var slide = (TranslateTransform)content.RenderTransform;
            slide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(320))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
            // Rows reveal one after another as the drawer opens.
            if (content is StackPanel stack)
            {
                int i = 0;
                foreach (var child in stack.Children.OfType<FrameworkElement>())
                {
                    child.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
                        {
                            BeginTime = TimeSpan.FromMilliseconds(40 + i * 28),
                        });
                    i++;
                }
            }
            if (panel != FriendsPanel)
                PanelItems().FirstOrDefault()?.Focus();
        }

        private void ClosePanel(Grid panel)
        {
            if (panel.Visibility != Visibility.Visible
                || (string)panel.Tag == "closing") return;
            panel.Tag = "closing";
            var (content, shade, from) = PanelParts(panel);
            shade.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)));
            var slide = (TranslateTransform)content.RenderTransform;
            var anim = new DoubleAnimation(from, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };
            anim.Completed += (s, e) =>
            {
                if ((string)panel.Tag == "closing")
                {
                    panel.Visibility = Visibility.Collapsed;
                    HideDrawerBlur();
                }
            };
            slide.BeginAnimation(TranslateTransform.XProperty, anim);
            _ = _media.RefreshAsync();
        }

        private List<Button> PanelItems()
        {
            var content = WhatsNewPanel.Visibility == Visibility.Visible
                    ? WhatsNewContent
                : GameMenuPanel.Visibility == Visibility.Visible
                    ? (StackPanel)GameMenuContent
                : MenuPanel.Visibility == Visibility.Visible ? MenuContent
                : SettingsPanel.Visibility == Visibility.Visible ? SettingsContent
                : FriendsContent;
            var items = new List<Button>();
            CollectButtons(content, items);
            return items.Where(b => b.Visibility == Visibility.Visible).ToList();
        }

        private void CollectButtons(DependencyObject node, List<Button> items)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(node))
            {
                if (child is Button b) items.Add(b);
                if (child is DependencyObject d) CollectButtons(d, items);
            }
        }

        private void MoveMenuFocus(int dir)
        {
            var items = PanelItems();
            if (items.Count == 0) return;
            int i = items.FindIndex(b => b.IsKeyboardFocused);
            i = i < 0 ? 0 : (i + dir + items.Count) % items.Count;
            items[i].Focus();
        }

        private void Overlay_MouseDown(object sender, MouseButtonEventArgs e)
        {
            // Clicks on a row do their thing, clicks anywhere else close.
            var node = e.OriginalSource as DependencyObject;
            while (node != null && !(node is Button))
                node = VisualTreeHelper.GetParent(node);
            if (node is Button) return;
            HideGameMenu();
            HideWhatsNew();
            ClosePanel(MenuPanel);
            ClosePanel(FriendsPanel);
            ClosePanel(SettingsPanel);
        }

        private void MenuButton_Click(object sender, RoutedEventArgs e) => TogglePanel(MenuPanel);
        private void FriendsButton_Click(object sender, RoutedEventArgs e) => TogglePanel(FriendsPanel);

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            RenderSettings();
            TogglePanel(SettingsPanel);
        }

        private void SettingsBack_Click(object sender, RoutedEventArgs e) =>
            ClosePanel(SettingsPanel);
        private void Exit_Click(object sender, RoutedEventArgs e) => Close();

        private void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleSearch(!_searchOpen);
            if (_searchOpen) SearchBox.Focus();
        }

        private void ToggleSearch(bool open)
        {
            _searchOpen = open;
            var anim = new DoubleAnimation(open ? 320 : 0, TimeSpan.FromSeconds(0.3))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            SearchBox.BeginAnimation(WidthProperty, anim);
            SearchBox.BeginAnimation(OpacityProperty,
                new DoubleAnimation(open ? 1 : 0, TimeSpan.FromSeconds(0.3)));
            if (!open) SearchBox.Text = "";
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string q = SearchBox.Text.Trim();
            if (string.IsNullOrEmpty(q)) return;
            var hit = OrderedGames().FirstOrDefault(g =>
                g.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            if (hit != null && hit != _selected)
            {
                    SelectGame(hit);
            }
        }

        private void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && _selected != null)
            {
                LaunchGame(_selected);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                ToggleSearch(false);
                Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Down || e.Key == Key.Right)
            {
                MoveSelection(1);
                e.Handled = true;
            }
            else if (e.Key == Key.Up || e.Key == Key.Left)
            {
                MoveSelection(-1);
                e.Handled = true;
            }
        }

        private void ShowToast(string text)
        {
            ToastText.Text = text;
            Toast.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }


        private TaskCompletionSource<bool> _dialogResult;

        private void ShowDialog(Action<StackPanel> build)
        {
            DialogContent.Children.Clear();
            build(DialogContent);
            DialogOverlay.Visibility = Visibility.Visible;
        }

        private void CloseDialog(bool result)
        {
            DialogOverlay.Visibility = Visibility.Collapsed;
            _dialogResult?.TrySetResult(result);
            _dialogResult = null;
        }

        private TextBlock DialogTitle(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 28,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 14),
            };
        }

        private TextBlock DialogBody(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 16,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 20),
            };
        }

        private TextBlock FieldLabel(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
                Margin = new Thickness(0, 12, 0, 6),
            };
        }

        private StackPanel DialogButtons(params (string Text, bool Accent, Action Click)[] buttons)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 24, 0, 0),
            };
            foreach (var (text, accent, click) in buttons)
            {
                var button = new Button
                {
                    Content = text,
                    Margin = new Thickness(10, 0, 0, 0),
                    Padding = new Thickness(20, 10, 20, 10),
                };
                if (accent) button.Style = (Style)FindResource("AccentButton");
                var captured = click;
                button.Click += (s, e) => captured();
                row.Children.Add(button);
            }
            return row;
        }

        private Task<bool> PromptAsync(string title, string body, string yes, string no)
        {
            _dialogResult = new TaskCompletionSource<bool>();
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle(title));
                panel.Children.Add(DialogBody(body));
                panel.Children.Add(DialogButtons(
                    (no, false, () => CloseDialog(false)),
                    (yes, true, () => CloseDialog(true))));
            });
            return _dialogResult.Task;
        }

        private void ShowMessage(string title, string body)
        {
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle(title));
                panel.Children.Add(DialogBody(body));
                panel.Children.Add(DialogButtons(("OK", true, () => CloseDialog(true))));
            });
        }


        private async void Scan_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            await RunScanAsync(false);
        }

        private async void ScanAll_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            bool yes = await PromptAsync("Scan all drives?",
                "This checks every drive for known games. It can take a few minutes. " +
                "You can cancel it any time.",
                "Scan all drives", "Cancel");
            if (yes) await RunScanAsync(true);
        }

        private async Task RunScanAsync(bool allDrives)
        {
            _scanCts = new CancellationTokenSource();
            var status = new TextBlock
            {
                FontSize = 16,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
                TextWrapping = TextWrapping.Wrap,
            };
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle("Scanning for games"));
                panel.Children.Add(status);
                panel.Children.Add(DialogButtons(
                    ("Cancel", false, () => _scanCts.Cancel())));
            });
            try
            {
                var progress = new Progress<string>(s =>
                    Dispatcher.Invoke(() => status.Text = s));
                List<FoundGame> found = allDrives
                    ? await Scanner.ScanAllAsync(_scanCts.Token, s => ((IProgress<string>)progress).Report(s))
                    : await Scanner.ScanCommonAsync(_scanCts.Token, s => ((IProgress<string>)progress).Report(s));
                int added = 0;
                foreach (var f in found)
                {
                    if (AddFoundGame(f)) added++;
                }
                Store.Save(_data);
                _steamUpdates = Scanner.SteamUpdatesPending();
                CloseDialog(true);
                RenderAll();
                ShowToast(added > 0
                    ? "Added " + added + (added == 1 ? " game." : " games.")
                    : "No new games found.");
                await FetchMissingArtAsync();
                RenderAll();
            }
            catch (OperationCanceledException)
            {
                CloseDialog(false);
                ShowToast("Scan cancelled.");
            }
            catch (Exception ex)
            {
                CloseDialog(false);
                ShowMessage("Scan failed", ex.Message);
            }
        }

        private bool AddFoundGame(FoundGame found)
        {
            string catalogKey = found.Catalog?.Key ?? "";
            bool exists = _data.Games.Any(g =>
                (!string.IsNullOrEmpty(catalogKey) && g.CatalogKey == catalogKey)
                || (found.SteamAppId > 0 && g.SteamAppId == found.SteamAppId)
                || (!string.IsNullOrEmpty(found.ExePath)
                    && string.Equals(g.ExePath, found.ExePath, StringComparison.OrdinalIgnoreCase)));
            if (exists)
            {
                var match = _data.Games.FirstOrDefault(g =>
                    (!string.IsNullOrEmpty(catalogKey) && g.CatalogKey == catalogKey)
                    || (found.SteamAppId > 0 && g.SteamAppId == found.SteamAppId)
                    || (!string.IsNullOrEmpty(found.ExePath)
                        && string.Equals(g.ExePath, found.ExePath, StringComparison.OrdinalIgnoreCase)));
                if (match != null && string.IsNullOrEmpty(match.ExePath))
                    match.ExePath = found.ExePath;
                return false;
            }
            var game = new GameEntry
            {
                Name = found.Catalog?.Name ?? found.SteamName,
                Kind = found.SteamAppId > 0 ? "steam" : "exe",
                ExePath = found.ExePath ?? "",
                SteamAppId = found.SteamAppId,
                CatalogKey = catalogKey,
            };
            if (!string.IsNullOrEmpty(game.ExePath))
                game.ArtCustom = ArtCache.ExtractExeIcon(game.ExePath, game.Id);
            _data.Games.Add(game);
            return true;
        }

        private async Task FetchMissingArtAsync()
        {
            foreach (var game in _data.Games.ToList())
            {
                try
                {
                    if (game.SteamAppId > 0
                        && (string.IsNullOrEmpty(game.ArtPortrait)
                            || string.IsNullOrEmpty(game.ArtWide)
                            || string.IsNullOrEmpty(game.ArtHero)))
                    {
                        await ArtCache.FetchSteamArtAsync(game);
                    }
                    var catalog = Catalog.ByKey(game.CatalogKey);
                    if (catalog != null && !string.IsNullOrEmpty(catalog.ArtWideUrl)
                        && string.IsNullOrEmpty(game.ArtWide))
                    {
                        game.ArtWide = await ArtCache.DownloadAsync(
                            catalog.ArtWideUrl, game.Id + "_wide.jpg");
                        if (string.IsNullOrEmpty(game.ArtHero)) game.ArtHero = game.ArtWide;
                        if (string.IsNullOrEmpty(game.ArtPortrait)) game.ArtPortrait = game.ArtWide;
                    }
                    if (game.Kind == "roblox" && game.RobloxUniverseId > 0
                        && string.IsNullOrEmpty(game.ArtWide))
                    {
                        var infos = await _roblox.GetGamesAsync(new[] { game.RobloxUniverseId });
                        if (infos.Count > 0) await SaveRobloxArtAsync(game, infos[0]);
                    }
                }
                catch { }
            }
            Store.Save(_data);
        }

        private async Task SaveRobloxArtAsync(GameEntry game, RobloxGameInfo info)
        {
            string wide = await ArtCache.DownloadAsync(info.ThumbUrl, game.Id + "_wide.png");
            string icon = await ArtCache.DownloadAsync(info.IconUrl, game.Id + "_icon.png");
            if (!string.IsNullOrEmpty(wide)) game.ArtWide = wide;
            if (!string.IsNullOrEmpty(icon)) game.ArtPortrait = icon;
            if (string.IsNullOrEmpty(game.ArtPortrait)) game.ArtPortrait = game.ArtWide;
            if (string.IsNullOrEmpty(game.ArtHero)) game.ArtHero = game.ArtWide;
        }

        private void AddApp_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            var nameBox = new TextBox();
            var pathBox = new TextBox();
            var argsBox = new TextBox();
            var imageBox = new TextBox();
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle("Add a game"));
                panel.Children.Add(FieldLabel("Game file (.exe)"));
                var pathRow = new Grid();
                pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pathRow.Children.Add(pathBox);
                var browse = new Button { Content = "Browse", Margin = new Thickness(10, 0, 0, 0) };
                Grid.SetColumn(browse, 1);
                browse.Click += (s, ev) =>
                {
                    var dlg = new Microsoft.Win32.OpenFileDialog
                    {
                        Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*",
                        Title = "Pick the game file",
                    };
                    if (dlg.ShowDialog() == true)
                    {
                        pathBox.Text = dlg.FileName;
                        if (string.IsNullOrWhiteSpace(nameBox.Text))
                            nameBox.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
                    }
                };
                pathRow.Children.Add(browse);
                panel.Children.Add(pathRow);
                panel.Children.Add(FieldLabel("Name"));
                panel.Children.Add(nameBox);
                panel.Children.Add(FieldLabel("Launch arguments (optional)"));
                panel.Children.Add(argsBox);
                panel.Children.Add(FieldLabel("Your own thumbnail image (optional)"));
                var imageRow = new Grid();
                imageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                imageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                imageRow.Children.Add(imageBox);
                var browseImage = new Button { Content = "Browse", Margin = new Thickness(10, 0, 0, 0) };
                Grid.SetColumn(browseImage, 1);
                browseImage.Click += (s, ev) =>
                {
                    var dlg = new Microsoft.Win32.OpenFileDialog
                    {
                        Filter = "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg",
                        Title = "Pick a thumbnail",
                    };
                    if (dlg.ShowDialog() == true) imageBox.Text = dlg.FileName;
                };
                imageRow.Children.Add(browseImage);
                panel.Children.Add(imageRow);
                panel.Children.Add(DialogButtons(
                    ("Cancel", false, () => CloseDialog(false)),
                    ("Add game", true, () =>
                    {
                        string path = pathBox.Text.Trim();
                        if (!File.Exists(path))
                        {
                            ShowToast("Pick a game file first.");
                            return;
                        }
                        var game = new GameEntry
                        {
                            Name = string.IsNullOrWhiteSpace(nameBox.Text)
                                ? Path.GetFileNameWithoutExtension(path)
                                : nameBox.Text.Trim(),
                            Kind = "manual",
                            ExePath = path,
                            LaunchArgs = argsBox.Text.Trim(),
                        };
                        game.ArtCustom = ArtCache.ExtractExeIcon(path, game.Id);
                        if (File.Exists(imageBox.Text.Trim()))
                        {
                            string dest = game.Id + "_custom" + Path.GetExtension(imageBox.Text.Trim());
                            try
                            {
                                Directory.CreateDirectory(Store.ArtDir);
                                File.Copy(imageBox.Text.Trim(),
                                    Path.Combine(Store.ArtDir, dest), true);
                                game.ArtCustom = dest;
                                game.ArtWide = dest;
                                game.ArtPortrait = dest;
                                game.ArtHero = dest;
                            }
                            catch { }
                        }
                        _data.Games.Add(game);
                        _selected = game;
                        Store.Save(_data);
                        CloseDialog(true);
                        RenderAll();
                        ShowToast("Added " + game.Name);
                    })));
            });
        }

        private void AddRoblox_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            var searchBox = new TextBox();
            var linkBox = new TextBox();
            var results = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            var status = new TextBlock
            {
                FontSize = 15,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
            };
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle("Add a Roblox game"));
                panel.Children.Add(FieldLabel("Search by name"));
                var searchRow = new Grid();
                searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                searchRow.Children.Add(searchBox);
                var searchButton = new Button { Content = "Search", Margin = new Thickness(10, 0, 0, 0) };
                Grid.SetColumn(searchButton, 1);
                searchRow.Children.Add(searchButton);
                panel.Children.Add(searchRow);
                panel.Children.Add(FieldLabel("Or paste a game link"));
                var linkRow = new Grid();
                linkRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                linkRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                linkRow.Children.Add(linkBox);
                var linkButton = new Button { Content = "Add link", Margin = new Thickness(10, 0, 0, 0) };
                Grid.SetColumn(linkButton, 1);
                linkRow.Children.Add(linkButton);
                panel.Children.Add(linkRow);
                panel.Children.Add(status);
                panel.Children.Add(results);
                panel.Children.Add(DialogButtons(("Close", false, () => CloseDialog(false))));

                searchButton.Click += async (s, ev) =>
                {
                    string q = searchBox.Text.Trim();
                    if (string.IsNullOrEmpty(q)) return;
                    status.Text = "Searching...";
                    results.Children.Clear();
                    try
                    {
                        var games = await _roblox.SearchGamesAsync(q);
                        status.Text = games.Count == 0
                            ? "No games found for that search."
                            : "Pick a game to add it.";
                        foreach (var info in games.Take(12))
                            results.Children.Add(RobloxResultRow(info, status));
                    }
                    catch (Exception ex)
                    {
                        status.Text = "Search failed. " + ex.Message;
                    }
                };
                searchBox.KeyDown += (s, ev) =>
                {
                    if (ev.Key == Key.Enter)
                    {
                        searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        ev.Handled = true;
                    }
                };
                linkButton.Click += async (s, ev) =>
                {
                    long placeId = RobloxService.ParsePlaceId(linkBox.Text);
                    if (placeId <= 0)
                    {
                        status.Text = "That link does not look like a Roblox game link.";
                        return;
                    }
                    status.Text = "Looking up that game...";
                    try
                    {
                        long universeId = await _roblox.UniverseFromPlaceAsync(placeId);
                        var games = await _roblox.GetGamesAsync(new[] { universeId });
                        if (games.Count == 0)
                        {
                            status.Text = "Could not find that game.";
                            return;
                        }
                        await AddRobloxGameAsync(games[0]);
                        status.Text = "Added " + games[0].Name + ".";
                    }
                    catch (Exception ex)
                    {
                        status.Text = "Could not add that game. " + ex.Message;
                    }
                };
            });
        }

        private Border RobloxResultRow(RobloxGameInfo info, TextBlock status)
        {
            var row = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x23, 0x2B, 0x35)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var thumb = new Image { Width = 96, Height = 54, Stretch = Stretch.UniformToFill };
            if (!string.IsNullOrEmpty(info.ThumbUrl))
            {
                try { thumb.Source = new BitmapImage(new Uri(info.ThumbUrl)); } catch { }
            }
            grid.Children.Add(thumb);
            var text = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = info.Name,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            text.Children.Add(new TextBlock
            {
                Text = info.Playing.ToString("N0") + " playing",
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
            });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            row.Child = grid;
            row.MouseLeftButtonUp += async (s, e) =>
            {
                await AddRobloxGameAsync(info);
                status.Text = "Added " + info.Name + ".";
            };
            return row;
        }

        private async Task AddRobloxGameAsync(RobloxGameInfo info)
        {
            var existing = _data.Games.FirstOrDefault(g =>
                g.Kind == "roblox" && g.RobloxUniverseId == info.UniverseId);
            if (existing != null)
            {
                _selected = existing;
                RenderAll();
                return;
            }
            var game = new GameEntry
            {
                Name = info.Name,
                Kind = "roblox",
                RobloxPlaceId = info.PlaceId,
                RobloxUniverseId = info.UniverseId,
            };
            await SaveRobloxArtAsync(game, info);
            _data.Games.Add(game);
            _selected = game;
            Store.Save(_data);
            RenderAll();
        }

        private void ShowEditGame(GameEntry game)
        {
            var nameBox = new TextBox { Text = game.Name };
            var argsBox = new TextBox { Text = game.LaunchArgs ?? "" };
            var favBox = new CheckBox { Content = "Favorite", IsChecked = game.Favorite, Margin = new Thickness(0, 16, 0, 0) };
            var imageBox = new TextBox();
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle("Edit game"));
                panel.Children.Add(FieldLabel("Name"));
                panel.Children.Add(nameBox);
                if (game.Kind != "roblox")
                {
                    panel.Children.Add(FieldLabel("Launch arguments"));
                    panel.Children.Add(argsBox);
                }
                panel.Children.Add(FieldLabel("Your own thumbnail image (optional)"));
                var imageRow = new Grid();
                imageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                imageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                imageRow.Children.Add(imageBox);
                var browse = new Button { Content = "Browse", Margin = new Thickness(10, 0, 0, 0) };
                Grid.SetColumn(browse, 1);
                browse.Click += (s, ev) =>
                {
                    var dlg = new Microsoft.Win32.OpenFileDialog
                    {
                        Filter = "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg",
                        Title = "Pick a thumbnail",
                    };
                    if (dlg.ShowDialog() == true) imageBox.Text = dlg.FileName;
                };
                imageRow.Children.Add(browse);
                panel.Children.Add(imageRow);
                panel.Children.Add(favBox);
                panel.Children.Add(DialogButtons(
                    ("Cancel", false, () => CloseDialog(false)),
                    ("Save", true, () =>
                    {
                        if (!string.IsNullOrWhiteSpace(nameBox.Text))
                            game.Name = nameBox.Text.Trim();
                        game.LaunchArgs = argsBox.Text.Trim();
                        game.Favorite = favBox.IsChecked == true;
                        if (File.Exists(imageBox.Text.Trim()))
                        {
                            string dest = game.Id + "_custom" + Path.GetExtension(imageBox.Text.Trim());
                            try
                            {
                                Directory.CreateDirectory(Store.ArtDir);
                                File.Copy(imageBox.Text.Trim(),
                                    Path.Combine(Store.ArtDir, dest), true);
                                game.ArtCustom = dest;
                                game.ArtWide = dest;
                                game.ArtPortrait = dest;
                                game.ArtHero = dest;
                            }
                            catch { }
                        }
                        Store.Save(_data);
                        CloseDialog(true);
                        RenderAll();
                    })));
            });
        }

        private void EditRows_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle("Edit rows"));
                panel.Children.Add(DialogBody(
                    "Rename rows, delete rows you do not want, or make a new one. " +
                    "Add games to a row by right clicking the game."));
                var list = new StackPanel();
                panel.Children.Add(list);
                void Rebuild()
                {
                    list.Children.Clear();
                    foreach (var row in _data.Rows.ToList())
                    {
                        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        var nameBox = new TextBox { Text = row.Name };
                        grid.Children.Add(nameBox);
                        var save = new Button { Content = "Rename", Margin = new Thickness(8, 0, 0, 0) };
                        Grid.SetColumn(save, 1);
                        var captured = row;
                        save.Click += (s, ev) =>
                        {
                            string old = captured.Name;
                            string name = nameBox.Text.Trim();
                            if (string.IsNullOrEmpty(name)) return;
                            captured.Name = name;
                            if (_data.Settings.ExpandedRow == old)
                                _data.Settings.ExpandedRow = name;
                            Store.Save(_data);
                            RenderRail();
                            RenderExpanded();
                            ShowToast("Row renamed.");
                        };
                        grid.Children.Add(save);
                        var delete = new Button { Content = "Delete", Margin = new Thickness(8, 0, 0, 0) };
                        Grid.SetColumn(delete, 2);
                        delete.Click += (s, ev) =>
                        {
                            _data.Rows.Remove(captured);
                            if (_data.Settings.ExpandedRow == captured.Name)
                                _data.Settings.ExpandedRow = "";
                            Store.Save(_data);
                            RenderRail();
                            RenderExpanded();
                            Rebuild();
                        };
                        grid.Children.Add(delete);
                        list.Children.Add(grid);
                    }
                }
                Rebuild();
                var newName = new TextBox();
                panel.Children.Add(FieldLabel("New row name"));
                var newRow = new Grid();
                newRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                newRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                newRow.Children.Add(newName);
                var add = new Button { Content = "Add row", Margin = new Thickness(8, 0, 0, 0) };
                Grid.SetColumn(add, 1);
                add.Click += (s, ev) =>
                {
                    string name = newName.Text.Trim();
                    if (string.IsNullOrEmpty(name)) return;
                    _data.Rows.Add(new RowDef { Name = name });
                    newName.Text = "";
                    Store.Save(_data);
                    RenderRail();
                    Rebuild();
                };
                newRow.Children.Add(add);
                panel.Children.Add(newRow);
                panel.Children.Add(DialogButtons(("Done", true, (Action)(() => CloseDialog(true)))));
            });
        }


        private async Task RestoreLoginAsync()
        {
            try
            {
                if (_data.Settings.UseWatchbloxLogin)
                {
                    await TryWatchbloxLoginAsync(prompt: false);
                    return;
                }
                string cookie = Store.Unprotect(_data.Settings.EncryptedCookie);
                if (string.IsNullOrEmpty(cookie)) return;
                _roblox.SetCookie(cookie);
                var user = await _roblox.GetAuthenticatedUserAsync();
                _data.Settings.RobloxUsername = user.Username;
                _data.Settings.RobloxUserId = user.Id;
                Store.Save(_data);
            }
            catch
            {
                _roblox.ClearCookie();
            }
            UpdateMenuStatus();
        }

        private async Task<bool> TryWatchbloxLoginAsync(bool prompt)
        {
            try
            {
                string cookie = Store.ReadWatchbloxCookie();
                if (string.IsNullOrEmpty(cookie))
                {
                    if (prompt) ShowToast("No Watchblox login found on this PC.");
                    return false;
                }
                var probe = new RobloxService();
                probe.SetCookie(cookie);
                var user = await probe.GetAuthenticatedUserAsync();
                if (prompt)
                {
                    bool yes = await PromptAsync("Use your Watchblox login?",
                        "Found your Watchblox login as " + user.Username + ". " +
                        "Playdeck can use it to load your Roblox favorites, " +
                        "recently played games, and friends. It reads the login " +
                        "from Watchblox each time and never changes Watchblox.",
                        "Use it", "No thanks");
                    if (!yes)
                    {
                        _data.Settings.WatchbloxPromptDone = true;
                        Store.Save(_data);
                        return false;
                    }
                }
                _roblox.SetCookie(cookie);
                var me = await _roblox.GetAuthenticatedUserAsync();
                _data.Settings.UseWatchbloxLogin = true;
                _data.Settings.WatchbloxPromptDone = true;
                _data.Settings.RobloxUsername = me.Username;
                _data.Settings.RobloxUserId = me.Id;
                Store.Save(_data);
                UpdateMenuStatus();
                _friendsTimer.Start();
                await PullRobloxLibraryAsync();
                await RefreshFriendsAsync();
                return true;
            }
            catch (Exception ex)
            {
                if (prompt) ShowMessage("Watchblox login", "Could not use that login. " + ex.Message);
                return false;
            }
        }

        private async Task OfferWatchbloxLoginAsync()
        {
            if (_data.Settings.WatchbloxPromptDone) return;
            await TryWatchbloxLoginAsync(prompt: true);
        }

        private async void UseWatchblox_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            await TryWatchbloxLoginAsync(prompt: true);
        }

        private async void RobloxLogin_Click(object sender, RoutedEventArgs e)
        {
            MenuPanel.Visibility = Visibility.Collapsed;
            FriendsPanel.Visibility = Visibility.Collapsed;
            var window = new LoginWindow { Owner = this };
            if (window.ShowDialog() != true || string.IsNullOrEmpty(window.SessionCookie))
                return;
            try
            {
                _roblox.SetCookie(window.SessionCookie);
                var user = await _roblox.GetAuthenticatedUserAsync();
                _data.Settings.EncryptedCookie = Store.Protect(window.SessionCookie);
                _data.Settings.UseWatchbloxLogin = false;
                _data.Settings.RobloxUsername = user.Username;
                _data.Settings.RobloxUserId = user.Id;
                Store.Save(_data);
                UpdateMenuStatus();
                ShowToast("Logged in as " + user.Username);
                _friendsTimer.Start();
                await PullRobloxLibraryAsync();
                await RefreshFriendsAsync();
            }
            catch (Exception ex)
            {
                _roblox.ClearCookie();
                ShowMessage("Login failed", ex.Message);
            }
        }

        private void RobloxLogout_Click(object sender, RoutedEventArgs e)
        {
            _roblox.ClearCookie();
            _data.Settings.EncryptedCookie = "";
            _data.Settings.UseWatchbloxLogin = false;
            _data.Settings.RobloxUsername = "";
            _data.Settings.RobloxUserId = 0;
            Store.Save(_data);
            _friendsTimer.Stop();
            FriendsBadge.Visibility = Visibility.Collapsed;
            FriendsList.Children.Clear();
            UpdateMenuStatus();
            ShowToast("Logged out of Roblox.");
        }

        private async Task PullRobloxLibraryAsync()
        {
            if (!_roblox.IsLoggedIn || _roblox.CurrentUser == null) return;
            try
            {
                var favorites = await _roblox.GetFavoritesAsync(_roblox.CurrentUser.Id);
                var recent = await _roblox.GetRecentlyPlayedAsync();
                int added = 0;
                foreach (var info in favorites.Concat(recent))
                {
                    if (_data.Games.Any(g => g.Kind == "roblox"
                        && g.RobloxUniverseId == info.UniverseId)) continue;
                    var game = new GameEntry
                    {
                        Name = info.Name,
                        Kind = "roblox",
                        RobloxPlaceId = info.PlaceId,
                        RobloxUniverseId = info.UniverseId,
                    };
                    await SaveRobloxArtAsync(game, info);
                    _data.Games.Add(game);
                    added++;
                }
                Store.Save(_data);
                RenderAll();
                if (added > 0)
                    ShowToast("Added " + added + " Roblox " + (added == 1 ? "game." : "games."));
            }
            catch (Exception ex)
            {
                ShowToast("Could not load your Roblox games. " + ex.Message);
            }
        }

        private async Task RefreshFriendsAsync()
        {
            try
            {
                if (!_roblox.IsLoggedIn || _roblox.CurrentUser == null)
                {
                    FriendsStatus.Text = "Log in with Roblox to see your friends here.";
                    FriendsLoginButton.Visibility = Visibility.Visible;
                    FriendsBadge.Visibility = Visibility.Collapsed;
                    return;
                }
                FriendsLoginButton.Visibility = Visibility.Collapsed;
                var friends = await _roblox.GetFriendsAsync(_roblox.CurrentUser.Id);
                _friends = friends;
                if (_selected != null) RenderHeroFriends(_selected);
                int online = friends.Count(f => f.PresenceType > 0);
                FriendsBadgeText.Text = online.ToString();
                FriendsBadge.Visibility = online > 0 ? Visibility.Visible : Visibility.Collapsed;
                FriendsStatus.Text = online > 0
                    ? online + (online == 1 ? " friend online" : " friends online")
                    : "No friends online right now.";
                FriendsList.Children.Clear();
                foreach (var friend in friends.Take(60))
                    FriendsList.Children.Add(FriendRow(friend));
            }
            catch (Exception ex)
            {
                FriendsStatus.Text = "Could not load friends. " + ex.Message;
            }
        }

        private Border FriendRow(RobloxFriend friend)
        {
            var row = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 14, 14, 14),
                Margin = new Thickness(0, 0, 0, 8),
            };
            row.MouseEnter += (s, e) => row.Background =
                AccentBrush(0x2E);
            row.MouseLeave += (s, e) => row.Background = Brushes.Transparent;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatar = new Grid { Width = 48, Height = 48 };
            avatar.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x47, 0x5E)),
                CornerRadius = new CornerRadius(4),
                Child = new TextBlock
                {
                    Text = string.IsNullOrEmpty(friend.DisplayName)
                        ? "?" : friend.DisplayName.Substring(0, 1).ToUpperInvariant(),
                    FontSize = 19,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
            if (!string.IsNullOrEmpty(friend.AvatarUrl))
            {
                try
                {
                    avatar.Children.Add(new Image
                    {
                        Source = new BitmapImage(new Uri(friend.AvatarUrl)),
                        Stretch = Stretch.UniformToFill,
                    });
                }
                catch { }
            }
            grid.Children.Add(avatar);

            string status = friend.PresenceType == 2
                ? "In " + (string.IsNullOrEmpty(friend.LastLocation) ? "a game" : friend.LastLocation)
                : friend.PresenceType == 3 ? "In Studio"
                : friend.PresenceType == 1 ? "Online" : "Offline";
            var text = new StackPanel
            {
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(friend.DisplayName) ? friend.Username : friend.DisplayName,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            text.Children.Add(new TextBlock
            {
                Text = status,
                FontSize = 15,
                Foreground = friend.PresenceType > 0
                    ? new SolidColorBrush(Color.FromRgb(0xA4, 0xD0, 0x07))
                    : new SolidColorBrush(Color.FromRgb(0x8F, 0x98, 0xA3)),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            if (friend.PresenceType == 2 && friend.PlaceId > 0)
            {
                var join = new Button
                {
                    Content = "Join",
                    Padding = new Thickness(14, 6, 14, 6),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                join.Click += (s, e) => LaunchRobloxPlace(friend.PlaceId, friend.GameId);
                Grid.SetColumn(join, 2);
                grid.Children.Add(join);
            }
            row.Child = grid;
            return row;
        }

        private void UpdateMenuStatus()
        {
            int count = _data.Games.Count;
            string login = _roblox.IsLoggedIn && _roblox.CurrentUser != null
                ? "Logged in as " + _roblox.CurrentUser.Username
                    + (_data.Settings.UseWatchbloxLogin ? " through Watchblox." : ".")
                : "Not logged in to Roblox.";
            MenuStatus.Text = "v" + Updater.CurrentVersion + ". " + count
                + (count == 1 ? " game. " : " games. ") + login;
            MenuRobloxButton.Visibility = _roblox.IsLoggedIn
                ? Visibility.Collapsed : Visibility.Visible;
            MenuRobloxLogoutButton.Visibility = _roblox.IsLoggedIn
                ? Visibility.Visible : Visibility.Collapsed;
            MenuWatchbloxButton.Visibility = !_roblox.IsLoggedIn && Store.WatchbloxInstalled()
                ? Visibility.Visible : Visibility.Collapsed;
            if (!_roblox.IsLoggedIn)
            {
                FriendsStatus.Text = "Log in with Roblox to see your friends here.";
                FriendsLoginButton.Visibility = Visibility.Visible;
            }
        }


        private void ApplySettings()
        {
            var st = _data.Settings;
            ApplyAccent();
            UpdateClock();
            BgDim.Opacity = st.BackgroundDim == "Low" ? 0.55 : 1;
            BgDimExtra.Opacity = st.BackgroundDim == "High" ? 0.22 : 0;
            if (!st.ShowMusic) MusicPanel.Visibility = Visibility.Collapsed;
            if (!st.ShowMusic || !st.ShowLyrics)
                LyricsPanel.Visibility = Visibility.Collapsed;
            else _ = _media.RefreshAsync();
            RailPanel.Visibility = _data.Games.Count == 0 || !st.ShowRail
                ? Visibility.Collapsed : Visibility.Visible;
            if (!st.ShowRail)
            {
                ExpandedPanel.Visibility = Visibility.Collapsed;
                LayoutScene(false);
            }
            VitalsText.Visibility = st.ShowVitals
                ? Visibility.Visible : Visibility.Collapsed;
            if (st.ShowVitals)
            {
                if (!_vitalsWired)
                {
                    _vitalsWired = true;
                    _vitalsTimer.Interval = TimeSpan.FromSeconds(2);
                    _vitalsTimer.Tick += (s, e) => UpdateVitals();
                }
                UpdateVitals();
                if (IsActive) _vitalsTimer.Start();
            }
            if (!st.ShowVitals) _vitalsTimer.Stop();
        }

        private void SaveSettings()
        {
            Store.Save(_data);
            ApplySettings();
            RenderSettings();
        }

        private string OnOff(bool value) => value ? "On" : "Off";

        private string Cycle(string current, params string[] options)
        {
            int i = Array.IndexOf(options, current);
            return options[(i + 1) % options.Length];
        }

        private void RenderSettings()
        {
            var st = _data.Settings;
            SettingsList.Children.Clear();
            SettingsList.Children.Add(SettingRow("Intro animation",
                OnOff(st.IntroOnLaunch),
                () => { st.IntroOnLaunch = !st.IntroOnLaunch; SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Check for updates on launch",
                OnOff(st.CheckUpdatesOnLaunch),
                () => { st.CheckUpdatesOnLaunch = !st.CheckUpdatesOnLaunch; SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Music player",
                OnOff(st.ShowMusic),
                () => { st.ShowMusic = !st.ShowMusic; SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Lyrics",
                OnOff(st.ShowLyrics),
                () => { st.ShowLyrics = !st.ShowLyrics; SaveSettings(); ApplySettings(); }));
            SettingsList.Children.Add(SettingRow("Rows rail",
                OnOff(st.ShowRail),
                () => { st.ShowRail = !st.ShowRail; SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Clock",
                st.Clock24 ? "24-hour" : "12-hour",
                () => { st.Clock24 = !st.Clock24; SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Background dim",
                st.BackgroundDim,
                () => { st.BackgroundDim = Cycle(st.BackgroundDim, "Low", "Medium", "High"); SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Tile size",
                st.TileSize,
                () => { st.TileSize = Cycle(st.TileSize, "Small", "Medium", "Large"); SaveSettings(); RenderCapsules(); }));
            SettingsList.Children.Add(SettingRow("Start with Windows",
                OnOff(st.StartWithWindows),
                () => { st.StartWithWindows = !st.StartWithWindows; SetStartWithWindows(st.StartWithWindows); SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Keep awake while downloading",
                OnOff(st.KeepAwakeWhileDownloading),
                () =>
                {
                    st.KeepAwakeWhileDownloading =
                        !st.KeepAwakeWhileDownloading;
                    SaveSettings();
                    CheckDownloads();
                }));
            SettingsList.Children.Add(SettingRow("When a game launches",
                st.OnGameLaunch,
                () => { st.OnGameLaunch = Cycle(st.OnGameLaunch, "Stay open", "Minimize", "Close Playdeck"); SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Vitals corner",
                OnOff(st.ShowVitals),
                () => { st.ShowVitals = !st.ShowVitals; SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Accent color",
                st.AccentColor,
                () => { st.AccentColor = Cycle(st.AccentColor,
                    "Purple", "Pink", "Blue", "Teal", "Red"); SaveSettings(); }));
            SettingsList.Children.Add(SettingRow("Sort games",
                st.SortOrder,
                () =>
                {
                    st.SortOrder = Cycle(st.SortOrder,
                        "Recent", "Most played", "A to Z");
                    _stripOffset = 0;
                    SaveSettings();
                    RenderAll();
                }));
            int hidden = _data.Games.Count(g => g.Hidden);
            SettingsList.Children.Add(SettingRow("Hidden games",
                hidden == 0 ? "None" : hidden.ToString(),
                () => ShowHiddenGames()));
        }

        private void ShowHiddenGames()
        {
            var hidden = _data.Games.Where(g => g.Hidden)
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle("Hidden games"));
                if (hidden.Count == 0)
                    panel.Children.Add(DialogBody(
                        "Nothing is hidden. Right click a game and pick Hide game."));
                foreach (var game in hidden)
                {
                    var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
                    row.ColumnDefinitions.Add(new ColumnDefinition
                        { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition
                        { Width = GridLength.Auto });
                    row.Children.Add(new TextBlock
                    {
                        Text = game.Name,
                        FontSize = 18,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                    var unhide = new Button
                    {
                        Content = "Unhide",
                        Padding = new Thickness(16, 7, 16, 7),
                    };
                    var captured = game;
                    unhide.Click += (s, e) =>
                    {
                        captured.Hidden = false;
                        Store.Save(_data);
                        RenderAll();
                        RenderSettings();
                        ShowHiddenGames();
                    };
                    Grid.SetColumn(unhide, 1);
                    row.Children.Add(unhide);
                    panel.Children.Add(row);
                }
                panel.Children.Add(DialogButtons(
                    ("Done", true, (Action)(() => CloseDialog(true)))));
            });
        }

        private Button SettingRow(string label, string value, Action change)
        {
            var grid = new Grid { Width = 560 };
            grid.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition
                { Width = GridLength.Auto });
            grid.Children.Add(new TextBlock { Text = label });
            var val = new TextBlock
            {
                Text = value,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xAE)),
            };
            Grid.SetColumn(val, 1);
            grid.Children.Add(val);
            var button = new Button
            {
                Content = grid,
                Style = (Style)FindResource("SceneMenuButton"),
                FontSize = 25,
                Padding = new Thickness(18, 10, 18, 10),
            };
            button.Click += (s, e) => change();
            return button;
        }

        private void SetStartWithWindows(bool on)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    "Software\\Microsoft\\Windows\\CurrentVersion\\Run", true);
                if (key == null) return;
                if (on)
                    key.SetValue("Playdeck", "\"" + Environment.ProcessPath + "\"");
                else
                    key.DeleteValue("Playdeck", false);
            }
            catch { }
        }

        private void AfterLaunch()
        {
            if (_data.Settings.OnGameLaunch == "Minimize")
                WindowState = WindowState.Minimized;
            else if (_data.Settings.OnGameLaunch == "Close Playdeck")
                Close();
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemTimes(out long idle, out long kernel,
            out long user);

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        private void UpdateVitals()
        {
            try
            {
                double cpu = 0;
                if (GetSystemTimes(out long idle, out long kernel, out long user))
                {
                    long total = (kernel - _cpuKernel) + (user - _cpuUser);
                    if (_cpuKernel != 0 && total > 0)
                        cpu = 100.0 * (1 - (double)(idle - _cpuIdle) / total);
                    _cpuIdle = idle; _cpuKernel = kernel; _cpuUser = user;
                }
                var mem = new MemoryStatus
                    { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                uint ram = GlobalMemoryStatusEx(ref mem) ? mem.MemoryLoad : 0;
                string gpu = GpuUtilization();
                VitalsText.Inlines.Clear();
                VitalsText.Inlines.Add(new Run(
                    "CPU " + Math.Round(Math.Clamp(cpu, 0, 100))
                    + "%   " + gpu + "   RAM " + ram + "%"));
                string disk = DiskWarning();
                if (!string.IsNullOrEmpty(disk))
                    VitalsText.Inlines.Add(new Run("   " + disk)
                    {
                        Foreground = new SolidColorBrush(
                            Color.FromRgb(0xF5, 0xB0, 0x4C)),
                    });
            }
            catch { }
        }

        // Only shows when a drive that holds games, or the system
        // drive, is under 10% free or under 25 GB free. Checked at
        // most once a minute, the rest of vitals runs every 2s.
        private string DiskWarning()
        {
            if ((DateTime.UtcNow - _diskCheckedAt).TotalSeconds < 60)
                return _diskWarning;
            _diskCheckedAt = DateTime.UtcNow;
            _diskWarning = "";
            try
            {
                var roots = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);
                void AddRoot(string path)
                {
                    try
                    {
                        string root = Path.GetPathRoot(path ?? "");
                        if (!string.IsNullOrEmpty(root)) roots.Add(root);
                    }
                    catch { }
                }
                AddRoot(Environment.SystemDirectory);
                foreach (var game in _data.Games) AddRoot(game.ExePath);
                foreach (string lib in Scanner.SteamLibraryFolders())
                    AddRoot(lib);
                string worstRoot = "";
                long worstFree = long.MaxValue;
                foreach (string root in roots)
                {
                    try
                    {
                        var drive = new DriveInfo(root);
                        if (!drive.IsReady
                            || drive.DriveType != DriveType.Fixed)
                            continue;
                        long free = drive.AvailableFreeSpace;
                        long total = drive.TotalSize;
                        bool low = free < 25L * 1024 * 1024 * 1024
                            || (total > 0 && free < total / 10);
                        if (low && free < worstFree)
                        {
                            worstFree = free;
                            worstRoot = root;
                        }
                    }
                    catch { }
                }
                if (!string.IsNullOrEmpty(worstRoot))
                {
                    string letter = worstRoot.TrimEnd('\\', '/');
                    double gb = worstFree / 1073741824.0;
                    _diskWarning = "DISK " + letter + " "
                        + (gb >= 1
                            ? Math.Round(gb) + " GB free"
                            : Math.Round(worstFree / 1048576.0)
                                + " MB free");
                }
            }
            catch { _diskWarning = ""; }
            return _diskWarning;
        }

        // GPU use from the Windows GPU Engine counters, matched to
        // the discrete card when there is one. Integrated only counts
        // when the machine has nothing else.
        private string GpuUtilization()
        {
            try
            {
                if (!_gpuChecked)
                {
                    _gpuChecked = true;
                    _gpuLuidKey = PickGpuLuidKey();
                }
                if (string.IsNullOrEmpty(_gpuLuidKey)) return "GPU --";
                if ((DateTime.UtcNow - _gpuCountersAt).TotalSeconds > 30)
                    RefreshGpuCounters();
                if (_gpuCounters.Count == 0) return "GPU --";
                var byEngine = new Dictionary<string, double>();
                foreach (var pair in _gpuCounters)
                {
                    double value;
                    try { value = pair.Value.NextValue(); }
                    catch { continue; }
                    string engine = pair.Key.Substring(
                        pair.Key.LastIndexOf("engtype_", StringComparison.Ordinal));
                    byEngine.TryGetValue(engine, out double had);
                    byEngine[engine] = had + value;
                }
                if (byEngine.Count == 0) return "GPU --";
                double busiest = byEngine.Values.Max();
                return "GPU " + Math.Round(Math.Clamp(busiest, 0, 100)) + "%";
            }
            catch { return "GPU --"; }
        }

        private void RefreshGpuCounters()
        {
            _gpuCountersAt = DateTime.UtcNow;
            try
            {
                var category = new PerformanceCounterCategory("GPU Engine");
                var names = category.GetInstanceNames()
                    .Where(n => n.IndexOf(_gpuLuidKey,
                        StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
                foreach (string stale in _gpuCounters.Keys
                    .Where(k => !names.Contains(k)).ToList())
                {
                    _gpuCounters[stale].Dispose();
                    _gpuCounters.Remove(stale);
                }
                foreach (string name in names)
                {
                    if (_gpuCounters.ContainsKey(name)) continue;
                    var counter = new PerformanceCounter(
                        "GPU Engine", "Utilization Percentage", name, true);
                    counter.NextValue(); // first read primes it
                    _gpuCounters[name] = counter;
                }
            }
            catch { }
        }

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(
            ref Guid riid, out IntPtr factory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiAdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public int LuidLow;
            public int LuidHigh;
            public uint Flags;
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDxgiAdapter1
        {
            // IUnknown is implicit. IDXGIObject, then IDXGIAdapter.
            void SetPrivateData(ref Guid name, uint size, IntPtr data);
            void SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            void GetPrivateData(ref Guid name, ref uint size, IntPtr data);
            void GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
            void GetDesc(IntPtr desc);
            [PreserveSig] int CheckInterfaceSupport(ref Guid riid, out long version);
            [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
        }

        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDxgiFactory1
        {
            void SetPrivateData(ref Guid name, uint size, IntPtr data);
            void SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            void GetPrivateData(ref Guid name, ref uint size, IntPtr data);
            void GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int EnumAdapters(uint index, out IntPtr adapter);
            void MakeWindowAssociation(IntPtr handle, uint flags);
            void GetWindowAssociation(out IntPtr handle);
            void CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
            void CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
            [PreserveSig] int EnumAdapters1(uint index, out IDxgiAdapter1 adapter);
            [PreserveSig] int IsCurrent();
        }

        private string PickGpuLuidKey()
        {
            IntPtr factoryPtr = IntPtr.Zero;
            try
            {
                var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
                if (CreateDXGIFactory1(ref iid, out factoryPtr) != 0
                    || factoryPtr == IntPtr.Zero)
                    return "";
                var factory = (IDxgiFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
                DxgiAdapterDesc1? discrete = null;
                DxgiAdapterDesc1? fallback = null;
                for (uint i = 0; ; i++)
                {
                    if (factory.EnumAdapters1(i, out var adapter) != 0
                        || adapter == null)
                        break;
                    try
                    {
                        if (adapter.GetDesc1(out var desc) != 0) continue;
                        if (desc.VendorId == 0x1414) continue; // basic render
                        if ((desc.Flags & 2) != 0) continue; // software
                        ulong vram = desc.DedicatedVideoMemory.ToUInt64();
                        if (vram >= 512UL * 1024 * 1024)
                        {
                            if (discrete == null || vram
                                > discrete.Value.DedicatedVideoMemory.ToUInt64())
                                discrete = desc;
                        }
                        else if (fallback == null)
                        {
                            fallback = desc;
                        }
                    }
                    finally { Marshal.ReleaseComObject(adapter); }
                }
                var pick = discrete ?? fallback;
                if (pick == null) return "";
                return "luid_0x" + pick.Value.LuidHigh.ToString("X8")
                    + "_0x" + pick.Value.LuidLow.ToString("X8");
            }
            catch { return ""; }
            finally
            {
                if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            }
        }

        private void CopyLink(string link)
        {
            try
            {
                Clipboard.SetText(link);
                ShowToast("Link copied.");
            }
            catch { ShowToast("Could not copy the link."); }
        }

        private string _serverSort = "Emptiest";

        private void ShowServers(GameEntry game)
        {
            ShowDialog(panel =>
            {
                panel.Children.Add(DialogTitle(game.Name + " servers"));
                var sortRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 0, 0, 16),
                };
                foreach (string sort in new[]
                    { "Emptiest", "Fullest", "Lowest ping" })
                {
                    var captured = sort;
                    var button = new Button
                    {
                        Content = sort,
                        Padding = new Thickness(16, 8, 16, 8),
                        Margin = new Thickness(0, 0, 10, 0),
                    };
                    if (sort == _serverSort)
                        button.Style = (Style)FindResource("AccentButton");
                    button.Click += (s2, e2) =>
                    {
                        _serverSort = captured;
                        ShowServers(game);
                    };
                    sortRow.Children.Add(button);
                }
                var refresh = new Button
                {
                    Content = "Refresh",
                    Padding = new Thickness(16, 8, 16, 8),
                };
                refresh.Click += (s2, e2) => ShowServers(game);
                sortRow.Children.Add(refresh);
                panel.Children.Add(sortRow);
                var status = DialogBody("Loading servers...");
                panel.Children.Add(status);
                var list = new StackPanel();
                panel.Children.Add(list);
                panel.Children.Add(DialogButtons(
                    ("Close", false, (Action)(() => CloseDialog(false)))));
                _ = LoadServersAsync(game, status, list);
            });
        }

        private async Task LoadServersAsync(GameEntry game,
            TextBlock status, StackPanel list)
        {
            try
            {
                int sortOrder = _serverSort == "Emptiest" ? 1 : 2;
                var servers = await GameInfo.ServersAsync(
                    game.RobloxPlaceId, sortOrder, CancellationToken.None);
                if (_serverSort == "Lowest ping")
                    servers = servers
                        .OrderBy(sv => sv.Ping < 0 ? double.MaxValue : sv.Ping)
                        .ToList();
                if (DialogOverlay.Visibility != Visibility.Visible) return;
                if (servers.Count == 0)
                {
                    status.Text = "No public servers right now.";
                    return;
                }
                status.Text = servers.Count + " public servers. "
                    + "Pick one to join it.";
                foreach (var server in servers.Take(30))
                {
                    var captured = server;
                    string label = server.Playing + " / " + server.MaxPlayers
                        + " players"
                        + (server.Ping >= 0
                            ? "   ·   " + Math.Round(server.Ping) + " ms ping"
                            : "")
                        + (server.MaxPlayers > 0
                            && server.Playing >= server.MaxPlayers
                            ? "   ·   full" : "");
                    var button = new Button
                    {
                        Content = label,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(18, 12, 18, 12),
                        Margin = new Thickness(0, 0, 0, 8),
                        FontSize = 17,
                    };
                    button.Click += (s2, e2) =>
                    {
                        CloseDialog(false);
                        LaunchRobloxPlace(game.RobloxPlaceId, captured.Id);
                    };
                    list.Children.Add(button);
                }
                var items = new List<Button>();
                CollectButtons(DialogContent, items);
                items.FirstOrDefault()?.Focus();
            }
            catch
            {
                status.Text = "Could not load servers. "
                    + "Check your connection and refresh.";
            }
        }

        // Keep the PC awake only while a download is actually
        // moving. Checked once a minute, tray included, because
        // downloads run in the background. Cheap file reads.
        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);

        private void CheckDownloads()
        {
            try
            {
                bool active = _data.Settings.KeepAwakeWhileDownloading
                    && Scanner.DownloadActive();
                if (active && !_keepAwakeHeld)
                {
                    // ES_CONTINUOUS | ES_SYSTEM_REQUIRED
                    SetThreadExecutionState(0x80000000 | 0x00000001);
                    _keepAwakeHeld = true;
                }
                else if (!active && _keepAwakeHeld)
                {
                    ReleaseKeepAwake();
                }
            }
            catch { }
        }

        private void ReleaseKeepAwake()
        {
            if (!_keepAwakeHeld) return;
            _keepAwakeHeld = false;
            try { SetThreadExecutionState(0x80000000); }
            catch { }
        }

        private void UpdateMusic(NowPlaying info)
        {
            if (!_data.Settings.ShowMusic || info == null
                || string.IsNullOrEmpty(info.Title))
            {
                MusicPanel.Visibility = Visibility.Collapsed;
                LyricsPanel.Visibility = Visibility.Collapsed;
                StopEq();
                return;
            }
            MusicPanel.Visibility = Visibility.Visible;
            _musicDuration = info.DurationSeconds;
            _musicPosition = info.PositionSeconds;
            _musicPositionAt = DateTime.UtcNow;
            _musicPlaying = info.IsPlaying;
            _musicCanSeek = info.CanSeek;
            string key = info.Title + "|" + info.Artist + "|"
                + (info.Thumbnail?.Length ?? 0);
            if (key != _musicKey)
            {
                _musicKey = key;
                _ = LoadLyricsAsync(info);
                MusicTitle.Text = info.Title;
                MusicArtist.Text = info.Artist;
                ResetMarquee(MusicTitle);
                ResetMarquee(MusicArtist);
                if (info.Thumbnail != null && info.Thumbnail.Length > 0)
                {
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.DecodePixelWidth = 160;
                        bmp.StreamSource = new MemoryStream(info.Thumbnail);
                        bmp.EndInit();
                        bmp.Freeze();
                        MusicArtBrush.ImageSource = bmp;
                        // Tiny copy stretched back up reads as blur.
                        var small = new TransformedBitmap(bmp,
                            new ScaleTransform(0.08, 0.08));
                        small.Freeze();
                        MusicBackdrop.Source = small;
                    }
                    catch { }
                }
                else
                {
                    MusicArtBrush.ImageSource = null;
                    MusicBackdrop.Source = null;
                }
            }
            MusicPlayPauseIcon.Data = Geometry.Parse(info.IsPlaying
                ? "M5,3 H10 V21 H5 Z M14,3 H19 V21 H14 Z"
                : "M7,3 L20,12 L7,21 Z");
            double fraction = info.DurationSeconds > 0
                ? Math.Clamp(info.PositionSeconds / info.DurationSeconds, 0, 1) : 0;
            double track = MusicProgressTrack.ActualWidth > 10
                ? MusicProgressTrack.ActualWidth : 234;
            MusicProgress.Width = track * fraction;
            MusicElapsed.Text = FormatTime(info.PositionSeconds);
            MusicTotal.Text = info.DurationSeconds > 0
                ? FormatTime(info.DurationSeconds) : "";
            if (info.IsPlaying && IsActive
                && MusicPanel.Visibility == Visibility.Visible)
                _eq.Ensure(info.SourceAppId);
            else StopEq();
        }

        private async Task LoadLyricsAsync(NowPlaying info)
        {
            string key = info.Artist + "|" + info.Title;
            _lyricsKey = key;
            _lyrics = new List<LyricLine>();
            _lyricIndex = -2;
            LyricsPanel.Visibility = Visibility.Collapsed;
            if (!_data.Settings.ShowLyrics) return;
            var lines = await LyricsService.GetAsync(
                info.Title, info.Artist, info.Album, info.DurationSeconds);
            if (_lyricsKey != key) return;
            _lyrics = lines;
            _lyricIndex = -2;
            UpdateLyrics();
        }

        private void UpdateLyrics()
        {
            bool expanded = ExpandedPanel.Visibility == Visibility.Visible;
            if (!_data.Settings.ShowLyrics || _lyrics.Count == 0
                || MusicPanel.Visibility != Visibility.Visible || expanded
                || !IsActive)
            {
                if (expanded || _lyrics.Count == 0
                    || !_data.Settings.ShowLyrics)
                    LyricsPanel.Visibility = Visibility.Collapsed;
                return;
            }
            double pos = _musicPosition + (_musicPlaying
                ? (DateTime.UtcNow - _musicPositionAt).TotalSeconds : 0);
            int index = -1;
            for (int i = 0; i < _lyrics.Count; i++)
            {
                if (_lyrics[i].Time <= pos) index = i;
                else break;
            }
            if (index != _lyricIndex
                || LyricsPanel.Visibility != Visibility.Visible)
            {
                _lyricIndex = index;
                string current = index >= 0 ? _lyrics[index].Text : "";
                string next = "";
                for (int i = index + 1; i < _lyrics.Count; i++)
                {
                    if (!string.IsNullOrEmpty(_lyrics[i].Text))
                    {
                        next = _lyrics[i].Text;
                        break;
                    }
                }
                if (string.IsNullOrEmpty(current)
                    && string.IsNullOrEmpty(next))
                {
                    LyricsPanel.Visibility = Visibility.Collapsed;
                    return;
                }
                BuildLyricRuns(index);
                LyricNext.Text = next;
                LyricsPanel.Visibility = Visibility.Visible;
                LyricsPanel.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.35, 1,
                        TimeSpan.FromMilliseconds(220)));
            }
            PaintKaraoke(pos);
        }

        // Split the current line into one Run per word so the fill can
        // sweep across it. Word times come from <mm:ss.xx> tags when the
        // LRC has them, otherwise they are estimated from word lengths.
        private void BuildLyricRuns(int index)
        {
            LyricCurrent.Inlines.Clear();
            _lyricRuns.Clear();
            _lyricWordStarts.Clear();
            _lyricWordEnds.Clear();
            if (index < 0) return;
            var line = _lyrics[index];
            double lineEnd = LineEnd(index);

            var texts = new List<string>();
            if (line.Words != null && line.Words.Count > 0)
            {
                for (int i = 0; i < line.Words.Count; i++)
                {
                    texts.Add(line.Words[i].Text);
                    _lyricWordStarts.Add(line.Words[i].Time);
                    _lyricWordEnds.Add(i + 1 < line.Words.Count
                        ? line.Words[i + 1].Time : lineEnd);
                }
            }
            else
            {
                foreach (string word in line.Text.Split(' '))
                    if (word.Length > 0) texts.Add(word + " ");
                if (texts.Count > 0)
                    texts[texts.Count - 1] =
                        texts[texts.Count - 1].TrimEnd();
                // A long gap usually means the singing stops early, so
                // cap the fill instead of crawling to the next line.
                double span = Math.Min(lineEnd - line.Time,
                    Math.Max(1.5, line.Text.Length * 0.09));
                double totalWeight = 0;
                foreach (string t in texts)
                    totalWeight += t.Trim().Length + 2;
                double at = line.Time;
                foreach (string t in texts)
                {
                    double length = span * (t.Trim().Length + 2)
                        / Math.Max(1, totalWeight);
                    _lyricWordStarts.Add(at);
                    _lyricWordEnds.Add(at + length);
                    at += length;
                }
            }

            foreach (string text in texts)
            {
                var run = new Run(text) { Foreground = Brushes.White };
                _lyricRuns.Add(run);
                LyricCurrent.Inlines.Add(run);
            }
        }

        private double LineEnd(int index)
        {
            for (int i = index + 1; i < _lyrics.Count; i++)
                if (_lyrics[i].Time > _lyrics[index].Time)
                    return _lyrics[i].Time;
            return _musicDuration > _lyrics[index].Time
                ? _musicDuration : _lyrics[index].Time + 4;
        }

        private void PaintKaraoke(double pos)
        {
            if (_lyricRuns.Count == 0) return;
            Color accent = AccentValue();
            if (_karaokeBrush == null || _karaokeColor != accent)
            {
                _karaokeColor = accent;
                _karaokeBrush = new SolidColorBrush(accent);
            }
            for (int i = 0; i < _lyricRuns.Count; i++)
            {
                double start = _lyricWordStarts[i];
                double end = Math.Max(start + 0.05, _lyricWordEnds[i]);
                double fraction = Math.Clamp(
                    (pos - start) / (end - start), 0, 1);
                if (fraction >= 1)
                    _lyricRuns[i].Foreground = _karaokeBrush;
                else if (fraction <= 0)
                    _lyricRuns[i].Foreground = Brushes.White;
                else
                {
                    // Hard stop partway through the word being sung.
                    var fill = new LinearGradientBrush
                    {
                        StartPoint = new Point(0, 0),
                        EndPoint = new Point(1, 0),
                    };
                    fill.GradientStops.Add(
                        new GradientStop(accent, 0));
                    fill.GradientStops.Add(
                        new GradientStop(accent, fraction));
                    fill.GradientStops.Add(
                        new GradientStop(Colors.White, fraction));
                    fill.GradientStops.Add(
                        new GradientStop(Colors.White, 1));
                    _lyricRuns[i].Foreground = fill;
                }
            }
        }

        private static string FormatTime(double seconds)
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
            return t.TotalHours >= 1
                ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
        }

        private void SetEqLevels(float[] levels)
        {
            var bars = new[] { Eq1, Eq2, Eq3, Eq4, Eq5, Eq6 };
            for (int i = 0; i < bars.Length; i++)
            {
                if (!(bars[i].RenderTransform is ScaleTransform scale))
                {
                    scale = new ScaleTransform(1, 0.08);
                    bars[i].RenderTransform = scale;
                    bars[i].RenderTransformOrigin = new Point(0.5, 1);
                }
                double level = i < levels.Length ? levels[i] : 0;
                scale.ScaleY = 0.08 + Math.Clamp(level, 0, 1) * 0.92;
            }
        }

        private void StopEq()
        {
            _eq.Stop();
            SetEqLevels(new float[6]);
        }

        private void ResetMarquee(TextBlock text)
        {
            text.RenderTransform = new TranslateTransform();
        }

        private void MarqueeHover(TextBlock text, Canvas clip)
        {
            text.Measure(new Size(double.PositiveInfinity,
                double.PositiveInfinity));
            double overflow = text.DesiredSize.Width - clip.ActualWidth;
            if (overflow <= 4) return;
            var move = new TranslateTransform();
            text.RenderTransform = move;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, -overflow - 8,
                    TimeSpan.FromSeconds(Math.Max(1.2, overflow / 45)))
                {
                    BeginTime = TimeSpan.FromSeconds(0.35),
                    EasingFunction = new SineEase
                        { EasingMode = EasingMode.EaseInOut },
                });
        }

        private void MusicTitle_MouseEnter(object sender, MouseEventArgs e)
            => MarqueeHover(MusicTitle, MusicTitleClip);

        private void MusicTitle_MouseLeave(object sender, MouseEventArgs e)
            => ResetMarquee(MusicTitle);

        private void MusicArtist_MouseEnter(object sender, MouseEventArgs e)
            => MarqueeHover(MusicArtist, MusicArtistClip);

        private void MusicArtist_MouseLeave(object sender, MouseEventArgs e)
            => ResetMarquee(MusicArtist);

        private void MusicControl_MouseEnter(object sender, MouseEventArgs e)
        {
            if (sender is Button button
                && button.Content is System.Windows.Shapes.Path path)
                path.Fill = AccentBrush();
        }

        private void MusicControl_MouseLeave(object sender, MouseEventArgs e)
        {
            if (sender is Button button
                && button.Content is System.Windows.Shapes.Path path)
                path.Fill = Brushes.White;
        }

        private async void MusicProgress_Click(object sender,
            MouseButtonEventArgs e)
        {
            if (!_musicCanSeek || _musicDuration <= 0) return;
            double width = MusicProgressTrack.ActualWidth;
            if (width <= 0) return;
            double fraction = Math.Clamp(
                e.GetPosition(MusicProgressTrack).X / width, 0, 1);
            MusicProgress.Width = width * fraction;
            MusicElapsed.Text = FormatTime(_musicDuration * fraction);
            await _media.SeekAsync(_musicDuration * fraction);
            await _media.RefreshAsync();
        }

        private async void MusicPrev_Click(object sender, RoutedEventArgs e)
            => await _media.PreviousAsync();

        private async void MusicPlayPause_Click(object sender, RoutedEventArgs e)
            => await _media.PlayPauseAsync();

        private async void MusicNext_Click(object sender, RoutedEventArgs e)
            => await _media.NextAsync();


        [StructLayout(LayoutKind.Sequential)]
        private struct XInputGamepad
        {
            public ushort Buttons;
            public byte LeftTrigger;
            public byte RightTrigger;
            public short ThumbLX;
            public short ThumbLY;
            public short ThumbRX;
            public short ThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XInputState
        {
            public uint PacketNumber;
            public XInputGamepad Gamepad;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern int XInputGetState(int userIndex, out XInputState state);

        private ushort _lastButtons;
        private string _padDir = "";
        private DateTime _padDirSince = DateTime.MinValue;
        private DateTime _padDirLast = DateTime.MinValue;

        private void ActivateButton(Button button)
        {
            button?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        private void PadMoveFocus(List<Button> items, int dir)
        {
            if (items.Count == 0) return;
            int i = items.FindIndex(b => b.IsKeyboardFocused);
            i = i < 0 ? 0 : (i + dir + items.Count) % items.Count;
            items[i].Focus();
            items[i].BringIntoView();
        }

        // Full pad navigation. D-pad and left stick move, A confirms,
        // B backs out, bumpers page the row, X search, Y friends,
        // Start menu, Back settings.
        private void StartGamepadPolling()
        {
            _padTimer = new DispatcherTimer
                { Interval = TimeSpan.FromMilliseconds(50) };
            _padTimer.Tick += (s, e) =>
            {
                try
                {
                    if (XInputGetState(0, out var state) != 0)
                    {
                        _lastButtons = 0;
                        _padDir = "";
                        return;
                    }
                    ushort buttons = state.Gamepad.Buttons;
                    ushort pressed = (ushort)(buttons & ~_lastButtons);
                    _lastButtons = buttons;
                    if (!_introDone)
                    {
                        if (pressed != 0) EndIntro();
                        return;
                    }
                    const ushort Up = 0x0001, Down = 0x0002;
                    const ushort Left = 0x0004, Right = 0x0008;
                    const ushort Start = 0x0010, Back = 0x0020;
                    const ushort LB = 0x0100, RB = 0x0200;
                    const ushort A = 0x1000, B = 0x2000;
                    const ushort X = 0x4000, Y = 0x8000;

                    // Direction with hold-to-repeat.
                    string dir = "";
                    if ((buttons & Left) != 0 || state.Gamepad.ThumbLX < -16000)
                        dir = "left";
                    else if ((buttons & Right) != 0 || state.Gamepad.ThumbLX > 16000)
                        dir = "right";
                    else if ((buttons & Up) != 0 || state.Gamepad.ThumbLY > 16000)
                        dir = "up";
                    else if ((buttons & Down) != 0 || state.Gamepad.ThumbLY < -16000)
                        dir = "down";
                    bool dirStep = false;
                    if (dir != _padDir)
                    {
                        _padDir = dir;
                        _padDirSince = DateTime.UtcNow;
                        _padDirLast = DateTime.UtcNow;
                        dirStep = dir != "";
                    }
                    else if (dir != ""
                        && (DateTime.UtcNow - _padDirSince).TotalMilliseconds > 400
                        && (DateTime.UtcNow - _padDirLast).TotalMilliseconds > 160)
                    {
                        _padDirLast = DateTime.UtcNow;
                        dirStep = true;
                    }

                    if (DialogOverlay.Visibility == Visibility.Visible)
                    {
                        var items = new List<Button>();
                        CollectButtons(DialogContent, items);
                        items = items.Where(b => b.IsEnabled
                            && b.Visibility == Visibility.Visible).ToList();
                        if (dirStep)
                            PadMoveFocus(items,
                                dir == "down" || dir == "right" ? 1 : -1);
                        else if ((pressed & A) != 0)
                            ActivateButton(
                                items.FirstOrDefault(b => b.IsKeyboardFocused)
                                ?? items.LastOrDefault());
                        else if ((pressed & B) != 0)
                            CloseDialog(false);
                        return;
                    }

                    if ((pressed & Start) != 0)
                    {
                        HideGameMenu();
                        TogglePanel(MenuPanel);
                        return;
                    }
                    if ((pressed & Back) != 0)
                    {
                        HideGameMenu();
                        RenderSettings();
                        TogglePanel(SettingsPanel);
                        return;
                    }
                    if ((pressed & Y) != 0)
                    {
                        HideGameMenu();
                        TogglePanel(FriendsPanel);
                        return;
                    }

                    if (PanelOpen)
                    {
                        var items = PanelItems();
                        if (dirStep && (dir == "up" || dir == "down"))
                            PadMoveFocus(items, dir == "down" ? 1 : -1);
                        else if ((pressed & A) != 0)
                            ActivateButton(
                                items.FirstOrDefault(b => b.IsKeyboardFocused)
                                ?? items.FirstOrDefault());
                        else if ((pressed & B) != 0)
                        {
                            HideGameMenu();
                            HideWhatsNew();
                            ClosePanel(MenuPanel);
                            ClosePanel(FriendsPanel);
                            ClosePanel(SettingsPanel);
                        }
                        return;
                    }

                    if ((pressed & X) != 0)
                    {
                        ToggleSearch(!_searchOpen);
                        if (_searchOpen) SearchBox.Focus();
                        return;
                    }
                    if (dirStep && dir == "left")
                        MoveSelection(-1, ensureVisible: true);
                    else if (dirStep && dir == "right")
                        MoveSelection(1, ensureVisible: true);
                    else if ((pressed & LB) != 0) PageSelection(-1);
                    else if ((pressed & RB) != 0) PageSelection(1);
                    else if ((pressed & A) != 0 && _selected != null)
                        LaunchGame(_selected);
                    else if ((pressed & B) != 0 && _searchOpen)
                    {
                        ToggleSearch(false);
                        Focus();
                    }
                }
                catch { }
            };
            _padTimer.Start();
        }
    }
}
