using Civiti.Application.Responses.Places;

namespace Civiti.Infrastructure.Services.Places;

/// <summary>
/// The whole search, in memory and read-only once built, so any number of requests can use it at the
/// same time. How results are ranked is described in docs/technical/places-search.md.
/// </summary>
internal sealed class PlaceIndex
{
    public const string Attribution = "© OpenStreetMap contributors (ODbL). Limitele sectoarelor: ANCPI (CC BY 4.0)";

    /// <summary>Only this many of the best names get the more expensive checks: number, distance.</summary>
    private const int Shortlist = 80;

    private readonly PlaceData _data;
    private readonly SectorMap _sectors;
    private readonly StreetMap _map;
    private readonly NameIndex _names = new();

    /// <summary>Streets that share their name and a sector with another one.</summary>
    private readonly HashSet<int> _needsZone = [];

    public PlaceIndex(PlaceData data)
    {
        _data = data;
        _sectors = new SectorMap(data.Sectors);
        _map = new StreetMap(data.Streets);

        // Entries 0..S-1 are streets, the rest landmarks.
        for (var i = 0; i < data.Streets.Length; i++)
        {
            _names.Add(i, data.Streets[i].Name);
            foreach (StreetAlias alias in data.Streets[i].Aliases)
            {
                _names.Add(i, alias.Name, isAlias: true, isOld: alias.IsOld);
            }
        }
        for (var i = 0; i < data.Landmarks.Length; i++)
        {
            _names.Add(data.Streets.Length + i, data.Landmarks[i].Name);
            foreach (var alias in data.Landmarks[i].Aliases)
            {
                _names.Add(data.Streets.Length + i, alias, isAlias: true);
            }
        }
        _names.Complete();

        foreach (var twins in Enumerable.Range(0, data.Streets.Length).GroupBy(i => data.Streets[i].Name).Where(g => g.Count() > 1))
        {
            _needsZone.UnionWith(twins.Where(a => twins.Any(b =>
                a != b && data.Streets[a].Sectors.Intersect(data.Streets[b].Sectors).Any())));
        }
    }

    // --- search ---

    private sealed record Candidate(int Entry, FoundNumber? Number, NameMatch Match, float Score, bool SplitsRange);

    public List<PlaceSuggestion> Suggest(string text, GeoPoint? near, int limit)
    {
        var query = PlaceQuery.Parse(text);
        NameIndex.WordCache cache = new();

        List<Candidate> candidates = Collect(query, cache, near, lenient: false);
        if (candidates.Count == 0)
        {
            candidates = Collect(query, cache, near, lenient: true);
        }

        DropUnlikely(candidates);
        PutOwnNamesFirst(candidates, query.Sector);

        List<PlaceSuggestion> results = [];
        Dictionary<int, Candidate> shown = [];
        foreach (Candidate candidate in candidates
                     .OrderByDescending(c => c.Score)
                     .ThenByDescending(c => ImportanceOf(c.Entry))
                     .ThenBy(c => c.Entry))
        {
            // The same street with and without the number, only when it is a close call, as in
            // "1 decembrie 19" on the way to 1918. Never with two numbers.
            if (shown.TryGetValue(candidate.Entry, out Candidate? better)
                && (better.Score - candidate.Score > 12 || (better.Number is null) == (candidate.Number is null)))
            {
                continue;
            }
            PlaceSuggestion suggestion = ToSuggestion(candidate, query.Sector);
            if (results.Any(r => r.Label == suggestion.Label && r.SecondaryText == suggestion.SecondaryText))
            {
                continue;
            }
            shown.TryAdd(candidate.Entry, candidate);
            results.Add(suggestion);
            if (results.Count == limit)
            {
                break;
            }
        }
        return results;
    }

