using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Nectar.WinUI.Services;

public sealed record MediaSnapshot(
    bool HasSession,
    bool IsPlaying,
    string Title,
    string Artist,
    TimeSpan Position,
    TimeSpan Duration,
    IRandomAccessStreamReference? Thumbnail);

public sealed class MediaService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;

    public MediaSnapshot Current { get; private set; } = new(false, false, string.Empty, string.Empty, TimeSpan.Zero, TimeSpan.Zero, null);

    public event EventHandler<MediaSnapshot>? MediaChanged;

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            AttachSession(_manager.GetCurrentSession());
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
        AttachSession(sender.GetCurrentSession());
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
        if (_currentSession is null)
        {
            Current = new MediaSnapshot(false, false, string.Empty, string.Empty, TimeSpan.Zero, TimeSpan.Zero, null);
            MediaChanged?.Invoke(this, Current);
            return;
        }

        try
        {
            var playback = _currentSession.GetPlaybackInfo();
            bool isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var props = await _currentSession.TryGetMediaPropertiesAsync();
            var tl = _currentSession.GetTimelineProperties();
            TimeSpan duration = tl.EndTime > tl.StartTime ? tl.EndTime - tl.StartTime : TimeSpan.Zero;
            TimeSpan position = tl.Position > tl.StartTime ? tl.Position - tl.StartTime : TimeSpan.Zero;

            Current = new MediaSnapshot(
                HasSession: true,
                IsPlaying: isPlaying,
                Title: props?.Title ?? string.Empty,
                Artist: props?.Artist ?? string.Empty,
                Position: position,
                Duration: duration,
                Thumbnail: props?.Thumbnail);

            MediaChanged?.Invoke(this, Current);
        }
        catch { }
    }
}
