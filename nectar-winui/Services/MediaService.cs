using Windows.Graphics.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Windows.UI;

namespace Nectar.WinUI.Services;

public sealed record MediaSnapshot(
    bool HasSession,
    bool IsPlaying,
    string Title,
    string Artist,
    TimeSpan Position,
    TimeSpan Duration,
    IRandomAccessStreamReference? Thumbnail,
    string SourceAppId = "");

public sealed class MediaService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private long _refreshGeneration;
    private bool _disposed;
    private readonly object _filterSync = new();
    private readonly HashSet<string> _blockedApps = new(StringComparer.OrdinalIgnoreCase);
    private string _lastTrackKey = string.Empty;

    public MediaSnapshot Current { get; private set; } = new(false, false, string.Empty, string.Empty, TimeSpan.Zero, TimeSpan.Zero, null);

    public event EventHandler<MediaSnapshot>? MediaChanged;
    public event EventHandler<MediaSnapshot>? TrackChanged;

    public IReadOnlyList<string> BlockedApps
    {
        get { lock (_filterSync) return [.. _blockedApps]; }
    }

    public void SetBlockedApps(IEnumerable<string> apps)
    {
        lock (_filterSync)
        {
            _blockedApps.Clear();
            foreach (string a in apps)
            {
                if (!string.IsNullOrWhiteSpace(a)) _blockedApps.Add(a.Trim());
            }
        }
        if (_manager is not null)
        {
            AttachSession(SelectBestSession(_manager));
            _ = RefreshSnapshotAsync();
        }
    }

    public bool IgnoreNoisyBrowserSessions { get; set; } = true;

    public void AddBlockedApp(string appPattern)
    {
        if (string.IsNullOrWhiteSpace(appPattern)) return;
        lock (_filterSync) _blockedApps.Add(appPattern.Trim());
        if (_manager is not null)
        {
            AttachSession(SelectBestSession(_manager));
            _ = RefreshSnapshotAsync();
        }
    }

    public void RemoveBlockedApp(string appPattern)
    {
        if (string.IsNullOrWhiteSpace(appPattern)) return;
        lock (_filterSync) _blockedApps.Remove(appPattern.Trim());
        if (_manager is not null)
        {
            AttachSession(SelectBestSession(_manager));
            _ = RefreshSnapshotAsync();
        }
    }

    public bool IsBlockedApp(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return false;
        lock (_filterSync)
        {
            return MediaSourceFilter.ShouldIgnoreSource(
                sourceAppId,
                _blockedApps,
                isPlaying: true,
                title: "active",
                ignoreMutedOrIdleBrowsers: false);
        }
    }

    private bool ShouldIgnoreSession(string? sourceAppId, bool isPlaying, string? title)
    {
        lock (_filterSync)
        {
            return MediaSourceFilter.ShouldIgnoreSource(
                sourceAppId,
                _blockedApps,
                isPlaying: isPlaying,
                title: title,
                ignoreMutedOrIdleBrowsers: IgnoreNoisyBrowserSessions);
        }
    }

    private GlobalSystemMediaTransportControlsSession? SelectBestSession(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        var primary = manager.GetCurrentSession();
        if (primary is not null && !IsBlockedApp(primary.SourceAppUserModelId)) return primary;
        try
        {
            var sessions = manager.GetSessions();
            GlobalSystemMediaTransportControlsSession? fallback = null;
            foreach (var s in sessions)
            {
                if (IsBlockedApp(s.SourceAppUserModelId)) continue;
                try
                {
                    if (s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        return s;
                }
                catch { }
                fallback ??= s;
            }
            return fallback;
        }
        catch
        {
            return primary is not null && !IsBlockedApp(primary.SourceAppUserModelId) ? primary : null;
        }
    }

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            AttachSession(SelectBestSession(_manager));
            await RefreshSnapshotAsync();
        }
        catch
        {
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        if (_currentSession is null) return;
        try { await _currentSession.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task SkipNextAsync()
    {
        if (_currentSession is null) return;
        try { await _currentSession.TrySkipNextAsync(); } catch { }
    }

    public async Task SkipPreviousAsync()
    {
        if (_currentSession is null) return;
        try { await _currentSession.TrySkipPreviousAsync(); } catch { }
    }


    public async Task SeekAsync(TimeSpan position)
    {
        if (_currentSession is null) return;
        try
        {
            await _currentSession.TryChangePlaybackPositionAsync(Math.Max(0, position.Ticks));
            await RefreshSnapshotAsync();
        }
        catch { }
    }

    public static async Task<Color?> SampleDominantColorAsync(IRandomAccessStreamReference? thumbRef)
    {
        if (thumbRef is null) return null;
        try
        {
            using var stream = await thumbRef.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var transform = new BitmapTransform { ScaledWidth = 16, ScaledHeight = 16, InterpolationMode = BitmapInterpolationMode.Linear };
            var provider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            byte[] pixels = provider.DetachPixelData();
            long rSum = 0, gSum = 0, bSum = 0, count = 0;
            for (int i = 0; i + 3 < pixels.Length; i += 4)
            {
                byte b = pixels[i];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];
                byte a = pixels[i + 3];
                if (a < 128) continue;
                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                if (max < 28 || (max - min) < 16) continue;
                rSum += r; gSum += g; bSum += b; count++;
            }

            if (count == 0) return null;
            return Color.FromArgb(255, (byte)(rSum / count), (byte)(gSum / count), (byte)(bSum / count));
        }
        catch
        {
            return null;
        }
    }

    public void RefreshTimelineOnly()
    {
        if (_currentSession is null || !Current.HasSession) return;
        try
        {
            var tl = _currentSession.GetTimelineProperties();
            TimeSpan duration = tl.EndTime - tl.StartTime;
            TimeSpan pos = tl.Position - tl.StartTime;
            if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
            if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
            Current = Current with { Position = pos, Duration = duration };
        }
        catch { }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        AttachSession(SelectBestSession(sender));
        _ = RefreshSnapshotAsync();
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged -= OnSessionChanged;
            _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged -= OnTimelineChanged;
        }

        _currentSession = session;

        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged += OnSessionChanged;
            _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged += OnTimelineChanged;
        }
    }

    private void OnSessionChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs a) => _ = RefreshSnapshotAsync();
    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs a) => _ = RefreshSnapshotAsync();
    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs a) => _ = RefreshSnapshotAsync();

    private async Task RefreshSnapshotAsync()
    {
        if (_disposed) return;
        long gen = Interlocked.Increment(ref _refreshGeneration);
        var session = _currentSession;
        if (session is null)
        {
            Current = new MediaSnapshot(false, false, string.Empty, string.Empty, TimeSpan.Zero, TimeSpan.Zero, null);
            MediaChanged?.Invoke(this, Current);
            return;
        }

        try
        {
            var playback = session.GetPlaybackInfo();
            bool isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var props = await session.TryGetMediaPropertiesAsync();
            if (_disposed || Volatile.Read(ref _refreshGeneration) != gen) return;

            var tl = session.GetTimelineProperties();
            TimeSpan duration = tl.EndTime > tl.StartTime ? tl.EndTime - tl.StartTime : TimeSpan.Zero;
            TimeSpan position = tl.Position > tl.StartTime ? tl.Position - tl.StartTime : TimeSpan.Zero;

            string sourceApp = session.SourceAppUserModelId ?? string.Empty;
            string title = props?.Title ?? string.Empty;
            if (ShouldIgnoreSession(sourceApp, isPlaying, title))
            {
                Current = new MediaSnapshot(false, false, string.Empty, string.Empty, TimeSpan.Zero, TimeSpan.Zero, null);
                MediaChanged?.Invoke(this, Current);
                return;
            }
            string artist = props?.Artist ?? string.Empty;
            Current = new MediaSnapshot(
                HasSession: true,
                IsPlaying: isPlaying,
                Title: title,
                Artist: artist,
                Position: position,
                Duration: duration,
                Thumbnail: props?.Thumbnail,
                SourceAppId: sourceApp);

            MediaChanged?.Invoke(this, Current);

            string trackKey = $"{title}|{artist}";
            if (isPlaying && !string.IsNullOrWhiteSpace(title) && !string.Equals(trackKey, _lastTrackKey, StringComparison.Ordinal))
            {
                bool hadPrior = !string.IsNullOrEmpty(_lastTrackKey);
                _lastTrackKey = trackKey;
                if (hadPrior)
                {
                    TrackChanged?.Invoke(this, Current);
                }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_manager is not null)
        {
            try { _manager.CurrentSessionChanged -= OnCurrentSessionChanged; } catch { }
            _manager = null;
        }
        AttachSession(null);
    }
}
