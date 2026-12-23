using System.Diagnostics;
using Civiti.Application.Responses.Places;
using Civiti.Application.Services;
using Civiti.Infrastructure.Services.Places;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Civiti.Tests.Services.Places;

/// <summary>Runs on the data that is shipped, loaded once for the whole class.</summary>
public class OsmPlaceSearchTests(OsmPlaceSearchTests.Shipped shipped) : IClassFixture<OsmPlaceSearchTests.Shipped>
{
    public sealed class Shipped
    {
        public IPlaceSearch Places { get; } = new OsmPlaceSearch(NullLogger<OsmPlaceSearch>.Instance);
    }

    [Theory]
    [InlineData(44.4780, 26.0700, "Sector 1")] // Herăstrău
    [InlineData(44.4510, 26.1290, "Sector 2")] // Obor
    [InlineData(44.4190, 26.1690, "Sector 3")] // Titan
    [InlineData(44.3850, 26.1150, "Sector 4")] // Berceni
    [InlineData(44.4130, 26.0650, "Sector 5")] // Rahova
    [InlineData(44.4230, 26.0200, "Sector 6")] // Drumul Taberei
    public async Task Should_Know_The_Six_Sectors(double latitude, double longitude, string expected)
    {
        PlaceReverseResponse answer = await shipped.Places.ReverseAsync(latitude, longitude);

        answer.InServiceArea.Should().BeTrue();
        answer.District.Should().Be(expected);
        answer.Address.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(44.4920, 26.1850)] // Voluntari
    [InlineData(44.3800, 26.1700)] // Popești-Leordeni
    [InlineData(44.4600, 25.9700)] // Chiajna
    [InlineData(46.7712, 23.6236)] // Cluj-Napoca
    [InlineData(0, 0)]
    [InlineData(-90, 180)]
    public async Task Should_Know_What_Is_Outside(double latitude, double longitude)
    {
        PlaceReverseResponse answer = await shipped.Places.ReverseAsync(latitude, longitude);

        answer.InServiceArea.Should().BeFalse();
        answer.District.Should().BeNull();
        answer.Address.Should().BeNull();
    }

    [Theory]
    [InlineData("resita 14", "Strada Reșița 14", "Sector 4")]
    [InlineData("13 septembrie 90", "Calea 13 Septembrie 90", "Sector 5")]
    [InlineData("sos stefan cel mare 30", "Șoseaua Ștefan cel Mare 30", "Sector 2")]
    [InlineData("nicolae nicoleanu 30", "Strada Nicolae Nicoleanu 30", "Sector 1")]
    [InlineData("daniel danielopolu 10", "Strada Daniel Danielopolu 10", "Sector 1")]
    [InlineData("ferdinand 1 20", "Bulevardul Ferdinand I 20", "Sector 2")]
    [InlineData("calea dorobanti 168", "Calea Dorobanților 168", "Sector 1")]
    [InlineData("septembrie 13 nr 90", "Calea 13 Septembrie 90", "Sector 5")]
    [InlineData("Calea 13 Septembrie-81-83", "Calea 13 Septembrie 81-83", "Sector 5")]
    [InlineData("mihai bravu 1/3", "Șoseaua Mihai Bravu 1", "Sector 2")]
    [InlineData("leordina 1/3", "Strada Leordina 1", "Sector 1")]
    [InlineData("Bulevardul 1 Decembrie 1918 – 12", "Bulevardul 1 Decembrie 1918 nr. 12", "Sector 3")]
    [InlineData("Str Resita nr 14 cod postal 040123", "Strada Reșița 14", "Sector 4")]
    [InlineData("Strada Reșița 14, Municipiul București", "Strada Reșița 14", "Sector 4")]
    public async Task Should_Find_Real_Addresses(string text, string label, string district)
    {
        PlaceSuggestion first = (await shipped.Places.SuggestAsync(text)).Items[0];

        first.Label.Should().Be(label);
        first.District.Should().Be(district);
        first.IsExact.Should().BeTrue();
    }

    [Fact]
    public async Task Should_Choose_Between_Two_Houses_With_One_Number()
    {
        PlaceSuggestion first = (await shipped.Places.SuggestAsync("bulevardul dacia 115")).Items[0];
        PlaceSuggestion west = (await shipped.Places.SuggestAsync("bulevardul dacia 115", 44.4450, 26.0906)).Items[0];

        first.District.Should().Be("Sector 2", "113 and 117 are there");
        west.District.Should().Be("Sector 1");
        west.Label.Should().Be(first.Label).And.Be("Bulevardul Dacia 115");
        (first.IsExact || west.IsExact).Should().BeFalse();
    }

    /// <summary>All 5,000 names take seconds; these are the hard ones and one in ten of the others.</summary>
    [Fact]
    public async Task Should_Find_Every_Street_By_Its_Own_Name()
    {
        string[] names = [.. PlaceData.LoadEmbedded().Streets.Select(s => s.Name).Distinct()
            .Where((name, i) => i % 10 == 0 || PlaceText.Words(name) is var words
                && words.Any(w => w.Any(char.IsDigit) || words.Any(other => other != w && other.StartsWith(w))))];

        foreach (var name in names)
        {
            (await shipped.Places.SuggestAsync(name)).Items.Select(s => s.Label).Should().Contain(name);
        }
    }

