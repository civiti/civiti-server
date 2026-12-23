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
internal readonly record struct FoundNumber(string Text, GeoPoint Position, NumberFit Fit);

/// <summary>Finds where a house number is on a street, or where it should be.</summary>
internal static class HouseNumbers
{
    public static FoundNumber Find(StreetData street, TypedNumber typed)
    {
        HouseNumber[] numbers = street.Numbers;
        List<GeoPoint> exact = [];
        HouseNumber? sameBuilding = null;
        HouseNumber? below = null, above = null, belowSameSide = null, aboveSameSide = null;
        var text = typed.ToString();

        foreach (HouseNumber number in numbers)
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
                sameBuilding ??= number;
                continue;
            }

            var sameSide = (number.Low - typed.Low) % 2 == 0;
            if (number.Low < typed.Low)
            {
                below = number;
                belowSameSide = sameSide ? number : belowSameSide;
            }
            else
            {
                above ??= number;
                aboveSameSide ??= sameSide ? number : null;
            }
        }

        if (exact.Count > 0)
        {
            return new FoundNumber(text, MostCentral(exact), NumberFit.Exact);
        }
        if (sameBuilding is { } building)
        {
            return new FoundNumber(text, building.Position, NumberFit.SameBuilding);
        }
        if (belowSameSide is { } low && aboveSameSide is { } high)
        {
            return new FoundNumber(text, Between(street, low, high, typed.Low), NumberFit.Between);
        }
        if (below is { } lowAny && above is { } highAny)
        {
            return new FoundNumber(text, Between(street, lowAny, highAny, typed.Low), NumberFit.Between);
        }
        if ((belowSameSide ?? aboveSameSide ?? below ?? above) is { } nearest)
        {
            var isFar = typed.Low > nearest.Low * 1.3 + 20;
            return new FoundNumber(text, OnStreet(street, nearest.Position), isFar ? NumberFit.FarOutside : NumberFit.Outside);
        }
        return new FoundNumber(text, Middle(street), NumberFit.Unknown);
    }

    // "14a1" and "14A1" are the same; so are "14/A" and "14A".
    private static bool SameSuffix(string known, string typed) =>
        known.Replace("/", string.Empty).Equals(typed, StringComparison.OrdinalIgnoreCase);

    /// <summary>A building may have several entrances with one number; take the one in the middle.</summary>
    private static GeoPoint MostCentral(List<GeoPoint> points) =>
        points.Count < 3 ? points[0] : points.MinBy(p => points.Sum(q => Geometry.Distance(p, q)));

    private static GeoPoint Between(StreetData street, HouseNumber low, HouseNumber high, int number)
    {
        var share = (double)(number - low.Low) / (high.Low - low.Low);
        return OnStreet(street, new GeoPoint(
            (int)Math.Round(low.Position.LatE5 + share * (high.Position.LatE5 - low.Position.LatE5)),
            (int)Math.Round(low.Position.LonE5 + share * (high.Position.LonE5 - low.Position.LonE5))));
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
