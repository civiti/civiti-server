namespace Civiti.Infrastructure.Services.Places;

/// <summary>
/// Distances on a flat map in metres. Over the 25 km of București the error against a globe is
/// well under a metre for the short distances measured here.
/// </summary>
internal static class Geometry
{
    private const double MetresPerDegreeLatitude = 111121.0;
    private static readonly double MetresPerDegreeLongitude = 111320.0 * Math.Cos(44.43 * Math.PI / 180);

    public static (double X, double Y) ToMetres(double latitude, double longitude) =>
        (longitude * MetresPerDegreeLongitude, latitude * MetresPerDegreeLatitude);

    public static (double X, double Y) ToMetres(GeoPoint point) => ToMetres(point.Latitude, point.Longitude);

    public static GeoPoint ToPoint(double x, double y) =>
        GeoPoint.From(y / MetresPerDegreeLatitude, x / MetresPerDegreeLongitude);

    public static double Distance(GeoPoint a, GeoPoint b)
    {
        var (ax, ay) = ToMetres(a);
        var (bx, by) = ToMetres(b);
        return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    }

    /// <summary>The point of segment AB closest to P, and how far it is.</summary>
    public static (double X, double Y, double Distance) Closest(
        double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        var length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / length, 0, 1);
        double x = ax + t * dx, y = ay + t * dy;
        return (x, y, Math.Sqrt((px - x) * (px - x) + (py - y) * (py - y)));
    }

    /// <summary>
    /// Whether a ray going east from P crosses edge AB; an odd number of crossings means inside.
    /// The edge is always taken from its lower end, so two polygons that share it round the same way
    /// and every point belongs to exactly one of them.
    /// </summary>
    public static bool Crosses(double px, double py, double ax, double ay, double bx, double by)
    {
        if (ay > py == by > py)
        {
            return false;
        }
        if (ay > by)
        {
            (ax, ay, bx, by) = (bx, by, ax, ay);
        }
        return px < (bx - ax) * (py - ay) / (by - ay) + ax;
    }
}
