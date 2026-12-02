using System.Globalization;
using System.Text.Json;

namespace SleepTimer;

// Reads the block-sequence representation used by LRCLIB's Lyricsfile responses.
internal static class LyricsfileReader
{
    public static IReadOnlyList<LyricLine> Parse(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml) || yaml.Length > 1_000_000)
            return [];

        var lines = new List<LyricLine>();
        FieldSet? line = null;
        FieldSet? word = null;
        var words = new List<LyricWord>();
        var inLines = false;
        var inWords = false;
        var lineIndent = -1;
        var wordIndent = -1;

        void FinishWord()
        {
            if (word is { Start: { } start, Text: { } text } && !string.IsNullOrWhiteSpace(text))
                words.Add(new LyricWord(start, word.End > start ? word.End : null, text));
            word = null;
        }

        void FinishLine()
        {
            FinishWord();
            var start = line?.Start ?? words.FirstOrDefault()?.Start;
            if (line is not null && start.HasValue)
            {
                var text = line.Text ?? string.Concat(words.Select(item => item.Text));
                lines.Add(new LyricLine(start.Value, text.Trim(), words.OrderBy(item => item.Start).ToArray()));
            }
            words.Clear();
            line = null;
            inWords = false;
            wordIndent = -1;
        }

        foreach (var raw in yaml.Split('\n'))
        {
            var value = raw.Trim();
            if (value.Length == 0 || value.StartsWith('#'))
                continue;
            var indent = raw.Length - raw.TrimStart().Length;
            if (!inLines)
            {
                inLines = indent == 0 && value == "lines:";
                continue;
            }
            var sequenceItem = value.StartsWith("- ", StringComparison.Ordinal) || value == "-";
            if (lineIndent < 0 && sequenceItem)
                lineIndent = indent;
            if (indent == 0 && !sequenceItem)
                break;
            if (sequenceItem && indent == lineIndent)
            {
                FinishLine();
                line = new FieldSet();
                Store(line, value.Length > 1 ? value[2..] : "");
                continue;
            }
            if (line is null)
                continue;
            if (indent == lineIndent + 2 && !sequenceItem)
            {
                FinishWord();
                inWords = value == "words:";
                Store(line, value);
                continue;
            }
            if (!inWords)
                continue;
            if (sequenceItem)
            {
                if (wordIndent < 0)
                    wordIndent = indent;
                if (wordIndent == indent)
                {
                    FinishWord();
                    word = new FieldSet();
                    Store(word, value.Length > 1 ? value[2..] : "");
                }
            }
            else if (word is not null && indent == wordIndent + 2)
                Store(word, value);
        }
        FinishLine();
        return lines;
    }

    private static void Store(FieldSet fields, string property)
    {
        var separator = property.IndexOf(':');
        if (separator < 0)
            return;
        var value = property[(separator + 1)..].Trim();
        switch (property[..separator])
        {
            case "text": fields.Text = ReadText(value); break;
            case "start_ms": fields.Start = ReadTime(value); break;
            case "end_ms": fields.End = ReadTime(value); break;
        }
    }

    private static TimeSpan? ReadTime(string value) =>
        double.TryParse(value.Trim('\'', '"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds)
            && milliseconds is >= 0 and <= 86_400_000 ? TimeSpan.FromMilliseconds(milliseconds) : null;

    private static string? ReadText(string value)
    {
        if (value.Length > 1 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'");
        if (value.StartsWith('"'))
        {
            try { return JsonSerializer.Deserialize<string>(value); }
            catch (JsonException) { return null; }
        }
        return value is "|" or ">" or "|-" or ">-" or "~" or "null" ? null : value;
    }

    private sealed class FieldSet
    {
        public string? Text;
        public TimeSpan? Start;
        public TimeSpan? End;
    }
}
