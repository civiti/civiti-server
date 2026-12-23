namespace Civiti.Application.Responses.Places;

/// <summary>What a suggestion is. Plain strings, so a client can ignore a kind it does not know yet.</summary>
public static class PlaceKinds
{
    /// <summary>A street with a number.</summary>
    public const string Address = "address";

    /// <summary>A street without a number; the position is the middle of the street.</summary>
    public const string Street = "street";

    /// <summary>A landmark: park, square, station, school, neighbourhood and so on.</summary>
    public const string Place = "place";
}

/// <summary>Response model for the list shown while somebody types an address</summary>
public class PlaceSuggestionsResponse
{
    public List<PlaceSuggestion> Items { get; set; } = [];

    /// <summary>Credit for the map data, to be shown wherever the results are</summary>
    public string Attribution { get; set; } = string.Empty;
}

/// <summary>One line in the list of suggestions</summary>
public class PlaceSuggestion
{
    /// <summary>First line, e.g. "Strada Reșița 14"</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// Second line, e.g. "Sector 4"; tells apart streets with the same name, and says which other or
    /// former name was found, e.g. "Sector 1 (nume vechi: Șoseaua Kiseleff)"
    /// </summary>
    public string SecondaryText { get; set; } = string.Empty;

    /// <summary>"address", "street" or "place"</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The address to store with an issue, e.g. "Strada Reșița 14, București"</summary>
    public string Address { get; set; } = string.Empty;

    public double Latitude { get; set; }
    public double Longitude { get; set; }

    /// <summary>The sector of the returned position, e.g. "Sector 4"</summary>
    public string District { get; set; } = string.Empty;

    /// <summary>
    /// True when the position is that of the number or landmark itself. False for an estimated house
    /// number, for one that the street has in two places far apart, and for a street without a number:
    /// there the user should check the pin.
    /// </summary>
    public bool IsExact { get; set; }
}

/// <summary>Response model for the address of a point on the map</summary>
public class PlaceReverseResponse
{
    /// <summary>Whether the point is inside one of the six sectors</summary>
    public bool InServiceArea { get; set; }

    /// <summary>"Sector 1" to "Sector 6"; null outside the six sectors</summary>
    public string? District { get; set; }

    /// <summary>The address to store with an issue; null outside the sectors or when nothing is nearby</summary>
    public string? Address { get; set; }

    public string? Street { get; set; }
    public string? HouseNumber { get; set; }

    /// <summary>
    /// Metres from the point to the house number, or to the street when there is no number; 0 inside
    /// a park, cemetery or lake named in the address. Null when there is no address.
    /// </summary>
    public int? DistanceMeters { get; set; }

    /// <summary>Whether another sector is within about 30 m, so the district is worth confirming</summary>
    public bool NearDistrictBorder { get; set; }

    /// <summary>The other sectors within about 30 m, nearest first; empty when there are none</summary>
    public List<string> NearbyDistricts { get; set; } = [];

    /// <summary>Credit for the map data, to be shown wherever the result is</summary>
    public string Attribution { get; set; } = string.Empty;
}
