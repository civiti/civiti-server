namespace Civiti.Infrastructure.Services.Places;

/// <summary>How landmarks are described to people.</summary>
internal static class LandmarkNames
{
    public static string Describe(LandmarkCategory category) => category switch
    {
        LandmarkCategory.Metro => "Metrou",
        LandmarkCategory.Rail => "Gară",
        LandmarkCategory.Mall => "Centru comercial",
        LandmarkCategory.Park => "Parc",
        LandmarkCategory.Hospital => "Spital",
        LandmarkCategory.Neighbourhood => "Cartier",
        LandmarkCategory.Square => "Piață",
        LandmarkCategory.Market => "Piață agroalimentară",
        LandmarkCategory.University => "Universitate",
        LandmarkCategory.TownHall => "Instituție publică",
        LandmarkCategory.Stadium => "Stadion",
        LandmarkCategory.Museum => "Muzeu",
        LandmarkCategory.Theatre => "Teatru",
        LandmarkCategory.Cemetery => "Cimitir",
        LandmarkCategory.Lake => "Lac",
        LandmarkCategory.BusStation => "Autogară",
        LandmarkCategory.School => "Școală",
        LandmarkCategory.Stop => "Stație STB",
        LandmarkCategory.Police => "Poliție",
        LandmarkCategory.Courthouse => "Instituție judiciară",
        LandmarkCategory.Church => "Lăcaș de cult",
        LandmarkCategory.Library => "Bibliotecă",
        LandmarkCategory.FireStation => "Pompieri",
        LandmarkCategory.Kindergarten => "Grădiniță",
        LandmarkCategory.Residential => "Ansamblu rezidențial",
        LandmarkCategory.Sports => "Bază sportivă",
        _ => "Loc"
    };

    /// <summary>"Titan" alone is not an address a town hall can use; "Cartierul Titan" is.</summary>
    public static string ForAddress(LandmarkData landmark) =>
        landmark.Category == LandmarkCategory.Neighbourhood && !landmark.Name.StartsWith("Cartier", StringComparison.Ordinal)
            ? $"Cartierul {landmark.Name}"
            : landmark.Name;
}