    /// <summary>
    /// The list is never padded: next to a clear answer, guesses only make it harder to read.
    /// </summary>
    private static void DropUnlikely(List<Candidate> candidates)
    {
        // What was typed exists, so nothing was misspelled.
        if (candidates.Any(c => c.Match is { Quality: > 0.97f, Coverage: > 0.5f }))
        {
            candidates.RemoveAll(c => c.Match.Quality < 0.8f);
        }

        // A number is left out only when no name explains it: "carol 1/20" is number 20 on Carol I. Words
        // come first: "carol davila 1/2" is number 1 on Carol Davila, flat 2.
        var words = candidates.Select(c => c.Match.WordsLeftOut).DefaultIfEmpty(0).Min();
        var numbers = candidates.Where(c => c.Match.WordsLeftOut == words).Select(c => c.Match.NumbersLeftOut).DefaultIfEmpty(0).Min();
        candidates.RemoveAll(c => c.Match.NumbersLeftOut > numbers || numbers > 0 && c.Match.WordsLeftOut > words);
        // "carol 1-20" is number 20 on Carol I, not the numbers 1 to 20 on another street.
        if (candidates.Any(c => c.SplitsRange && c.Match.IsWhole))
        {
            candidates.RemoveAll(c => c.Number is not null && !c.SplitsRange);
        }

        // "1 decembrie 1918" is a whole street name, not number 1 on "Decembrie 1918". "carol 1" can be either.
        HashSet<int> wholeNames = [.. candidates
            .Where(c => c.Number is null && c.Match is { Quality: > 0.97f, Coverage: > 0.97f, ReadsOneAsNumeral: false })
            .Select(c => c.Entry)];
        candidates.RemoveAll(c => c.Number is not null && wholeNames.Contains(c.Entry));

        // The number is on the street that was typed, or in its name; do not invent it on others.
        var known = candidates.Where(c => c.Number?.Fit == NumberFit.Exact || c.Number is null && c.Match is { IsWhole: true, ReadsOneAsNumeral: false })
            .Select(c => c.Match.Coverage).DefaultIfEmpty(0).Max();
        candidates.RemoveAll(c => c.Number?.Fit is NumberFit.Unknown or NumberFit.FarOutside && c.Match.Coverage < known);
    }

    /// <summary>
    /// A large street that has a name only as its other or former one does not come before the street
    /// that is really called that, unless only the large one has the number: "Calea Dorobanți 168" is on
    /// Calea Dorobanților, and not on the short piece with the other spelling.
    /// </summary>
    private void PutOwnNamesFirst(List<Candidate> candidates, int sector)
    {
        List<Candidate> ownNames = [.. candidates
            .Where(c => c.Match is { IsWhole: true, IsAlias: false } && c.Entry < _data.Streets.Length)
            .Where(c => sector == 0 || IsInSector(c.Entry, sector))];
        var lowest = LowestScore(ownNames);
        var lowestWithNumber = LowestScore(ownNames.Where(HasTheNumber));
        for (var i = 0; i < candidates.Count; i++)
        {
            var limit = HasTheNumber(candidates[i]) ? lowestWithNumber : lowest;
            if (candidates[i].Match.IsAlias && candidates[i].Score >= limit)
            {
                candidates[i] = candidates[i] with { Score = limit - 1 };
            }
        }

        static bool HasTheNumber(Candidate c) => c.Number?.Fit is NumberFit.Exact or NumberFit.SameBuilding;
        static float LowestScore(IEnumerable<Candidate> of) => of.Select(c => c.Score).DefaultIfEmpty(float.MaxValue).Min();
    }

    private List<Candidate> Collect(PlaceQuery query, NameIndex.WordCache cache, GeoPoint? near, bool lenient)
    {
        List<(NameMatch Match, Reading Reading, float Score)> matches = [];
        foreach (Reading reading in query.Readings)
        {
            Dictionary<int, NameMatch> best = [];
            foreach (NameMatch match in _names.Match(reading, cache, lenient))
            {
                var isStreet = match.Entry < _data.Streets.Length;
                if (isStreet ? reading.LandmarksOnly : reading.Number is not null)
                {
                    continue;
                }
                if (!best.TryGetValue(match.Entry, out NameMatch known) || match.Score > known.Score)
                {
                    best[match.Entry] = match;
                }
            }
            foreach (NameMatch match in best.Values)
            {
                // Somebody who typed little most likely wants something well known; a full name needs no help.
                var score = match.Score - reading.Penalty
                    + ImportanceOf(match.Entry) * (0.08f + 0.2f * (1 - match.Coverage))
                    + (match.Entry < _data.Streets.Length ? 0 : LandmarkAdjustment(match));
                if (query.Sector != 0 && !IsInSector(match.Entry, query.Sector))
                {
                    score -= 35;
                }
                matches.Add((match, reading, score));
            }
        }

        List<Candidate> candidates = [];
        foreach (var (match, reading, baseScore) in matches.OrderByDescending(m => m.Score).ThenBy(m => m.Match.Entry).Take(Shortlist))
        {
            var score = baseScore;
            FoundNumber? number = null;
            if (reading.Number is not null)
            {
                number = HouseNumbers.Find(_data.Streets[match.Entry], reading.Number, near);
                score += number.Value.Fit switch
                {
                    NumberFit.Exact => 12,
                    NumberFit.SameBuilding => 9,
                    NumberFit.Between => 6,
                    NumberFit.Outside => 1,
                    NumberFit.FarOutside => -12,
                    _ => -1
                };
            }
            if (near is { } position)
            {
                var distance = number is { } found
                    ? Geometry.Distance(position, found.Position)
                    : DistanceTo(match.Entry, position);
                score += (float)((8 + 12 * (1 - match.Coverage)) * Math.Exp(-distance / 2500));
            }
            candidates.Add(new Candidate(match.Entry, number, match, score, reading.SplitsRange));
        }
        return candidates;
    }

