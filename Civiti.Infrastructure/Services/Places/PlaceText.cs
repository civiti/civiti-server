using System.Text;

namespace Civiti.Infrastructure.Services.Places;

/// <summary>How much a word says about which street is meant.</summary>
internal enum WordRole : byte
{
    /// <summary>Part of the actual name.</summary>
    Name,

    /// <summary>Strada, Bulevardul, Calea: people leave it out or get it wrong.</summary>
    StreetType,

    /// <summary>Doctor, General, Sfântul: people leave it out or shorten it.</summary>
    Rank,

    /// <summary>de, la, cel and the like.</summary>
    Filler
}

/// <summary>
/// Turns names and typed text into comparable words: no diacritics, lower case, abbreviations
/// written out. Used the same way for the index and for what people type.
/// </summary>
internal static class PlaceText
{
    // The first form is the one kept in the index; the others are ways to write it.
    private static readonly string[] StreetTypes =
    [
        "strada str stra", "bulevardul bd bld blv blvd bvd bdul bul bulev bulevard", "calea cal cale",
        "soseaua sos sosea", "aleea al alee", "intrarea int intr intrare", "piata pta pt piete", "drumul dr drum",
        "splaiul spl splai", "fundatura fnd fund fundatura", "prelungirea prel prelungire", "pasajul pas pasaj",
        "piateta", "scuarul scuar", "podul pod", "cheiul chei", "rondul rond", "autostrada"
    ];

    private static readonly string[] Ranks =
    [
        "doctor dr", "general gen gral gl", "colonel col clnl", "locotenent lt lct locot", "sublocotenent slt sublt sublocot",
        "maior mr maj", "major mj maj", "capitan cpt cap cpit", "caporal cap cpl", "sergent sg sgt serg", "soldat sold sd",
        "aviator av avi", "avocat av", "inginer ing", "profesor prof pr", "arhitect arh", "plutonier plt plut",
        "fruntas frt fr", "comandor cdor cmdr", "amiral am", "contraamiral", "maresal mares", "academician acad",
        "pictor pict", "sculptor sculpt", "poet", "preot pr", "parintele pr parinte", "episcop ep episcopul",
        "mitropolit mitr mitropolitul", "medic", "erou eroul", "voievod vv", "domnitorul domnitor",
        "sfantul sf sfant sfanta sfantu sfintii sfinti sfintul sfinta sfintu sfinte"
    ];

    // Landmark words that people write with or without the article.
    private static readonly string[] Landmarks =
    [
        "parcul parc", "gradina gradini", "spitalul spital", "liceul liceu", "colegiul colegiu", "cimitirul cimitir",
        "muzeul muzeu", "teatrul teatru", "lacul lac", "cartierul cartier", "stadionul stadion", "statia statie",
        "universitatea universitate", "facultatea facultate", "primaria primarie", "politia politie",
        "complexul complex", "grupul grup", "ansamblul ansamblu", "gheorghe gh", "tribunalul tribunal", "gara", "metrou",
        "scoala", "gradinita", "biserica", "biblioteca", "mall", "judecatoria judecatorie", "autogara", "sectia sectie"
    ];

    private static readonly HashSet<string> Fillers =
    [
        "de", "la", "din", "cel", "cea", "cei", "lui", "si", "al", "ale", "a", "ai", "pe", "sub", "cu", "in", "nr", "numarul"
    ];

    private static readonly Dictionary<string, string[]> WrittenOut = BuildWrittenOut();
    private static readonly Dictionary<string, WordRole> Roles = BuildRoles();

    private static readonly string[] LongRanks = [.. Ranks.SelectMany(l => l.Split(' ')).Where(w => w.Length >= 5)];

    /// <summary>Words that name a kind of place, so a query with one of them is about a landmark.</summary>
    private static readonly HashSet<string> LandmarkWords =
        [.. Landmarks.Select(l => l.Split(' ')[0]).Where(w => w is not "gheorghe" and not "grupul")];

    private static Dictionary<string, string[]> BuildWrittenOut()
    {
        Dictionary<string, List<string>> forms = [];
        foreach (var line in (string[])[.. StreetTypes, .. Ranks, .. Landmarks])
        {
            var words = line.Split(' ');
            foreach (var word in words)
            {
                if (!forms.TryGetValue(word, out List<string>? full))
                {
                    forms[word] = full = [];
                }
                if (!full.Contains(words[0]))
                {
                    full.Add(words[0]);
                }
            }
        }
        return forms.ToDictionary(f => f.Key, f => f.Value.ToArray());
    }

    private static Dictionary<string, WordRole> BuildRoles()
    {
        Dictionary<string, WordRole> roles = [];
        foreach (var filler in Fillers)
        {
            roles[filler] = WordRole.Filler;
        }
        foreach (var line in Ranks)
        {
            roles[line.Split(' ')[0]] = WordRole.Rank;
        }
        foreach (var line in StreetTypes)
        {
            roles[line.Split(' ')[0]] = WordRole.StreetType;
        }
        return roles;
    }

