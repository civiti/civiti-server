using System.ComponentModel.DataAnnotations;
using Civiti.Application.Responses.Issues;

namespace Civiti.Application.Requests.Issues;

/// <summary>
/// Request model for an owner editing their own civic issue.
/// <para>
/// The body is a <b>complete replacement</b> of the editable content, not a patch: every field
/// of <see cref="IssueContentRequest"/> must be supplied on every call, and
/// <see cref="IssueContentRequest.PhotoUrls"/> / <see cref="IssueContentRequest.Authorities"/>
/// are the complete desired sets. Accepting an all-optional partial would let a client that
/// simply omits a field silently blank a previously-set value.
/// </para>
/// <para>
/// A successful edit always sends the issue back for admin re-approval — see
/// <c>IssueEditPolicy</c> for the status transitions.
/// </para>
/// </summary>
public class UpdateIssueRequest : IssueContentRequest, IValidatableObject
{
    /// <summary>
    /// Acknowledges that saving sends the issue back to the moderation queue. Must be
    /// <c>true</c>.
    /// <para>
    /// There is no status in which a silent owner edit is legitimate: every editable status is
    /// either awaiting moderation already or has been publicly approved, and editing an
    /// approved issue without re-review is a moderation bypass (approve something benign, then
    /// quietly swap in spam). The flag is rejected rather than ignored so a client that means
    /// to skip re-approval learns that it cannot, instead of believing it succeeded.
    /// </para>
    /// </summary>
    /// <example>true</example>
    [Required]
    public bool? Resubmit { get; set; }

    /// <summary>
    /// The <c>updatedAt</c> the client last read for this issue — an optimistic-concurrency
    /// token. If it no longer matches the stored value the edit is rejected with
    /// <c>409 ISSUE_EDIT_CONFLICT</c> and nothing is written.
    /// <para>
    /// Without it, an owner sitting on a stale form silently overwrites whatever happened
    /// meanwhile — including an admin's approval or rejection.
    /// </para>
    /// </summary>
    /// <example>2026-07-21T09:00:00Z</example>
    [Required]
    public DateTime? ExpectedUpdatedAt { get; set; }

    /// <summary>
    /// The request that would save <paramref name="current"/> exactly as it is: every editable
    /// field copied over, photos in display order with the primary first, and each authority as
    /// the input that recreates it.
    /// <para>
    /// For a client that edits a few fields at a time (the MCP <c>update_issue</c> tool): start
    /// from this, overwrite only what the user changed, and an omitted field keeps its value
    /// instead of being blanked by the full-replacement contract. Kept next to the request so a
    /// field added to <see cref="IssueContentRequest"/> is added here too; a reflection test
    /// fails if one is missed.
    /// </para>
    /// <para>
    /// <paramref name="expectedUpdatedAt"/> must be the value the caller last read, never
    /// <c>current.UpdatedAt</c>: substituting a fresh value would defeat the concurrency check
    /// and let a stale edit overwrite whatever changed in between.
    /// </para>
    /// </summary>
    public static UpdateIssueRequest FromCurrent(IssueDetailResponse current, DateTime expectedUpdatedAt)
    {
        ArgumentNullException.ThrowIfNull(current);

        return new UpdateIssueRequest
        {
            Title = current.Title,
            Description = current.Description,
            Category = current.Category,
            Address = current.Address,
            District = current.District ?? string.Empty,
            Latitude = current.Latitude,
            Longitude = current.Longitude,
            Urgency = current.Urgency,
            DesiredOutcome = current.DesiredOutcome,
            CommunityImpact = current.CommunityImpact,
            // OrderByDescending is stable, so the other photos keep their display order.
            PhotoUrls = current.Photos
                .OrderByDescending(p => p.IsPrimary)
                .Select(p => p.Url)
                .ToList(),
            Authorities = current.Authorities
                .Select(a => a.IsPredefined && a.AuthorityId is not null
                    ? new IssueAuthorityInput { AuthorityId = a.AuthorityId }
                    : new IssueAuthorityInput { CustomName = a.Name, CustomEmail = a.Email })
                .ToList(),
            Resubmit = true,
            ExpectedUpdatedAt = expectedUpdatedAt
        };
    }

    /// <summary>
    /// Whether saving this request would store exactly the content <paramref name="other"/> holds.
    /// Ignores <see cref="Resubmit"/> and <see cref="ExpectedUpdatedAt"/>; treats an absent and an
    /// empty optional text, photo list or authority list as the same. Photo order counts, since the
    /// first photo is the primary.
    /// <para>
    /// Lets a partial-edit client refuse a call that changes nothing: saving one would still send
    /// the issue back for approval, taking an Active issue off the public site for no reason.
    /// </para>
    /// </summary>
    public bool HasSameContentAs(IssueContentRequest other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return Title == other.Title
            && Description == other.Description
            && Category == other.Category
            && Address == other.Address
            && District == other.District
            && Latitude == other.Latitude
            && Longitude == other.Longitude
            && Urgency == other.Urgency
            && string.IsNullOrEmpty(DesiredOutcome) == string.IsNullOrEmpty(other.DesiredOutcome)
            && (string.IsNullOrEmpty(DesiredOutcome) || DesiredOutcome == other.DesiredOutcome)
            && string.IsNullOrEmpty(CommunityImpact) == string.IsNullOrEmpty(other.CommunityImpact)
            && (string.IsNullOrEmpty(CommunityImpact) || CommunityImpact == other.CommunityImpact)
            && (PhotoUrls ?? []).SequenceEqual(other.PhotoUrls ?? [])
            && (Authorities ?? []).Select(AuthorityKey).SequenceEqual((other.Authorities ?? []).Select(AuthorityKey));
    }

    private static (Guid?, string?, string?) AuthorityKey(IssueAuthorityInput? input) =>
        (input?.AuthorityId, input?.CustomName, input?.CustomEmail);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Resubmit == false)
        {
            yield return new ValidationResult(
                "Editing an issue always sends it back for admin approval; 'resubmit' must be true.",
                [nameof(Resubmit)]);
        }
    }
}
