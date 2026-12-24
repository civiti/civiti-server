using Civiti.Application.Responses.Places;
using FluentAssertions;

namespace Civiti.Tests.Services.Places;

public class PlaceReverseTests
{
    private static PlaceReverseResponse Reverse(double latitude, double longitude) => SmallCity.Index.Reverse(latitude, longitude);

    [Fact]
    public void Should_Give_The_Nearest_Number_On_The_Street()
    {
        PlaceReverseResponse answer = Reverse(44.45, 26.0541);

        answer.InServiceArea.Should().BeTrue();
        answer.District.Should().Be("Sector 1");
        answer.Street.Should().Be("Strada Lungă");
        answer.HouseNumber.Should().Be("5");
        answer.Address.Should().Be("Strada Lungă 5, București");
        answer.DistanceMeters.Should().BeInRange(22, 24);
        answer.NearDistrictBorder.Should().BeFalse();
        answer.NearbyDistricts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(44.45, 26.0603, "Strada Lungă")]
    [InlineData(44.45, 26.0597, "Strada Lungă")]
    [InlineData(44.4503, 26.06, "Strada Scurtă")]
    [InlineData(44.4497, 26.06, "Strada Scurtă")]
    public void Should_Pick_The_Street_The_Point_Is_On_At_A_Crossing(double latitude, double longitude, string expected)
    {
        Reverse(latitude, longitude).Street.Should().Be(expected);
    }

    [Fact]
    public void Should_Not_Take_The_Number_Of_The_Street_Behind_The_Building()
    {
        // On Strada Lungă, but closest to number 3 of Strada Scurtă.
        PlaceReverseResponse answer = Reverse(44.4500, 26.0605);

        answer.Street.Should().Be("Strada Lungă");
        answer.HouseNumber.Should().NotBe("3");
    }

    [Fact]
    public void Should_Give_The_Street_Alone_When_No_Number_Is_Near()
    {
        PlaceReverseResponse answer = Reverse(44.47, 26.0385);

        answer.Address.Should().Be("Bulevardul 1 Decembrie 1918, București");
        answer.HouseNumber.Should().BeNull();
        answer.DistanceMeters.Should().Be(0);
    }

    [Fact]
    public void Should_Name_The_Park_Around_A_Point()
    {
        PlaceReverseResponse answer = Reverse(44.415, 26.055);

        answer.Address.Should().Be("Parcul Florilor, București");
        answer.Street.Should().BeNull();
        answer.HouseNumber.Should().BeNull();
        answer.DistanceMeters.Should().Be(0);
    }

    [Theory]
    [InlineData(44.4165, "Lacul Florilor, București")]
    [InlineData(44.4175, "Parcul Florilor, București")] // on the island
    public void Should_Not_Take_An_Island_For_The_Lake(double latitude, string expected)
    {
        Reverse(latitude, 26.055).Address.Should().Be(expected);
    }

    [Fact]
    public void Should_Give_The_Sector_Alone_Far_From_Everything()
    {
        PlaceReverseResponse answer = Reverse(44.46, 26.17);

        answer.InServiceArea.Should().BeTrue();
        answer.District.Should().Be("Sector 2");
        answer.Address.Should().BeNull();
        answer.DistanceMeters.Should().BeNull();
    }

    [Theory]
    [InlineData(26.0997, "Sector 1", "Sector 2")] // 24 m west of the border
    [InlineData(26.1003, "Sector 2", "Sector 1")]
    public void Should_Flag_A_Point_Near_The_Border(double longitude, string district, string other)
    {
        PlaceReverseResponse answer = Reverse(44.46, longitude);

        answer.District.Should().Be(district);
        answer.NearDistrictBorder.Should().BeTrue();
        answer.NearbyDistricts.Should().Equal(other);
    }

    [Theory]
    [InlineData(26.0995)] // 40 m from the border
    [InlineData(26.0001)] // at the city limit, where there is no other sector to choose
    public void Should_Not_Flag_Other_Points(double longitude)
    {
        Reverse(44.46, longitude).NearDistrictBorder.Should().BeFalse();
    }

    [Fact]
    public void Should_Give_No_Address_Outside_The_City()
    {
        PlaceReverseResponse answer = Reverse(44.55, 26.05);

        answer.InServiceArea.Should().BeFalse();
        answer.District.Should().BeNull();
        answer.Address.Should().BeNull();
        answer.Street.Should().BeNull();
        answer.Attribution.Should().NotBeEmpty();
    }
}