    /// <summary>
    /// People report problems at addresses, so a street comes before a landmark with a similar name
    /// unless the text is clearly about the landmark: "parcul ...", "metrou ...", or its whole name.
    /// </summary>
    private static float LandmarkAdjustment(NameMatch match) =>
        match.NamesLandmark ? 4 : match.Coverage > 0.8 ? -7 : -14;

    private int ImportanceOf(int entry) => entry < _data.Streets.Length
        ? _data.Streets[entry].Importance
        : _data.Landmarks[entry - _data.Streets.Length].Importance;

    private bool IsInSector(int entry, int sector) => entry < _data.Streets.Length
        ? _data.Streets[entry].Sectors.Contains(sector)
        : _sectors.At(_data.Landmarks[entry - _data.Streets.Length].Position) == sector;

    private double DistanceTo(int entry, GeoPoint position)
    {
        if (entry >= _data.Streets.Length)
        {
            return Geometry.Distance(position, _data.Landmarks[entry - _data.Streets.Length].Position);
        }
        StreetData street = _data.Streets[entry];
        var nearest = double.MaxValue;
        foreach (StreetLine line in street.Lines)
        {
            foreach (GeoPoint point in line.Points)
            {
                nearest = Math.Min(nearest, Geometry.Distance(position, point));
            }
        }
        return street.Lines.Length > 0 ? nearest : Geometry.Distance(position, street.Numbers[0].Position);
    }

    private string LabelOf(int entry, FoundNumber? number)
    {
        if (entry >= _data.Streets.Length)
        {
            return _data.Landmarks[entry - _data.Streets.Length].Name;
        }
        var street = _data.Streets[entry].Name;
        return number is { } found ? WithNumber(street, found.Text) : street;
    }

    private static string WithNumber(string street, string number) =>
        char.IsDigit(street[^1]) ? $"{street} nr. {number}" : $"{street} {number}"; // "1 Decembrie 1918 nr. 12"

    private PlaceSuggestion ToSuggestion(Candidate candidate, int typedSector)
    {
        var label = LabelOf(candidate.Entry, candidate.Number);
        if (candidate.Entry >= _data.Streets.Length)
        {
            LandmarkData landmark = _data.Landmarks[candidate.Entry - _data.Streets.Length];
            var sector = SectorMap.Name(_sectors.At(landmark.Position));
            return new PlaceSuggestion
            {
                Label = label,
                SecondaryText = $"{LandmarkNames.Describe(landmark.Category)}, {sector}{OtherName(candidate.Match, label)}",
                Kind = PlaceKinds.Place,
                Address = $"{LandmarkNames.ForAddress(landmark)}, București",
                Latitude = landmark.Position.Latitude,
                Longitude = landmark.Position.Longitude,
                District = sector,
                IsExact = true
            };
        }

        StreetData street = _data.Streets[candidate.Entry];
        GeoPoint position = candidate.Number?.Position
            ?? HouseNumbers.Middle(street, typedSector != 0 && street.Sectors.Contains(typedSector)
                ? point => _sectors.At(point) == typedSector
                : null);
        var district = _sectors.At(position);
        if (district == 0)
        {
            district = street.Sectors[0]; // the line of a street on the city limit may be a metre outside
        }

        var secondary = candidate.Number is null && street.Sectors.Length > 1
            ? $"Sectoarele {string.Join(", ", street.Sectors[..^1])} și {street.Sectors[^1]}"
            : SectorMap.Name(district);
        if (_needsZone.Contains(candidate.Entry))
        {
            secondary += $", zona {street.Zone}";
        }
        secondary += OtherName(candidate.Match, street.Name);

        return new PlaceSuggestion
        {
            Label = label,
            SecondaryText = secondary,
            Kind = candidate.Number is null ? PlaceKinds.Street : PlaceKinds.Address,
            Address = $"{label}, București",
            Latitude = position.Latitude,
            Longitude = position.Longitude,
            District = SectorMap.Name(district),
            IsExact = candidate.Number is { Fit: NumberFit.Exact, IsScattered: false }
        };
    }

