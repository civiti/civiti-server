using System.Numerics;

namespace Civiti.Infrastructure.Services.Places;

/// <summary>How well one name answers one reading of a query.</summary>
/// <param name="Entry">Position in the list the index was built from.</param>
/// <param name="Quality">How well the typed words fit, 1 when every one is spelled as in the name.</param>
/// <param name="Coverage">How much of the name was typed, 0 to 1.</param>
/// <param name="IsAlias">Whether it was another name of the place that matched, not the one shown.</param>
/// <param name="IsOldName">Whether that other name is a former one.</param>
/// <param name="NamesLandmark">Whether a word such as "parcul" or "metrou" was typed and matched.</param>
/// <param name="IsWhole">Whether the name and the words typed are the same, up to the street type.</param>
/// <param name="ReadsOneAsNumeral">Whether a typed 1 was taken for the "I" of "Carol I".</param>
/// <param name="WordsLeftOut">How many of the words typed are not in the name.</param>
/// <param name="NumbersLeftOut">How many of the numbers typed are neither in the name nor the house number.</param>
internal readonly record struct NameMatch(
    int Entry, float Score, float Quality, float Coverage, string Name, bool IsAlias = false, bool IsOldName = false,
    bool NamesLandmark = false, bool IsWhole = false, bool ReadsOneAsNumeral = false,
    int WordsLeftOut = 0, int NumbersLeftOut = 0);

/// <summary>
/// Finds names by the words typed, in any order, unfinished or with a typing mistake. There are only
/// about 9,000 names, so every name is scored for every query; no search structure is needed.
/// </summary>
internal sealed class NameIndex
{
    /// <param name="Entry">Which street or landmark this is a name of.</param>
    private readonly record struct Name(int Entry, string Text, int Start, int Count, float Weight, bool IsAlias, bool IsOld);

    /// <param name="IsNumeral">The "I" of "Carol I", which people also type as 1.</param>
    private readonly record struct Word(int Token, float Weight, bool IsStreetType, bool IsNumeral);

    private readonly List<Name> _names = [];
    private readonly List<Word> _words = [];
    private readonly Dictionary<string, int> _tokenIds = [];
    private readonly List<string> _tokens = [];
    private readonly List<int> _uses = [];
    private string[] _stems = [];
    private uint[] _letters = [];

    public void Add(int entry, string text, bool isAlias = false, bool isOld = false)
    {
        List<string> words = PlaceText.Words(text);
        var start = _words.Count;
        for (var i = 0; i < words.Count; i++)
        {
            if (!_tokenIds.TryGetValue(words[i], out var token))
            {
                _tokenIds[words[i]] = token = _tokens.Count;
                _tokens.Add(words[i]);
                _uses.Add(0);
            }
            _uses[token]++;
            // Not the initial in "Mihail I. Eustatiu" or "I. L. Caragiale".
            var isNumeral = words[i] == "i" && i > 0 && words[i - 1].Length > 2 && (i == words.Count - 1 || words[i + 1] == "al");
            _words.Add(new Word(token, 0, i == 0 && PlaceText.RoleOf(words[i]) == WordRole.StreetType, isNumeral));
        }
        _names.Add(new Name(entry, text, start, words.Count, 0, isAlias, isOld));
    }

    /// <summary>To be called once, after the last <see cref="Add"/>.</summary>
    public void Complete()
    {
        for (var i = 0; i < _words.Count; i++)
        {
            _words[i] = _words[i] with { Weight = _words[i].IsStreetType ? 0 : WeightOf(_words[i].Token) };
        }
        for (var i = 0; i < _names.Count; i++)
        {
            Name name = _names[i];
            var weight = 0f;
            for (var w = 0; w < name.Count; w++)
            {
                weight += _words[name.Start + w].Weight;
            }
            _names[i] = name with { Weight = weight };
        }
        _letters = [.. _tokens.Select(LettersOf)];
        _stems = [.. _tokens.Select(PlaceText.Stem)];
        _names.TrimExcess();
        _words.TrimExcess();
    }

