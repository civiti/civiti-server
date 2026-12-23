namespace Civiti.Infrastructure.Services.Places;

/// <param name="Distance">Metres to the middle of the street.</param>
/// <param name="FromKerb">Metres to its edge; 0 on the street.</param>
internal readonly record struct NearestStreet(int Street, double Distance, double FromKerb);

internal readonly record struct NearestNumber(int Street, int Number, double Distance);

/// <summary>Finds streets and house numbers around a point, through a grid of 100 m squares.</summary>
internal sealed class StreetMap
{
    /// <summary>Farther than this a street says nothing about the point.</summary>
    public const double MaxMetres = 300;

    private const double CellMetres = 100;

    private readonly StreetData[] _streets;
    private readonly Segment[] _segments;
    private readonly Grid _segmentGrid;
    private readonly (int Street, int Number)[] _numbers;
    private readonly Grid _numberGrid;

    private readonly record struct Segment(float Ax, float Ay, float Bx, float By, float HalfWidth, int Street);

    // Coordinates are kept relative to this corner so that a float is precise to the centimetre.
    private readonly double _originX;
    private readonly double _originY;

    public StreetMap(StreetData[] streets)
    {
        _streets = streets;
        (_originX, _originY) = Geometry.ToMetres(44.3, 25.9);

        List<Segment> segments = [];
        List<(int, int)> numbers = [];
        for (var s = 0; s < streets.Length; s++)
        {
            foreach (StreetLine line in streets[s].Lines)
            {
                for (var i = 1; i < line.Points.Length; i++)
                {
                    var (ax, ay) = Local(line.Points[i - 1]);
                    var (bx, by) = Local(line.Points[i]);
                    segments.Add(new Segment(ax, ay, bx, by, line.HalfWidth, s));
                }
            }
            for (var n = 0; n < streets[s].Numbers.Length; n++)
            {
                numbers.Add((s, n));
                if (streets[s].Lines.Length == 0)
                {
                    // Known only from its house numbers: each of them stands in for a bit of street.
                    var (x, y) = Local(streets[s].Numbers[n].Position);
                    segments.Add(new Segment(x, y, x, y, 6, s));
                }
            }
        }
        _segments = [.. segments];
        _numbers = [.. numbers];
        _segmentGrid = new Grid(_segments.Length, i => (_segments[i].Ax, _segments[i].Ay, _segments[i].Bx, _segments[i].By));
        _numberGrid = new Grid(_numbers.Length, i =>
        {
            var (x, y) = Local(_streets[_numbers[i].Street].Numbers[_numbers[i].Number].Position);
            return (x, y, x, y);
        });
    }

    private (float X, float Y) Local(GeoPoint point)
    {
        var (x, y) = Geometry.ToMetres(point);
        return ((float)(x - _originX), (float)(y - _originY));
    }

    /// <summary>
    /// The street a point is on. On a wide boulevard the pavement is 10 m from the middle and may be
    /// closer to a side street, so distances are measured against the width of each street. On a
    /// crossing the street whose middle is relatively closer wins; the order of the data breaks a tie.
    /// </summary>
    public NearestStreet? Nearest(double latitude, double longitude)
    {
        var (globalX, globalY) = Geometry.ToMetres(latitude, longitude);
        double x = globalX - _originX, y = globalY - _originY;
        NearestStreet? best = null;
        var bestRank = double.MaxValue;

        for (var reach = CellMetres; ; reach = MaxMetres)
        {
            foreach (var index in _segmentGrid.Around(x, y, reach))
            {
                Segment segment = _segments[index];
                var distance = Geometry.Closest(x, y, segment.Ax, segment.Ay, segment.Bx, segment.By).Distance;
                if (distance > MaxMetres)
                {
                    continue;
                }
                var fromKerb = Math.Max(0, distance - segment.HalfWidth);
                var rank = fromKerb == 0 ? distance / segment.HalfWidth : 1 + fromKerb;
                if (rank < bestRank || rank == bestRank && segment.Street < best!.Value.Street)
                {
                    best = new NearestStreet(segment.Street, distance, fromKerb);
                    bestRank = rank;
                }
            }
            // Beyond the squares searched nothing can be closer than their edge.
            if (reach == MaxMetres || best is { } found && found.FromKerb < CellMetres - 15)
            {
                return best;
            }
        }
    }

    /// <summary>The house number closest to a point, on one street or on any.</summary>
    public NearestNumber? NearestHouseNumber(double latitude, double longitude, double reach, int? street = null)
    {
        var (globalX, globalY) = Geometry.ToMetres(latitude, longitude);
        double x = globalX - _originX, y = globalY - _originY;
        NearestNumber? best = null;
        foreach (var index in _numberGrid.Around(x, y, reach))
        {
            var (candidate, number) = _numbers[index];
            if (street is not null && candidate != street)
            {
                continue;
            }
            var (nx, ny) = Local(_streets[candidate].Numbers[number].Position);
            var distance = Math.Sqrt((nx - x) * (nx - x) + (ny - y) * (ny - y));
            if (distance <= reach && (best is null || distance < best.Value.Distance))
            {
                best = new NearestNumber(candidate, number, distance);
            }
        }
        return best;
    }

    /// <summary>Which items touch which square, as one sorted list with an index into it.</summary>
    private sealed class Grid
    {
        private const int Columns = 280;
        private const int Rows = 300;

        private readonly int[] _start = new int[Columns * Rows + 1];
        private readonly int[] _items;

        public Grid(int count, Func<int, (float Ax, float Ay, float Bx, float By)> boxOf)
        {
            List<(int Cell, int Item)> cells = new(count * 2);
            for (var i = 0; i < count; i++)
            {
                var (ax, ay, bx, by) = boxOf(i);
                // The whole bounding box: a few squares too many for a long diagonal segment.
                for (var row = Row(Math.Min(ay, by)); row <= Row(Math.Max(ay, by)); row++)
                {
                    for (var column = Column(Math.Min(ax, bx)); column <= Column(Math.Max(ax, bx)); column++)
                    {
                        cells.Add((row * Columns + column, i));
                    }
                }
            }
            foreach (var (cell, _) in cells)
            {
                _start[cell + 1]++;
            }
            for (var i = 1; i < _start.Length; i++)
            {
                _start[i] += _start[i - 1];
            }
            _items = new int[cells.Count];
            var next = _start[..^1];
            foreach (var (cell, item) in cells)
            {
                _items[next[cell]++] = item;
            }
        }

        public IEnumerable<int> Around(double x, double y, double reach)
        {
            for (var row = Row(y - reach); row <= Row(y + reach); row++)
            {
                for (var column = Column(x - reach); column <= Column(x + reach); column++)
                {
                    var cell = row * Columns + column;
                    for (var i = _start[cell]; i < _start[cell + 1]; i++)
                    {
                        yield return _items[i];
                    }
                }
            }
        }

        private static int Row(double y) => Math.Clamp((int)(y / CellMetres), 0, Rows - 1);

        private static int Column(double x) => Math.Clamp((int)(x / CellMetres), 0, Columns - 1);
    }
}
