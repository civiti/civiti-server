using Civiti.Application.Responses.Places;
using Civiti.Infrastructure.Services.Places;
using FluentAssertions;

namespace Civiti.Tests.Services.Places;

public class PlaceSuggestTests
{
    private static List<PlaceSuggestion> Suggest(string text, GeoPoint? near = null) => SmallCity.Index.Suggest(text, near, 5);

    [Theory]
    [InlineData("Strada Lungă 5")]
    [InlineData("strada lunga 5")]
    [InlineData("STR. LUNGA NR. 5")]
    [InlineData("lunga str 5")]
    [InlineData("5 lunga")]
    [InlineData("lunga nr5")]
    [InlineData("Strada Lungă 5, bl. V6, sc. 2, ap. 14, Sector 1, București")]
    [InlineData("str lumga 5")]
    [InlineData("Strada Lungă 5, cod poștal 040123, Municipiul București")]
    [InlineData("str lunga nr 5 cod postal 040123")]
    [InlineData("Lungă 5, CP 040123, mun. Bucuresti")]
    [InlineData("lunga 5, 040123 oras bucuresti")]
    [InlineData("lunga 5 bl. M5/3 ap 4")]
    public void Should_Find_An_Address_However_It_Is_Typed(string text)
    {
        PlaceSuggestion first = Suggest(text)[0];

        first.Label.Should().Be("Strada Lungă 5");
        first.SecondaryText.Should().Be("Sector 1");
        first.Kind.Should().Be("address");
        first.Address.Should().Be("Strada Lungă 5, București");
        first.District.Should().Be("Sector 1");
        first.IsExact.Should().BeTrue();
        first.Latitude.Should().Be(44.4502);
        first.Longitude.Should().Be(26.054);
    }

    [Theory]
    [InlineData("sg maj popescu")]
    [InlineData("sergent popescu ion")]
    [InlineData("serg. popescu")]
    [InlineData("ion popescu")]
    [InlineData("popes")]
    [InlineData("sargent popescu")]
    public void Should_Understand_Ranks_Short_Written_Out_Or_Missing(string text)
    {
        Suggest(text)[0].Label.Should().Be("Strada Sergent Major Popescu Ion");
    }

    [Theory]
    [InlineData("strada scurtă")]
    [InlineData("scurţ")]
    [InlineData("scu")]
    [InlineData("sc")]
    public void Should_Find_A_Street_From_A_Few_Letters(string text)
    {
        PlaceSuggestion first = Suggest(text)[0];

        first.Label.Should().Be("Strada Scurtă");
        first.Kind.Should().Be("street");
        first.IsExact.Should().BeFalse("the middle of the street is not where the problem is");
    }

    [Theory]
    [InlineData("13 septembrie 90", "Calea 13 Septembrie 90")]
    [InlineData("calea 13 septembrie nr 90", "Calea 13 Septembrie 90")]
    [InlineData("13 septembrie", "Calea 13 Septembrie")]
    [InlineData("13 sept", "Calea 13 Septembrie")]
    [InlineData("11 iunie 10", "Strada 11 Iunie 10")]
    [InlineData("1 decembrie 1918", "Bulevardul 1 Decembrie 1918")]
    [InlineData("1 decembrie 1918 12", "Bulevardul 1 Decembrie 1918 nr. 12")]
    [InlineData("bd 1 decembrie 1918 33a", "Bulevardul 1 Decembrie 1918 nr. 33A")]
    [InlineData("1 decembrie 12", "Bulevardul 1 Decembrie 1918 nr. 12")]
    [InlineData("septembrie 13 90", "Calea 13 Septembrie 90")] // the name the other way round
    [InlineData("septembrie 13, 90", "Calea 13 Septembrie 90")]
    [InlineData("septembrie 13 nr 90", "Calea 13 Septembrie 90")]
    public void Should_Tell_The_House_Number_From_Digits_In_The_Name(string text, string expected)
    {
        Suggest(text)[0].Label.Should().Be(expected);
    }

