using System.Text.RegularExpressions;

namespace Civiti.Infrastructure.Services.Claude;

/// <summary>
/// Finds text a draft must never carry: links, number plates and phone numbers. The prompt forbids
/// them too, but a sign in a photo can still end up in the answer. A match empties the whole field, so
/// the rules also have to let ordinary text through, such as "blocul B 123 are" or a period of dates.
/// </summary>
internal static partial class PhotoDraftTextRules
{
    private const string Counties =
        "AB|AR|AG|BC|BH|BN|BT|BR|BV|BZ|CL|CS|CJ|CT|CV|DB|DJ|GL|GR|GJ|HR|HD|IL|IS|IF|MM|MH|MS|NT|OT|PH|SJ|SM|SB|SV|TR|TM|TL|VL|VS|VN|B";

    // What can follow "B 123 " and have the length of a plate's letters without being one: engine names
    // and units in any case, and common words in lower case ("B 123 SUS" is a real kind of plate).
    private const string Ordinary =
        "(?i:CDI|CGI|CRD|DCI|GDI|GTD|GTI|HDI|JTD|SDI|TCE|TDI|TSI|VTI|ANI|BUC|LEI|MIN|ORE)"
        + "|ale|alb|apt|are|azi|bis|cad|cam|cea|cei|cel|cum|dar|des|din|est|etc|fac|fie|gri|iar|jos|loc|lui|mai|mic|noi|nou|par|per|pot|sau|sub|sud|sus|tot|vor";

    private const string Start = @"(?<![\p{L}\p{N}])";
    private const string End = @"(?![\p{L}\p{N}])";
    private const string Separators = @"[\s.\-]{0,3}";

    internal static bool IsAllowed(string text)
    {
        if (LinkRegex().IsMatch(text))
        {
            return false;
        }

        var plain = SpaceRegex().Replace(SeparatorRegex().Replace(text, "-"), " ");
        return !PlateRegex().IsMatch(plain)
            && !SpecialPlateRegex().IsMatch(plain)
            && !PhoneRegex().IsMatch(DateRegex().Replace(plain, ";"));
    }

    // Dashes of any kind, slashes and middle dots, all used between the parts of a plate or a phone number.
    [GeneratedRegex(@"[\p{Pd}\u2212/\\\u2044\u2215·•‧∙⋅_]")]
    private static partial Regex SeparatorRegex();

    // Non-breaking and other wide or narrow spaces, and characters without width.
    [GeneratedRegex(@"[\p{Zs}\p{Cf}]")]
    private static partial Regex SpaceRegex();

    // Addresses with or without a scheme, e-mail addresses, and any "word.xx/path". The endings are
    // lower or upper case only, so a missing space after a full stop ("trotuar.Eu") is not read as a site.
    [GeneratedRegex(
        @"(?i:https?://|www\.)|\S@\S"
        + @"|[\p{L}\p{N}-]\.(?:ro|com|net|org|eu|info|app|gov|edu|md|bg|ly|me|gl|shop|store|online|xyz|RO|COM|NET|ORG|EU|INFO|APP|GOV|EDU|MD|BG|LY|ME|GL|SHOP|STORE|ONLINE|XYZ)" + End
        + @"|[\p{L}\p{N}-]\.(?:[a-z]{2,}|[A-Z]{2,})/\S")]
    private static partial Regex LinkRegex();

    // B 123 ABC, CJ-12-ABC, b123abc. Not a plate: an ordinary word after a space, and a new sentence
    // ("lângă blocul B 12. Are gropi").
    [GeneratedRegex(
        Start + "(?i:" + Counties + ")" + Separators + @"\d{2,3}"
        + @"(?!\.\s+[A-Z][a-z]|[\s.\-]*\s(?:" + Ordinary + ")" + End + ")"
        + Separators + "[A-Za-z]{3}" + End, RegexOptions.CultureInvariant)]
    private static partial Regex PlateRegex();

    // In order: red temporary plates, B 012345, which start with 0 or have six digits (SB 1234 can be the
    // number of a pole); diplomatic plates, CD 123 456; and Bulgarian plates, CB 1234 AB, which are common
    // on Romanian streets. Upper case only.
    [GeneratedRegex(
        Start + "(?:(?:" + Counties + ")" + Separators + @"(?:0\d{2,5}|\d{6})"
        + @"|(?:CD|TC|CO)[\s\-]?\d{3}[\s\-]?\d{3}"
        + @"|[A-Z]{1,2}[\s\-]?\d{4}[\s\-]?[A-Z]{2})" + End)]
    private static partial Regex SpecialPlateRegex();

    // Taken out before looking for phone numbers: 01.03.2026-30.09.2026 has the digits of one.
    [GeneratedRegex(@"(?<!\d)(?:\d{1,2}[.\-]\d{1,2}[.\-](?:19|20)\d{2}|(?:19|20)\d{2}-\d{2}-\d{2})(?!\d)")]
    private static partial Regex DateRegex();

    // Ten digits starting with 0, or an international number, with any usual separators. Shorter
    // numbers (112, a bus line) are not phone numbers of a person.
    [GeneratedRegex(@"(?<!\d)0[2-9](?:[\s.\-()]{0,3}\d){8}(?!\d)|(?:\+|(?<!\d)00)[1-9](?:[\s.\-()]{0,3}\d){8,14}(?!\d)")]
    private static partial Regex PhoneRegex();
}
