using System.Reflection;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Authority;
using Civiti.Application.Responses.Issues;
using Civiti.Domain.Entities;
using FluentAssertions;

namespace Civiti.Tests.Validators;

/// <summary>
/// <see cref="UpdateIssueRequest.FromCurrent"/> is what keeps an MCP partial edit from blanking
/// fields the caller did not mention. A field added to the request but not copied here would be
/// wiped on every such edit, so the parity check below is reflective rather than a list.
/// </summary>
public class UpdateIssueRequestFromCurrentTests
{
    private static readonly DateTime Token = new(2026, 12, 14, 11, 42, 52, DateTimeKind.Utc);

    private static IssueDetailResponse FullyPopulated() => new()
    {
        Id = Guid.NewGuid(),
        Title = "Vehicul abandonat",
        Description = "Un vehicul abandonat pe spațiul verde",
        Category = IssueCategory.Transportation,
        Address = "Strada Topliceanu 2",
        District = "Sector 5",
        Latitude = 44.416,
        Longitude = 26.065,
        Urgency = UrgencyLevel.High,
        DesiredOutcome = "Ridicarea vehiculului",
        CommunityImpact = "Spațiul verde este ocupat",
        UpdatedAt = Token.AddHours(1),
        Photos =
        [
            new IssuePhotoResponse { Url = "https://cdn.test/b.jpg", IsPrimary = false },
            new IssuePhotoResponse { Url = "https://cdn.test/a.jpg", IsPrimary = true },
            new IssuePhotoResponse { Url = "https://cdn.test/c.jpg", IsPrimary = false }
        ],
        Authorities =
        [
            new IssueAuthorityResponse { AuthorityId = Guid.NewGuid(), Name = "Primăria", Email = "p@test.ro", IsPredefined = true },
            new IssueAuthorityResponse { AuthorityId = null, Name = "Poliția Locală", Email = "pl@test.ro", IsPredefined = false }
        ],
        User = new UserBasicResponse()
    };

    [Fact]
    public void EveryWritableRequestProperty_IsPopulated()
    {
        UpdateIssueRequest request = UpdateIssueRequest.FromCurrent(FullyPopulated(), Token);
        var fresh = new UpdateIssueRequest();

        // Compared with a freshly constructed request, not the CLR default: a property with an
        // initializer (Urgency defaults to Medium) would otherwise pass without being copied.
        var unset = typeof(UpdateIssueRequest)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite)
            .Where(p => IsUnset(p.GetValue(request)) || SameAs(p.GetValue(request), p.GetValue(fresh)))
            .Select(p => p.Name)
            .ToList();

        unset.Should().BeEmpty(
            "FromCurrent must copy every field of the request, or a partial MCP edit silently clears it");
    }

    [Fact]
    public void ValuesAreCopied_PrimaryPhotoFirst_AndAuthoritiesAsInputs()
    {
        IssueDetailResponse current = FullyPopulated();

        UpdateIssueRequest request = UpdateIssueRequest.FromCurrent(current, Token);

        request.Title.Should().Be(current.Title);
        request.Description.Should().Be(current.Description);
        request.Category.Should().Be(current.Category);
        request.Address.Should().Be(current.Address);
        request.District.Should().Be(current.District);
        request.Latitude.Should().Be(current.Latitude);
        request.Longitude.Should().Be(current.Longitude);
        request.Urgency.Should().Be(current.Urgency);
        request.DesiredOutcome.Should().Be(current.DesiredOutcome);
        request.CommunityImpact.Should().Be(current.CommunityImpact);
        request.PhotoUrls.Should().Equal("https://cdn.test/a.jpg", "https://cdn.test/b.jpg", "https://cdn.test/c.jpg");
        request.Authorities.Should().HaveCount(2);
        request.Authorities![0].AuthorityId.Should().Be(current.Authorities[0].AuthorityId);
        request.Authorities[0].CustomName.Should().BeNull();
        request.Authorities[1].AuthorityId.Should().BeNull();
        request.Authorities[1].CustomName.Should().Be("Poliția Locală");
        request.Authorities[1].CustomEmail.Should().Be("pl@test.ro");
        request.Resubmit.Should().BeTrue();
    }

    [Fact]
    public void TheConcurrencyToken_IsTheCallersValue_NotTheIssuesCurrentOne()
    {
        IssueDetailResponse current = FullyPopulated();

        UpdateIssueRequest request = UpdateIssueRequest.FromCurrent(current, Token);

        request.ExpectedUpdatedAt.Should().Be(Token);
        request.ExpectedUpdatedAt.Should().NotBe(current.UpdatedAt);
    }

    [Fact]
    public void HasSameContentAs_NoticesAChangeToAnySingleContentField()
    {
        // Reflective for the same reason as the parity check above: a content field the comparison
        // forgot would make update_issue refuse an edit that changed only that field.
        IssueDetailResponse current = FullyPopulated();
        UpdateIssueRequest baseline = UpdateIssueRequest.FromCurrent(current, Token);
        UpdateIssueRequest.FromCurrent(current, Token).HasSameContentAs(baseline).Should().BeTrue();

        foreach (PropertyInfo property in typeof(IssueContentRequest).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
        {
            UpdateIssueRequest changed = UpdateIssueRequest.FromCurrent(current, Token);
            property.SetValue(changed, Different(property.GetValue(changed), property.PropertyType));

            changed.HasSameContentAs(baseline).Should().BeFalse($"a different {property.Name} is a change");
        }
    }

    [Fact]
    public void HasSameContentAs_TreatsAbsentAndEmptyOptionalValuesAlike()
    {
        IssueDetailResponse current = FullyPopulated();
        UpdateIssueRequest a = UpdateIssueRequest.FromCurrent(current, Token);
        UpdateIssueRequest b = UpdateIssueRequest.FromCurrent(current, Token);
        a.DesiredOutcome = null;
        b.DesiredOutcome = "";
        a.PhotoUrls = null;
        b.PhotoUrls = [];

        a.HasSameContentAs(b).Should().BeTrue();
    }

    private static object? Different(object? value, Type type) => value switch
    {
        string s => s + " (schimbat)",
        double d => d + 0.5,
        IssueCategory c => c == IssueCategory.Other ? IssueCategory.Safety : IssueCategory.Other,
        UrgencyLevel u => u == UrgencyLevel.Low ? UrgencyLevel.Urgent : UrgencyLevel.Low,
        List<string> list => list.Append("https://cdn.test/extra.jpg").ToList(),
        List<IssueAuthorityInput> list => list.Append(new IssueAuthorityInput { CustomName = "Alta", CustomEmail = "alta@test.ro" }).ToList(),
        null when type == typeof(string) => "nou",
        _ => throw new InvalidOperationException($"No 'different' value for {type.Name}; add one.")
    };

    private static bool IsUnset(object? value) => value switch
    {
        null => true,
        string s => s.Length == 0,
        System.Collections.ICollection c => c.Count == 0,
        _ => false
    };

    private static bool SameAs(object? value, object? freshValue) =>
        value is not null && value is not System.Collections.ICollection && value.Equals(freshValue);
}