    public static TheoryData<string, string> NamesThatEndLikeANumber()
    {
        TheoryData<string, string> cases = [];
        foreach (var separator in (string[])[" ", ", ", " nr. ", "-", " - ", "–", " — ", "/"])
        {
            cases.Add($"1 decembrie 1918{separator}12", "Bulevardul 1 Decembrie 1918 nr. 12");
            cases.Add($"Bulevardul Carol I{separator}20", "Bulevardul Carol I 20");
            cases.Add($"carol 1{separator}20", "Bulevardul Carol I 20");
            cases.Add($"carol 1{separator}1", "Bulevardul Carol I 1");
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(NamesThatEndLikeANumber))]
    public void Should_Take_The_Last_Number_However_It_Is_Set_Apart(string text, string expected)
    {
        List<PlaceSuggestion> suggestions = Suggest(text);

        suggestions[0].Label.Should().Be(expected);
        suggestions[0].IsExact.Should().BeTrue();
        suggestions.Should().NotContain(s => s.IsExact && s.Label != expected);
    }

    [Theory]
    [InlineData("Strada Lungă-49-53", "Strada Lungă 49-53")]
    [InlineData("1 decembrie 1918-33-35", "Bulevardul 1 Decembrie 1918 nr. 33-35")]
    [InlineData("carol 1 - 12 bis", "Bulevardul Carol I 12 bis")]
    public void Should_Keep_All_Of_A_Number_After_A_Dash(string text, string expected)
    {
        Suggest(text)[0].Label.Should().Be(expected);
    }

    [Theory]
    [InlineData("carol 1")] // the king or the house
    [InlineData("bd carol 1")]
    public void Should_Offer_Both_When_A_One_Can_Be_The_Name_Or_The_House(string text)
    {
        Suggest(text).Take(2).Select(s => s.Label).Should().BeEquivalentTo("Bulevardul Carol I", "Bulevardul Carol I 1");
    }

    [Theory]
    [InlineData("carol davila 1/2")]
    [InlineData("carol davila 1 2")]
    [InlineData("str carol davila 1, 20")]
    [InlineData("carol davila 1/1")]
    public void Should_Not_Take_The_House_For_The_Numeral_Of_Another_Name(string text)
    {
        PlaceSuggestion first = Suggest(text)[0];

        first.Label.Should().Be("Strada Doctor Carol Davila 1", "the second number is the flat");
        first.IsExact.Should().BeTrue();
        Suggest(text).Should().NotContain(s => s.Label.StartsWith("Bulevardul Carol I"));
    }

    [Theory]
    [InlineData("1 iunie 7")] // there is only an 11 Iunie
    [InlineData("10 iunie 7")]
    [InlineData("12 decembrie 1989 47")]
    [InlineData("90 septembrie 7")]
    [InlineData("lunga 5 noiembrie 9")]
    public void Should_Not_Use_An_Earlier_Number_Instead_Of_The_Last(string text)
    {
        var last = text[text.LastIndexOf(' ')..];
        Suggest(text).Should().NotContain(s => s.Kind == PlaceKinds.Address && !s.Label.EndsWith(last));
    }

    [Theory]
    [InlineData("george georgescu")]
    [InlineData("georgescu george")]
    [InlineData("george georges")]
    [InlineData("geo georgescu")]
    public void Should_Find_A_Name_With_Two_Words_That_Start_The_Same(string text)
    {
        Suggest(text)[0].Label.Should().Be("Strada George Georgescu");
        Suggest($"{text} 5")[0].Should().Match<PlaceSuggestion>(s => s.Label == "Strada George Georgescu 5" && s.IsExact);
    }

    [Fact]
    public void Should_Choose_The_Copy_Of_A_Number_That_Its_Neighbours_Support()
    {
        PlaceSuggestion first = Suggest("stejarilor 5")[0];

        first.Longitude.Should().Be(26.150, "that is where 3 and 7 are");
        first.IsExact.Should().BeFalse("another number 5 is 3 km away");
    }

    [Theory]
    [InlineData(26.115, 26.112)]
    [InlineData(26.145, 26.150)]
    public void Should_Choose_The_Copy_Of_A_Number_Nearest_To_The_Given_Position(double near, double expected)
    {
        PlaceSuggestion first = Suggest("stejarilor 5", GeoPoint.From(44.49, near))[0];

        first.Longitude.Should().Be(expected);
        first.IsExact.Should().BeFalse();
    }

    [Fact]
    public void Should_Call_A_Number_With_Entrances_Side_By_Side_Exact()
    {
        Suggest("stejarilor 9")[0].IsExact.Should().BeTrue();
    }