    [Fact]
    public async Task Should_Take_The_Last_Number_After_Every_Name_That_Looks_Like_One()
    {
        string[] names = [.. PlaceData.LoadEmbedded().Streets.Select(s => s.Name).Distinct()
            .Where(name => name.Any(char.IsDigit) || name.EndsWith(" I"))];
        names.Should().Contain(["Bulevardul Carol I", "Bulevardul 1 Mai", "Bulevardul Anul 1864"]).And.HaveCountLessThan(30,
            "a house number in a street name is for the build script to take out");

        foreach (var name in names.Concat(names.Where(n => n.EndsWith(" I")).Select(n => n[..^1] + "1")))
        {
            foreach (var separator in (string[])[" ", ", ", " nr. ", "-", " - ", "–", "/"])
            {
                foreach (var number in (string[])["1", "12", "20", "99"])
                {
                    var text = name + separator + number;
                    List<PlaceSuggestion> items = (await shipped.Places.SuggestAsync(text, limit: IPlaceSearch.MaxLimit)).Items;
                    items.Should().Contain(s => s.Kind == PlaceKinds.Address && s.Label.EndsWith(" " + number), text);
                    items.Should().NotContain(s => s.IsExact && !s.Label.EndsWith(" " + number), text);
                }
            }
        }
    }

    [Fact]
    public async Task Should_Ship_Complete_Data()
    {
        PlaceData data = PlaceData.LoadEmbedded();

        data.Sectors.Select(s => s.Number).Should().Equal(1, 2, 3, 4, 5, 6);
        data.Streets.Should().HaveCountGreaterThan(5000);
        data.Streets.Sum(s => s.Numbers.Length).Should().BeGreaterThan(130_000);
        data.Streets.Should().OnlyContain(s => s.Sectors.Length > 0 && (s.Lines.Length > 0 || s.Numbers.Length > 0));
        data.Landmarks.Should().HaveCountGreaterThan(3000);
        data.Landmarks.Should().OnlyContain(l => Enum.IsDefined(l.Category));
        data.Streets.Select(s => s.Name).Concat(data.Landmarks.Select(l => l.Name))
            .Should().NotContain(name => name.Any("şţŞŢ".Contains), "Romanian is written with a comma below");
        (await shipped.Places.SuggestAsync("resita")).Attribution.Should().Contain("OpenStreetMap contributors").And.Contain("ANCPI");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    [InlineData("a.")]
    public async Task Should_Answer_Too_Little_Text_Without_The_Data(string? text)
    {
        OsmPlaceSearch places = new(NullLogger<OsmPlaceSearch>.Instance, () => throw new InvalidDataException("not needed"));

        (await places.SuggestAsync(text)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Should_Answer_Text_That_Is_Too_Long_With_An_Empty_List()
    {
        OsmPlaceSearch places = new(NullLogger<OsmPlaceSearch>.Instance, () => throw new InvalidDataException("not needed"));

        (await places.SuggestAsync(new string('a', 1_000_000))).Items.Should().BeEmpty();
        (await shipped.Places.SuggestAsync("resita 14".PadRight(IPlaceSearch.MaxQueryLength))).Items.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("constantin alexandru gheorghe ion nicolae vasile stefan mihai")]
    [InlineData("zzzzzz qqqqq xxxxxx")]
    [InlineData("1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20 21 22 23 24 25")]
    [InlineData("str str str str str str str str str str str str str str str str str str str str")]
    public async Task Should_Stay_Quick_When_Nothing_Matches(string text)
    {
        await shipped.Places.SuggestAsync(text);

        // Takes 2 to 7 ms. This is about text that makes the search run away, so the limit is far above
        // what a busy build machine needs. The best of a few runs counts.
        List<double> milliseconds = [];
        for (var i = 0; i < 10; i++)
        {
            var started = Stopwatch.GetTimestamp();
            await shipped.Places.SuggestAsync(text);
            milliseconds.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        milliseconds.Min().Should().BeLessThan(2000);
    }

    [Fact]
    public async Task Should_Try_Again_After_A_Failed_Load()
    {
        var loads = 0;
        OsmPlaceSearch places = new(NullLogger<OsmPlaceSearch>.Instance,
            () => ++loads == 1 ? throw new InvalidDataException("damaged") : PlaceData.LoadEmbedded());

        await places.Invoking(p => p.SuggestAsync("resita")).Should().ThrowAsync<PlaceSearchUnavailableException>();
        (await places.SuggestAsync("resita")).Items.Should().NotBeEmpty();
        (await places.SuggestAsync("unirii")).Items.Should().NotBeEmpty();
        loads.Should().Be(2);
    }

    [Fact]
    public async Task Should_Make_Early_Requests_Wait_For_One_Load()
    {
        var loads = 0;
        using ManualResetEventSlim gate = new();
        OsmPlaceSearch places = new(NullLogger<OsmPlaceSearch>.Instance, () =>
        {
            Interlocked.Increment(ref loads);
            gate.Wait();
            return PlaceData.LoadEmbedded();
        });

        Task<PlaceSuggestionsResponse>[] early = [.. Enumerable.Range(0, 5).Select(_ => places.SuggestAsync("resita"))];
        early.Should().OnlyContain(request => !request.IsCompleted);
        gate.Set();

        (await Task.WhenAll(early)).Should().OnlyContain(answer => answer.Items.Count > 0);
        loads.Should().Be(1);
    }
}
