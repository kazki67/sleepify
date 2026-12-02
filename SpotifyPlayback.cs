using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace SleepTimer;

internal sealed class SpotifyPlayback(Dispatcher dispatcher) : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession? session;
    private int metadataVersion;
    private bool disposed;
    private bool commandInProgress;

    public Track? CurrentTrack { get; private set; }
    public bool? IsAvailable { get; private set; }
    public bool IsPlaying { get; private set; }
    public TimeSpan Duration { get; private set; }

    public bool CanGoPrevious { get; private set; }
    public bool CanGoNext { get; private set; }
    public bool CanSeek { get; private set; }
    public bool CanTogglePlayback => canToggle || (IsPlaying ? canPause : canPlay);

    private bool canToggle;
    private bool canPause;
    private bool canPlay;

    private TimeSpan timelineStart;
    private TimeSpan position;
    private double playbackRate = 1;
    private long positionTimestamp;

    public TimeSpan Position
    {
        get
        {
            if (Duration <= TimeSpan.Zero)
                return TimeSpan.Zero;

            var elapsed = IsPlaying ? Stopwatch.GetElapsedTime(positionTimestamp) * playbackRate : TimeSpan.Zero;
            return TimeSpan.FromSeconds(Math.Clamp((position + elapsed).TotalSeconds, 0, Duration.TotalSeconds));
        }
    }

    public event Action? TrackChanged;
    public event Action? PlaybackChanged;

    public async Task StartAsync()
    {
        try
        {
            var availableSessions = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (disposed)
                return;

            manager = availableSessions;
            IsAvailable = true;
            manager.SessionsChanged += SessionsChanged;
            SelectSpotifySession();
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            IsAvailable = false;
            PlaybackChanged?.Invoke();
        }
    }

    public Task<bool> PreviousAsync() =>
        CanGoPrevious ? SendCommandAsync(session => session.TrySkipPreviousAsync()) : Task.FromResult(false);

    public Task<bool> NextAsync() =>
        CanGoNext ? SendCommandAsync(session => session.TrySkipNextAsync()) : Task.FromResult(false);

    public Task<bool> SeekAsync(double fraction)
    {
        if (!CanSeek || Duration <= TimeSpan.Zero)
            return Task.FromResult(false);

        var offset = TimeSpan.FromTicks((long)(Duration.Ticks * Math.Clamp(fraction, 0, 1)));
        var target = timelineStart + offset;
        return SendCommandAsync(session => session.TryChangePlaybackPositionAsync(target.Ticks));
    }

    public Task<bool> TogglePlaybackAsync()
    {
        if (canToggle)
            return SendCommandAsync(session => session.TryTogglePlayPauseAsync());

        if (!CanTogglePlayback)
            return Task.FromResult(false);

        return SendCommandAsync(session => IsPlaying ? session.TryPauseAsync() : session.TryPlayAsync());
    }

    private async Task<bool> SendCommandAsync(Func<GlobalSystemMediaTransportControlsSession, IAsyncOperation<bool>> command)
    {
        if (disposed || commandInProgress || session is not { } selected)
            return false;

        commandInProgress = true;
        try
        {
            return await command(selected);
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            commandInProgress = false;
            if (!disposed && ReferenceEquals(session, selected))
                RefreshPlayback();
        }
    }

    private void SessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args) =>
        dispatcher.InvokeAsync(SelectSpotifySession);

    private void SelectSpotifySession()
    {
        if (disposed || manager is null)
            return;

        var spotify = manager.GetSessions().FirstOrDefault(candidate => IsSpotify(candidate.SourceAppUserModelId));

        if (spotify is not null && session is not null &&
            spotify.SourceAppUserModelId == session.SourceAppUserModelId && spotify.Equals(session))
            return;

        DetachSession();
        session = spotify;
        if (session is not null)
        {
            session.MediaPropertiesChanged += MediaChanged;
            session.PlaybackInfoChanged += PlaybackInfoChanged;
            session.TimelinePropertiesChanged += TimelineChanged;
            _ = ReadTrackAsync(session);
        }

        RefreshPlayback();
    }

    private static bool IsSpotify(string appId) =>
        appId.Equals("Spotify.exe", StringComparison.OrdinalIgnoreCase) ||
        appId.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
        appId.StartsWith("SpotifyAB.SpotifyMusic_", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(appId).Equals("Spotify.exe", StringComparison.OrdinalIgnoreCase);

    private void MediaChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args) =>
        dispatcher.InvokeAsync(() => { if (!disposed && sender.Equals(session)) _ = ReadTrackAsync(sender); });

    private void PlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args) =>
        DispatchPlaybackChange(sender);

    private void TimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args) =>
        DispatchPlaybackChange(sender);

    private void DispatchPlaybackChange(GlobalSystemMediaTransportControlsSession sender) =>
        dispatcher.InvokeAsync(() => { if (!disposed && sender.Equals(session)) RefreshPlayback(); });

    private async Task ReadTrackAsync(GlobalSystemMediaTransportControlsSession selected)
    {
        var version = ++metadataVersion;

        try
        {
            var properties = await selected.TryGetMediaPropertiesAsync();
            if (disposed || version != metadataVersion)
                return;

            var title = properties?.Title;
            if (string.IsNullOrWhiteSpace(title))
            {
                CurrentTrack = null;
                TrackChanged?.Invoke();
                return;
            }

            var media = properties!;
            var identifier = new TrackIdentity(title, media.Artist, media.AlbumTitle);
            CurrentTrack = new Track(identifier, CurrentTrack?.Identity == identifier ? CurrentTrack.Artwork : null);
            RefreshPlayback();
            TrackChanged?.Invoke();

            var artwork = await ReadArtworkAsync(media.Thumbnail);
            if (artwork is not null && !disposed && version == metadataVersion && CurrentTrack is { } track)
            {
                CurrentTrack = track with { Artwork = artwork };
                TrackChanged?.Invoke();
            }
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            // A session can close while an asynchronous media query is in progress.
            if (!disposed && version == metadataVersion)
            {
                CurrentTrack = null;
                TrackChanged?.Invoke();
            }
        }
    }

    private static async Task<BitmapSource?> ReadArtworkAsync(IRandomAccessStreamReference? thumbnail)
    {
        if (thumbnail is null)
            return null;

        try
        {
            using var stream = await thumbnail.OpenReadAsync();
            if (stream.Size is 0 or > 8 * 1024 * 1024)
                return null;

            using var reader = new DataReader(stream);
            var length = await reader.LoadAsync((uint)stream.Size);
            var bytes = new byte[length];
            reader.ReadBytes(bytes);
            using var memory = new MemoryStream(bytes);

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 256;
            image.StreamSource = memory;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or IOException or NotSupportedException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private void RefreshPlayback()
    {
        try
        {
            var playback = session?.GetPlaybackInfo();
            var timeline = session?.GetTimelineProperties();
            var controls = playback?.Controls;
            CanGoPrevious = controls?.IsPreviousEnabled == true;
            CanGoNext = controls?.IsNextEnabled == true;
            CanSeek = controls?.IsPlaybackPositionEnabled == true;
            canToggle = controls?.IsPlayPauseToggleEnabled == true;
            canPause = controls?.IsPauseEnabled == true;
            canPlay = controls?.IsPlayEnabled == true;
            IsPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            playbackRate = playback?.PlaybackRate is > 0 and <= 5 ? playback.PlaybackRate.Value : 1;
            timelineStart = timeline?.StartTime ?? TimeSpan.Zero;
            Duration = timeline is null ? TimeSpan.Zero : timeline.EndTime - timelineStart;
            position = timeline is null ? TimeSpan.Zero : timeline.Position - timelineStart;
            positionTimestamp = Stopwatch.GetTimestamp();

            if (IsPlaying && timeline is not null && timeline.LastUpdatedTime != default)
            {
                var age = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
                if (age > TimeSpan.Zero && age < Duration)
                    position += age * playbackRate;
            }
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            CanGoPrevious = CanGoNext = CanSeek = canToggle = canPause = canPlay = IsPlaying = false;
            Duration = TimeSpan.Zero;
        }

        PlaybackChanged?.Invoke();
    }

    private void DetachSession()
    {
        if (session is null)
            return;

        session.MediaPropertiesChanged -= MediaChanged;
        session.PlaybackInfoChanged -= PlaybackInfoChanged;
        session.TimelinePropertiesChanged -= TimelineChanged;
        session = null;
        metadataVersion++;
        CurrentTrack = null;
        TrackChanged?.Invoke();
    }

    public void Dispose()
    {
        disposed = true;
        if (manager is not null)
            manager.SessionsChanged -= SessionsChanged;
        DetachSession();
    }

    public sealed record Track(TrackIdentity Identity, BitmapSource? Artwork)
    {
        public string Title => Identity.Title;
        public string Artist => Identity.Artist;
        public string Album => Identity.Album;
    }
}