    [Theory]
    [InlineData("intrarea serelor", "")]
    [InlineData("serelor", "")]
    [InlineData("intrarea serelor 5", " 5")]
    public void Should_Put_The_Street_With_That_Name_Before_One_That_Is_Also_Called_So(string text, string number)
    {
        Suggest(text).Select(s => (s.Label, s.SecondaryText)).Should().StartWith(
            [($"Intrarea Serelor{number}", "Sector 2"), ($"Șoseaua Viilor{number}", "Sector 2 (alt nume: Intrarea Serelor)")]);
    }

    [Fact]
    public void Should_Find_A_Number_On_The_Street_That_Has_It()
    {
        PlaceSuggestion first = Suggest("intrarea serelor 8")[0];

        first.Label.Should().Be("Șoseaua Viilor 8", "the street really called that has no number 8");
        first.IsExact.Should().BeTrue();
    }

    [Fact]
    public void Should_Estimate_A_Missing_Number_Between_Its_Neighbours()
    {
        PlaceSuggestion first = Suggest("lunga 7")[0];

        first.Label.Should().Be("Strada Lungă 7");
        first.IsExact.Should().BeFalse();
        first.Longitude.Should().BeApproximately(26.056, 1e-5, "7 is half way from 5 to 9");
        first.Latitude.Should().BeApproximately(44.45, 1e-5, "an estimate is on the street, not on a building");
    }

    [Theory]
    [InlineData("lunga 14", "Strada Lungă 14")] // only 14A is known
    [InlineData("lunga 60", "Strada Lungă 60")] // past the last one
    [InlineData("popescu ion 3", "Strada Sergent Major Popescu Ion 3")] // no numbers at all
    [InlineData("lunga 9b", "Strada Lungă 9B")]
    [InlineData("lunga mare 9b", "Strada Lungă 9B")] // a word too many must not cost the number
    [InlineData("lunga 14/3", "Strada Lungă 14")] // number 14, flat 3
    [InlineData("lunga 14 3", "Strada Lungă 14")]
    public void Should_Keep_The_Typed_Number_And_Not_Call_It_Exact(string text, string expected)
    {
        PlaceSuggestion first = Suggest(text)[0];

        first.Label.Should().Be(expected);
        first.IsExact.Should().BeFalse();
    }

    [Theory]
    [InlineData("lunga 51", "Strada Lungă 51")]
    [InlineData("lunga 49-53", "Strada Lungă 49-53")]
    [InlineData("lunga 49 - 53", "Strada Lungă 49-53")]
    [InlineData("lunga 53-49", "Strada Lungă 49-53")]
    public void Should_Match_Numbers_Inside_A_Range(string text, string expected)
    {
        PlaceSuggestion first = Suggest(text)[0];

        first.Label.Should().Be(expected);
        first.IsExact.Should().BeTrue();
        first.Longitude.Should().Be(26.068);
    }

    [Fact]
    public void Should_Not_Put_An_Even_Number_In_An_Odd_Range()
    {
        Suggest("lunga 50")[0].IsExact.Should().BeFalse("50 is across the street from 49-53");
    }

    [Fact]
    public void Should_List_Streets_With_The_Same_Name_By_Sector()
    {
        Suggest("strada florilor").Select(s => (s.Label, s.SecondaryText)).Take(2).Should().BeEquivalentTo(
            [("Strada Florilor", "Sector 1"), ("Strada Florilor", "Sector 2")]);

        Suggest("strada florilor 7 sector 2")[0].District.Should().Be("Sector 2");
        Suggest("florilor 7 s2")[0].District.Should().Be("Sector 2");
    }

    [Fact]
    public void Should_Prefer_The_Nearer_Street()
    {
        Suggest("florilor", GeoPoint.From(44.42, 26.15))[0].District.Should().Be("Sector 2");
        Suggest("florilor", GeoPoint.From(44.42, 26.02))[0].District.Should().Be("Sector 1");
    }

    [Fact]
    public void Should_Put_Streets_Before_Landmarks_Unless_The_Landmark_Is_Named()
    {
        Suggest("florilor")[0].Kind.Should().Be("street");

        PlaceSuggestion park = Suggest("parcul florilor")[0];
        park.Kind.Should().Be("place");
        park.SecondaryText.Should().Be("Parc, Sector 1");
        park.IsExact.Should().BeTrue();
    }

