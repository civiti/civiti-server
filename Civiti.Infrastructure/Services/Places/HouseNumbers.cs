namespace Civiti.Infrastructure.Services.Places;

internal enum NumberFit
{
    /// <summary>The number is in the data.</summary>
    Exact,

    /// <summary>The same number with another letter is in the data, e.g. 110A for 110.</summary>
    SameBuilding,

    /// <summary>Between two known numbers.</summary>
    Between,

    /// <summary>Past the last known number, though not by much.</summary>
    Outside,

    /// <summary>Far past the last known number: probably another street is meant.</summary>
    FarOutside,

    /// <summary>The street has no known numbers.</summary>
    Unknown
}

/// <param name="Text">The number to show; always the one that was asked for.</param>
/// <param name="IsScattered">Whether the data has the number in places too far apart to be one address.</param>
internal readonly record struct FoundNumber(string Text, GeoPoint Position, NumberFit Fit, bool IsScattered = false);

/// <summary>Finds where a house number is on a street, or where it should be.</summary>
internal static class HouseNumbers
{
    /// <summary>Entrances of one building or a large estate are closer together than this.</summary>
    private const double ScatteredMetres = 150;

    /// <param name="near">Where somebody is or looks at the map, to choose between copies of a number.</param>
    public static FoundNumber Find(StreetData street, TypedNumber typed, GeoPoint? near = null)
    {
        List<GeoPoint> exact = [], sameBuilding = [];
        int below = 0, above = 0, belowSameSide = 0, aboveSameSide = 0;
        var text = typed.ToString();

        foreach (HouseNumber number in street.Numbers)
        {
            var isSame = number.Low == typed.Low && SameSuffix(number.Suffix, typed.Suffix)
                && number.High == typed.High && SameSuffix(number.HighSuffix, typed.HighSuffix);
            // "51" is in the building numbered 49-53, "50" is across the street.
            var isInRange = typed.High == 0 && typed.Suffix.Length == 0 && number.High != 0
                && number.Low <= typed.Low && typed.Low <= number.High && (typed.Low - number.Low) % 2 == 0;
            if (isSame || isInRange)
            {
                exact.Add(number.Position);
                continue;
            }
            if (number.Low == typed.Low)
            {
                sameBuilding.Add(number.Position);
                continue;
            }

            var sameSide = (number.Low - typed.Low) % 2 == 0;
            if (number.Low < typed.Low)
            {
                below = number.Low;
                belowSameSide = sameSide ? number.Low : belowSameSide;
            }
            else
            {
                above = above == 0 ? number.Low : above;
                aboveSameSide = aboveSameSide == 0 && sameSide ? number.Low : aboveSameSide;
            }
        }

        if (exact.Count > 0)
        {
            return new FoundNumber(text, Choose(street, exact, typed.Low, near), NumberFit.Exact, AreScattered(exact));
        }
        if (sameBuilding.Count > 0)
        {
            return new FoundNumber(text, Choose(street, sameBuilding, typed.Low, near), NumberFit.SameBuilding);
        }
        if (belowSameSide != 0 && aboveSameSide != 0)
        {
            return new FoundNumber(text, Between(street, belowSameSide, aboveSameSide, typed.Low), NumberFit.Between);
        }
        if (below != 0 && above != 0)
        {
            return new FoundNumber(text, Between(street, below, above, typed.Low), NumberFit.Between);
        }
        if (((int[])[belowSameSide, aboveSameSide, below, above]).FirstOrDefault(n => n != 0) is not 0 and var nearest)
        {
            var isFar = typed.Low > nearest * 1.3 + 20;
            GeoPoint position = Choose(street, PositionsOf(street, nearest), nearest, near);
            return new FoundNumber(text, OnStreet(street, position), isFar ? NumberFit.FarOutside : NumberFit.Outside);
        }
        return new FoundNumber(text, Middle(street), NumberFit.Unknown);
    }

    private static List<GeoPoint> PositionsOf(StreetData street, int low) =>
        [.. street.Numbers.Where(n => n.Low == low).Select(n => n.Position)];

    private static bool AreScattered(List<GeoPoint> points) =>
        points.Any(p => points.Any(q => Geometry.Distance(p, q) > ScatteredMetres));

