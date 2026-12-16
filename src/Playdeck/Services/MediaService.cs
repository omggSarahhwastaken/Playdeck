using System;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Playdeck.Services
{
    public class NowPlaying
    {
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public byte[] Thumbnail;
        public bool IsPlaying;
        public double PositionSeconds;
        public double DurationSeconds;
        public bool CanSeek;
        public string SourceAppId = "";
    }

    public class MediaService
    {
        private GlobalSystemMediaTransportControlsSessionManager _manager;
        private GlobalSystemMediaTransportControlsSession _session;
        private string _thumbKey = "";
        private byte[] _thumbBytes;

        public event Action<NowPlaying> Changed;

        public async Task StartAsync()
        {
            try
            {
                _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                _manager.CurrentSessionChanged += async (s, e) => await HookSessionAsync();
                await HookSessionAsync();
            }
            catch
            {
                Changed?.Invoke(null);
            }
        }

        private async Task HookSessionAsync()
        {
            try
            {
                if (_session != null)
                {
                    _session.MediaPropertiesChanged -= OnSessionChanged;
                    _session.PlaybackInfoChanged -= OnSessionChanged;
                    _session.TimelinePropertiesChanged -= OnSessionChanged;
                }
                _session = _manager?.GetCurrentSession();
                if (_session != null)
                {
                    _session.MediaPropertiesChanged += OnSessionChanged;
                    _session.PlaybackInfoChanged += OnSessionChanged;
                    _session.TimelinePropertiesChanged += OnSessionChanged;
                }
                await RefreshAsync();
            }
            catch { }
        }

        private async void OnSessionChanged(
            GlobalSystemMediaTransportControlsSession sender, object args)
        {
            await RefreshAsync();
        }

        public async Task RefreshAsync()
        {
            try
            {
                if (_session == null)
                {
                    Changed?.Invoke(null);
                    return;
                }
                var props = await _session.TryGetMediaPropertiesAsync();
                if (props == null || string.IsNullOrEmpty(props.Title))
                {
                    Changed?.Invoke(null);
                    return;
                }
                var info = new NowPlaying
                {
                    SourceAppId = _session.SourceAppUserModelId ?? "",
                    Title = props.Title ?? "",
                    Artist = props.Artist ?? "",
                    Album = props.AlbumTitle ?? "",
                };
                var playback = _session.GetPlaybackInfo();
                info.CanSeek = playback != null && playback.Controls != null
                    && playback.Controls.IsPlaybackPositionEnabled;
                info.IsPlaying = playback != null
                    && playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var timeline = _session.GetTimelineProperties();
                if (timeline != null)
                {
                    info.PositionSeconds = timeline.Position.TotalSeconds;
                    info.DurationSeconds = timeline.EndTime.TotalSeconds;
                }
                string thumbKey = info.SourceAppId + "|" + info.Title
                    + "|" + info.Artist + "|" + info.Album;
                if (thumbKey != _thumbKey)
                {
                    _thumbKey = thumbKey;
                    _thumbBytes = null;
                    if (props.Thumbnail != null)
                    {
                        using (var stream = await props.Thumbnail.OpenReadAsync())
                        {
                            if (stream != null && stream.Size > 0 && stream.Size < 4000000)
                            {
                                var reader = new DataReader(stream.GetInputStreamAt(0));
                                await reader.LoadAsync((uint)stream.Size);
                                _thumbBytes = new byte[stream.Size];
                                reader.ReadBytes(_thumbBytes);
                            }
                        }
                    }
                }
                info.Thumbnail = _thumbBytes;
                Changed?.Invoke(info);
            }
            catch
            {
                Changed?.Invoke(null);
            }
        }

        public async Task PlayPauseAsync()
        {
            try { if (_session != null) await _session.TryTogglePlayPauseAsync(); } catch { }
        }

        public async Task SeekAsync(double seconds)
        {
            try
            {
                if (_session != null)
                    await _session.TryChangePlaybackPositionAsync(
                        TimeSpan.FromSeconds(Math.Max(0, seconds)).Ticks);
            }
            catch { }
        }

        public async Task NextAsync()
        {
            try { if (_session != null) await _session.TrySkipNextAsync(); } catch { }
        }

        public async Task PreviousAsync()
        {
            try { if (_session != null) await _session.TrySkipPreviousAsync(); } catch { }
        }
    }
}
