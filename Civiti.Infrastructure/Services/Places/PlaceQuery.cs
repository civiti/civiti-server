using System.Text.RegularExpressions;

namespace Civiti.Infrastructure.Services.Places;

/// <summary>A house number as somebody typed it.</summary>
/// <param name="High">The end of a typed range such as 49-53, else 0.</param>
internal sealed record TypedNumber(int Low, string Suffix, int High, string HighSuffix)
{
    public override string ToString() => High == 0 ? $"{Low}{Suffix}" : $"{Low}{Suffix}-{High}{HighSuffix}";
}

/// <param name="CanBeUnfinished">Whether it is the last word, which people may still be typing.</param>
internal sealed record TypedWord(string Text, string[] FullForms, bool CanBeUnfinished)
{
    private bool? _isMisspelledRank;

    /// <summary>Asked for every name in the index, so worked out only once.</summary>
    public bool IsMisspelledRank => _isMisspelledRank ??= PlaceText.IsMisspelledRank(Text);

    public bool IsNumeric { get; } = char.IsDigit(Text[0]);

    /// <summary>A word that may be missing from the name without making it another street.</summary>
    public WordRole Role { get; } = IsCity(Text) ? WordRole.Filler
        : FullForms.Length > 0 ? PlaceText.RoleOf(FullForms[0]) : PlaceText.RoleOf(Text);

    public static bool IsCity(string word) => word is "bucuresti" or "bucharest" or "romania";
}

/// <summary>One way to read a query: which words are the name and which one, if any, is the number.</summary>
/// <param name="Penalty">How unusual the reading is, e.g. a number in front of the street.</param>
/// <param name="LandmarksOnly">
/// Set when "nr" says that the number is a house number: "Școala nr. 5" is still a name.
/// </param>
/// <param name="AfterNumber">
/// The first of the words typed after the house number. All other digits must be in the name: a number
/// that somebody typed is never left out in silence.
/// </param>
/// <param name="SplitsRange">Set when "1-20" is read as number 20 on a street that ends in 1.</param>
internal sealed record Reading(
    TypedWord[] Words, TypedNumber? Number, float Penalty, bool LandmarksOnly = false, int AfterNumber = int.MaxValue,
    bool SplitsRange = false);

/// <summary>
/// Reads typed text. A number is not decided here: in "13 septembrie 90" and "1 decembrie 1918" only
/// the street names tell which number is the house, so every reading is kept and scored.
/// </summary>
internal sealed partial class PlaceQuery
{
    private const string Units = "bl|bloc|blocul|sc|scara|et|etaj|etajul|ap|apart|apartament|apartamentul|"
        + "corp|corpul|interfon|int|cam|camera|tronson|tr|parter|lot";

    private static readonly HashSet<string> UnitWords = [.. Units.Split('|')];

    private const int MaxNumbersTried = 4;

    /// <summary>More than any address needs; it keeps pasted text from costing more than a search should.</summary>
    private const int MaxWords = 12;

    public IReadOnlyList<Reading> Readings { get; }

    /// <summary>The sector somebody typed ("sector 4"), or 0.</summary>
    public int Sector { get; }

    private PlaceQuery(IReadOnlyList<Reading> readings, int sector)
    {
        Readings = readings;
        Sector = sector;
    }

    [GeneratedRegex("^(?<low>[1-9][0-9]{0,3})(?<suffix>bis|[a-z]{1,2}[0-9]{0,2})?(-(?<high>[1-9][0-9]{0,3})(?<highSuffix>bis|[a-z][0-9]{0,2})?)?$")]
    private static partial Regex HouseNumberPattern();