    /// <summary>A word used by many streets ("Ion", "Nicolae") says less than one used by a single street.</summary>
    private float WeightOf(int token)
    {
        var text = _tokens[token];
        return PlaceText.RoleOf(text) switch
        {
            WordRole.Rank => 0.15f,
            WordRole.Filler => 0.08f,
            _ when PlaceText.IsLandmarkWord(text) => 0.15f, // "parcul", "metrou", "școala"
            _ when text.Length == 1 && !char.IsDigit(text[0]) => 0.1f, // an initial
            _ when text.Length == 4 && char.IsDigit(text[0]) => 0.4f, // the year in "1 Decembrie 1918"
            _ => 1 / (1 + 0.35f * MathF.Log(_uses[token]))
        };
    }

    /// <summary>
    /// Every name that contains all the words of a reading. With <paramref name="lenient"/>, names
    /// that contain most of them.
    /// </summary>
    public List<NameMatch> Match(Reading reading, WordCache cache, bool lenient)
    {
        TypedWord[] typed = reading.Words;
        var found = new Closeness[typed.Length][];
        for (var i = 0; i < typed.Length; i++)
        {
            found[i] = cache.Get(typed[i], this);
        }
        int[] longestFirst = [.. Enumerable.Range(0, typed.Length).OrderByDescending(i => typed[i].Text.Length)];

        List<NameMatch> matches = [];
        foreach (Name name in _names)
        {
            if (CanMatch(name, reading, found, lenient) && Score(name, reading, found, longestFirst, lenient) is { } match)
            {
                matches.Add(match);
            }
        }
        return matches;
    }

    /// <summary>Most names have nothing to do with the query; this finds out at the first word.</summary>
    private bool CanMatch(Name name, Reading reading, Closeness[][] found, bool lenient)
    {
        TypedWord[] typed = reading.Words;
        var any = false;
        for (var i = 0; i < typed.Length; i++)
        {
            var fits = false;
            for (var w = 0; w < name.Count && !fits; w++)
            {
                fits = Compare(typed[i], found[i], _words[name.Start + w]).Quality > 0;
            }
            any |= fits;
            if (!fits && !lenient && typed[i].Role == WordRole.Name)
            {
                return false;
            }
        }
        return any;
    }

    private static Closeness Compare(TypedWord typed, Closeness[] found, Word word) =>
        word.IsNumeral && typed.Text == "1" ? new Closeness(1, 1) : found[word.Token];

