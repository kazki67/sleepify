using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace SleepTimer;

internal sealed record TrackIdentity(string Title, string Artist, string Album);
internal sealed record LyricWord(TimeSpan Start, TimeSpan? End, string Text);
internal sealed record LyricLine(TimeSpan Start, string Text, IReadOnlyList<LyricWord>? Words = null);
internal sealed record TrackLyrics(IReadOnlyList<LyricLine> Lines, string? PlainText, bool Instrumental, string Source = "LRCLIB")
{
    private static readonly Regex Timestamp = new(@"\[(\d{1,4}):([0-5]\d)(?:[.:](\d{1,3}))?\]");
    private static readonly Regex Offset = new(@"(?im)^\s*\[offset:\s*([+-]?\d+)\s*\]");

    public static IReadOnlyList<LyricLine> Parse(string? lrc)
    {
        if (string.IsNullOrWhiteSpace(lrc))
            return [];

        var offset = int.TryParse(Offset.Match(lrc).Groups[1].Value, NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var milliseconds) ? milliseconds : 0;
        var lines = new List<LyricLine>();

        foreach (var line in lrc.Split('\n'))
        {
            var source = line.Trim();
            var tags = Timestamp.Matches(source);
            if (tags.Count == 0 || tags[0].Index != 0)
                continue;

            var end = 0;
            foreach (Match tag in tags)
            {
                if (tag.Index != end)
                    break;
                end += tag.Length;
            }

            var lyric = source[end..].Trim();
            foreach (Match tag in tags)
            {
                if (tag.Index >= end)
                    break;
                var minutes = int.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture);
                var seconds = int.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture);
                var fraction = int.Parse(tag.Groups[3].Value.PadRight(3, '0'), CultureInfo.InvariantCulture);
                var start = TimeSpan.FromMilliseconds(Math.Max(0, (minutes * 60 + seconds) * 1000L + fraction + offset));
                lines.Add(new LyricLine(start, lyric));
            }
        }

        return lines.GroupBy(line => line.Start).OrderBy(group => group.Key)
            .Select(group => new LyricLine(group.Key,
                string.Join("\n", group.Select(line => line.Text).Where(text => text.Length > 0).Distinct())))
            .ToArray();
    }

    public int LineAt(TimeSpan position)
    {
        var low = 0;
        var high = Lines.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Lines[middle].Start <= position)
                low = middle + 1;
            else
                high = middle;
        }
        return low - 1;
    }
}

