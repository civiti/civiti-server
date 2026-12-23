using System.IO.Compression;
using System.Text;

namespace Civiti.Infrastructure.Services.Places;

/// <summary>A position in 1e-5 degrees (about a metre), the precision of the address data.</summary>
internal readonly record struct GeoPoint(int LatE5, int LonE5)
{
    public double Latitude => LatE5 / 1e5;
    public double Longitude => LonE5 / 1e5;

    public static GeoPoint From(double latitude, double longitude) =>
        new((int)Math.Round(latitude * 1e5), (int)Math.Round(longitude * 1e5));
}

/// <summary>A house number: 14, 14A, 14 bis or a range such as 49-53 (<see cref="High"/> is 0 without a range).</summary>
internal readonly record struct HouseNumber(ushort Low, string Suffix, ushort High, string HighSuffix, GeoPoint Position)
{
    public override string ToString() => High == 0 ? $"{Low}{Suffix}" : $"{Low}{Suffix}-{High}{HighSuffix}";
}

internal sealed record StreetAlias(string Name, bool IsOld);

/// <param name="HalfWidth">Metres from the line to the kerb, roughly.</param>
internal sealed record StreetLine(float HalfWidth, GeoPoint[] Points);

/// <summary>
/// One street in one place. Two streets with the same name in different parts of the city are two
/// of these. <see cref="Sectors"/> are the ones it runs through. <see cref="Lines"/> is empty for
/// the few streets known only from their house numbers.
/// </summary>
internal sealed record StreetData(
    string Name,
    StreetAlias[] Aliases,
    int Importance,
    int[] Sectors,
    string Zone,
    StreetLine[] Lines,
    HouseNumber[] Numbers);

/// <summary>Same codes as CATEGORIES in scripts/build-places-data.py.</summary>
internal enum LandmarkCategory
{
    Metro = 1, Rail, Mall, Park, Hospital, Neighbourhood, Square, Market, University, TownHall, Stadium, Museum,
    Theatre, Cemetery, Lake, BusStation, School, Stop, Police, Courthouse, Church, Library, FireStation,
    Kindergarten, Residential, Sports
}

internal sealed record LandmarkData(string Name, LandmarkCategory Category, int Importance, string[] Aliases, GeoPoint Position);

/// <summary>A park, cemetery or lake.</summary>
/// <param name="Rings">The outline, then its holes, such as the islands in a lake.</param>
internal sealed record AreaData(string Name, GeoPoint[][] Rings);

/// <param name="Rings">Longitude and latitude in degrees; closed, so the first vertex is repeated at the end.</param>
internal sealed record SectorData(int Number, (double Lon, double Lat)[][] Rings);