    [Fact]
    public void Should_Write_A_Neighbourhood_As_An_Address()
    {
        PlaceSuggestion first = Suggest("titan")[0];

        first.Label.Should().Be("Titan");
        first.Address.Should().Be("Cartierul Titan, București");
    }

    [Fact]
    public void Should_Find_A_Street_By_Its_Old_Name_And_Say_So()
    {
        PlaceSuggestion first = Suggest("constructorilor 8")[0];

        first.Label.Should().Be("Bulevardul Ion Mihalache 8");
        first.SecondaryText.Should().Be("Sector 1 (nume vechi: Bulevardul Constructorilor)");
    }

    [Theory]
    [InlineData("xqzw")]
    [InlineData("strada xqzwk 5")]
    [InlineData("--- , .")]
    [InlineData("99999999999999999999")]
    [InlineData("🙂🙂 ")]
    [InlineData("nr nr sector sector bl bl")]
    [InlineData("\0 4 İ ß \u0326 \" \\ ٣ １２")]
    public void Should_Answer_Nonsense_With_An_Empty_List(string text)
    {
        Suggest(text).Should().BeEmpty();
    }

    [Theory]
    [InlineData("lunga 14000")]
    [InlineData("lunga 0")]
    [InlineData("lunga 007")]
    public void Should_Not_Leave_Out_A_Number_That_Cannot_Be_A_House(string text)
    {
        Suggest(text).Should().BeEmpty("the street alone would look like an answer to what was typed");
    }

    [Fact]
    public void Should_Respect_The_Limit()
    {
        SmallCity.Index.Suggest("strada", null, 2).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("Ştefan ŢIŢEICA", "stefan titeica")] // cedilla, as typed on older keyboards
    [InlineData("Ștefan Țițeica", "stefan titeica")]
    [InlineData("Ion s\u0326i Ma\u0306ria", "ion si maria")] // letter and mark as two characters
    [InlineData("B-dul  Mărăști", "b-dul marasti")]
    public void Should_Remove_Diacritics(string text, string expected)
    {
        string.Join(' ', PlaceText.Plain(text).Split(' ', StringSplitOptions.RemoveEmptyEntries)).Should().Be(expected);
    }

    [Theory]
    [InlineData("magheru", "magehru", 1)] // two letters swapped
    [InlineData("magheru", "magheu", 1)]
    [InlineData("magheru", "magheeru", 1)]
    [InlineData("magheru", "maghiru", 1)]
    [InlineData("magheru", "magheru", 0)]
    public void Should_Count_Typing_Mistakes(string typed, string word, int expected)
    {
        NameIndex.EditDistance(typed, word).Whole.Should().Be(expected);
    }

    [Theory]
    [InlineData("str")]
    [InlineData("bd")]
    [InlineData("bld")]
    [InlineData("blvd")]
    [InlineData("b-dul")]
    [InlineData("sos")]
    [InlineData("șos.")]
    [InlineData("cal")]
    [InlineData("al")]
    [InlineData("int")]
    [InlineData("intr")]
    [InlineData("pta")]
    [InlineData("p-ța")]
    [InlineData("spl")]
    [InlineData("dr")]
    [InlineData("fnd")]
    [InlineData("prel")]
    public void Should_Know_The_Short_Street_Types(string text)
    {
        PlaceQuery.Parse($"{text} florilor").Readings[^1].Words[0].FullForms
            .Should().Contain(form => PlaceText.RoleOf(form) == WordRole.StreetType);
    }

    [Theory]
    [InlineData("sg")]
    [InlineData("serg")]
    [InlineData("mr")]
    [InlineData("maior")]
    [InlineData("gen")]
    [InlineData("col")]
    [InlineData("cpt")]
    [InlineData("lt")]
    [InlineData("slt")]
    [InlineData("dr")]
    [InlineData("prof")]
    [InlineData("ing")]
    [InlineData("av")]
    [InlineData("sf")]
    public void Should_Know_The_Short_Ranks(string text)
    {
        TypedWord word = PlaceQuery.Parse($"{text} popescu").Readings[^1].Words[0];

        word.FullForms.Append(word.Text).Should().Contain(form => PlaceText.RoleOf(form) == WordRole.Rank);
    }
}
