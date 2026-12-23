using System.Text.RegularExpressions;

namespace Civiti.Infrastructure.Services.Claude;

/// <summary>
/// Finds text a draft must never carry: links, number plates and phone numbers. The prompt forbids
/// them too, but a sign in a photo can still end up in the answer.
/// </summary>
internal static partial class PhotoDraftTextRules
{
    private const string Counties =
        "AB|AR|AG|BC|BH|BN|BT|BR|BV|BZ|CL|CS|CJ|CT|CV|DB|DJ|GL|GR|GJ|HR|HD|IL|IS|IF|MM|MH|MS|NT|OT|PH|SJ|SM|SB|SV|TR|TM|TL|VL|VS|VN|B";

    internal static bool IsAllowed(string text) =>
        !LinkRegex().IsMatch(text)
        && !PlateRegex().IsMatch(text)
        && !CompactPlateRegex().IsMatch(text)
        && !PhoneRegex().IsMatch(text);

    // Addresses with or without a scheme, and e-mail addresses. The endings are lower or upper case
    // only, so a missing space after a full stop ("trotuar.Eu") is not read as a site.
    [GeneratedRegex(@"(?i:https?://|www\.)|[\p{L}\p{N}-]\.(?:ro|com|net|org|eu|info|app|gov|edu|RO|COM|NET|ORG|EU|INFO|APP|GOV|EDU)(?![\p{L}\p{N}])|\S@\S")]
    private static partial Regex LinkRegex();

    // Upper case and known county codes only: "de 10 ani" and "pe 15 mai" have the shape of a plate.
    // In order: B 123 ABC and CJ-12-ABC; red temporary plates, B 012345 (three digits after DJ are left
    // out, DJ 101 is a county road); diplomatic plates, CD 123 456; and Bulgarian plates, CB 1234 AB,
    // which are common on Romanian streets.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:(?:" + Counties + @")[\s.\-–]{0,3}\d{2,3}[\s.\-–]{0,3}[A-Z]{3}|(?!DJ[\s\-–]?\d{3}(?!\d))(?:" + Counties + @")[\s\-–]?\d{3,6}|(?:CD|TC|CO)[\s\-–]?\d{3}[\s\-–]?\d{3}|[A-Z]{1,2}[\s\-–]?\d{4}[\s\-–]?[A-Z]{2})(?![\p{L}\p{N}])")]
    private static partial Regex PlateRegex();

    // The same plate written without spaces is safe to match in any case: "b123abc", "cj-12-abc".
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?i:" + Counties + @")[.\-–]?\d{2,3}[.\-–]?[A-Za-z]{3}(?![\p{L}\p{N}])")]
    private static partial Regex CompactPlateRegex();

    // Ten digits starting with 0, or an international number, with any usual separators. Shorter
    // numbers (112, a bus line) are not phone numbers of a person.
    [GeneratedRegex(@"(?<!\d)0[2-9](?:[\s.\-–/()]{0,3}\d){8}(?!\d)|(?:\+|(?<!\d)00)[1-9](?:[\s.\-–/()]{0,3}\d){8,14}(?!\d)")]
    private static partial Regex PhoneRegex();
}