/// <summary>
/// Everything the search runs on. Written by scripts/build-places-data.py and embedded in this
/// assembly; see docs/technical/places-search.md for the sources and their licences.
/// </summary>
internal sealed record PlaceData(
    string OsmTimestamp,
    string SectorsVersion,
    SectorData[] Sectors,
    StreetData[] Streets,
    LandmarkData[] Landmarks,
    AreaData[] Areas)
{
    private const string ResourceName = "Civiti.Infrastructure.Services.Places.Data.bucharest-places.bin.gz";
    private const int FormatVersion = 1;

    public static PlaceData LoadEmbedded()
    {
        using Stream resource = typeof(PlaceData).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        return Read(resource);
    }

    public static PlaceData Read(Stream compressed)
    {
        using GZipStream gzip = new(compressed, CompressionMode.Decompress);
        using MemoryStream buffer = new();
        gzip.CopyTo(buffer);
        Reader reader = new(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));

        if (!reader.Bytes(9).SequenceEqual("CIVPLACES"u8) || reader.UInt() != FormatVersion)
        {
            throw new InvalidDataException("The places data does not have the expected format; rebuild it with scripts/build-places-data.py.");
        }

        var osmTimestamp = reader.Text();
        var sectorsVersion = reader.Text();

        var sectors = new SectorData[6];
        for (var i = 0; i < sectors.Length; i++)
        {
            var number = reader.UInt();
            var rings = new (double, double)[reader.UInt()][];
            for (var r = 0; r < rings.Length; r++)
            {
                rings[r] = new (double, double)[reader.UInt()];
                int lat = 0, lon = 0;
                for (var p = 0; p < rings[r].Length; p++)
                {
                    lat += reader.Int();
                    lon += reader.Int();
                    rings[r][p] = (lon / 1e6, lat / 1e6);
                }
            }
            sectors[i] = new SectorData(number, rings);
        }

        var suffixes = reader.Texts();
        var zones = reader.Texts();

        var streets = new StreetData[reader.UInt()];
        GeoPoint last = new(4443000, 2610000);
        for (var i = 0; i < streets.Length; i++)
        {
            var name = reader.Text();
            var aliases = new StreetAlias[reader.UInt()];
            for (var a = 0; a < aliases.Length; a++)
            {
                var isOld = reader.UInt() == 1;
                aliases[a] = new StreetAlias(reader.Text(), isOld);
            }
            var importance = reader.UInt();
            var sectorBits = reader.UInt();
            int[] streetSectors = [.. Enumerable.Range(1, 6).Where(number => (sectorBits & 1 << number - 1) != 0)];
            var zone = zones[reader.UInt()];

            var lines = new StreetLine[reader.UInt()];
            for (var l = 0; l < lines.Length; l++)
            {
                var halfWidth = reader.UInt() / 2f;
                lines[l] = new StreetLine(halfWidth, reader.Points(ref last));
            }

            var numbers = new HouseNumber[reader.UInt()];
            var low = 0;
            for (var n = 0; n < numbers.Length; n++)
            {
                low += reader.UInt();
                var suffix = suffixes[reader.UInt()];
                var span = reader.UInt();
                var highSuffix = span == 0 ? string.Empty : suffixes[reader.UInt()];
                last = reader.Point(last);
                numbers[n] = new HouseNumber((ushort)low, suffix, (ushort)(span == 0 ? 0 : low + span), highSuffix, last);
            }
            streets[i] = new StreetData(name, aliases, importance, streetSectors, zone, lines, numbers);
        }

        var landmarks = new LandmarkData[reader.UInt()];
        last = new GeoPoint(4443000, 2610000);
        for (var i = 0; i < landmarks.Length; i++)
        {
            var name = reader.Text();
            var category = (LandmarkCategory)reader.UInt();
            var importance = reader.UInt();
            var aliases = reader.Texts();
            last = reader.Point(last);
            landmarks[i] = new LandmarkData(name, category, importance, aliases, last);
        }

        var areas = new AreaData[reader.UInt()];
        for (var i = 0; i < areas.Length; i++)
        {
            var name = reader.Text();
            var rings = new GeoPoint[reader.UInt()][];
            for (var r = 0; r < rings.Length; r++)
            {
                rings[r] = reader.Points(ref last);
            }
            areas[i] = new AreaData(name, rings);
        }

        return new PlaceData(osmTimestamp, sectorsVersion, sectors, streets, landmarks, areas);
    }

    /// <summary>The counterpart of Writer in the build script.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public ReadOnlySpan<byte> Bytes(int count)
        {
            ReadOnlySpan<byte> bytes = _data.Slice(_position, count);
            _position += count;
            return bytes;
        }

        public int UInt()
        {
            int value = 0, shift = 0;
            byte part;
            do
            {
                part = _data[_position++];
                value |= (part & 127) << shift;
                shift += 7;
            } while (part > 127);
            return value;
        }

        public int Int()
        {
            var value = UInt();
            return (value & 1) == 0 ? value >> 1 : -(value >> 1) - 1;
        }

        public string Text()
        {
            var length = UInt();
            return Encoding.UTF8.GetString(Bytes(length));
        }

        public string[] Texts()
        {
            var values = new string[UInt()];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = Text();
            }
            return values;
        }

        public GeoPoint Point(GeoPoint previous)
        {
            var lat = previous.LatE5 + Int();
            return new GeoPoint(lat, previous.LonE5 + Int());
        }

        public GeoPoint[] Points(ref GeoPoint last)
        {
            var points = new GeoPoint[UInt()];
            for (var i = 0; i < points.Length; i++)
            {
                points[i] = last = Point(last);
            }
            return points;
        }
    }
}
