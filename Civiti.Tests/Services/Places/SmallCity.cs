using Civiti.Infrastructure.Services.Places;

namespace Civiti.Tests.Services.Places;

/// <summary>
/// A made-up city of two square sectors that meet at longitude 26.10, small enough to know every
/// answer. At this latitude 0.001 degrees are 111 m north and 79 m east.
/// </summary>
internal static class SmallCity
{
    public static PlaceIndex Index { get; } = new(new PlaceData(
        "2026-01-01T00:00:00Z",
        "1",
        [
            new SectorData(1, [Square(26.00, 26.10)]),
            new SectorData(2, [Square(26.10, 26.20)])
        ],
        [
            // West to east along 44.450, the odd numbers on the north side.
            Street("Strada Lungă", 1, [(44.45, 26.05), (44.45, 26.07)],
                Number(1, 44.4502, 26.050), Number(2, 44.4498, 26.050), Number(5, 44.4502, 26.054),
                Number(9, 44.4502, 26.058), Number(14, 44.4498, 26.061, "A"), Number(49, 44.4502, 26.068, high: 53)),
            // South to north, crossing it at 26.060.
            Street("Strada Scurtă", 1, [(44.449, 26.06), (44.451, 26.06)], Number(3, 44.4506, 26.0602)),
            Street("Bulevardul 1 Decembrie 1918", 1, [(44.47, 26.02), (44.47, 26.04)],
                Number(12, 44.4702, 26.025), Number(33, 44.4698, 26.030, "A")),
            Street("Calea 13 Septembrie", 1, [(44.48, 26.02), (44.48, 26.04)], Number(90, 44.4802, 26.035)),
            Street("Strada 11 Iunie", 1, [(44.49, 26.02), (44.49, 26.03)], Number(10, 44.4902, 26.025)),
            Street("Strada Sergent Major Popescu Ion", 1, [(44.41, 26.02), (44.41, 26.03)]),
            Street("Strada Florilor", 1, [(44.42, 26.02), (44.42, 26.03)], Number(7, 44.4202, 26.025)),
            Street("Strada Florilor", 2, [(44.42, 26.15), (44.42, 26.16)], Number(7, 44.4202, 26.155)),
            Street("Bulevardul Ion Mihalache", 1, [(44.43, 26.02), (44.43, 26.03)]) with
            {
                Aliases = [new StreetAlias("Bulevardul Constructorilor", IsOld: true)]
            },
            Street("Strada George Georgescu", 2, [(44.485, 26.12), (44.485, 26.13)], Number(5, 44.4852, 26.125)),
            Street("Bulevardul Carol I", 2, [(44.48, 26.12), (44.48, 26.14)],
                Number(1, 44.4802, 26.121), Number(12, 44.4798, 26.130), Number(20, 44.4798, 26.135)),
            Street("Strada Doctor Carol Davila", 2, [(44.465, 26.12), (44.465, 26.13)], Number(1, 44.4652, 26.121)),
            // Number 5 is between 3 and 7 and once more 3 km west of them; 9 has two entrances 40 m apart.
            Street("Strada Stejarilor", 2, [(44.49, 26.11), (44.49, 26.16)],
                Number(5, 44.4902, 26.112), Number(3, 44.4902, 26.149), Number(5, 44.4902, 26.150),
                Number(7, 44.4902, 26.151), Number(9, 44.4902, 26.1520), Number(9, 44.4902, 26.1525)),
            Street("Intrarea Serelor", 2, [(44.475, 26.12), (44.475, 26.121)], Number(5, 44.4752, 26.1205)) with { Importance = 5 },
            Street("Șoseaua Viilor", 2, [(44.47, 26.12), (44.47, 26.15)], Number(5, 44.4702, 26.125), Number(8, 44.4698, 26.128)) with
            {
                Importance = 90,
                Aliases = [new StreetAlias("Intrarea Serelor", IsOld: false)]
            }
        ],
        [
            new LandmarkData("Parcul Florilor", LandmarkCategory.Park, 30, [], Point(44.4150, 26.055)),
            new LandmarkData("Titan", LandmarkCategory.Neighbourhood, 30, [], Point(44.4250, 26.155))
        ],
        [
            // A lake with an island, in a park.
            new AreaData("Lacul Florilor", [Ring(44.4160, 26.0530, 44.4190, 26.0570), Ring(44.4170, 26.0545, 44.4180, 26.0555)]),
            new AreaData("Parcul Florilor", [Ring(44.41, 26.05, 44.42, 26.06)])
        ]));

    private static StreetData Street(string name, int sector, (double Lat, double Lon)[] line, params HouseNumber[] numbers) =>
        new(name, [], 20, [sector], "Centru", [new StreetLine(5, [.. line.Select(p => Point(p.Lat, p.Lon))])],
            [.. numbers.OrderBy(n => n.Low)]);

    private static HouseNumber Number(int low, double latitude, double longitude, string suffix = "", int high = 0) =>
        new((ushort)low, suffix, (ushort)high, string.Empty, Point(latitude, longitude));

    private static GeoPoint[] Ring(double south, double west, double north, double east) =>
        [Point(south, west), Point(south, east), Point(north, east), Point(north, west), Point(south, west)];

    private static GeoPoint Point(double latitude, double longitude) => GeoPoint.From(latitude, longitude);

    private static (double Lon, double Lat)[] Square(double west, double east) =>
        [(west, 44.40), (east, 44.40), (east, 44.50), (west, 44.50), (west, 44.40)];
}
