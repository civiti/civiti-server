using System.Text.Json;
using System.Text.Json.Nodes;
using Civiti.Application.Responses.Issues;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Services.Claude;
using FluentAssertions;
using Xunit;

namespace Civiti.Tests.Services;

/// <summary>
/// The checks on the model's answer. A value that breaks a rule becomes null; the draft is kept.
/// </summary>
public class PhotoDraftParserTests
{
    internal const string ValidAnswer = """
        {"isCivicIssue":true,"problemType":"Pothole","category":"Infrastructure","urgency":"High",
        "title":"Groapă mare în carosabil","description":"Pe carosabil se vede o groapă mare, cu marginile rupte.",
        "desiredOutcome":"Repararea carosabilului.","communityImpact":"Poate provoca accidente.",
        "confidence":{"category":"high","urgency":"medium","title":"high","description":"high","desiredOutcome":"medium","communityImpact":"low"},
        "privacy":{"facesVisible":false,"licensePlatesVisible":true,"photoIndexes":[2]}}
        """;

    private static PhotoDraftResponse? Parse(string json, int photoCount = 2) => PhotoDraftParser.Parse(json, photoCount, out _);

    private static PhotoDraftResponse ParseWith(string field, JsonNode? value, int photoCount = 2)
    {
        JsonNode answer = JsonNode.Parse(ValidAnswer)!;
        answer[field] = value;
        return Parse(answer.ToJsonString(), photoCount)!;
    }