    public static PlaceQuery Parse(string text)
    {
        var plain = PostcodeAndCity().Replace(PlaceText.Plain(text), " ");
        plain = UnitWithSlash().Replace(plain, "$1"); // "bl. M5/3"
        // "49 - 53" is one number, "1918 - 12" is the end of a name and a number.
        plain = TwoNumbers().Replace(plain, pair => IsRange(pair) ? $"{pair.Groups[1]}-{pair.Groups[3]}" : $"{pair.Groups[1]} {pair.Groups[3]}");
        // Somebody who is still typing did not finish the last word.
        var unfinished = plain.Length > 0 && char.IsLetterOrDigit(plain[^1]);

        List<string> parts = [];
        foreach (var part in PlaceText.Split(plain))
        {
            var joined = part.Replace("-", string.Empty);
            if (NumberThenWord().Match(part) is { Success: true } glued)
            {
                parts.Add(glued.Groups[1].Value); // "13septembrie"
                parts.Add(glued.Groups[2].Value);
            }
            else if (!part.Contains('-') || PlaceText.FullForms(joined).Length > 0)
            {
                parts.Add(joined); // "b-dul", "p-ta"
            }
            else if (HouseNumberPattern().IsMatch(part))
            {
                parts.Add(part);
            }
            else if (part.IndexOf('-') is var dash && HouseNumberPattern().IsMatch(part[(dash + 1)..]))
            {
                parts.AddRange(part[..dash], part[(dash + 1)..]); // "decebal-25-29"
            }
            else
            {
                parts.AddRange(part.Split('-', StringSplitOptions.RemoveEmptyEntries));
            }
        }

        var forced = -1;
        List<string> words = DropUnits(parts, ref forced);
        var sector = TakeSector(words, ref forced);
        if (words.Count > MaxWords)
        {
            words.RemoveRange(MaxWords, words.Count - MaxWords);
        }

        List<Reading> readings = [];
        var numbers = 0;
        for (var i = words.Count - 1; i >= 0 && numbers < MaxNumbersTried; i--)
        {
            if (forced >= 0 && i != forced || !HouseNumberPattern().IsMatch(words[i]))
            {
                continue;
            }
            numbers++;
            AddNumber(words, i);
            // "carol 1-20" is number 20 on Carol I
            if (forced < 0 && words[i].Split('-') is [var first, var second])
            {
                AddNumber([.. words[..i], first, second, .. words[(i + 1)..]], i + 1, splitsRange: true);
            }
        }
        Add(words, -1, 0);

        return new PlaceQuery(readings, sector);

        void AddNumber(List<string> from, int at, bool splitsRange = false)
        {
            // "5 a" and "5 bis" are one number, but "13 s" may be the start of "13 Septembrie".
            var hasSuffix = at + 1 < from.Count && from[at].All(char.IsDigit)
                && (from[at + 1] == "bis" || from[at + 1] is [>= 'a' and <= 'z']);
            if (hasSuffix)
            {
                Add(from, at, 2, splitsRange);
            }
            Add(from, at, 1, splitsRange);
        }

        void Add(List<string> from, int at, int length, bool splitsRange = false)
        {
            List<TypedWord> name = [];
            var nameAfter = 0;
            for (var i = 0; i < from.Count; i++)
            {
                if (i >= at && i < at + length)
                {
                    continue;
                }
                // The second 1 of "1/1" is a flat, not the start of "13 Septembrie".
                var isFlat = at >= 0 && i > at && from[i].All(char.IsDigit);
                name.Add(new TypedWord(from[i], PlaceText.FullForms(from[i]), unfinished && i == from.Count - 1 && !isFlat));
                if (at >= 0 && i > at)
                {
                    nameAfter++;
                }
            }
            // "strada 5": the number has to be part of the name. In "strada bucuresti 5" the city is the name.
            if (name.Count == 0 || at >= 0 && name.All(w => w.Role is WordRole.StreetType or WordRole.Filler)
                && !(at > 0 && TypedWord.IsCity(from[at - 1])))
            {
                return;
            }
            TypedNumber? number = at < 0 ? null : ParseNumber(string.Concat(from.Skip(at).Take(length)));
            readings.Add(new Reading([.. name], number, nameAfter == 0 ? 0 : 4,
                LandmarksOnly: at < 0 && numbers > 0 && forced >= 0, AfterNumber: at < 0 ? int.MaxValue : at, splitsRange));
        }
    }

    /// <summary>The same limit as in scripts/build-places-data.py.</summary>
    private static bool IsRange(Match pair) =>
        Math.Abs(int.Parse(pair.Groups[2].Value) - int.Parse(pair.Groups[4].Value)) <= 100;

