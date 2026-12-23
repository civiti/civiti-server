using System.Text.RegularExpressions;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;

namespace Civiti.Infrastructure.Services;

/// <summary>
/// Which authorities to suggest for a problem in a sector of Bucharest. Plain rules, no AI. They live
/// in code because the Authorities table does not say what each authority deals with; once it does
/// (issue #164), this table is the starting data for it.
/// </summary>
internal static partial class AuthoritySuggestionRules
{
    /// <summary>
    /// An authority the rules refer to. Two ids, because the same authority has a random id in the
    /// live database and a fixed one in every database filled by <see cref="StaticDataSeeder"/>. Ids
    /// and not names or e-mail addresses: those get corrected, and a correction must not silently
    /// remove a suggestion.
    /// </summary>
    internal sealed record KnownAuthority(Guid LiveId, Guid SeededId)
    {
        internal KnownAuthority(string liveId, string seededId) : this(Guid.Parse(liveId), Guid.Parse(seededId))
        {
        }

        internal bool Matches(Guid id) => id == LiveId || id == SeededId;
    }

    /// <summary>One suggestion. <paramref name="Preselected"/> is false for an authority that only
    /// sometimes deals with the problem, so the user has to choose it.</summary>
    internal sealed record Suggestion(KnownAuthority Authority, bool Preselected);

    private static readonly KnownAuthority CityHall = new("54ac5783-14ee-4f7f-9f6f-650b9ba612fb", "a0000000-0000-0000-0000-000000000001"); // Primăria Municipiului București
    private static readonly KnownAuthority AnimalCare = new("71088de9-2796-4a1e-9e9c-d3e8f01cbf3f", "a0000000-0000-0000-0000-000000000003"); // ASPA București
    private static readonly KnownAuthority StreetsAdministration = new("55b8ced1-89ed-41d4-85fa-d7666cd708dc", "a0000000-0000-0000-0000-000000000005"); // Administrația Străzilor București
    private static readonly KnownAuthority PoliceAnimalProtectionS1 = new("fb96608c-f9bc-4d1e-baa5-aef04ad3e584", "a0000000-0000-0000-0000-000000001004"); // Poliția Locală S1 (Protecția Animalelor)
    private static readonly KnownAuthority AnimalProtectionS1 = new("f8902df8-bf9d-4af1-9b2e-3d97d082a9cc", "a0000000-0000-0000-0000-000000001005"); // Protecția Animalelor S1
    private static readonly KnownAuthority SanitationS1 = new("0853b6a5-130f-41b3-96f7-685a7b154f08", "a0000000-0000-0000-0000-000000001006"); // Direcția de Utilități Publice, Salubrizare și Protecția Mediului S1
    private static readonly KnownAuthority SanitationS3 = new("c7e0b794-e8ee-4b0f-9026-dbc489f9de75", "a0000000-0000-0000-0000-000000003003"); // Salubritate S3
    private static readonly KnownAuthority ParkingS3 = new("f418b814-e1d5-4744-9cc1-4fd4bc9ff84a", "a0000000-0000-0000-0000-000000003004"); // Directia Parcari
    private static readonly KnownAuthority TrafficS3 = new("08288beb-4af4-4c92-a24c-070649a20f65", "a0000000-0000-0000-0000-000000003006"); // Serviciul Circulație pe Dumurile Publice
    private static readonly KnownAuthority ConstructionControlS3 = new("af654742-553b-460e-9a6f-fe35fd889f50", "a0000000-0000-0000-0000-000000003007"); // Serviciul Disciplina în Construcții
    private static readonly KnownAuthority AnimalPoliceS5 = new("c8e38251-dd34-4412-92a3-5d51e0e802f1", "a0000000-0000-0000-0000-000000005003"); // Serviciul Politia Animalelor
    private static readonly KnownAuthority SanitationS5 = new("658ae426-cf4b-4e6c-a566-b06535eb58d4", "a0000000-0000-0000-0000-000000005004"); // Serviciul Monitorizare Și Control Salubrizare
    private static readonly KnownAuthority GreenSpacesS5 = new("6c81a012-143b-46d8-82db-e88657f36876", "a0000000-0000-0000-0000-000000005005"); // Serviciul Spații Verzi
    private static readonly KnownAuthority UrbanDevelopmentS5 = new("55ceb661-d9d4-440d-8968-07a13bd90859", "a0000000-0000-0000-0000-000000005006"); // Administrația Dezvoltare Urbană
    private static readonly KnownAuthority PublicDomainS6 = new("8a1a2e9d-80c9-45dc-9866-abf1f185f1c3", "a0000000-0000-0000-0000-000000006004"); // ADP Sector 6

    private static readonly KnownAuthority[] SectorHalls =
    [
        new("61deeb87-862d-4abd-a405-c2cc66317103", "a0000000-0000-0000-0000-000000001001"), // Primăria Sector 1
        new("99f533d0-d6a7-4837-9bf1-c3b2edc08eef", "a0000000-0000-0000-0000-000000002001"), // Primăria Sector 2
        new("0478ff1d-fdaf-4168-b789-f84fd429439c", "a0000000-0000-0000-0000-000000003001"), // Primăria Sector 3
        new("a1c75884-6324-4944-9191-2422474736da", "a0000000-0000-0000-0000-000000004001"), // Primăria Sector 4
        new("9c288470-172e-4703-872d-8aa42d0af88e", "a0000000-0000-0000-0000-000000005001"), // Primăria Sector 5
        new("883bf6b7-9b7b-40d9-89a7-5d1107de07c7", "a0000000-0000-0000-0000-000000006001") // Primăria Sector 6
    ];