    [Fact]
    public void Parse_ReadsEveryField()
    {
        PhotoDraftResponse draft = Parse(ValidAnswer)!;

        draft.Should().BeEquivalentTo(new PhotoDraftResponse
        {
            IsCivicIssue = true,
            ProblemType = IssueProblemType.Pothole,
            Category = IssueCategory.Infrastructure,
            Urgency = UrgencyLevel.High,
            Title = "Groapă mare în carosabil",
            Description = "Pe carosabil se vede o groapă mare, cu marginile rupte.",
            DesiredOutcome = "Repararea carosabilului.",
            CommunityImpact = "Poate provoca accidente.",
            Confidence = new PhotoDraftConfidence
            {
                Category = DraftConfidence.High,
                Urgency = DraftConfidence.Medium,
                Title = DraftConfidence.High,
                Description = DraftConfidence.High,
                DesiredOutcome = DraftConfidence.Medium,
                CommunityImpact = DraftConfidence.Low
            },
            // The model's "Imaginea 2" is position 1 in the request.
            Privacy = new PhotoDraftPrivacy { LicensePlatesVisible = true, PhotoIndexes = [1] },
            UsedFallback = false
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("nu este JSON")]
    [InlineData("""{"isCivicIssue":true,"title":"Groa""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"isCivicIssue":"true"}""")]
    public void Parse_WhenTheAnswerIsNotADraft_ReturnsNull(string json) => Parse(json).Should().BeNull();

    [Fact]
    public void Parse_WhenOtherFieldsAreMissingOrOfTheWrongType_LeavesThemEmpty()
    {
        PhotoDraftResponse draft = Parse("""{"isCivicIssue":true,"title":5,"category":null,"confidence":[],"privacy":"x"}""")!;

        draft.Should().BeEquivalentTo(new PhotoDraftResponse { IsCivicIssue = true });
    }

    [Theory]
    [InlineData("Graffiti")]
    [InlineData("7")]
    [InlineData("Pothole,Waste")]
    public void Parse_WhenAnEnumValueIsUnknown_LeavesItEmptyWithLowConfidence(string value)
    {
        ParseWith("problemType", value).ProblemType.Should().BeNull();

        PhotoDraftResponse draft = ParseWith("category", value);
        draft.Category.Should().BeNull();
        draft.Confidence.Category.Should().Be(DraftConfidence.Low);
        draft.Title.Should().NotBeNull();
    }

    [Fact]
    public void Parse_NeverReturnsUnspecifiedUrgency() => ParseWith("urgency", "Unspecified").Urgency.Should().BeNull();

    [Fact]
    public void Parse_ChecksLengths()
    {
        ParseWith("title", new string('a', 200)).Title.Should().HaveLength(200);
        ParseWith("title", new string('a', 201)).Title.Should().BeNull();
        ParseWith("description", "scurt").Description.Should().BeNull();
        ParseWith("description", new string('a', 2000)).Description.Should().HaveLength(2000);
        ParseWith("description", new string('a', 2001)).Description.Should().BeNull();
        ParseWith("desiredOutcome", new string('a', 1000)).DesiredOutcome.Should().HaveLength(1000);
        ParseWith("desiredOutcome", new string('a', 1001)).DesiredOutcome.Should().BeNull();
        ParseWith("communityImpact", new string('a', 1001)).CommunityImpact.Should().BeNull();
    }

    [Fact]
    public void Parse_CleansSpacing_AndTreatsBlankAsEmpty()
    {
        ParseWith("title", "  Groapă\n mare ").Title.Should().Be("Groapă mare");
        ParseWith("description", " Prima parte.\nA doua parte. ").Description.Should().Be("Prima parte.\nA doua parte.");
        ParseWith("desiredOutcome", "   ").DesiredOutcome.Should().BeNull();
    }

    [Theory]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("desiredOutcome")]
    [InlineData("communityImpact")]
    public void Parse_WhenATextIsForbidden_DropsOnlyThatField(string field)
    {
        JsonNode answer = JsonNode.Parse(ValidAnswer)!;
        answer[field] = "Mașina cu numărul B 123 ABC este parcată aici.";

        PhotoDraftResponse draft = PhotoDraftParser.Parse(answer.ToJsonString(), 2, out List<string> dropped)!;

        dropped.Should().Equal(field);
        new[] { draft.Title, draft.Description, draft.DesiredOutcome, draft.CommunityImpact }.Count(t => t is null).Should().Be(1);
        JsonSerializer.Serialize(draft).Should().NotContain("B 123 ABC");
    }

    [Fact]
    public void Parse_WhenItIsNotACivicIssue_DropsEveryText()
    {
        PhotoDraftResponse draft = ParseWith("isCivicIssue", false);

        draft.IsCivicIssue.Should().BeFalse();
        draft.UsedFallback.Should().BeFalse();
        draft.Title.Should().BeNull();
        draft.Description.Should().BeNull();
        draft.DesiredOutcome.Should().BeNull();
        draft.CommunityImpact.Should().BeNull();
        draft.Confidence.Title.Should().Be(DraftConfidence.Low);
    }

    [Theory]
    [InlineData("[3,1,1]", 3, new[] { 0, 2 })]
    [InlineData("[0,5,-1,99999999999,1.5,\"2\"]", 4, new int[0])]
    [InlineData("[]", 1, new[] { 0 })]
    [InlineData("null", 2, new int[0])]
    public void Parse_TurnsImageNumbersIntoPositions(string indexes, int photoCount, int[] expected) =>
        ParseWith("privacy", JsonNode.Parse($$"""{"facesVisible":true,"licensePlatesVisible":false,"photoIndexes":{{indexes}}}"""), photoCount)
            .Privacy.PhotoIndexes.Should().Equal(expected);

    [Fact]
    public void Parse_WhenNothingIsVisible_IgnoresImageNumbers() =>
        ParseWith("privacy", JsonNode.Parse("""{"facesVisible":false,"licensePlatesVisible":false,"photoIndexes":[1]}"""))
            .Privacy.PhotoIndexes.Should().BeEmpty();

    [Theory]
    // Number plates
    [InlineData("Mașina B 123 ABC blochează trotuarul.")]
    [InlineData("Mașina B-123-ABC blochează trotuarul.")]
    [InlineData("Mașina B 12 ABC blochează trotuarul.")]
    [InlineData("Mașina CJ 12 ABC blochează trotuarul.")]
    [InlineData("Mașina CJ-12-ABC blochează trotuarul.")]
    [InlineData("Mașina IF.12.ABC blochează trotuarul.")]
    [InlineData("Mașina B123ABC blochează trotuarul.")]
    [InlineData("Mașina b123abc blochează trotuarul.")]
    [InlineData("Mașina cj-12-abc blochează trotuarul.")]
    [InlineData("Numărul: „B 123 ABC”.")]
    [InlineData("Mașina cu număr roșu B 012345 stă aici.")]
    [InlineData("Mașina cu număr roșu CJ 1234 stă aici.")]
    [InlineData("Mașina cu număr roșu B-123456 stă aici.")]
    [InlineData("Mașina CD 123 456 stă aici.")]
    [InlineData("Mașina CB 1234 AB stă aici.")]
    // Phone numbers
    [InlineData("Sunați la 0722123456.")]
    [InlineData("Sunați la 0722 123 456.")]
    [InlineData("Sunați la 0722.123.456.")]
    [InlineData("Sunați la 021-314-15-16.")]
    [InlineData("Sunați la +40 722 123 456.")]
    [InlineData("Sunați la +40 (0)722 123 456.")]
    [InlineData("Sunați la 0040722123456.")]
    // Links
    [InlineData("Vezi https://example.com/a")]
    [InlineData("Vezi HTTP://EXAMPLE.TEST")]
    [InlineData("Vezi www.exemplu.test")]
    [InlineData("Vezi exemplu.ro pentru detalii")]
    [InlineData("Vezi sub-domeniu.exemplu.com.")]
    [InlineData("Vezi EXEMPLU.RO")]
    [InlineData("Scrie la cineva@exemplu.test")]
    public void IsAllowed_RefusesPlatesPhonesAndLinks(string text) => PhotoDraftTextRules.IsAllowed(text).Should().BeFalse();

    [Theory]
    [InlineData("Copacul are peste 10 ani și este uscat.")]
    [InlineData("Situația durează de 10 ani, iar pe 15 mai s-a agravat.")]
    [InlineData("Groapa are cam 30 cm și ar 12 ani vechime.")]
    [InlineData("Asfaltul s-a surpat pe DJ 101 și pe DN 1.")]
    [InlineData("Stația autobuzului 336 și a tramvaiului 41 este distrusă.")]
    [InlineData("Risc de electrocutare la 220 V sau 400 V.")]
    [InlineData("În caz de pericol se sună la 112.")]
    [InlineData("Lucrarea trebuia terminată în 2025, conform O.G. 27/2002.")]
    [InlineData("Groapa este pe trotuar.Oamenii o ocolesc pe carosabil.")]
    [InlineData("Gunoiul include moloz, saci, mobilă etc. și ocupă tot trotuarul.")]
    [InlineData("Stâlpul nr. 12 este înclinat, iar cablurile atârnă.")]
    [InlineData("Capacul lipsește; gura de canal este descoperită.")]
    public void IsAllowed_AcceptsOrdinarySentences(string text) => PhotoDraftTextRules.IsAllowed(text).Should().BeTrue();
}
