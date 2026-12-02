using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SleepTimer;

public partial class MainWindow : Window
{
    private readonly Countdown countdown = new();
    private readonly DispatcherTimer refresh = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };


    private readonly SpotifyPlayback spotify;
    private readonly DispatcherTimer trackRefresh = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(160)
    };

    private bool updatingTrackProgress;
    private bool draggingTrackProgress;
    private bool seekingTrackProgress;

    private readonly PreferencesStore preferencesStore;
    private readonly Func<Task<string?>> requestShutdown;
    private readonly Func<Task<string?>> closeSpotify;
    private readonly Func<nint, bool> turnOffDisplay;
    private readonly TrayController tray;
    private SleepPreferences preferences;
    private SleepPreferences? runPreferences;
    private WindowState restoredState = WindowState.Maximized;
    private bool isClosing;
    private bool finishing;
    private bool shutdownPending;
    private bool screenOffTriggered;
    private bool manualScreenOffPending;
    private bool shutdownRequested;
    private int timerRunId;

    public MainWindow() : this(PreferencesStore.Local,
        WindowsPower.RequestShutdownAsync, SpotifyProcess.CloseAsync, WindowsPower.TurnOffDisplay)
    {
    }

    internal MainWindow(PreferencesStore preferencesStore,
        Func<Task<string?>> requestShutdown, Func<Task<string?>> closeSpotify, Func<nint, bool> turnOffDisplay)
    {
        this.preferencesStore = preferencesStore;
        this.requestShutdown = requestShutdown;
        this.closeSpotify = closeSpotify;
        this.turnOffDisplay = turnOffDisplay;
        InitializeComponent();
        preferences = preferencesStore.Load();
        ApplyTheme();
        RestorePlaybackLayout();
        tray = new TrayController(ShowFromTray, () => _ = TurnOffDisplayAfterDelayAsync(), CancelTimer, Close);
        LoadSettingsControls();
        if (preferences.RememberDuration)
            ShowTime(TimeSpan.FromSeconds(preferences.LastDurationSeconds));
        SetTimerMessage();
        spotify = new SpotifyPlayback(Dispatcher);
        spotify.TrackChanged += RenderTrack;
        spotify.PlaybackChanged += RenderPlayback;
        trackRefresh.Tick += (_, _) => RenderPlaybackPosition();
        Loaded += OnWindowLoaded;
        IsVisibleChanged += (_, _) => RenderPlayback();
        StateChanged += HandleWindowStateChanged;
        MainContent.SizeChanged += (_, _) => UpdatePlaybackLayout();
        TimerCard.SizeChanged += (_, _) => UpdatePlaybackLayout();
        refresh.Tick += (_, _) => RenderCountdown();

        if (preferences.StartMinimized)
        {
            ShowActivated = false;
            WindowState = WindowState.Minimized;
        }

        foreach (var field in new[] { Hours, Minutes, Seconds })
        {
            DataObject.AddPastingHandler(field, TimeField_Pasting);
            field.TextChanged += (_, _) => { if (runPreferences is null) SetTimerMessage(); };
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowBackdrop.Apply(this);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
            return;

        isClosing = true;
        refresh.Stop();
        WindowsPower.SetKeepAwake(false);
    }

    protected override void OnClosed(EventArgs e)
    {
        spotify.TrackChanged -= RenderTrack;
        spotify.PlaybackChanged -= RenderPlayback;
        spotify.Dispose();
        trackRefresh.Stop();
        CancelLyricsLookup();
        tray.Dispose();
        base.OnClosed(e);
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        await spotify.StartAsync();
        RenderPlayback();
    }

    private void HandleWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
            restoredState = WindowState;

        RenderPlayback();
    }

    private void ShowFromTray()
    {
        if (isClosing)
            return;

        ShowInTaskbar = true;
        ShowActivated = true;
        Show();
        WindowState = restoredState;
        Activate();
    }

    private void LoadSettingsControls()
    {
        AutoScreenOffSetting.IsChecked = preferences.ScreenOffOnStart;
        CloseSpotifySetting.IsChecked = preferences.CloseSpotify;
        ShutdownSetting.IsChecked = preferences.ShutDown;
        ScreenOffDelaySetting.ItemsSource = SleepPreferences.DisplayDelays;
        ScreenOffDelaySetting.SelectedItem = preferences.ScreenOffDelaySeconds;
        CloseSpotifySetting.IsEnabled = !preferences.ShutDown;
        StartMinimizedSetting.IsChecked = preferences.StartMinimized;
        RememberDurationSetting.IsChecked = preferences.RememberDuration;

        foreach (var setting in new[]
        {
            AutoScreenOffSetting, CloseSpotifySetting, ShutdownSetting, StartMinimizedSetting, RememberDurationSetting
        })
        {
            setting.Checked += SettingsChanged;
            setting.Unchecked += SettingsChanged;
        }
        ScreenOffDelaySetting.SelectionChanged += SettingsChanged;
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        preferences = preferences with
        {
            ScreenOffOnStart = AutoScreenOffSetting.IsChecked == true,
            CloseSpotify = ShutdownSetting.IsChecked == true || CloseSpotifySetting.IsChecked == true,
            ShutDown = ShutdownSetting.IsChecked == true,
            ScreenOffDelaySeconds = (int?)ScreenOffDelaySetting.SelectedItem ?? preferences.ScreenOffDelaySeconds,
            StartMinimized = StartMinimizedSetting.IsChecked == true,
            RememberDuration = RememberDurationSetting.IsChecked == true
        };

        CloseSpotifySetting.IsEnabled = !preferences.ShutDown;
        CloseSpotifySetting.IsChecked = preferences.CloseSpotify;
        SavePreferences();
        SetTimerMessage();
    }

    private void SavePreferences()
    {
        try
        {
            preferencesStore.Save(preferences);
            SettingsMessage.Text = string.Empty;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SettingsMessage.Text = "Settings couldn't be saved. They'll apply until Sleepify closes.";
            if (!SettingsPage.IsVisible)
                ShowTimerError("Settings couldn't be saved.");
        }
    }

    private async void ScreenOff_Click(object sender, RoutedEventArgs e) => await TurnOffDisplayAfterDelayAsync();

    private async Task TurnOffDisplayAfterDelayAsync()
    {
        if (manualScreenOffPending)
            return;

        manualScreenOffPending = true;
        await Task.Delay(TimeSpan.FromMilliseconds(1500));
        manualScreenOffPending = false;
        if (!isClosing)
            TurnOffDisplay();
    }

    private void TurnOffDisplay()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || !turnOffDisplay(handle))
            ShowTimerError("Windows couldn't turn off the display.");
    }

    private void RenderTrack()
    {
        var track = spotify.CurrentTrack;
        TrackTitle.Text = track?.Title ?? "Nothing playing";
        TrackArtist.Text = track?.Artist ?? "Play a track in the Spotify desktop app";
        TrackAlbum.Text = track?.Album ?? string.Empty;
        TrackCover.ImageSource = track?.Artwork;
        if (track?.Identity != lyricsTrack)
            BeginLyricsLookup(track?.Identity);
        RenderPlayback();
    }

    private void RenderPlayback()
    {
        SpotifyPrevious.IsEnabled = spotify.CanGoPrevious;
        SpotifyNext.IsEnabled = spotify.CanGoNext;
        SpotifyToggle.IsEnabled = spotify.CanTogglePlayback;
        SpotifyToggleIcon.Data = (Geometry)FindResource(spotify.IsPlaying ? "PlaybackPauseShape" : "PlaybackPlayShape");
        SpotifyToggleIcon.Margin = new Thickness(spotify.IsPlaying ? 0 : 2, 0, 0, 0);
        var toggleLabel = spotify.IsPlaying ? "Pause Spotify" : "Play Spotify";
        SpotifyToggle.ToolTip = toggleLabel;
        AutomationProperties.SetName(SpotifyToggle, toggleLabel);
        TrackSource.Text = spotify.IsAvailable is null ? "Spotify · Checking playback"
            : spotify.IsAvailable == false ? "Spotify · Media access unavailable"
            : spotify.CurrentTrack is null ? "Spotify · Waiting for playback"
            : spotify.IsPlaying ? "Spotify · Playing" : "Spotify · Paused";
        if (spotify.CurrentTrack is null)
            SetLyricsMessage(spotify.IsAvailable switch
            {
                true => "Play a track in Spotify Desktop to see lyrics.",
                false => "Windows media controls are unavailable.",
                null => "Checking for Spotify Desktop playback…"
            });
        RenderTrackTime();

        if (spotify.CurrentTrack is not null && spotify.IsPlaying && spotify.Duration > TimeSpan.Zero &&
            IsVisible && WindowState != WindowState.Minimized && TimerPage.IsVisible)
            trackRefresh.Start();
        else
            trackRefresh.Stop();
    }

    private async void SpotifyPrevious_Click(object sender, RoutedEventArgs e) =>
        ShowSpotifyCommandResult(await spotify.PreviousAsync());

    private async void SpotifyToggle_Click(object sender, RoutedEventArgs e) =>
        await ToggleSpotifyPlaybackAsync();

    private async Task ToggleSpotifyPlaybackAsync() =>
        ShowSpotifyCommandResult(await spotify.TogglePlaybackAsync());

    private async void SpotifyNext_Click(object sender, RoutedEventArgs e) =>
        ShowSpotifyCommandResult(await spotify.NextAsync());

    private void ShowSpotifyCommandResult(bool accepted)
    {
        if (!accepted)
            TrackSource.Text = "Spotify · Command unavailable";
    }

    private void RenderTrackTime()
    {
        var hasTimeline = spotify.CurrentTrack is not null && spotify.Duration > TimeSpan.Zero;
        var canSeek = hasTimeline && spotify.CanSeek;
        TrackTimeline.Opacity = hasTimeline ? 1 : 0.48;
        TrackProgress.IsEnabled = canSeek;
        TrackDuration.Text = hasTimeline ? FormatTrackTime(spotify.Duration) : "—:—";

        if (canSeek)
        {
            TrackProgress.SmallChange = Math.Min(1, 5 / spotify.Duration.TotalSeconds);
            TrackProgress.LargeChange = Math.Min(1, 15 / spotify.Duration.TotalSeconds);
        }

        RenderPlaybackPosition();
    }

    private void RenderPlaybackPosition()
    {
        if (TrackProgress.IsEnabled && (draggingTrackProgress || seekingTrackProgress))
            return;

        var hasTimeline = spotify.CurrentTrack is not null && spotify.Duration > TimeSpan.Zero;
        var elapsed = spotify.Position;
        RenderActiveLyric(hasTimeline ? elapsed : null);
        var seconds = hasTimeline ? (int)elapsed.TotalSeconds : -1;
        if (seconds != displayedTrackSecond)
        {
            TrackElapsed.Text = hasTimeline ? FormatTrackTime(elapsed) : "—:—";
            displayedTrackSecond = seconds;
        }
        updatingTrackProgress = true;
        TrackProgress.Value = hasTimeline ? elapsed.TotalSeconds / spotify.Duration.TotalSeconds : 0;
        updatingTrackProgress = false;
    }

    private int displayedTrackSecond = int.MinValue;

    private async void TrackProgress_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingTrackProgress || seekingTrackProgress || !TrackProgress.IsEnabled)
            return;

        displayedTrackSecond = int.MinValue;
        TrackElapsed.Text = FormatTrackTime(spotify.Duration * e.NewValue);
        if (!draggingTrackProgress)
            await SeekSpotifyAsync(e.NewValue);
    }

    private void TrackProgress_DragStarted(object sender, DragStartedEventArgs e) =>
        draggingTrackProgress = true;

    private async void TrackProgress_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        draggingTrackProgress = false;
        if (e.Canceled)
            RenderTrackTime();
        else
            await SeekSpotifyAsync(TrackProgress.Value);
    }

    private async Task SeekSpotifyAsync(double fraction)
    {
        if (seekingTrackProgress || !TrackProgress.IsEnabled)
            return;

        seekingTrackProgress = true;
        try
        {
            ShowSpotifyCommandResult(await spotify.SeekAsync(fraction));
        }
        finally
        {
            seekingTrackProgress = false;
            RenderTrackTime();
        }
    }

    private static string FormatTrackTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");

    private void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (shutdownPending)
        {
            CancelTimer();
            return;
        }

        if (finishing || shutdownRequested)
            return;

        if (countdown.IsRunning)
        {
            countdown.Pause();
            refresh.Stop();
            WindowsPower.SetKeepAwake(false);
            RenderCountdown();
            if (countdown.Remaining > TimeSpan.Zero)
            {
                UpdateControls("Paused", "_Resume", "\uE768", editing: false);
                tray.SetTimerStatus("Sleepify · Paused", canCancel: true);
            }
            return;
        }

        var starting = runPreferences is null;
        if (starting)
        {
            if (countdown.Duration == TimeSpan.Zero)
            {
                if (!TryReadDuration(out var duration))
                    return;
                countdown.SetDuration(duration);
            }

            runPreferences = preferences;
            preferences = preferences with { LastDurationSeconds = (int)countdown.Duration.TotalSeconds };
            if (preferences.RememberDuration)
                SavePreferences();
            timerRunId++;
            screenOffTriggered = false;
        }

        countdown.Resume();
        SetTimerMessage();
        UpdateControls("Time remaining", "_Pause", "\uE769", editing: false);
        if (!WindowsPower.SetKeepAwake(true))
            ShowTimerError("Windows couldn't keep the PC awake during the timer.");

        RenderCountdown();
        if (countdown.IsRunning)
            refresh.Start();
    }

    private void Reset_Click(object sender, RoutedEventArgs e) => CancelTimer();

    private void CancelTimer()
    {
        if (shutdownRequested)
            return;

        var cancelledShutdown = shutdownPending;
        shutdownPending = false;
        refresh.Stop();
        WindowsPower.SetKeepAwake(false);
        timerRunId++;
        runPreferences = null;
        if (countdown.Duration > TimeSpan.Zero)
            ShowTime(countdown.Duration);
        countdown.SetDuration(TimeSpan.Zero);
        TimerProgress.Value = 0;
        UpdateControls("Set duration", "_Start timer", "\uE768", editing: true);
        tray.SetTimerStatus("Sleepify", canCancel: false);
        SetTimerMessage();
        if (cancelledShutdown)
            SetTimerMessage("Shutdown cancelled");
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        var minutes = int.Parse((string)((Button)sender).Tag, CultureInfo.InvariantCulture);
        ShowTime(TimeSpan.FromMinutes(minutes));
    }

    private bool TryReadDuration(out TimeSpan duration)
    {
        duration = TimeSpan.Zero;

        if (!int.TryParse(Hours.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var hours))
            return ShowInputError(Hours, "Enter hours between 00 and 99.");
        if (!int.TryParse(Minutes.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > 59)
            return ShowInputError(Minutes, "Enter minutes between 00 and 59.");
        if (!int.TryParse(Seconds.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds > 59)
            return ShowInputError(Seconds, "Enter seconds between 00 and 59.");

        duration = new TimeSpan(hours, minutes, seconds);
        return duration > TimeSpan.Zero || ShowInputError(Minutes, "Set a duration of at least one second.");
    }

    private bool ShowInputError(TextBox field, string message)
    {
        field.Focus();
        field.SelectAll();
        ShowTimerError(message);
        return false;
    }

    private void RenderCountdown()
    {
        var remaining = countdown.Remaining;
        ShowTime(TimeSpan.FromSeconds(Math.Ceiling(remaining.TotalSeconds)));
        TimerProgress.Value = 1 - remaining.TotalSeconds / countdown.Duration.TotalSeconds;

        if (remaining > TimeSpan.Zero)
        {
            if (countdown.IsRunning)
            {
                tray.SetTimerStatus($"Sleepify · {Math.Ceiling(remaining.TotalMinutes)} min left", canCancel: true);
                if (!screenOffTriggered && runPreferences is { ScreenOffOnStart: true } planned &&
                    countdown.Duration - remaining >= TimeSpan.FromSeconds(planned.ScreenOffDelaySeconds))
                {
                    screenOffTriggered = true;
                    TurnOffDisplay();
                }
            }
            return;
        }

        countdown.Pause();
        refresh.Stop();
        _ = FinishTimerAsync();
    }

    private async Task FinishTimerAsync()
    {
        var completedRun = runPreferences;
        if (completedRun is null)
            return;

        var completedRunId = timerRunId;
        runPreferences = null;
        shutdownPending = completedRun.ShutDown;
        finishing = completedRun.CloseSpotify || shutdownPending;
        string? failure = null;

        if (finishing)
        {
            UpdateControls("Closing Spotify…", shutdownPending ? "_Cancel shutdown" : "Start _again",
                shutdownPending ? "\uE711" : "\uE768", editing: false);
            SetTimerMessage(shutdownPending ? "Windows shuts down after Spotify closes" : string.Empty);
            tray.SetTimerStatus("Sleepify · Closing Spotify", canCancel: shutdownPending);
            failure = await closeSpotify();
        }

        finishing = false;
        if (isClosing || completedRunId != timerRunId)
        {
            if (!isClosing)
                PrimaryAction.IsEnabled = true;
            return;
        }

        if (shutdownPending && failure is null)
        {
            shutdownPending = false;
            shutdownRequested = true;
            tray.SetTimerStatus("Sleepify · Shutting down", canCancel: false);
            UpdateControls("Shutting down Windows…", "Start _again", "\uE768", editing: false);
            ResetAction.IsEnabled = false;
            failure = await requestShutdown();
            shutdownRequested = false;
            if (isClosing)
                return;
        }
        else if (shutdownPending)
        {
            failure = "Spotify couldn't close. Windows is still running.";
        }

        shutdownPending = false;
        WindowsPower.SetKeepAwake(false);
        UpdateControls("Timer finished", "Start _again", "\uE768", editing: false);
        tray.SetTimerStatus("Sleepify · Finished", canCancel: false);
        SetTimerMessage(string.Empty);
        if (failure is not null)
            ShowTimerError(failure);
    }

    private void SetTimerMessage(string? message = null)
    {
        var selected = runPreferences ?? preferences;
        message ??= (selected.CloseSpotify, selected.ShutDown) switch
        {
            (_, true) => "At zero: close Spotify, then shut down Windows",
            (true, false) => "At zero: close Spotify",
            _ => string.Empty
        };
        InputError.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        InputError.Text = message;
        InputError.ToolTip = message.Length > 0 ? message : null;
    }

    private void ShowTimerError(string message)
    {
        InputError.SetResourceReference(TextBlock.ForegroundProperty, "ThemeErrorBrush");
        InputError.Text = message;
        InputError.ToolTip = message;
        if (!IsVisible)
            tray.Notify(message);
    }

    private void ShowTime(TimeSpan time)
    {
        SetTimeField(Hours, (int)time.TotalHours);
        SetTimeField(Minutes, time.Minutes);
        SetTimeField(Seconds, time.Seconds);
    }

    private static void SetTimeField(TextBox field, int value)
    {
        var text = value.ToString("00", CultureInfo.InvariantCulture);
        if (field.Text != text)
            field.Text = text;
    }

    private void UpdateControls(string status, string button, string icon, bool editing)
    {
        PrimaryAction.IsEnabled = !shutdownRequested && (!finishing || shutdownPending);
        TimerState.Text = status;
        PrimaryLabel.Text = button;
        PrimaryIcon.Text = icon;
        AutomationProperties.SetName(PrimaryAction, button.Replace("_", string.Empty));
        ResetAction.IsEnabled = !editing;
        Presets.IsEnabled = editing;

        foreach (var field in new[] { Hours, Minutes, Seconds })
        {
            field.IsReadOnly = !editing;
            field.Focusable = editing;
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        UpdateLyricTimingControls();
        TimerPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Visible;
        BackButton.Focus();
        RenderPlayback();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        ShowTimerPage();
        SettingsButton.Focus();
    }

    private void ShowTimerPage()
    {
        SettingsPage.Visibility = Visibility.Collapsed;
        TimerPage.Visibility = Visibility.Visible;
        SettingsButton.Focus();
        RenderPlayback();
    }

    private void TimeField_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = !e.Text.All(char.IsAsciiDigit);
    }

    private void TimeField_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        var field = (TextBox)sender;
        if (e.SourceDataObject.GetData(DataFormats.UnicodeText) is not string text ||
            text.Length + field.Text.Length - field.SelectionLength > field.MaxLength ||
            !text.All(char.IsAsciiDigit))
            e.CancelCommand();
    }

    private void TimeField_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        ((TextBox)sender).SelectAll();

    private void TimeField_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down && AdjustTimeField((TextBox)sender, e.Key == Key.Up ? 1 : -1))
            e.Handled = true;
    }

    private void TimeField_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = AdjustTimeField((TextBox)sender, Math.Sign(e.Delta));
    }

    private bool AdjustTimeField(TextBox field, int delta)
    {
        if (field.IsReadOnly)
            return false;

        var limit = field == Hours ? 100 : 60;
        int.TryParse(field.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var current);
        current = Math.Min(current, limit - 1);
        SetTimeField(field, (current + delta + limit) % limit);
        field.SelectAll();
        return true;
    }
}

