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
        "confidence":{"problemType":"medium","category":"high","urgency":"medium","title":"high","description":"high","desiredOutcome":"medium","communityImpact":"low"},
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
                ProblemType = DraftConfidence.Medium,
                // Infrastructure follows from Pothole, so the model's own "high" is not used.
                Category = DraftConfidence.Medium,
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
        // Without a known problem type the model's own category is all there is.
        PhotoDraftResponse draft = ParseWith("problemType", value);
        draft.ProblemType.Should().BeNull();
        draft.Confidence.ProblemType.Should().Be(DraftConfidence.Low);
        draft.Category.Should().Be(IssueCategory.Infrastructure);
        draft.Confidence.Category.Should().Be(DraftConfidence.High);

        draft = ParseWithType("Other", category: value);
        draft.Category.Should().BeNull();
        draft.Confidence.Category.Should().Be(DraftConfidence.Low);
        draft.Title.Should().NotBeNull();
    }

    private static PhotoDraftResponse ParseWithType(string problemType, string category)
    {
        JsonNode answer = JsonNode.Parse(ValidAnswer)!;
        answer["problemType"] = problemType;
        answer["category"] = category;
        return Parse(answer.ToJsonString())!;
    }

    [Theory]
    [InlineData(IssueProblemType.Pothole, IssueCategory.Infrastructure)]
    [InlineData(IssueProblemType.Sidewalk, IssueCategory.Infrastructure)]
    [InlineData(IssueProblemType.IllegalConstruction, IssueCategory.Infrastructure)]
    [InlineData(IssueProblemType.WaterSewer, IssueCategory.Infrastructure)]
    [InlineData(IssueProblemType.Waste, IssueCategory.Environment)]
    [InlineData(IssueProblemType.GreenSpace, IssueCategory.Environment)]
    [InlineData(IssueProblemType.IllegalParking, IssueCategory.Transportation)]
    [InlineData(IssueProblemType.AbandonedVehicle, IssueCategory.Transportation)]
    [InlineData(IssueProblemType.TrafficSign, IssueCategory.Transportation)]
    [InlineData(IssueProblemType.Lighting, IssueCategory.Safety)]
    [InlineData(IssueProblemType.StrayAnimals, IssueCategory.Other)]
    public void Parse_TakesTheCategoryFromTheProblemType(IssueProblemType problemType, IssueCategory expected)
    {
        PhotoDraftResponse draft = ParseWithType(problemType.ToString(), category: "PublicServices");

        draft.Category.Should().Be(expected);
        draft.Confidence.Category.Should().Be(draft.Confidence.ProblemType).And.Be(DraftConfidence.Medium);
    }

    [Fact]
    public void Parse_ForAnotherProblem_KeepsTheCategoryOfTheModel()
    {
        PhotoDraftResponse draft = ParseWithType("Other", category: "PublicServices");

        draft.Category.Should().Be(IssueCategory.PublicServices);
        draft.Confidence.ProblemType.Should().Be(DraftConfidence.Medium);
        draft.Confidence.Category.Should().Be(DraftConfidence.High);
    }

    [Fact]
    public void ToCategory_KnowsEveryProblemType() =>
        Enum.GetValues<IssueProblemType>().Where(type => type.ToCategory() is null).Should().Equal(IssueProblemType.Other);

    [Fact]
    public void Parse_NeverReturnsUnspecifiedUrgency() => ParseWith("urgency", "Unspecified").Urgency.Should().BeNull();

    [Fact]
    public void Parse_ChecksLengths()
    {
        ParseWith("title", new string('a', 150)).Title.Should().HaveLength(150);
        ParseWith("title", new string('a', 151)).Title.Should().BeNull();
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
    [InlineData("Mașina cu număr roșu CJ 01234 stă aici.")]
    [InlineData("Mașina cu număr roșu B-123456 stă aici.")]
    [InlineData("Mașina CD 123 456 stă aici.")]
    [InlineData("Mașina CB 1234 AB stă aici.")]
    // Number plates as people type them
    [InlineData("Mașina cu numărul b 123 abc blochează trotuarul.")]
    [InlineData("Mașina cu numărul B 123 abc blochează trotuarul.")]
    [InlineData("Mașina cu numărul cj 12 abc blochează trotuarul.")]
    // Number plates with other separators: non-breaking hyphen, long dash, slash, middle dot, bullet
    [InlineData("Mașina B\u2011123\u2011ABC blochează trotuarul.")]
    [InlineData("Mașina B—123—ABC blochează trotuarul.")]
    [InlineData("Mașina B/123/ABC blochează trotuarul.")]
    [InlineData("Mașina B·123·ABC blochează trotuarul.")]
    [InlineData("Mașina B•123•ABC blochează trotuarul.")]
    // ... and with non-breaking, narrow and zero-width spaces
    [InlineData("Mașina B\u00A0123\u00A0ABC blochează trotuarul.")]
    [InlineData("Mașina B\u202F123\u202FABC blochează trotuarul.")]
    [InlineData("Mașina B\u200B123\u200BABC blochează trotuarul.")]
    [InlineData("Mașina cu număr roșu B\u2011012345 stă aici.")]
    // ... and at the end of a text
    [InlineData("Mașina cu numărul b 123 abc")]
    [InlineData("B\u2011123\u2011ABC")]
    [InlineData("B—123—ABC")]
    [InlineData("B/123/ABC")]
    [InlineData("B·123·ABC")]
    // An engine name written like a plate is a plate
    [InlineData("Mașina B-99-TDI blochează trotuarul.")]
    // Phone numbers
    [InlineData("Sunați la 0722123456.")]
    [InlineData("Sunați la 0722 123 456.")]
    [InlineData("Sunați la 0722.123.456.")]
    [InlineData("Sunați la 021-314-15-16.")]
    [InlineData("Sunați la +40 722 123 456.")]
    [InlineData("Sunați la +40 (0)722 123 456.")]
    [InlineData("Sunați la 0040722123456.")]
    [InlineData("Sunați la 0722\u2011123\u2011456.")]
    [InlineData("Sunați la 0722—123—456.")]
    [InlineData("Sunați la 0722/123456 după 01.03.2026.")]
    // Links
    [InlineData("Vezi https://example.com/a")]
    [InlineData("Vezi HTTP://EXAMPLE.TEST")]
    [InlineData("Vezi www.exemplu.test")]
    [InlineData("Vezi exemplu.ro pentru detalii")]
    [InlineData("Vezi sub-domeniu.exemplu.com.")]
    [InlineData("Vezi EXEMPLU.RO")]
    [InlineData("Scrie la cineva@exemplu.test")]
    [InlineData("bit.ly/abc")]
    [InlineData("t.me/abc")]
    [InlineData("firma.md")]
    [InlineData("wa.me/40722123456")]
    [InlineData("Vezi goo.gl sau magazin.bg")]
    [InlineData("Vezi exemplu.online/pagina")]
    [InlineData("Vezi exemplu.online sau exemplu.shop.")]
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
    // A block, a manhole cover class, a pole and a year after letters that are also a county code
    [InlineData("Blocul B 123 are fațada degradată.")]
    [InlineData("Capacul clasa B125 din fontă este spart.")]
    [InlineData("Stâlpul SB 1234 este înclinat.")]
    [InlineData("Pe panou scrie IS 2024.")]
    [InlineData("Lângă blocul B 12. Are gropi adânci.")]
    [InlineData("Scara B 12 - din spate - are ușa ruptă.")]
    [InlineData("Un Mercedes B 180 CDI pare abandonat.")]
    [InlineData("Blocul B 123 are fațada degradată")]
    [InlineData("capac clasa B125 din fontă")]
    [InlineData("stâlpul SB 1234")]
    [InlineData("IS 2024")]
    [InlineData("Mercedes B 180 CDI")]
    [InlineData("AR 24 ORE")]
    [InlineData("perioada 01.03.2026-30.09.2026")]
    [InlineData("Pe indicator scrie AR 24 ORE.")]
    // Dates
    [InlineData("Lucrare în perioada 01.03.2026-30.09.2026.")]
    [InlineData("Lucrare în perioada 03/04/2026 – 30/09/2026.")]
    [InlineData("Lucrare în perioada 03.04-05.06.2026.")]
    [InlineData("Lucrare în perioada 2026-03-01 - 2026-04-01.")]
    // Slashes and full stops that are not links
    [InlineData("Viteza maximă este de 30 km/h, iar pietonii și/sau bicicliștii circulă pe carosabil.")]
    [InlineData("Panoul nr.12/2026 este căzut, iar O.G.27/2002 nu este respectată.")]
    public void IsAllowed_AcceptsOrdinarySentences(string text) => PhotoDraftTextRules.IsAllowed(text).Should().BeTrue();
}
