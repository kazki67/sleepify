using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SleepTimer;

public partial class MainWindow
{
    private static readonly HttpClient LyricsHttp = CreateLyricsHttp();
    private readonly LyricClient lyricClient = new(LyricsHttp);
    private readonly List<TextBlock> lyricRows = new();
    private CancellationTokenSource? lyricsLookup;
    private TrackIdentity? lyricsTrack;
    private TrackLyrics? trackLyrics;
    private int activeLine = int.MinValue;
    private ScrollChangedEventHandler? lyricScrollTransition;
    private Border? lyricsBottomSpacer;

    private static HttpClient CreateLyricsHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Sleepify/2.0");
        return client;
    }

    private void ApplyTheme()
    {
        var theme = ThemePalette.Apply(Resources, preferences.Theme);
        preferences = preferences with { Theme = theme };
        foreach (MenuItem choice in ThemeButton.ContextMenu.Items)
        {
            if (choice.Header is string name)
            {
                choice.IsChecked = name == theme;
                choice.Tag ??= ThemePalette.Swatch(name);
            }
        }
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        ThemeButton.ContextMenu.PlacementTarget = ThemeButton;
        ThemeButton.ContextMenu.IsOpen = true;
    }

    private void ThemeChoice_Click(object sender, RoutedEventArgs e)
    {
        preferences = preferences with { Theme = (string)((MenuItem)sender).Header };
        ApplyTheme();
        SavePreferences();
    }

    private bool lyricsExpanded;
    private (WindowState State, WindowStyle Style, ResizeMode Resize)? windowBeforeFullscreen;
    private int lyricOffsetMilliseconds;

    private void ExpandLyrics_Click(object sender, RoutedEventArgs e) => SetLyricsExpanded(!lyricsExpanded);

    protected override async void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                ToggleFullscreen();
            return;
        }
        if (lyricsExpanded && e.Key == Key.Escape)
        {
            SetLyricsExpanded(false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && TimerPage.IsVisible &&
            e.OriginalSource is not TextBox && !ThemeButton.ContextMenu.IsOpen)
        {
            e.Handled = true;
            if (!e.IsRepeat && SpotifyToggle.IsEnabled)
                await ToggleSpotifyPlaybackAsync();
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void ToggleFullscreen()
    {
        if (windowBeforeFullscreen is { } previous)
        {
            WindowStyle = previous.Style;
            ResizeMode = previous.Resize;
            WindowState = previous.State;
            windowBeforeFullscreen = null;
            return;
        }

        windowBeforeFullscreen = (WindowState, WindowStyle, ResizeMode);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
    }

    private bool timerHidden;
    private bool timerHiddenBeforeStacking;
    private bool playbackStacked;

    private void ToggleTimer_Click(object sender, RoutedEventArgs e)
    {
        SetTimerHidden(!timerHidden);
        SavePlaybackLayout();
        MainContent.ScrollToTop();
        UpdatePlaybackLayout();
        UpdateLyricTypography();
        Dispatcher.InvokeAsync(PositionActiveLyric, DispatcherPriority.Loaded);
        AnimatePlaybackLayout();
    }

    private void StackPlayback_Click(object sender, RoutedEventArgs e)
    {
        playbackStacked = !playbackStacked;
        if (playbackStacked)
            timerHiddenBeforeStacking = timerHidden;
        SetTimerHidden(playbackStacked || timerHiddenBeforeStacking);
        ApplyPlaybackLayoutButton();
        SavePlaybackLayout();
        if (!playbackStacked)
            SetBrowsingLyrics(false);
        SetCompactPlayback(playbackStacked);
        RefreshLyricLayout();
    }

    private void ApplyPlaybackLayoutButton()
    {
        var label = playbackStacked ? "Put playback beside lyrics" : "Put playback above lyrics";
        StackPlayback.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(StackPlayback, label);
        LayoutIcon.LayoutTransform = playbackStacked ? new RotateTransform(90) : Transform.Identity;
    }

    private void RestorePlaybackLayout()
    {
        playbackStacked = preferences.PlaybackStacked;
        timerHiddenBeforeStacking = preferences.TimerHiddenBeforeStacking;
        SetTimerHidden(preferences.TimerHidden);
        ApplyPlaybackLayoutButton();
        SetCompactPlayback(playbackStacked);
        UpdatePlaybackLayout();
    }

    private void SavePlaybackLayout()
    {
        preferences = preferences with
        {
            PlaybackStacked = playbackStacked,
            TimerHidden = timerHidden,
            TimerHiddenBeforeStacking = timerHiddenBeforeStacking
        };
        SavePreferences();
    }

    private void SetTimerHidden(bool hidden)
    {
        timerHidden = hidden;
        TimerCard.Visibility = lyricsExpanded || hidden ? Visibility.Collapsed : Visibility.Visible;
        ToggleTimer.Content = hidden ? "Show timer" : "Hide timer";
    }

    private static string LyricOffsetKey(TrackIdentity track) => JsonSerializer.Serialize(track);

    private void UpdateLyricTimingControls()
    {
        var canAdjust = lyricsTrack is not null && trackLyrics is { Lines.Count: > 0 };
        LyricTimingTrack.Text = canAdjust ? $"{lyricsTrack!.Title} · {lyricsTrack.Artist}"
            : "Play a Spotify track with synced lyrics to adjust its timing.";
        LyricTimingControls.IsEnabled = canAdjust;
        ResetLyricTiming.IsEnabled = lyricOffsetMilliseconds != 0;
        LyricTimingValue.Text = $"{lyricOffsetMilliseconds / 1000.0:+0.0;-0.0;0.0} s";
    }

    private void AdjustLyricTiming_Click(object sender, RoutedEventArgs e)
    {
        if (lyricsTrack is not { } track || trackLyrics is not { Lines.Count: > 0 })
            return;

        lyricOffsetMilliseconds = int.TryParse((sender as Button)?.Tag as string, out var step)
            ? Math.Clamp(lyricOffsetMilliseconds + step, -10000, 10000) : 0;
        var key = LyricOffsetKey(track);
        if (lyricOffsetMilliseconds == 0)
            preferences.LyricOffsets.Remove(key);
        else
            preferences.LyricOffsets[key] = lyricOffsetMilliseconds;
        UpdateLyricTimingControls();
        SavePreferences();
    }

    private void SetLyricsExpanded(bool expanded)
    {
        lyricsExpanded = expanded;
        SetBrowsingLyrics(false);
        TrackSource.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        StackPlayback.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        TimerCard.Visibility = expanded || timerHidden ? Visibility.Collapsed : Visibility.Visible;
        TimerFooter.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        var label = expanded ? "Collapse lyrics" : "Expand lyrics";
        ExpandLyrics.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(ExpandLyrics, label);
        ExpandIcon.Text = expanded ? "\uE73F" : "\uE740";
        SetCompactPlayback(expanded || playbackStacked);
        Grid.SetRow(PlaybackCard, expanded ? 2 : 0);
        RefreshLyricLayout();
    }

    private void SetCompactPlayback(bool compact)
    {
        PlaybackCard.Padding = compact ? new Thickness(16,4,16,4) : new Thickness(22,18,22,18);
        TrackTitle.FontSize = compact ? 16 : 30;
        TrackArtist.FontSize = compact ? 12 : 15;
        TrackAlbum.FontSize = compact ? 10 : 12;
        SpotifyToggle.Width = SpotifyToggle.Height = compact ? 36 : 48;
        SpotifyToggleIcon.Width = compact ? 14 : 18;
        SpotifyToggleIcon.Height = compact ? 15 : 20;
        TransportButtons.Margin = compact ? new Thickness(0) : new Thickness(0,12,0,0);
        TrackTimeline.Margin = compact ? new Thickness(4,0,0,0) : new Thickness(0,12,0,0);
        TransportColumn.Width = compact ? new GridLength(2.7, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(TrackTimeline, compact ? 1 : 0);
        Grid.SetColumn(TransportButtons, compact ? 1 : 0);
        Grid.SetRow(TransportButtons, compact ? 0 : 2);
        Grid.SetRowSpan(AlbumCover.Parent as Grid ?? throw new InvalidOperationException(), compact ? 2 : 1);
    }

    private void RefreshLyricLayout()
    {
        foreach (var line in LyricLines.Children.OfType<TextBlock>())
            line.Text = FormatLyricText((string)line.Tag);
        UpdateLyricTypography();
        MainContent.ScrollToTop();
        UpdatePlaybackLayout();
        Dispatcher.InvokeAsync(PositionActiveLyric, DispatcherPriority.Loaded);
        AnimatePlaybackLayout();
    }

    private void AnimatePlaybackLayout()
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        PlaybackLayout.BeginAnimation(OpacityProperty, Transition(0.68, 1));
        var slide = new TranslateTransform();
        PlaybackLayout.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.YProperty, Transition(10, 0));
    }

    private void UpdatePlaybackLayout()
    {
        var stacked = playbackStacked && !lyricsExpanded;
        LyricsHeading.Visibility = stacked ? Visibility.Hidden : Visibility.Visible;
        LyricsCard.CornerRadius = lyricsExpanded ? new CornerRadius(18, 18, 0, 0)
            : stacked ? new CornerRadius(0, 0, 18, 18) : new CornerRadius(18);
        PlaybackCard.CornerRadius = lyricsExpanded ? new CornerRadius(0, 0, 18, 18)
            : stacked ? new CornerRadius(18, 18, 0, 0) : new CornerRadius(18);
        PlaybackCard.BorderThickness = lyricsExpanded ? new Thickness(1, 0, 1, 1)
            : stacked ? new Thickness(1, 1, 1, 0) : new Thickness(1);
        if (lyricsExpanded)
        {
            PlaybackColumn.Width = new GridLength(1, GridUnitType.Star);
            PlaybackColumnGap.Width = LyricsColumn.Width = new GridLength(0);
            Grid.SetColumn(LyricsCard, 0);
            Grid.SetRow(LyricsCard, 0);
            ExtraLyricsRow.Height = new GridLength(90);
            PlaybackRowGap.Height = new GridLength(0);
            PlaybackRow.Height = new GridLength(Math.Max(160, MainContent.ActualHeight - 103));
            AlbumCover.Width = AlbumCover.Height = 44;
            return;
        }
        var availableHeight = MainContent.ActualHeight - (timerHidden ? 12 : TimerCard.ActualHeight + 27);
        var narrow = MainContent.ActualWidth < 700;
        if (playbackStacked)
        {
            PlaybackColumn.Width = new GridLength(1, GridUnitType.Star);
            PlaybackColumnGap.Width = LyricsColumn.Width = new GridLength(0);
            Grid.SetColumn(LyricsCard, 0);
            Grid.SetRow(LyricsCard, 2);
            PlaybackRow.Height = new GridLength(105);
            PlaybackRowGap.Height = new GridLength(0);
            ExtraLyricsRow.Height = new GridLength(Math.Max(250, availableHeight - 105));
            AlbumCover.Width = AlbumCover.Height = 54;
            return;
        }
        PlaybackColumn.Width = new GridLength(narrow ? 1 : 10, GridUnitType.Star);
        PlaybackColumnGap.Width = new GridLength(narrow ? 0 : 14);
        LyricsColumn.Width = narrow ? new GridLength(0) : new GridLength(11, GridUnitType.Star);
        Grid.SetColumn(LyricsCard, narrow ? 0 : 2);
        Grid.SetRow(LyricsCard, narrow ? 2 : 0);
        PlaybackRowGap.Height = new GridLength(narrow ? 12 : 0);
        ExtraLyricsRow.Height = new GridLength(narrow ? (timerHidden ? Math.Max(300, MainContent.ActualHeight - 269) : 300) : 0);

        var height = narrow ? 245 : Math.Max(270, availableHeight);
        PlaybackRow.Height = new GridLength(height);
        var artSize = Math.Clamp(height - 150, 96, timerHidden ? 220 : 166);
        AlbumCover.Width = AlbumCover.Height = artSize;
    }

    private void BeginLyricsLookup(TrackIdentity? track)
    {
        StopLyricMotion();
        CancelLyricsLookup();
        SetBrowsingLyrics(false);
        lyricsTrack = track;
        lyricOffsetMilliseconds = track is null ? 0 :
            Math.Clamp(preferences.LyricOffsets.GetValueOrDefault(LyricOffsetKey(track)), -10000, 10000);
        trackLyrics = null;
        activeLine = int.MinValue;
        lyricRows.Clear();
        LyricLines.Children.Clear();
        LyricScroll.ScrollToTop();
        lyricsBottomSpacer = null;
        if (track is null)
        {
            SetLyricsMessage("Play a track in Spotify Desktop to see lyrics.");
            return;
        }

        if (string.IsNullOrWhiteSpace(track.Artist))
        {
            SetLyricsMessage("Spotify hasn't reported an artist for this track.");
            return;
        }

        var request = new CancellationTokenSource();
        lyricsLookup = request;
        SetLyricsMessage("Loading lyrics…");
        _ = LoadLyricsAsync(track, request);
    }

    private void CancelLyricsLookup()
    {
        lyricsLookup?.Cancel();
        lyricsLookup = null;
    }

    private async Task LoadLyricsAsync(TrackIdentity track, CancellationTokenSource request)
    {
        var cancellation = request.Token;
        try
        {
            // Give a session that published metadata first time to deliver its timeline.
            if (spotify.Duration <= TimeSpan.Zero)
                await Task.Delay(300, cancellation);

            var lyrics = await lyricClient.FindAsync(track, spotify.Duration, cancellation);
            if (cancellation.IsCancellationRequested || lyricsLookup != request)
                return;

            trackLyrics = lyrics;
            if (lyrics is null)
                SetLyricsMessage("No lyrics found for this track.");
            else if (lyrics.Instrumental)
                SetLyricsMessage("This track is instrumental.");
            else
                ShowLyrics(lyrics);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
        {
            if (lyricsLookup == request)
            {
                SetLyricsMessage("Couldn't load lyrics from the available providers.", retry: true);
            }
        }
        finally
        {
            if (lyricsLookup == request)
                lyricsLookup = null;
            request.Dispose();
        }
    }

    private void RetryLyrics_Click(object sender, RoutedEventArgs e) => BeginLyricsLookup(spotify.CurrentTrack?.Identity);

    private void SetLyricsMessage(string message, bool retry = false)
    {
        UpdateLyricTimingControls();
        LyricsHeading.ToolTip = null;
        LyricsMessage.Text = message;
        LyricsPlaceholder.Visibility = Visibility.Visible;
        LyricScroll.Visibility = Visibility.Collapsed;
        RetryLyrics.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowLyrics(TrackLyrics lyrics)
    {
        UpdateLyricTimingControls();
        var timed = lyrics.Lines.Count > 0;
        LyricsPlaceholder.Visibility = Visibility.Collapsed;
        LyricScroll.Visibility = Visibility.Visible;
        LyricScroll.VerticalScrollBarVisibility = timed ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        LyricsHeading.ToolTip = timed ? $"Synced lyrics · {lyrics.Source}" : $"Plain lyrics · {lyrics.Source}";
        LyricScroll.ScrollToTop();

        if (!timed)
        {
            var text = new TextBlock
            {
                Tag = lyrics.PlainText ?? "",
                Text = FormatLyricText(lyrics.PlainText ?? ""),
                TextWrapping = TextWrapping.Wrap,
                FontSize = GetLyricFontSize(timed: false),
                TextAlignment = TextAlignment.Left,
                LineStackingStrategy = LineStackingStrategy.MaxHeight,
                Margin = new Thickness(12, 0, 12, 0),
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextBrush");
            LyricLines.Children.Add(text);
            return;
        }


        foreach (var line in lyrics.Lines)
        {
            var text = new TextBlock
            {
                Tag = line.Text,
                Text = FormatLyricText(line.Text),
                TextWrapping = TextWrapping.Wrap,
                FontSize = GetLyricFontSize(timed: true),
                TextAlignment = TextAlignment.Left,
                FontWeight = FontWeights.Bold,
                Opacity = 0.20,
                Margin = new Thickness(12, 12, 12, 12)
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextBrush");
            text.MouseLeftButtonUp += async (_, e) =>
            {
                if (!spotify.CanSeek || spotify.Duration <= TimeSpan.Zero || trackLyrics != lyrics)
                    return;

                e.Handled = true;
                SetBrowsingLyrics(false);
                var seekPosition = line.Start + TimeSpan.FromMilliseconds(lyricOffsetMilliseconds);
                await SeekSpotifyAsync(Math.Clamp(seekPosition.TotalSeconds / spotify.Duration.TotalSeconds, 0, 1));
            };
            lyricRows.Add(text);
            LyricLines.Children.Add(text);
        }

        lyricsBottomSpacer = new Border();
        LyricLines.Children.Add(lyricsBottomSpacer);
        RenderActiveLyric(spotify.Duration > TimeSpan.Zero ? spotify.Position : null);
    }

    private string FormatLyricText(string text) => lyricsExpanded || playbackStacked
        ? text
        : string.Join("\n", text.Split('\n').Select(line => BalanceLyric(line.TrimEnd('\r'))));

    private static string BalanceLyric(string text)
    {
        // Keep short phrases together and split longer phrases between words.
        if (text.Length < 36 || text.Contains('\n'))
            return text;

        var middle = text.Length / 2;
        var before = text.LastIndexOf(' ', middle);
        var after = text.IndexOf(' ', middle);
        var split = before < 0 || (after >= 0 && after - middle < middle - before) ? after : before;
        return split > 0 && split < text.Length - 1
            ? text[..split].TrimEnd() + "\n" + text[(split + 1)..].TrimStart()
            : text;
    }

    private void RenderActiveLyric(TimeSpan? position)
    {
        if (trackLyrics is not { Lines.Count: > 0 } lyrics || lyricRows.Count == 0)
            return;

        var index = position is { } value ? lyrics.LineAt(value - TimeSpan.FromMilliseconds(lyricOffsetMilliseconds)) : -1;
        if (index == lyrics.Lines.Count - 1)
            while (index > 0 && string.IsNullOrWhiteSpace(lyrics.Lines[index].Text))
                index--;
        if (index == activeLine)
            return;

        var previousIndex = activeLine;
        var animate = previousIndex >= 0 && index == previousIndex + 1 && spotify.IsPlaying && SystemParameters.ClientAreaAnimation;
        activeLine = index;
        for (var row = 0; row < lyricRows.Count; row++)
        {
            if (Math.Abs(row - Math.Max(0, previousIndex)) > 2 && Math.Abs(row - Math.Max(0, index)) > 2)
                continue;
            var line = lyricRows[row];
            var opacity = row == index ? 1.0 : Math.Abs(row - Math.Max(0, index)) switch
            {
                <= 1 => 0.66,
                2 => 0.39,
                _ => 0.20
            };
            if ((double)line.GetAnimationBaseValue(OpacityProperty) == opacity)
                continue;
            var previous = line.Opacity;
            line.BeginAnimation(OpacityProperty, null);
            line.Opacity = opacity;
            if (animate && (row == index || row == previousIndex) && Math.Abs(previous - opacity) > 0.01)
                line.BeginAnimation(OpacityProperty, Transition(previous, opacity));
        }
        PositionActiveLyric(animate);
    }

    private double GetLyricFontSize(bool timed)
    {
        var width = LyricScroll.ActualWidth;
        var size = lyricsExpanded || playbackStacked ? Math.Clamp(width / 19, 30, 52) : (timerHidden ? Math.Clamp(width / 16, 30, 42) : Math.Clamp(width / 18, 27, 34));
        return timed ? size : size * 0.86;
    }

    private void UpdateLyricTypography()
    {
        var size = GetLyricFontSize(lyricRows.Count > 0);
        foreach (var line in LyricLines.Children.OfType<TextBlock>())
        {
            if (Math.Abs(line.FontSize - size) >= 0.1)
                line.FontSize = size;
        }
    }

    private void LyricScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            var width = LyricScroll.ViewportWidth;
            if (width > 0)
            {
                var inset = width * (lyricsExpanded ? 0.05 : 0.025);
                LyricLines.HorizontalAlignment = lyricsExpanded || playbackStacked ? HorizontalAlignment.Center : HorizontalAlignment.Left;
                LyricLines.Margin = lyricsExpanded || playbackStacked ? new Thickness(0) : new Thickness(inset, 0, 0, 0);
                LyricLines.Width = width * (lyricsExpanded || playbackStacked ? 0.90 : 0.79);
            }
            UpdateLyricTypography();
            PositionActiveLyric();
        }, DispatcherPriority.Loaded);
    }

    private bool browsingLyrics;

    private void SetBrowsingLyrics(bool browsing)
    {
        if (browsingLyrics == browsing) return;
        if (browsing)
            StopLyricMotion();
        browsingLyrics = browsing;
        SyncLyrics.Visibility = browsing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncLyrics_Click(object sender, RoutedEventArgs e)
    {
        SetBrowsingLyrics(false);
        PositionActiveLyric();
    }

    private void LyricsPan(object sender, ManipulationDeltaEventArgs e)
    {
        if (lyricsExpanded && lyricRows.Count > 0 && e.DeltaManipulation.Translation.Y != 0)
            SetBrowsingLyrics(true);
    }

    private void LyricsNavigation_KeyDown(object sender, KeyEventArgs e)
    {
        if (lyricsExpanded && lyricRows.Count > 0 && e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
            SetBrowsingLyrics(true);
    }

    private void LyricScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Keep the page itself scrollable on small windows while synced lyrics follow playback.
        if (lyricRows.Count > 0)
        {
            if (lyricsExpanded)
            {
                SetBrowsingLyrics(true);
                LyricScroll.ScrollToVerticalOffset(LyricScroll.VerticalOffset - e.Delta * 0.7);
            }
            else
                MainContent.ScrollToVerticalOffset(MainContent.VerticalOffset - e.Delta / 3.0);
            e.Handled = true;
        }
    }

    private static DoubleAnimation Transition(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(320))
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        FillBehavior = FillBehavior.Stop
    };

    private void PositionActiveLyric() => PositionActiveLyric(false);

    private void PositionActiveLyric(bool animate)
    {
        var previousOffset = LyricScroll.VerticalOffset - ((LyricLines.RenderTransform as TranslateTransform)?.Y ?? 0);
        StopLyricMotion();
        if (browsingLyrics || !LyricScroll.IsVisible || lyricRows.Count == 0 || lyricsBottomSpacer is null)
            return;

        var height = LyricScroll.ActualHeight;
        lyricsBottomSpacer.Height = Math.Min(36, height * 0.12);
        LyricLines.UpdateLayout();
        var index = Math.Max(0, activeLine);
        var line = lyricRows[index];
        var top = line.TranslatePoint(new Point(0, 0), LyricLines).Y;
        var target = top - Math.Max(5, (height - line.ActualHeight) * 0.44);
        if (index > 0)
        {
            var previousTop = lyricRows[index - 1].TranslatePoint(new Point(0, 0), LyricLines).Y;
            if (top + line.ActualHeight - previousTop + 10 <= height)
                target = Math.Min(target, previousTop - 5);
        }
        target = Math.Clamp(target, 0, LyricScroll.ScrollableHeight);
        if (Math.Abs(target - LyricScroll.VerticalOffset) <= 0.5)
            return;

        if (animate && Math.Abs(target - previousOffset) < height)
        {
            lyricScrollTransition = (_, args) =>
            {
                if (args.VerticalChange == 0)
                    return;

                StopLyricMotion();
                var translation = new TranslateTransform();
                LyricLines.RenderTransform = translation;
                translation.BeginAnimation(TranslateTransform.YProperty, Transition(args.VerticalOffset - previousOffset, 0));
            };
            LyricScroll.ScrollChanged += lyricScrollTransition;
        }
        LyricScroll.ScrollToVerticalOffset(target);
    }

    private void StopLyricMotion()
    {
        if (lyricScrollTransition is not null)
        {
            LyricScroll.ScrollChanged -= lyricScrollTransition;
            lyricScrollTransition = null;
        }
        LyricLines.ClearValue(RenderTransformProperty);
    }
}