internal sealed class LyricClient(HttpClient http)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(TrackIdentity Track, int Seconds), Cached> cache = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> cooldowns = new();

    public async Task<TrackLyrics?> FindAsync(TrackIdentity track, TimeSpan duration, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var key = (track, (int)Math.Round(duration.TotalSeconds));
        if (cache.TryGetValue(key, out var saved) && saved.Expires > DateTimeOffset.UtcNow)
        {
            if (saved.Failure is not null)
                throw new HttpRequestException("Lyrics providers unavailable.", null, saved.Failure);
            return saved.Result;
        }

        TrackLyrics? best = null;
        var interrupted = false;
        HttpStatusCode? failure = null;
        var providers = new Func<CancellationToken, Task<TrackLyrics?>>[]
        {
            token => FindLrcLibAsync(track, duration, token),
            token => FindLiriQoAsync(track, duration, token),
            token => FindOvhAsync(track, token)
        };
        for (var index = 0; index < providers.Length; index++)
        {
            if (index == 2 && Quality(best) >= 2)
                break;
            var lookup = providers[index];
            cancellation.ThrowIfCancellationRequested();
            TrackLyrics? candidate;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(index == 1 ? 25 : 8));
            try
            {
                candidate = await lookup(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException or
                OperationCanceledException or System.IO.IOException or NotSupportedException)
            {
                cancellation.ThrowIfCancellationRequested();
                interrupted = true;
                failure ??= (error as HttpRequestException)?.StatusCode ?? HttpStatusCode.ServiceUnavailable;
                continue;
            }
            if (Quality(candidate) > Quality(best))
                best = candidate;
            if (best is { Lines.Count: > 0 })
                break;
        }

        cancellation.ThrowIfCancellationRequested();
        if (cache.Count >= 100)
        {
            var oldest = cache.OrderBy(pair => pair.Value.Expires).FirstOrDefault();
            cache.TryRemove(oldest.Key, out _);
        }
        var cacheMinutes = interrupted && Quality(best) < 3 ? 1 : best is null ? 5 : 180;
        cache[key] = new Cached(best, DateTimeOffset.UtcNow.AddMinutes(cacheMinutes), best is null ? failure : null);
        if (best is null && interrupted)
            throw new HttpRequestException("Lyrics providers unavailable.", null, failure);
        return best;
    }

    private async Task<TrackLyrics?> FindLrcLibAsync(TrackIdentity track, TimeSpan duration, CancellationToken token)
    {
        var title = track.Title.Trim();
        var artist = track.Artist.Trim();
        var matches = await SearchLrcLibAsync(title, artist, token).ConfigureAwait(false);
        var best = SelectLrcLib(matches, track, duration);
        var baseTitle = TitleWithoutCredit(title);
        var lead = LeadArtist(artist);
        if (Quality(best) < 3 && (baseTitle != title || lead != artist))
        {
            var retry = await SearchLrcLibAsync(baseTitle, lead, token).ConfigureAwait(false);
            var alternative = SelectLrcLib(retry, track, duration);
            if (Quality(alternative) > Quality(best))
                best = alternative;
        }
        return best;
    }

    private async Task<LrcRecord[]> SearchLrcLibAsync(string title, string artist, CancellationToken token) =>
        await GetAsync<LrcRecord[]>($"https://lrclib.net/api/search?track_name={Escape(title)}&artist_name={Escape(artist)}",
            token).ConfigureAwait(false) ?? [];

    private static TrackLyrics? SelectLrcLib(IEnumerable<LrcRecord> matches, TrackIdentity track, TimeSpan duration)
    {
        return matches.OfType<LrcRecord>().Where(record => Matches(track, duration, record.TrackName, record.ArtistName, record.Duration))
            .Select(record =>
            {
                var lines = record.HasWordSync ? LyricsfileReader.Parse(record.Lyricsfile) : [];
                if (!lines.Any(line => line.Text.Length > 0))
                    lines = TrackLyrics.Parse(record.SyncedLyrics);
                return (Record: record, Lyrics: MakeResult(lines, record.PlainLyrics, "LRCLIB", record.Instrumental));
            })
            .Where(pair => pair.Lyrics is not null)
            .OrderByDescending(pair => Quality(pair.Lyrics))
            .ThenByDescending(pair => Normalize(pair.Record.TrackName) == Normalize(track.Title))
            .ThenByDescending(pair => Normalize(pair.Record.ArtistName) == Normalize(track.Artist))
            .ThenByDescending(pair => Normalize(pair.Record.AlbumName) == Normalize(track.Album))
            .ThenBy(pair => Math.Abs((pair.Record.Duration ?? 0) - duration.TotalSeconds))
            .Select(pair => pair.Lyrics)
            .FirstOrDefault();
    }

    private async Task<TrackLyrics?> FindLiriQoAsync(TrackIdentity track, TimeSpan duration, CancellationToken token)
    {
        var url = $"https://api.liriqo-alfarrizi.my.id/v1/lyrics?title={Escape(track.Title)}&artist={Escape(track.Artist)}";
        if (!string.IsNullOrWhiteSpace(track.Album))
            url += $"&album={Escape(track.Album)}";
        if (duration > TimeSpan.Zero)
            url += $"&duration={Math.Round(duration.TotalSeconds).ToString(CultureInfo.InvariantCulture)}";
        var response = await GetAsync<QoResponse>(url, token).ConfigureAwait(false);
        if (response is null)
            return null;
        var metadata = response.Metadata;
        if (metadata is not null && !Matches(track, duration, metadata.Title, metadata.Artist, ReadSeconds(metadata.Duration)))
            return null;
        if (metadata is null && Versioned(track.Title))
            return null;

        var candidates = (response.Tracks ?? []).Append(response.Primary).OfType<QoTrack>();
        return candidates.Select(candidate =>
        {
            var lines = (candidate.Timed ?? []).Where(line => line?.Start is >= 0 and <= 86_400_000)
                .Select(line =>
                {
                    var fallbackWords = line.Id is >= 0 && candidate.Words is { } groups && line.Id < groups.Length
                        ? groups[line.Id.Value] : null;
                    var words = (line.Words is { Length: > 0 } ? line.Words : fallbackWords ?? []).Where(word => word?.Start is >= 0 and <= 86_400_000 &&
                            !string.IsNullOrWhiteSpace(word.Text))
                        .Select(word => new LyricWord(TimeSpan.FromMilliseconds(word.Start!.Value),
                            word.End is >= 0 and <= 86_400_000 && word.End > word.Start
                                ? TimeSpan.FromMilliseconds(word.End.Value) : null, word.Text!))
                        .OrderBy(word => word.Start).ToArray();
                    return new LyricLine(TimeSpan.FromMilliseconds(line.Start!.Value), line.Text?.Trim() ?? "", words);
                }).ToArray();
            var plain = candidate.Plain;
            var reportedDuration = ReadSeconds(metadata?.Duration);
            if (duration > TimeSpan.Zero && reportedDuration is null && Versioned(track.Title))
            {
                lines = [];
            }
            else if (!lines.Any(line => line.Text.Length > 0))
                lines = TrackLyrics.Parse(candidate.Lrc).ToArray();
            var upstream = candidate.UpstreamProvider ?? candidate.LyricsSource ?? candidate.Provider;
            return MakeResult(lines, plain, string.IsNullOrWhiteSpace(upstream) ? "LiriQo" : $"LiriQo · {upstream}");
        }).OrderByDescending(Quality).FirstOrDefault();
    }

    private async Task<TrackLyrics?> FindOvhAsync(TrackIdentity track, CancellationToken token)
    {
        var artist = LeadArtist(track.Artist);
        var title = TitleWithoutCredit(track.Title);
        var response = await GetAsync<OvhResponse>($"https://api.lyrics.ovh/v1/{Escape(artist)}/{Escape(title)}", token)
            .ConfigureAwait(false);
        return MakeResult([], response?.Lyrics, "Lyrics.ovh");
    }

    private async Task<T?> GetAsync<T>(string url, CancellationToken token) where T : class
    {
        var uri = new Uri(url);
        if (cooldowns.TryGetValue(uri.Host, out var until) && until > DateTimeOffset.UtcNow)
            throw new HttpRequestException("Lyrics provider is in cooldown.");
        using var response = await http.GetAsync(uri, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var retry = response.Headers.RetryAfter;
            cooldowns[uri.Host] = retry?.Date ?? DateTimeOffset.UtcNow.Add(retry?.Delta ?? TimeSpan.FromSeconds(30));
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token).ConfigureAwait(false);
    }

    private static TrackLyrics? MakeResult(IEnumerable<LyricLine> lines, string? plain, string source, bool instrumental = false)
    {
        var distinct = lines.DistinctBy(line => (line.Start, line.Text)).OrderBy(line => line.Start).ToArray();
        if (distinct.Any(line => !string.IsNullOrWhiteSpace(line.Text)))
            return new TrackLyrics(distinct, plain, false, source);
        if (!string.IsNullOrWhiteSpace(plain))
            return new TrackLyrics([], plain.Trim(), false, source);
        return instrumental ? new TrackLyrics([], null, true, source) : null;
    }

    private static int Quality(TrackLyrics? result) => result switch
    {
        null => 0,
        { Instrumental: true } => 1,
        { Lines.Count: 0 } => 2,
        _ => result.Lines.Any(line => line.Words is { Count: > 0 }) ? 4 : 3
    };

    private static bool Matches(TrackIdentity expected, TimeSpan duration, string? title, string? artist, double? seconds) =>
        Normalize(TitleWithoutCredit(expected.Title)) == Normalize(TitleWithoutCredit(title ?? "")) &&
        (Normalize(expected.Artist) == Normalize(artist) || Normalize(LeadArtist(expected.Artist)) == Normalize(LeadArtist(artist ?? ""))) &&
        (duration <= TimeSpan.Zero || seconds is null || (double.IsFinite(seconds.Value) &&
            Math.Abs(duration.TotalSeconds - seconds.Value) <= 3)) &&
        (!Versioned(expected.Title) || seconds is > 0 || duration <= TimeSpan.Zero);

    private static bool Versioned(string title) =>
        Regex.IsMatch(title, @"\b(remix|live|acoustic|demo|edit|version|slowed|sped up|instrumental|karaoke|remaster(?:ed)?)\b",
            RegexOptions.IgnoreCase);

    private static string TitleWithoutCredit(string title)
    {
        var withoutBracketedCredit = Regex.Replace(title.Trim(), @"\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring)\s+[^)\]]+[)\]]",
            "", RegexOptions.IgnoreCase);
        return Regex.Replace(withoutBracketedCredit, @"\s+(?:feat\.?|ft\.?|featuring)\s+.*$", "",
            RegexOptions.IgnoreCase).TrimEnd(' ', '-', '–');
    }

    private static string LeadArtist(string artist) =>
        Regex.Split(artist.Trim(), @"\s*(?:,|;|\s+(?:feat\.?|ft\.?|featuring)\s+)\s*", RegexOptions.IgnoreCase)[0];

    private static string Normalize(string? value) =>
        string.Concat((value ?? "").Normalize(System.Text.NormalizationForm.FormKD)
            .Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static string Escape(string value) => Uri.EscapeDataString(value.Trim());

    private static double? ReadSeconds(System.Text.Json.JsonElement? value)
    {
        if (value is not { } element)
            return null;
        if (element.ValueKind == System.Text.Json.JsonValueKind.Number && element.TryGetDouble(out var number))
            return number > 0 ? number : null;
        if (element.ValueKind != System.Text.Json.JsonValueKind.String)
            return null;
        var text = element.GetString();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return number > 0 ? number : null;
        return TimeSpan.TryParseExact(text, ["m\\:ss", "mm\\:ss", "h\\:mm\\:ss"],
            CultureInfo.InvariantCulture, out var time) ? time.TotalSeconds : null;
    }

    private sealed record Cached(TrackLyrics? Result, DateTimeOffset Expires, HttpStatusCode? Failure);
    private sealed record LrcRecord(string? TrackName, string? ArtistName, string? AlbumName,
        double? Duration, bool Instrumental, string? PlainLyrics, string? SyncedLyrics, bool HasWordSync, string? Lyricsfile);
    private sealed record QoMetadata(string? Title, string? Artist, System.Text.Json.JsonElement? Duration);
    private sealed record QoResponse(QoMetadata? Metadata, QoTrack? Primary, QoTrack[]? Tracks);
    private sealed record QoTrack(string? Provider, string? UpstreamProvider, string? LyricsSource,
        string? Plain, string? Lrc, QoLine[]? Timed, QoWord[][]? Words);
    private sealed record QoLine(string? Text, long? Start, QoWord[]? Words, int? Id);
    private sealed record QoWord(string? Text, long? Start, long? End);
    private sealed record OvhResponse(string? Lyrics);
}

