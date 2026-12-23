namespace Civiti.Domain.Entities;

/// <summary>
/// What is wrong, in more detail than <see cref="IssueCategory"/>. Categories are too wide to tell
/// which authority to write to: a badly parked car is reported under three of them.
/// <para>
/// Not stored on the issue. The photo draft suggests one and the authority suggestions take one,
/// so the names are part of both API contracts.
/// </para>
/// </summary>
public enum IssueProblemType
{
    /// <summary>Vehicle parked on a sidewalk, crossing, green space or bike lane</summary>
    IllegalParking,
    /// <summary>Vehicle that looks abandoned</summary>
    AbandonedVehicle,
    /// <summary>Hole or broken surface in the roadway</summary>
    Pothole,
    /// <summary>Broken or blocked sidewalk, curb or ramp</summary>
    Sidewalk,
    /// <summary>Street lighting</summary>
    Lighting,
    /// <summary>Litter, dumped waste, full bins</summary>
    Waste,
    /// <summary>Trees, parks, playgrounds</summary>
    GreenSpace,
    /// <summary>Stray animals</summary>
    StrayAnimals,
    /// <summary>Building work that looks unauthorized or unsafe</summary>
    IllegalConstruction,
    /// <summary>Traffic signs, traffic lights, road markings</summary>
    TrafficSign,
    /// <summary>Water leaks, sewers, missing manhole covers</summary>
    WaterSewer,
    /// <summary>Anything else</summary>
    Other
}

public static class IssueProblemTypeExtensions
{
    /// <summary>
    /// The category users find a problem type under. It follows the examples on the category cards of
    /// the website, which is why stray animals are in Other and sewers in Infrastructure. Null for
    /// <see cref="IssueProblemType.Other"/>, which can belong to any category.
    /// </summary>
    public static IssueCategory? ToCategory(this IssueProblemType problemType) => problemType switch
    {
        IssueProblemType.Pothole or IssueProblemType.Sidewalk or IssueProblemType.IllegalConstruction
            or IssueProblemType.WaterSewer => IssueCategory.Infrastructure,
        IssueProblemType.Waste or IssueProblemType.GreenSpace => IssueCategory.Environment,
        IssueProblemType.IllegalParking or IssueProblemType.AbandonedVehicle
            or IssueProblemType.TrafficSign => IssueCategory.Transportation,
        IssueProblemType.Lighting => IssueCategory.Safety,
        IssueProblemType.StrayAnimals => IssueCategory.Other,
        IssueProblemType.Other => null,
        _ => throw new ArgumentOutOfRangeException(nameof(problemType), problemType, null)
    };
}