    private static readonly KnownAuthority[] SectorPolice =
    [
        new("2625372a-bc70-47a2-8098-922bcdf577ca", "a0000000-0000-0000-0000-000000001003"), // Poliția Locală S1
        new("5ef0966e-9b3d-4686-aac2-32c2b80d8552", "a0000000-0000-0000-0000-000000002002"), // Poliția Locală S2
        new("129af379-3d25-4e56-b2da-b3d45976121f", "a0000000-0000-0000-0000-000000003002"), // Poliția Locală S3
        new("2b5097e5-9d29-4026-8abc-b668f624e099", "a0000000-0000-0000-0000-000000004002"), // Poliția Locală S4
        new("bae2aa42-4a9f-40d1-b79d-15be11a53329", "a0000000-0000-0000-0000-000000005007"), // Poliția Locală S5
        new("bcfd9e3c-00a7-4e43-a17d-b53d02a05db0", "a0000000-0000-0000-0000-000000006002") // Poliţia Locală S6
    ];

    /// <summary>
    /// The suggestions in the order to show them, at most <see cref="IssueValidationLimits.MaxAuthorityCount"/>.
    /// The city hall of the sector is always one of them. Without a known problem type the category
    /// decides, and without that only the city hall is left. Without a known sector it is the city
    /// hall of Bucharest.
    /// </summary>
    internal static IReadOnlyList<Suggestion> For(string? district, IssueProblemType? problemType, IssueCategory? category)
    {
        if (FindSector(district) is not { } sector)
        {
            return [Yes(CityHall)];
        }

        IEnumerable<Suggestion> suggestions = problemType is { } type ? ForProblem(sector, type) : ForCategory(sector, category);
        return suggestions.Take(IssueValidationLimits.MaxAuthorityCount).ToList();
    }

    private static IEnumerable<Suggestion> ForProblem(int sector, IssueProblemType problemType)
    {
        Suggestion hall = Yes(SectorHalls[sector - 1]);
        Suggestion police = Yes(SectorPolice[sector - 1]);

        return (problemType, sector) switch
        {
            (IssueProblemType.IllegalParking or IssueProblemType.AbandonedVehicle, 3) => [police, hall, Yes(ParkingS3)],
            (IssueProblemType.IllegalParking or IssueProblemType.AbandonedVehicle, _) => [police, hall],

            // The streets administration looks after a list of main streets only.
            (IssueProblemType.Pothole or IssueProblemType.Sidewalk, 5) => [hall, Yes(UrbanDevelopmentS5), Maybe(StreetsAdministration)],
            (IssueProblemType.Pothole or IssueProblemType.Sidewalk, 6) => [hall, Yes(PublicDomainS6), Maybe(StreetsAdministration)],
            (IssueProblemType.Pothole or IssueProblemType.Sidewalk, _) => [hall, Maybe(StreetsAdministration)],

            (IssueProblemType.Waste, 1) => [hall, Yes(SanitationS1)],
            (IssueProblemType.Waste, 3) => [hall, Yes(SanitationS3)],
            (IssueProblemType.Waste, 5) => [hall, Yes(SanitationS5)],

            (IssueProblemType.GreenSpace, 5) => [hall, Yes(GreenSpacesS5)],
            (IssueProblemType.GreenSpace, 6) => [hall, Yes(PublicDomainS6)],

            // "Protecția Animalelor CJ Ilfov" is listed as city-wide but works for the county around
            // Bucharest, so it is left out on purpose.
            (IssueProblemType.StrayAnimals, 1) => [Yes(AnimalCare), Yes(PoliceAnimalProtectionS1), Yes(AnimalProtectionS1), hall],
            (IssueProblemType.StrayAnimals, 5) => [Yes(AnimalCare), Yes(AnimalPoliceS5), hall],
            (IssueProblemType.StrayAnimals, _) => [Yes(AnimalCare), hall],

            (IssueProblemType.IllegalConstruction, 3) => [hall, Yes(ConstructionControlS3)],
            (IssueProblemType.TrafficSign, 3) => [hall, Yes(TrafficS3)],

            _ => [hall]
        };
    }

    /// <summary>
    /// A category covers several kinds of problems, so only the city hall is preselected. The units
    /// that might fit are offered.
    /// </summary>
    private static IEnumerable<Suggestion> ForCategory(int sector, IssueCategory? category)
    {
        IssueProblemType[] covered = category switch
        {
            IssueCategory.Infrastructure => [IssueProblemType.Pothole],
            IssueCategory.Environment => [IssueProblemType.Waste, IssueProblemType.GreenSpace],
            IssueCategory.Transportation => [IssueProblemType.IllegalParking, IssueProblemType.TrafficSign],
            _ => []
        };

        KnownAuthority hall = SectorHalls[sector - 1];
        return covered
            .SelectMany(type => ForProblem(sector, type))
            .Select(suggestion => suggestion.Authority)
            .Where(authority => authority != hall)
            .Distinct()
            .Select(Maybe)
            .Prepend(Yes(hall));
    }

    private static Suggestion Yes(KnownAuthority authority) => new(authority, true);

    private static Suggestion Maybe(KnownAuthority authority) => new(authority, false);

    private static int? FindSector(string? district)
    {
        Match match = SectorRegex().Match(district ?? string.Empty);
        return match.Success ? int.Parse(match.Groups[1].Value) : null;
    }

    // "Sector 3" is how districts are stored; the other forms are what people type.
    [GeneratedRegex(@"^\s*(?:sector(?:ul)?\s*)?([1-6])\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SectorRegex();
}