    /// <summary>Block, staircase, floor and flat say nothing about the place on the map.</summary>
    private static List<string> DropUnits(List<string> parts, ref int forced)
    {
        List<string> words = [];
        var sawNumber = false;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part is "nr" or "numar" or "numarul" && i + 1 < parts.Count && char.IsDigit(parts[i + 1][0]))
            {
                forced = words.Count;
                continue;
            }
            if (UnitWords.Contains(part))
            {
                var value = i + 1 < parts.Count ? parts[i + 1] : null;
                // Without a value or a number before it this is a word like any other: "ap" can be
                // the start of Apărătorii, "int" is Intrarea.
                var isUnit = value is null
                    ? sawNumber && part != "int"
                    : (sawNumber || value.Any(char.IsDigit)) && (part != "int" || sawNumber) && (part != "int" || value.Length <= 3);
                if (isUnit)
                {
                    i++;
                    continue;
                }
            }
            sawNumber |= char.IsDigit(part[0]) && words.Count > 0;
            words.Add(part);
        }
        return words;
    }

    private static int TakeSector(List<string> words, ref int forced)
    {
        for (var i = 0; i < words.Count; i++)
        {
            var takes = words[i] switch
            {
                "sector" or "sectorul" or "sect" or "sec" when i + 1 < words.Count && words[i + 1] is [>= '1' and <= '6'] => 2,
                ['s', >= '1' and <= '6'] when i > 0 => 1,
                "sector" or "sectorul" when i > 0 && i == words.Count - 1 => 1, // the number is still to come
                _ => 0
            };
            // "Primăria Sectorului 4" is a name; there the words before it are the kind of place.
            if (takes == 0 || i == 0 && words.Count == takes)
            {
                continue;
            }
            var last = words[i + takes - 1][^1];
            words.RemoveRange(i, takes);
            if (forced > i)
            {
                forced -= takes;
            }
            return char.IsDigit(last) ? last - '0' : 0;
        }
        return 0;
    }

    private static TypedNumber ParseNumber(string text)
    {
        Match match = HouseNumberPattern().Match(text);
        var low = int.Parse(match.Groups["low"].Value);
        var high = match.Groups["high"].Success ? int.Parse(match.Groups["high"].Value) : 0;
        var suffix = Suffix(match.Groups["suffix"].Value);
        var highSuffix = Suffix(match.Groups["highSuffix"].Value);
        return high == 0 || high == low ? new TypedNumber(low, suffix, 0, string.Empty)
            : high > low ? new TypedNumber(low, suffix, high, highSuffix)
            : new TypedNumber(high, highSuffix, low, suffix);
    }

    /// <summary>Written as in the data: "14A", "14 bis".</summary>
    private static string Suffix(string typed) => typed == "bis" ? " bis" : typed.ToUpperInvariant();

    [GeneratedRegex("^([0-9]{1,4})(?!bis$)([a-z]{3,})$")]
    private static partial Regex NumberThenWord();

    [GeneratedRegex(@"(?<![0-9])(([0-9]{1,4})[a-z]?)\s*-\s*(([0-9]{1,4})[a-z]?)(?![0-9])")]
    private static partial Regex TwoNumbers();

    [GeneratedRegex($@"(\b({Units})\b[\s.]*[a-z]{{0,2}}[0-9]{{1,4}}[a-z]?)/[0-9a-z]{{1,4}}")]
    private static partial Regex UnitWithSlash();

    /// <summary>"cod poștal 040123", "CP 040123", a postcode alone, and the first word of "Municipiul București".</summary>
    [GeneratedRegex(@"\bcod(ul)?[\s.]+postal\b[\s:.]*[0-9]*|(\b(cod|c\.?\s?p)[\s:.]*)?(?<![0-9])[0-9]{6}(?![0-9])"
        + @"|\b(municipiul|mun|orasul|oras|localitatea|loc|judetul|jud)\b[\s.]*(?=bucur)")]
    private static partial Regex PostcodeAndCity();
}