    public static WordRole RoleOf(string word) => Roles.GetValueOrDefault(word, WordRole.Name);

    public static bool IsLandmarkWord(string word) => LandmarkWords.Contains(word);

    /// <summary>
    /// "mitropoltul", "sargent". Only worth asking when nothing else was found: "victor" is one letter
    /// away from "pictor".
    /// </summary>
    public static bool IsMisspelledRank(string word) =>
        word.Length >= 5 && LongRanks.Any(rank => NameIndex.EditDistance(word, rank).Whole == 1);

    /// <summary>The full forms a typed word can stand for ("dr" is Doctor and Drumul); empty when it is an ordinary word.</summary>
    public static string[] FullForms(string word) => WrittenOut.GetValueOrDefault(word, []);

    private static readonly string[] Endings =
        ["ilor", "elor", "iilor", "iei", "ului", "ei", "ii", "ea", "ia", "ul", "le", "a", "e", "i", "u"];

    /// <summary>
    /// The word without its case ending, so that Victoria, Victoriei and Unirea, Unirii meet. Only
    /// good for comparing: the result is often not a word.
    /// </summary>
    public static string Stem(string word)
    {
        var longest = 0;
        foreach (var ending in Endings)
        {
            if (ending.Length > longest && word.Length - ending.Length >= 4 && word.EndsWith(ending, StringComparison.Ordinal))
            {
                longest = ending.Length;
            }
        }
        return word[..^longest];
    }

    /// <summary>
    /// Lower case without diacritics, every dash a hyphen. Done by hand because the runtime image may
    /// run without ICU, and because both ş/ţ (cedilla) and ș/ț (comma) have to end up the same.
    /// </summary>
    public static string Plain(string text)
    {
        StringBuilder result = new(text.Length);
        foreach (var original in text)
        {
            var c = char.ToLowerInvariant(original);
            if (c is >= '\u0300' and <= '\u036f')
            {
                continue; // a diacritic typed as a separate character
            }
            result.Append(c switch
            {
                < '\u0080' => c,
                'ă' or 'â' or 'á' or 'à' or 'ä' or 'ã' or 'å' or 'ą' => 'a',
                'î' or 'í' or 'ì' or 'ï' or 'ı' => 'i',
                'ș' or 'ş' or 'š' or 'ś' => 's',
                'ț' or 'ţ' or 'ť' => 't',
                'é' or 'è' or 'ê' or 'ë' or 'ę' or 'ě' => 'e',
                'ó' or 'ò' or 'ô' or 'ö' or 'ő' or 'õ' or 'ø' => 'o',
                'ú' or 'ù' or 'û' or 'ü' or 'ű' or 'ů' => 'u',
                'ç' or 'ć' or 'č' => 'c',
                'ñ' or 'ń' => 'n',
                'ź' or 'ż' or 'ž' => 'z',
                'ý' => 'y',
                'ł' => 'l',
                'ğ' => 'g',
                'ř' => 'r',
                >= '\u2010' and <= '\u2015' or '\u2212' => '-',
                _ => c
            });
        }
        return result.ToString();
    }

    /// <summary>The words of a street or landmark name, abbreviations written out.</summary>
    public static List<string> Words(string name)
    {
        List<string> words = [];
        foreach (var part in Split(Plain(name)))
        {
            foreach (var word in part.Split('-', StringSplitOptions.RemoveEmptyEntries))
            {
                words.Add(WriteOut(word, isFirst: words.Count == 0));
            }
        }
        return words;
    }

    // Names in the data are typed by people too: "Strada Slt. Dima Cristescu". Only the first word can
    // be a shortened street type; further on "dr" is a doctor and "al" is just a small word.
    private static string WriteOut(string word, bool isFirst)
    {
        var forms = FullForms(word);
        if (forms.Length == 0 || forms.Contains(word) || !isFirst && word is "al" or "int" or "pas" or "fund" or "pt")
        {
            return word;
        }
        return isFirst ? forms[0] : forms.FirstOrDefault(f => RoleOf(f) != WordRole.StreetType) ?? forms[0];
    }

    /// <summary>Splits on everything except letters, digits and hyphens, and between letters and a number ("nr14").</summary>
    public static List<string> Split(string plain)
    {
        List<string> parts = [];
        var start = -1;
        for (var i = 0; i <= plain.Length; i++)
        {
            var c = i < plain.Length ? plain[i] : ' ';
            if (char.IsLetterOrDigit(c) || (c == '-' && start >= 0))
            {
                // "resita14", "nr14", "bl5", but not "a1"
                if (start >= 0 && char.IsDigit(c) && i - start >= 2 && AllLetters(plain, start, i))
                {
                    parts.Add(plain[start..i]);
                    start = i;
                }
                else if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                parts.Add(plain[start..i].TrimEnd('-'));
                start = -1;
            }
        }
        return parts;
    }

    private static bool AllLetters(string text, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (!char.IsLetter(text[i]))
            {
                return false;
            }
        }
        return true;
    }
}
