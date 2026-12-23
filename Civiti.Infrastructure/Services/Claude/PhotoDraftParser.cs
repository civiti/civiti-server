using System.Text.Json;
using System.Text.RegularExpressions;
using Civiti.Application.Mapping;
using Civiti.Application.Responses.Issues;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;

namespace Civiti.Infrastructure.Services.Claude;

/// <summary>
/// Turns the model's JSON into a draft. The schema already limits the answer, but it is checked again
/// here because a schema cannot express lengths or forbidden text. A value that breaks a rule becomes
/// null and the rest of the draft is kept.
/// </summary>
internal static partial class PhotoDraftParser
{
    /// <summary>
    /// Returns null when the text is not a usable answer at all. <paramref name="droppedFields"/> gets
    /// the names, never the values, of the texts that broke a rule.
    /// </summary>
    internal static PhotoDraftResponse? Parse(string json, int photoCount, out List<string> droppedFields)
    {
        droppedFields = [];

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("isCivicIssue", out JsonElement civic)
                || civic.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            var isCivicIssue = civic.GetBoolean();
            var problemType = ReadEnum<IssueProblemType>(root, "problemType");
            // The same kind of problem always gets the same category; the model only chooses for Other.
            IssueCategory? categoryOfType = problemType?.ToCategory();
            PhotoDraftResponse draft = new()
            {
                IsCivicIssue = isCivicIssue,
                ProblemType = problemType,
                Category = categoryOfType ?? ReadEnum<IssueCategory>(root, "category"),
                Urgency = ReadEnum<UrgencyLevel>(root, "urgency") is { } urgency and not UrgencyLevel.Unspecified ? urgency : null,
                Privacy = ReadPrivacy(root, photoCount)
            };

            // Nothing about a photo that is not a public problem, such as a home, belongs in a report.
            if (isCivicIssue)
            {
                draft.Title = ReadText(root, "title", 1, PhotoDraftLimits.MaxTitleLength, droppedFields, singleLine: true);
                draft.Description = ReadText(root, "description", IssueValidationLimits.MinDescriptionLength, IssueValidationLimits.MaxDescriptionLength, droppedFields);
                draft.DesiredOutcome = ReadText(root, "desiredOutcome", 1, IssueValidationLimits.MaxDesiredOutcomeLength, droppedFields);
                draft.CommunityImpact = ReadText(root, "communityImpact", 1, IssueValidationLimits.MaxCommunityImpactLength, droppedFields);
            }

            root.TryGetProperty("confidence", out JsonElement confidence);
            DraftConfidence typeConfidence = ReadConfidence(confidence, "problemType", draft.ProblemType);
            draft.Confidence = new PhotoDraftConfidence
            {
                ProblemType = typeConfidence,
                Category = categoryOfType is null ? ReadConfidence(confidence, "category", draft.Category) : typeConfidence,
                Urgency = ReadConfidence(confidence, "urgency", draft.Urgency),
                Title = ReadConfidence(confidence, "title", draft.Title),
                Description = ReadConfidence(confidence, "description", draft.Description),
                DesiredOutcome = ReadConfidence(confidence, "desiredOutcome", draft.DesiredOutcome),
                CommunityImpact = ReadConfidence(confidence, "communityImpact", draft.CommunityImpact)
            };

            return draft;
        }
    }

    private static string? ReadText(
        JsonElement root, string name, int minLength, int maxLength, List<string> droppedFields, bool singleLine = false)
    {
        var text = ReadString(root, name)?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (singleLine)
        {
            text = WhitespaceRegex().Replace(text, " ");
        }

        if (text.Length < minLength || text.Length > maxLength || !PhotoDraftTextRules.IsAllowed(text))
        {
            droppedFields.Add(name);
            return null;
        }

        return text;
    }

    private static T? ReadEnum<T>(JsonElement parent, string name) where T : struct, Enum =>
        EnumNames.Find<T>(ReadString(parent, name));

    private static DraftConfidence ReadConfidence(JsonElement confidence, string name, object? field) =>
        field is null ? DraftConfidence.Low : ReadEnum<DraftConfidence>(confidence, name) ?? DraftConfidence.Low;

    /// <summary>
    /// The model counts photos from 1, as in their labels; the API counts from 0, as in the request.
    /// </summary>
    private static PhotoDraftPrivacy ReadPrivacy(JsonElement root, int photoCount)
    {
        root.TryGetProperty("privacy", out JsonElement privacy);
        PhotoDraftPrivacy result = new()
        {
            FacesVisible = ReadBool(privacy, "facesVisible"),
            LicensePlatesVisible = ReadBool(privacy, "licensePlatesVisible")
        };

        if (!result.FacesVisible && !result.LicensePlatesVisible)
        {
            return result;
        }

        if (photoCount == 1)
        {
            result.PhotoIndexes = [0];
        }
        else if (privacy.TryGetProperty("photoIndexes", out JsonElement indexes) && indexes.ValueKind == JsonValueKind.Array)
        {
            result.PhotoIndexes = indexes.EnumerateArray()
                .Where(i => i.ValueKind == JsonValueKind.Number)
                .Select(i => i.TryGetInt32(out var number) ? number - 1 : -1)
                .Where(i => i >= 0 && i < photoCount)
                .Distinct()
                .Order()
                .ToList();
        }

        return result;
    }

    private static string? ReadString(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBool(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.True;

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