    /// <summary>
    /// One of the places that have the same number. When they are far apart some of them are wrong or
    /// belong to an older numbering; the right one is near the person or else near the neighbouring numbers.
    /// </summary>
    private static GeoPoint Choose(StreetData street, List<GeoPoint> points, int low, GeoPoint? near)
    {
        if (!AreScattered(points))
        {
            return MostCentral(points);
        }
        return near is { } position
            ? points.MinBy(p => Geometry.Distance(p, position))
            : MostCentral(BestSupported(street, points, low));
    }

    private static List<GeoPoint> BestSupported(StreetData street, List<GeoPoint> points, int low)
    {
        // Up to three numbers on each side, of the same side of the street if there are enough.
        ILookup<int, GeoPoint> others = street.Numbers.Where(n => n.Low != low).ToLookup(n => (int)n.Low, n => n.Position);
        List<int> neighbours = Around(others.Select(g => g.Key).Where(n => (n - low) % 2 == 0));
        if (neighbours.Count < 2)
        {
            neighbours = Around(others.Select(g => g.Key));
        }

        List<(GeoPoint Point, double Distance)> rated = [.. points.Select(p => (p, neighbours.Sum(n =>
            Math.Min(500, others[n].Min(q => Geometry.Distance(p, q))) / (2 + Math.Abs(n - low)))))];
        var best = rated.Min(r => r.Distance);
        return [.. rated.Where(r => r.Distance <= best).Select(r => r.Point)];

        List<int> Around(IEnumerable<int> lows) =>
            [.. lows.Where(n => n < low).OrderDescending().Take(3), .. lows.Where(n => n > low).Order().Take(3)];
    }

    // "14a1" and "14A1" are the same; so are "14/A" and "14A".
    private static bool SameSuffix(string known, string typed) =>
        known.Replace("/", string.Empty).Equals(typed, StringComparison.OrdinalIgnoreCase);

    /// <summary>A building may have several entrances with one number; take the one in the middle.</summary>
    private static GeoPoint MostCentral(List<GeoPoint> points) =>
        points.Count < 3 ? points[0] : points.MinBy(p => points.Sum(q => Geometry.Distance(p, q)));

    private static GeoPoint Between(StreetData street, int below, int above, int number)
    {
        // Two neighbours are near each other, so of numbers that exist twice the closest pair is the right one.
        List<GeoPoint> highs = PositionsOf(street, above);
        var (low, high) = PositionsOf(street, below).SelectMany(p => highs.Select(q => (p, q))).MinBy(t => Geometry.Distance(t.p, t.q));
        var share = (double)(number - below) / (above - below);
        return OnStreet(street, new GeoPoint(
            (int)Math.Round(low.LatE5 + share * (high.LatE5 - low.LatE5)),
            (int)Math.Round(low.LonE5 + share * (high.LonE5 - low.LonE5))));
    }

    /// <summary>The point of the street closest to a position.</summary>
    private static GeoPoint OnStreet(StreetData street, GeoPoint position)
    {
        var (x, y) = Geometry.ToMetres(position);
        var best = (X: x, Y: y, Distance: double.MaxValue);
        foreach (StreetLine line in street.Lines)
        {
            for (var i = 1; i < line.Points.Length; i++)
            {
                var (ax, ay) = Geometry.ToMetres(line.Points[i - 1]);
                var (bx, by) = Geometry.ToMetres(line.Points[i]);
                var candidate = Geometry.Closest(x, y, ax, ay, bx, by);
                if (candidate.Distance < best.Distance)
                {
                    best = candidate;
                }
            }
        }
        return Geometry.ToPoint(best.X, best.Y);
    }

    /// <summary>
    /// The middle of a street, on the street. With a filter, the middle of the part that passes it.
    /// </summary>
    public static GeoPoint Middle(StreetData street, Func<GeoPoint, bool>? filter = null)
    {
        double sumX = 0, sumY = 0, total = 0;
        foreach (StreetLine line in street.Lines)
        {
            for (var i = 1; i < line.Points.Length; i++)
            {
                if (filter is not null && !filter(line.Points[i]))
                {
                    continue;
                }
                var (ax, ay) = Geometry.ToMetres(line.Points[i - 1]);
                var (bx, by) = Geometry.ToMetres(line.Points[i]);
                var length = Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
                sumX += length * (ax + bx) / 2;
                sumY += length * (ay + by) / 2;
                total += length;
            }
        }
        if (total == 0)
        {
            return street.Numbers.Length > 0
                ? street.Numbers[street.Numbers.Length / 2].Position
                : street.Lines[0].Points[0];
        }
        return OnStreet(street, Geometry.ToPoint(sumX / total, sumY / total));
    }
}
