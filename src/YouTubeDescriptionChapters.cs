using MediaBrowser.Model.Entities;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Emby.YouTubePlugin
{
    // These are explicitly written timestamp/title navigation markers from an
    // item's description, not proof that YouTube enabled automatic chapters.
    // YouTube's own rules apply: the first mark at zero, at least three of
    // them, ascending, none shorter than ten seconds.
    // No network, inferred titles, fabricated zero marker or free-text seeking.
    internal static class YouTubeDescriptionChapters
    {
        private const long MinimumChapterTicks = 10 * TimeSpan.TicksPerSecond;
        private const long MaximumDurationTicks = 31L * 24 * 60 * 60 * TimeSpan.TicksPerSecond;
        private const int MaximumLineCharacters = 512;
        // Headings, credits or links between two marks; more text ends the list.
        private const int MaximumLinesBetween = 5;
        private const string Clock = @"[0-9]{1,3}:[0-9]{2}(?::[0-9]{2})?(?!:?[0-9])";
        private const string Dash = @"[-–—―−~→]";
        private const string Open = @"[\[(【（]", Close = @"[\])】）]";
        private const string RangeEnd = @"(?:" + Close + @"?\s*(?:" + Dash + @"|to\b|bis\b)\s*" + Open + "?" + Clock + ")?";
        // "0:00 Intro", "• [0:00] - Intro", "1. 00:00 – 00:54 Intro"
        private static readonly Regex TimeFirst = Pattern(@"\A[^\p{L}\p{N}]*(?:[0-9]{1,3}[^\p{L}\p{N}:]+)?(?<time>" + Clock + ")" + RangeEnd
            + @"(?![A-Za-z%])[\])}】）』」*_]*[.:,;]?");
        // "Intro 0:00", "Intro ..... (0:00 - 0:54)"
        private static readonly Regex TimeLast = Pattern("(?:" + Open + @"\s*|(?<![\p{L}\p{N}:]))(?<time>" + Clock + ")" + RangeEnd + @"\s*" + Close + @"?\s*\z");
        // "Intro (00:54)", "Intro - 00:54": the end or the length, not the title.
        private static readonly Regex TimeBehindTitle = Pattern(@"\s*(?:" + Dash + @"\s*" + Clock + "|" + Open + @"\s*" + Clock + RangeEnd + @"\s*" + Close + @")\s*\z");
        private static readonly Regex Address = Pattern(@"\bhttps?://\S+");
        // Behind the time: "19:00 Uhr", "7:00 PM". Not "am", a German title can
        // begin with it.
        private static readonly Regex TimeOfDay = Pattern(@"\A\s*(?:[Uu]hr|[AP]M|pm|[aApP]\.[mM]\.)(?!\p{L})");
        private static readonly char[] Separators = " -–—―−~→⇒➜►▶»›|•·=:".ToCharArray();
        private static readonly char[] Leaders = Separators.Concat(".…_").ToArray();

        private static Regex Pattern(string pattern) =>
            new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        // Vague: a time of day or no title. A mark within the list ("3:20 Uhr
        // ausbauen" of a watchmaker), behind other text an appointment.
        private readonly record struct Mark(long Ticks, string Title, bool TimeFirst, bool Vague);

        internal static ChapterInfo[] Read(string? description, long? durationTicks)
        {
            if (string.IsNullOrWhiteSpace(description) || description.Length > YouTubeDirectMetadata.MaximumDescriptionCharacters
                || durationTicks is not > 0 || durationTicks > MaximumDurationTicks)
                return Array.Empty<ChapterInfo>();
            var lines = description.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines.Length > 2048) return Array.Empty<ChapterInfo>();
            var marks = lines.Select(ReadMark).ToArray();
            // Other times can stand in front of the list ("live at 20:00"), so
            // every mark at zero is tried as the beginning of one.
            for (var first = 0; first < marks.Length; first++)
                if (marks[first]?.Ticks == 0 && ReadList(lines, marks, first, durationTicks.Value) is { } chapters)
                    return chapters;
            return Array.Empty<ChapterInfo>();
        }

        private static ChapterInfo[]? ReadList(string[] lines, Mark?[] marks, int first, long durationTicks)
        {
            var list = new List<Mark> { marks[first]!.Value };
            var between = 0;
            var gap = false; // Something else since the last mark, if only a blank line.
            for (var index = first + 1; index < lines.Length && between <= MaximumLinesBetween; index++)
            {
                if (marks[index] is not Mark mark || mark.TimeFirst != list[0].TimeFirst || gap && mark.Vague)
                {
                    if (!string.IsNullOrWhiteSpace(lines[index])) between++;
                    gap = true;
                    continue;
                }
                if (mark.Ticks == 0) break; // A second list, often in another language.
                if (mark.Ticks <= list[^1].Ticks || mark.Ticks >= durationTicks)
                {
                    if (gap) break; // Ordinary text behind the list.
                    return null;
                }
                list.Add(mark);
                between = 0;
                gap = false;
            }
            // Descriptions are plain text; markup is no title.
            if (list.Count < 3 || list.Count > YouTubeDirectMetadata.MaximumChapters
                || list.Any(mark => mark.Title.Length == 0 || mark.Title.IndexOfAny(new[] { '<', '>' }) >= 0)
                || list.Zip(list.Skip(1).Select(mark => mark.Ticks).Append(durationTicks), (mark, end) => end - mark.Ticks)
                    .Any(length => length < MinimumChapterTicks))
                return null;
            return list.Select((mark, index) => new ChapterInfo
            {
                Name = mark.Title, StartPositionTicks = mark.Ticks, ChapterIndex = index,
                MarkerType = MarkerType.Chapter
            }).ToArray();
        }

        private static Mark? ReadMark(string line)
        {
            if (line.Length > MaximumLineCharacters || !line.Contains(':')) return null;
            var match = TimeFirst.Match(line);
            var timeFirst = match.Success;
            if (!timeFirst) match = TimeLast.Match(line);
            if (!match.Success) return null;
            var parts = match.Groups["time"].Value.Split(':').Select(part => int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
            if (parts.Skip(1).Any(part => part > 59)) return null;
            var seconds = parts.Aggregate(0L, (sum, part) => sum * 60 + part);
            var text = timeFirst ? line[match.Length..] : line[..match.Index];
            var title = TimeBehindTitle.Replace(Address.Replace(text, string.Empty), string.Empty);
            title = new string(title.Select(character => char.IsControl(character) || char.IsWhiteSpace(character) ? ' ' : character).ToArray());
            title = timeFirst ? title.TrimStart(Separators).TrimEnd() : title.TrimStart(Separators).TrimEnd(Leaders);
            return new Mark(seconds * TimeSpan.TicksPerSecond,
                YouTubeDirectMetadata.LimitText(title, YouTubeDirectMetadata.MaximumChapterTitleCharacters), timeFirst,
                title.Length == 0 || timeFirst && TimeOfDay.IsMatch(text));
        }
    }
}
