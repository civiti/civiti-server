namespace Civiti.Infrastructure.Services.Places;

/// <summary>Which of the six sectors a point is in, from the official ANCPI polygons.</summary>
internal sealed class SectorMap
{
    /// <summary>How close another sector has to be for the district to be worth confirming.</summary>
    public const double BorderMetres = 30;

    private readonly Sector[] _sectors;
    private readonly Border[] _borders;

    private sealed record Sector(int Number, (double Lon, double Lat)[][] Rings, double West, double East, double South, double North);

    /// <summary>One edge between two sectors, in metres.</summary>
    private readonly record struct Border(double Ax, double Ay, double Bx, double By, int First, int Second);

    public SectorMap(IEnumerable<SectorData> sectors)
    {
        _sectors = [.. sectors.OrderBy(s => s.Number).Select(s => new Sector(
            s.Number,
            s.Rings,
            s.Rings.Min(r => r.Min(p => p.Lon)),
            s.Rings.Max(r => r.Max(p => p.Lon)),
            s.Rings.Min(r => r.Min(p => p.Lat)),
            s.Rings.Max(r => r.Max(p => p.Lat))))];

        // Neighbouring sectors share their edges vertex by vertex, so an edge that belongs to two of
        // them is an internal border and an edge that belongs to one is the city limit.
        Dictionary<((double, double), (double, double)), int> owners = [];
        List<Border> borders = [];
        foreach (Sector sector in _sectors)
        {
            foreach ((double Lon, double Lat)[] ring in sector.Rings)
            {
                for (var i = 1; i < ring.Length; i++)
                {
                    ((double Lon, double Lat) a, (double Lon, double Lat) b) = ring[i - 1].CompareTo(ring[i]) < 0
                        ? (ring[i - 1], ring[i])
                        : (ring[i], ring[i - 1]);
                    if (!owners.TryAdd((a, b), sector.Number) && owners[(a, b)] != sector.Number)
                    {
                        var (ax, ay) = Geometry.ToMetres(a.Lat, a.Lon);
                        var (bx, by) = Geometry.ToMetres(b.Lat, b.Lon);
                        borders.Add(new Border(ax, ay, bx, by, owners[(a, b)], sector.Number));
                    }
                }
            }
        }
        _borders = [.. borders];
    }

    public static string Name(int sector) => $"Sector {sector}";

    /// <summary>The sector number, or 0 outside the city.</summary>
    public int At(double latitude, double longitude)
    {
        foreach (Sector sector in _sectors)
        {
            if (longitude < sector.West || longitude > sector.East || latitude < sector.South || latitude > sector.North)
            {
                continue;
            }

            var inside = false;
            foreach ((double Lon, double Lat)[] ring in sector.Rings)
            {
                for (var i = 1; i < ring.Length; i++)
                {
                    inside ^= Geometry.Crosses(longitude, latitude, ring[i - 1].Lon, ring[i - 1].Lat, ring[i].Lon, ring[i].Lat);
                }
            }
            if (inside)
            {
                return sector.Number;
            }
        }
        return 0;
    }

    public int At(GeoPoint point) => At(point.Latitude, point.Longitude);

    /// <summary>The other sectors within <see cref="BorderMetres"/> of a point, nearest first.</summary>
    public List<int> Near(double latitude, double longitude, int sector)
    {
        var (x, y) = Geometry.ToMetres(latitude, longitude);
        Dictionary<int, double> nearest = [];
        foreach (Border border in _borders)
        {
            var distance = Geometry.Closest(x, y, border.Ax, border.Ay, border.Bx, border.By).Distance;
            if (distance > BorderMetres)
            {
                continue;
            }
            foreach (var other in (ReadOnlySpan<int>)[border.First, border.Second])
            {
                if (other != sector && distance < nearest.GetValueOrDefault(other, double.MaxValue))
                {
                    nearest[other] = distance;
                }
            }
        }
        return [.. nearest.OrderBy(n => n.Value).ThenBy(n => n.Key).Select(n => n.Key)];
    }
}
