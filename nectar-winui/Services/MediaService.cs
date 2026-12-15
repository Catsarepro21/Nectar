using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Nectar.WinUI.Services;

public sealed record MediaSnapshot(
    bool HasSession,
    bool IsPlaying,
    string Title,
    string Artist,
    IRandomAccessStreamReference? Thumbnail);

public sealed class MediaService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;

    public MediaSnapshot Current { get; private set; } = new(false, false, string.Empty, string.Empty, null);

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
            // SMTC may be unavailable in headless or restricted sessions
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

    private void OnCurrentSessionChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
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
        }

        _currentSession = session;

        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged += OnSessionChanged;
            _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
        }
    }

    private void OnSessionChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args) => _ = RefreshSnapshotAsync();

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args) => _ = RefreshSnapshotAsync();

    private async Task RefreshSnapshotAsync()
    {
        if (_currentSession is null)
        {
            Current = new MediaSnapshot(false, false, string.Empty, string.Empty, null);
            MediaChanged?.Invoke(this, Current);
            return;
        }

        try
        {
            var playback = _currentSession.GetPlaybackInfo();
            bool isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var props = await _currentSession.TryGetMediaPropertiesAsync();

            Current = new MediaSnapshot(
                HasSession: true,
                IsPlaying: isPlaying,
                Title: props?.Title ?? string.Empty,
                Artist: props?.Artist ?? string.Empty,
                Thumbnail: props?.Thumbnail);

            MediaChanged?.Invoke(this, Current);
        }
        catch
        {
            // Ignore transient WinRT media session teardown errors
        }
    }
}
