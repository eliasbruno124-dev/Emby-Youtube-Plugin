using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Emby.YouTubePlugin
{
    // Source captions use absolute video times. This is a format compatibility
    // boundary, not a seek/timeline mapper or proof of native client rendering.
    // Only a payload that is no caption file is refused. An odd character, tag
    // or cue costs that one place, never the whole track.
    internal static class YouTubeCaptionNormalizer
    {
        internal const string CacheRevision = "plain-vtt-v4";
        // Largest stored file; YouTubeSubtitleDelivery accepts no larger one.
        internal const int MaximumPayloadBytes = 2 * 1024 * 1024;
        // Automatic captions tag and time every word: about 0.5 MiB per hour.
        internal const int MaximumSourceBytes = 16 * 1024 * 1024;
        private const int MaximumCueSourceCharacters = 64 * 1024;
        private const int MaximumCueCharacters = 4096;
        private const int MaximumTagCharacters = 1024;
        private const long MaximumTimestampMilliseconds = 7L * 24 * 60 * 60 * 1000;
        private const long ArtefactMilliseconds = 50;
        private const string Header = "WEBVTT\n\n";
        private static readonly UTF8Encoding LenientUtf8 = new(false, false);
        private static readonly Regex Timing = new(
            @"\A[ \t]*(?:([0-9]{1,4}):)?([0-9]{1,2}):([0-9]{1,2})(?:[.,]([0-9]{1,3}))?[ \t]*-->[ \t]*(?:([0-9]{1,4}):)?([0-9]{1,2}):([0-9]{1,2})(?:[.,]([0-9]{1,3}))?(?:[ \t]|\z)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex Arrow = new("-{2,}>", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // Text is already escaped for VTT.
        private readonly record struct Cue(long Start, long End, string Text);

        internal static bool TryNormalize(byte[]? payload, out byte[] normalized)
        {
            normalized = Array.Empty<byte>();
            if (payload == null || payload.Length == 0 || payload.Length > MaximumSourceBytes)
                return false;
            // Invalid UTF-8 is decoded as U+FFFD and dropped by Clean.
            using var reader = new StreamReader(new MemoryStream(payload, writable: false), LenientUtf8, false);
            string? Next() => reader.ReadLine() is string source ? Clean(source) : null;
            var line = Next();
            if (line == null || !line.StartsWith("WEBVTT", StringComparison.Ordinal)
                || (line.Length > 6 && line[6] != ' ' && line[6] != '\t'))
                return false;
            for (line = Next(); !string.IsNullOrEmpty(line) && !TryTiming(line, out _, out _); line = Next())
            {
                // Mapped transport captions are not absolute source captions.
                // Silently dropping their map would change the timebase.
                if (line.StartsWith("X-TIMESTAMP-MAP", StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            var cues = new List<Cue>();
            var known = new HashSet<Cue>();
            var text = new StringBuilder();
            long start = -1, end = -1;
            bool firstOfBlock = true, comment = false, sorted = true;
            void Finish()
            {
                if (start >= 0 && end > start && end <= MaximumTimestampMilliseconds
                    && PlainText(text.ToString()) is { Length: > 0 } plain)
                {
                    // Automatic captions repeat the finished line for 10 ms
                    // between two windows. It is on screen already; a cue of its
                    // own only makes the line jump and the file twice as large.
                    // Nothing else is merged: a repeated word can be spoken twice.
                    if (end - start <= ArtefactMilliseconds && cues.Count > 0 && cues[^1] is var last
                        && start - last.End is >= 0 and <= ArtefactMilliseconds && LastLine(last.Text) == plain)
                        cues[^1] = last with { End = end };
                    // YouTube delivers some styled tracks with every cue twice,
                    // character for character; burned in, both lines are visible.
                    else if (known.Add(new Cue(start, end, plain)))
                    {
                        sorted &= cues.Count == 0 || start >= cues[^1].Start;
                        cues.Add(new Cue(start, end, plain));
                    }
                }
                start = -1;
                text.Clear();
            }
            for (; line != null; line = Next())
            {
                if (line.Length == 0)
                {
                    Finish();
                    firstOfBlock = true;
                    comment = false;
                    continue;
                }
                if (firstOfBlock)
                    comment = line is "STYLE" or "REGION" or "NOTE" || line.StartsWith("NOTE ", StringComparison.Ordinal)
                        || line.StartsWith("NOTE\t", StringComparison.Ordinal);
                firstOfBlock = false;
                if (comment)
                    continue;
                if (TryTiming(line, out var from, out var to))
                {
                    Finish();
                    (start, end) = (from, to);
                }
                else if (start >= 0 && text.Length < MaximumCueSourceCharacters)
                {
                    if (text.Length > 0) text.Append('\n');
                    text.Append(line, 0, Math.Min(line.Length, MaximumCueSourceCharacters - text.Length));
                }
                // Anything else is an identifier or a cue with an unreadable time.
            }
            Finish();
            if (cues.Count == 0)
                return false;
            if (!sorted)
                cues = cues.OrderBy(cue => cue.Start).ToList();
            normalized = Write(cues);
            return true;
        }

        private static byte[] Write(List<Cue> cues)
        {
            if (Header.Length + cues.Sum(Size) > MaximumPayloadBytes)
            {
                // The two-line windows of automatic captions carry every line
                // twice. One line per window keeps all words of a very long video.
                for (var index = cues.Count - 1; index > 0; index--)
                {
                    var repeated = LastLine(cues[index - 1].Text) + "\n";
                    if (cues[index].Text.StartsWith(repeated, StringComparison.Ordinal))
                        cues[index] = cues[index] with { Text = cues[index].Text[repeated.Length..] };
                }
            }
            var output = new StringBuilder(Header);
            var bytes = Header.Length;
            foreach (var cue in cues)
            {
                bytes += Size(cue);
                if (bytes > MaximumPayloadBytes)
                {
                    YouTubeChannel.LogPublic("[YT] A caption track is larger than " + MaximumPayloadBytes / 1024 / 1024
                        + " MiB; it ends at " + Timestamp(cue.Start) + ".");
                    break;
                }
                output.Append(Timestamp(cue.Start)).Append(" --> ").Append(Timestamp(cue.End)).Append('\n')
                    .Append(cue.Text).Append("\n\n");
            }
            return LenientUtf8.GetBytes(output.ToString());
        }

        // Two times of up to 13 characters, the arrow and three line feeds.
        private static int Size(Cue cue) => 34 + LenientUtf8.GetByteCount(cue.Text);

        private static string LastLine(string text) => text[(text.LastIndexOf('\n') + 1)..];

        private static string Timestamp(long milliseconds) => string.Create(CultureInfo.InvariantCulture,
            $"{milliseconds / 3600000:00}:{milliseconds / 60000 % 60:00}:{milliseconds / 1000 % 60:00}.{milliseconds % 1000:000}");

        // Geometry, regions and alignment behind the times are not copied.
        private static bool TryTiming(string line, out long start, out long end)
        {
            start = end = 0;
            if (!line.Contains("-->", StringComparison.Ordinal))
                return false;
            var match = Timing.Match(line);
            if (!match.Success)
                return false;
            long Read(int group)
            {
                long Number(int offset) => match.Groups[group + offset].Success
                    ? long.Parse(match.Groups[group + offset].Value, NumberStyles.None, CultureInfo.InvariantCulture) : 0;
                var fraction = match.Groups[group + 3].Value.PadRight(3, '0');
                return ((Number(0) * 60 + Number(1)) * 60 + Number(2)) * 1000 + int.Parse(fraction, NumberStyles.None, CultureInfo.InvariantCulture);
            }
            start = Read(1);
            end = Read(5);
            return true;
        }

        private static string PlainText(string source)
        {
            var stripped = new StringBuilder(source.Length);
            for (var index = 0; index < source.Length; index++)
            {
                var close = source[index] == '<'
                    ? source.IndexOf('>', index + 1, Math.Min(MaximumTagCharacters, source.Length - index - 1)) : -1;
                if (close < 0 || !IsMarkup(source[(index + 1)..close], out var lineBreak))
                {
                    stripped.Append(source[index]);
                    continue;
                }
                if (lineBreak) stripped.Append('\n');
                index = close;
            }
            // Decode entities only after tags have been removed, so escaped
            // literal markup stays visible text, never an active tag.
            var decoded = Clean(WebUtility.HtmlDecode(stripped.ToString())).Replace('\r', '\n');
            // An arrow in the text can pass for a timing line in SRT and VTT.
            decoded = Arrow.Replace(decoded, "->");
            if (decoded.Length > MaximumCueCharacters)
                decoded = decoded[..(char.IsHighSurrogate(decoded[MaximumCueCharacters - 1]) ? MaximumCueCharacters - 1 : MaximumCueCharacters)];
            var escaped = new StringBuilder(decoded.Length);
            foreach (var line in decoded.Split('\n'))
            {
                if (!line.Any(IsVisible)) continue;
                if (escaped.Length > 0) escaped.Append('\n');
                foreach (var character in line)
                {
                    switch (character)
                    {
                        case '&': escaped.Append("&amp;"); break;
                        case '<': escaped.Append("&lt;"); break;
                        case '>': escaped.Append("&gt;"); break;
                        default: escaped.Append(character); break;
                    }
                }
            }
            return escaped.ToString();
        }

        // WebVTT and SRT markup without the brackets. "<3" or "a < b" is text.
        private static bool IsMarkup(string tag, out bool lineBreak)
        {
            lineBreak = false;
            if (tag.Contains('<') || tag.Contains('\n'))
                return false;
            if (tag.Length >= 9 && tag[^4] == '.' && tag[^7] == ':'
                && tag.All(character => character is >= '0' and <= '9' or ':' or '.'))
                return true; // Time of the next word.
            var name = tag.StartsWith('/') ? tag[1..] : tag;
            var boundary = name.IndexOfAny(new[] { '.', ' ', '\t', '/' });
            if (boundary >= 0) name = name[..boundary];
            name = name.ToLowerInvariant();
            lineBreak = name == "br";
            return lineBreak || name is "b" or "i" or "u" or "c" or "v" or "lang" or "ruby" or "rt" or "font";
        }

        private static bool IsVisible(char character) => !char.IsWhiteSpace(character)
            && char.GetUnicodeCategory(character) != UnicodeCategory.Format;

        // Control characters break SRT and VTT readers or show as boxes. The
        // direction marks of Arabic and Hebrew captions are ordinary text.
        private static string Clean(string text)
        {
            static bool Keep(char character) => character is '\t' or '\r' or '\n'
                || !char.IsControl(character) && character is not ('\u2028' or '\u2029' or '\uFEFF' or '\uFFFD' or '\uFFFE' or '\uFFFF');
            if (text.All(Keep))
                return text;
            var result = new StringBuilder(text.Length);
            foreach (var character in text)
            {
                if (Keep(character)) result.Append(character);
                else if (char.IsWhiteSpace(character)) result.Append(' '); // Vertical tab, form feed, NEL, line separators.
            }
            return result.ToString();
        }
    }
}