    /// <summary>Why this place is in the list, when its label does not show it.</summary>
    private static string OtherName(NameMatch match, string label) =>
        match.IsOldName ? $" (nume vechi: {match.Name})"
        : match.IsAlias && PlaceText.Words(match.Name).Except(PlaceText.Words(label)).Any() ? $" (alt nume: {match.Name})"
        : string.Empty;

    // --- reverse ---

    /// <summary>In a yard this far from the kerb the building with a number next to the point says more.</summary>
    private const double OffStreetMetres = 15;
    private const double NextToBuildingMetres = 20;

    /// <summary>In a park this far from the kerb the park is the address.</summary>
    private const double InsideAreaMetres = 25;

    /// <summary>Added to the half width of the street, since numbers sit on the buildings behind the pavement.</summary>
    private const double NumberReachMetres = 45;

    public PlaceReverseResponse Reverse(double latitude, double longitude)
    {
        PlaceReverseResponse response = new() { Attribution = Attribution };
        var sector = _sectors.At(latitude, longitude);
        if (sector == 0)
        {
            return response;
        }

        response.InServiceArea = true;
        response.District = SectorMap.Name(sector);
        response.NearbyDistricts = [.. _sectors.Near(latitude, longitude, sector).Select(SectorMap.Name)];
        response.NearDistrictBorder = response.NearbyDistricts.Count > 0;

        NearestStreet? nearest = _map.Nearest(latitude, longitude);
        if (nearest is null || nearest.Value.FromKerb > OffStreetMetres)
        {
            if (_map.NearestHouseNumber(latitude, longitude, NextToBuildingMetres) is { } building)
            {
                return AtNumber(building);
            }
            if ((nearest is null || nearest.Value.FromKerb > InsideAreaMetres) && AreaAt(latitude, longitude) is { } area)
            {
                response.Address = $"{area}, București";
                response.DistanceMeters = 0;
                return response;
            }
        }
        if (nearest is not { } street)
        {
            return response;
        }

        var reach = NumberReachMetres + (street.Distance - street.FromKerb);
        if (_map.NearestHouseNumber(latitude, longitude, reach, street.Street) is { } number)
        {
            return AtNumber(number);
        }

        response.Street = _data.Streets[street.Street].Name;
        response.Address = $"{response.Street}, București";
        response.DistanceMeters = (int)Math.Round(street.Distance);
        return response;

        PlaceReverseResponse AtNumber(NearestNumber found)
        {
            StreetData owner = _data.Streets[found.Street];
            response.Street = owner.Name;
            response.HouseNumber = owner.Numbers[found.Number].ToString();
            response.Address = $"{WithNumber(response.Street, response.HouseNumber)}, București";
            response.DistanceMeters = (int)Math.Round(found.Distance);
            return response;
        }
    }

    private string? AreaAt(double latitude, double longitude)
    {
        foreach (AreaData area in _data.Areas)
        {
            var inside = false;
            // A point in a hole crosses two rings, so it comes out as outside.
            foreach (GeoPoint[] ring in area.Rings)
            {
                for (var i = 1; i < ring.Length; i++)
                {
                    GeoPoint a = ring[i - 1], b = ring[i];
                    inside ^= Geometry.Crosses(longitude, latitude, a.Longitude, a.Latitude, b.Longitude, b.Latitude);
                }
            }
            if (inside)
            {
                return area.Name;
            }
        }
        return null;
    }
}