    /// <summary>
    /// Gives every typed word its own word of the name, or -1. Words spelled exactly come first, then the
    /// longest: "george" is also the start of "Georgescu", which "george georgescu" needs for itself.
    /// </summary>
    private void Pair(Name name, TypedWord[] typed, Closeness[][] found, int[] longestFirst, Span<int> pairs)
    {
        pairs.Fill(-1);
        uint used = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            var onlyExact = pass == 0;
            foreach (var i in longestFirst)
            {
                if (pairs[i] >= 0)
                {
                    continue;
                }
                var bestValue = 0f;
                for (var w = 0; w < name.Count && w < 32; w++)
                {
                    Word word = _words[name.Start + w];
                    if ((used & 1u << w) != 0 || onlyExact && _tokens[word.Token] != typed[i].Text)
                    {
                        continue;
                    }
                    // The small constant lets a street type or an initial be matched when nothing better is.
                    var value = Compare(typed[i], found[i], word).Quality * (word.Weight + 0.05f);
                    if (value > bestValue)
                    {
                        (pairs[i], bestValue) = (w, value);
                    }
                }
                if (pairs[i] >= 0)
                {
                    used |= 1u << pairs[i];
                }
            }
        }
    }

    private NameMatch? Score(Name name, Reading reading, Closeness[][] found, int[] longestFirst, bool lenient)
    {
        TypedWord[] typed = reading.Words;
        Span<int> pairs = stackalloc int[typed.Length];
        Pair(name, typed, found, longestFirst, pairs);

        float matchedWeight = 0, quality = 0, covered = 0, adjustment = 0;
        int previous = -1, missed = 0, missedLetters = 0, matchedLetters = 0, ranksLeftOut = 0, numbersLeftOut = 0;
        bool inOrder = true, onlyTypes = true, typeMatched = false, namesLandmark = false, isUnfinished = false;
        bool hasType = name.Count > 0 && _words[name.Start].IsStreetType, readsOneAsNumeral = false, isFarFetched = false;

        for (var i = 0; i < typed.Length; i++)
        {
            WordRole role = typed[i].Role;
            onlyTypes &= role == WordRole.StreetType;

            if (pairs[i] < 0)
            {
                switch (role)
                {
                    case WordRole.Filler:
                        adjustment -= typed[i].Text.Length == 1 ? 8 : 1; // "Ferentari A" is not "Ferentari"
                        break;
                    case WordRole.Rank:
                        adjustment -= 5;
                        break;
                    case WordRole.StreetType:
                        adjustment -= hasType ? 14 : 5;
                        break;
                    case WordRole.Name when !lenient:
                        return null;
                    case WordRole.Name when typed[i].IsNumeric:
                        // Only what directly follows the house number can be a block or a flat: "14 3", "14/3".
                        if (i != reading.AfterNumber + numbersLeftOut)
                        {
                            return null;
                        }
                        numbersLeftOut++;
                        adjustment -= 22;
                        break;
                    case WordRole.Name when typed[i].IsMisspelledRank:
                        ranksLeftOut++;
                        adjustment -= 8;
                        break;
                    default:
                        missed++;
                        missedLetters += typed[i].Text.Length;
                        break;
                }
                continue;
            }

            var isBefore = pairs[i] < previous;
            // "15 noiembrie 19" is not number 15 on "19 Noiembrie", but "septembrie 13, 90" is number 90 on
            // "13 Septembrie".
            if (isBefore && typed[i].IsNumeric && i >= reading.AfterNumber)
            {
                return null;
            }
            inOrder &= !isBefore;
            previous = pairs[i];
            Word hit = _words[name.Start + pairs[i]];
            Closeness closeness = Compare(typed[i], found[i], hit);
            if (hit.IsStreetType)
            {
                typeMatched = true;
                continue;
            }
            matchedWeight += hit.Weight;
            quality += hit.Weight * closeness.Quality;
            covered += hit.Weight * closeness.Completeness;
            matchedLetters += typed[i].Text.Length;
            isUnfinished = typed[i].CanBeUnfinished && closeness.Completeness < 1;
            namesLandmark |= closeness is { Quality: > 0.9f, Completeness: > 0.7f } && PlaceText.IsLandmarkWord(_tokens[hit.Token]);
            readsOneAsNumeral |= hit.IsNumeral && typed[i].IsNumeric;
            isFarFetched |= closeness.Quality < 0.45f;
        }
        // "leordina 1/3" is number 1 on Strada Leordina, not number 3 on "Ferdinand I".
        if (readsOneAsNumeral && isFarFetched)
        {
            return null;
        }

        if (matchedWeight == 0)
        {
            // "strada" alone lists streets; "strada xyz" must not.
            return onlyTypes && typeMatched
                ? new NameMatch(name.Entry, 30, 1, 0, name.Text, name.IsAlias, name.IsOld)
                : null;
        }
        quality /= matchedWeight;
        if (missed > 0 && (missedLetters > matchedLetters || quality < 0.7f))
        {
            return null;
        }

        var coverage = name.Weight == 0 ? 1 : Math.Min(1, covered / name.Weight);
        // The rest of the name counts against it, but less so while the last word is still being
        // typed: "const" is as much the start of Constantin Brâncoveanu as of Constanța.
        var restCounts = isUnfinished ? 0.3f : 0.5f;
        var score = 100 * quality * (1 - restCounts * (1 - coverage)) + adjustment - 22 * missed;
        score += typeMatched ? 6 : 0;
        score += inOrder ? 2 : 0;
        score -= name.IsOld ? 8 : name.IsAlias ? 1 : 0;
        return new NameMatch(name.Entry, score, quality, coverage, name.Text, name.IsAlias, name.IsOld, namesLandmark,
            IsWhole: quality > 0.97f && coverage > 0.97f && adjustment > -5 && missed == 0, readsOneAsNumeral,
            missed + ranksLeftOut, numbersLeftOut);
    }

    /// <summary>How close a typed word is to a word of the index.</summary>
    /// <param name="Completeness">How much of the word was typed.</param>
    internal readonly record struct Closeness(float Quality, float Completeness);

    /// <summary>The readings of a query share most of their words; each is compared with the index once.</summary>
    internal sealed class WordCache
    {
        private readonly Dictionary<(string, bool), Closeness[]> _known = [];

        public Closeness[] Get(TypedWord word, NameIndex index)
        {
            if (!_known.TryGetValue((word.Text, word.CanBeUnfinished), out Closeness[]? closeness))
            {
                _known[(word.Text, word.CanBeUnfinished)] = closeness = index.Compare(word);
            }
            return closeness;
        }
    }

    private Closeness[] Compare(TypedWord typed)
    {
        var result = new Closeness[_tokens.Count];
        var text = typed.Text;
        var letters = LettersOf(text);
        var stem = PlaceText.Stem(text);
        // "strada" is not a misspelled "Straja"
        var edits = typed.IsNumeric || typed.FullForms.Length > 0 || text.Length is < 4 or > 24 ? 0 : text.Length < 8 ? 1 : 2;

        for (var i = 0; i < result.Length; i++)
        {
            var token = _tokens[i];
            var share = (float)text.Length / token.Length;
            if (token.StartsWith(text, StringComparison.Ordinal))
            {
                if (token.Length == text.Length)
                {
                    result[i] = new Closeness(1, 1);
                }
                else if (typed.CanBeUnfinished)
                {
                    result[i] = new Closeness(0.82f + 0.18f * share, share);
                }
                else if (!typed.IsNumeric)
                {
                    result[i] = new Closeness(0.7f + 0.2f * share, share); // "const brancoveanu"
                }
                continue;
            }
            if (typed.IsNumeric)
            {
                continue;
            }
            if (stem == _stems[i])
            {
                result[i] = new Closeness(0.85f, 1); // another ending: "victoria" for "Victoriei"
                continue;
            }
            // A letter that the other word does not have costs at least one edit, so most of the
            // vocabulary is skipped without computing a distance.
            if (edits == 0 || BitOperations.PopCount(letters & ~_letters[i]) > edits || char.IsDigit(token[0]))
            {
                continue;
            }
            var (whole, start) = EditDistance(text, token);
            var sameStart = text[0] == token[0] ? 1f : 0.92f;
            if (whole <= edits)
            {
                result[i] = new Closeness(sameStart * (whole == 1 ? text.Length > 4 ? 0.76f : 0.62f : 0.58f), 1);
            }
            else if (start <= edits && text.Length > 4)
            {
                var close = start == 1 ? typed.CanBeUnfinished ? 0.66f : 0.54f : 0.46f;
                result[i] = new Closeness(sameStart * close, Math.Min(1, share));
            }
        }

        foreach (var form in typed.FullForms)
        {
            if (_tokenIds.TryGetValue(form, out var token))
            {
                result[token] = new Closeness(1, 1);
            }
        }
        return result;
    }

    private static uint LettersOf(string text)
    {
        uint letters = 0;
        foreach (var c in text)
        {
            letters |= c is >= 'a' and <= 'z' ? 1u << (c - 'a') : 1u << 26;
        }
        return letters;
    }

    /// <summary>
    /// Insertions, deletions, replacements and swaps of neighbours between the typed word and the
    /// whole of the other word, and the same against its best matching beginning.
    /// </summary>
    internal static (int Whole, int Start) EditDistance(string typed, string word)
    {
        var width = typed.Length + 1;
        Span<int> beforePrevious = stackalloc int[width];
        Span<int> previous = stackalloc int[width];
        Span<int> current = stackalloc int[width];
        for (var i = 0; i < width; i++)
        {
            previous[i] = i;
        }
        var start = typed.Length;

        for (var w = 1; w <= word.Length; w++)
        {
            current[0] = w;
            for (var t = 1; t < width; t++)
            {
                var same = typed[t - 1] == word[w - 1];
                var cost = Math.Min(Math.Min(previous[t], current[t - 1]) + 1, previous[t - 1] + (same ? 0 : 1));
                if (t > 1 && w > 1 && typed[t - 1] == word[w - 2] && typed[t - 2] == word[w - 1])
                {
                    cost = Math.Min(cost, beforePrevious[t - 2] + 1);
                }
                current[t] = cost;
            }
            start = Math.Min(start, current[width - 1]);
            Span<int> spare = beforePrevious;
            beforePrevious = previous;
            previous = current;
            current = spare;
        }
        return (previous[width - 1], start);
    }
}
