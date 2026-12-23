using System.Net;
using Civiti.Api.Endpoints;
using Civiti.Application.Responses.Authority;
using Civiti.Application.Services;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Data;
using Civiti.Infrastructure.Services;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Civiti.Tests.Services;

/// <summary>
/// The suggestion rules against the authorities the seeder really creates, so a mistyped id shows up
/// here as a missing suggestion.
/// </summary>
public class AuthoritySuggestionTests : IAsyncLifetime
{
    private const string Streets = "(Administrația Străzilor București)";

    private readonly TestDbContextFactory _dbFactory = new();

    public async Task InitializeAsync()
    {
        await using ServiceProvider provider = new ServiceCollection()
            .AddScoped<CivitiDbContext>(_ => _dbFactory.CreateContext())
            .BuildServiceProvider();
        await new StaticDataSeeder(provider, NullLogger<StaticDataSeeder>.Instance).StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync()
    {
        _dbFactory.Dispose();
        return Task.CompletedTask;
    }

    private async Task<List<SuggestedAuthorityResponse>> SuggestAsync(
        string? district, IssueProblemType? problemType = null, IssueCategory? category = null)
    {
        await using CivitiDbContext context = _dbFactory.CreateContext();
        return await new AuthorityService(NullLogger<AuthorityService>.Instance, context)
            .GetSuggestedAuthoritiesAsync(district, problemType, category);
    }

    // Names in order, with the ones that are not preselected in brackets.
    private static string[] Names(IEnumerable<SuggestedAuthorityResponse> authorities) =>
        authorities.Select(a => a.Preselected ? a.Name : $"({a.Name})").ToArray();

    public static TheoryData<int, IssueProblemType> EverySectorAndProblemType()
    {
        TheoryData<int, IssueProblemType> data = [];
        for (var sector = 1; sector <= 6; sector++)
        {
            foreach (IssueProblemType type in Enum.GetValues<IssueProblemType>())
            {
                data.Add(sector, type);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EverySectorAndProblemType))]
    public async Task EverySectorAndProblemType_IncludesTheCityHallOfTheSector(int sector, IssueProblemType problemType)
    {
        List<SuggestedAuthorityResponse> authorities = await SuggestAsync($"Sector {sector}", problemType);

        authorities.Should().ContainSingle(a => a.Name == $"Primăria Sector {sector}").Which.Preselected.Should().BeTrue();
        authorities.Should().HaveCountLessThanOrEqualTo(5).And.OnlyHaveUniqueItems(a => a.Id);
        authorities.Should().OnlyContain(a => a.District == null || a.District == $"Sector {sector}");
        authorities.Should().NotContain(a => a.Name.Contains("Ilfov"));
        // Nothing was skipped: every id in the rules exists in a seeded database.
        authorities.Should().HaveCount(AuthoritySuggestionRules.For($"Sector {sector}", problemType, null).Count);
    }

    [Theory]
    [InlineData(1, IssueProblemType.IllegalParking, "Poliția Locală S1", "Primăria Sector 1")]
    [InlineData(2, IssueProblemType.AbandonedVehicle, "Poliția Locală S2", "Primăria Sector 2")]
    [InlineData(3, IssueProblemType.IllegalParking, "Poliția Locală S3", "Primăria Sector 3", "Directia Parcari")]
    [InlineData(4, IssueProblemType.IllegalParking, "Poliția Locală S4", "Primăria Sector 4")]
    [InlineData(5, IssueProblemType.IllegalParking, "Poliția Locală S5", "Primăria Sector 5")]
    [InlineData(6, IssueProblemType.IllegalParking, "Poliţia Locală S6", "Primăria Sector 6")]
    [InlineData(1, IssueProblemType.Pothole, "Primăria Sector 1", Streets)]
    [InlineData(5, IssueProblemType.Sidewalk, "Primăria Sector 5", "Administrația Dezvoltare Urbană", Streets)]
    [InlineData(6, IssueProblemType.Pothole, "Primăria Sector 6", "ADP Sector 6", Streets)]
    [InlineData(1, IssueProblemType.Waste, "Primăria Sector 1", "Direcția de Utilități Publice, Salubrizare și Protecția Mediului S1")]
    [InlineData(2, IssueProblemType.Waste, "Primăria Sector 2")]
    [InlineData(3, IssueProblemType.Waste, "Primăria Sector 3", "Salubritate S3")]
    [InlineData(5, IssueProblemType.Waste, "Primăria Sector 5", "Serviciul Monitorizare Și Control Salubrizare")]
    [InlineData(5, IssueProblemType.GreenSpace, "Primăria Sector 5", "Serviciul Spații Verzi")]
    [InlineData(6, IssueProblemType.GreenSpace, "Primăria Sector 6", "ADP Sector 6")]
    [InlineData(1, IssueProblemType.StrayAnimals, "ASPA București", "Poliția Locală S1 (Protecția Animalelor)", "Protecția Animalelor S1", "Primăria Sector 1")]
    [InlineData(4, IssueProblemType.StrayAnimals, "ASPA București", "Primăria Sector 4")]
    [InlineData(5, IssueProblemType.StrayAnimals, "ASPA București", "Serviciul Politia Animalelor", "Primăria Sector 5")]
    [InlineData(3, IssueProblemType.IllegalConstruction, "Primăria Sector 3", "Serviciul Disciplina în Construcții")]
    [InlineData(3, IssueProblemType.TrafficSign, "Primăria Sector 3", "Serviciul Circulație pe Dumurile Publice")]
    [InlineData(3, IssueProblemType.Lighting, "Primăria Sector 3")]
    [InlineData(3, IssueProblemType.WaterSewer, "Primăria Sector 3")]
    [InlineData(3, IssueProblemType.Other, "Primăria Sector 3")]
    public async Task ProblemType_DecidesTheAuthoritiesAndTheirOrder(int sector, IssueProblemType problemType, params string[] expected) =>
        Names(await SuggestAsync($"Sector {sector}", problemType)).Should().Equal(expected);

    [Theory]
    [InlineData(3, IssueCategory.Transportation, "Primăria Sector 3", "(Poliția Locală S3)", "(Directia Parcari)", "(Serviciul Circulație pe Dumurile Publice)")]
    [InlineData(5, IssueCategory.Environment, "Primăria Sector 5", "(Serviciul Monitorizare Și Control Salubrizare)", "(Serviciul Spații Verzi)")]
    [InlineData(1, IssueCategory.Infrastructure, "Primăria Sector 1", Streets)]
    [InlineData(1, IssueCategory.Safety, "Primăria Sector 1")]
    [InlineData(1, IssueCategory.PublicServices, "Primăria Sector 1")]
    [InlineData(1, IssueCategory.Other, "Primăria Sector 1")]
    public async Task WithoutAProblemType_TheCategoryDecides_AndOnlyTheCityHallIsPreselected(int sector, IssueCategory category, params string[] expected) =>
        Names(await SuggestAsync($"Sector {sector}", null, category)).Should().Equal(expected);

    [Fact]
    public async Task ProblemType_WinsOverCategory() =>
        Names(await SuggestAsync("Sector 2", IssueProblemType.Lighting, IssueCategory.Transportation)).Should().Equal("Primăria Sector 2");

    [Fact]
    public async Task WithoutProblemTypeAndCategory_OnlyTheCityHallOfTheSectorIsSuggested() =>
        Names(await SuggestAsync("Sector 4")).Should().Equal("Primăria Sector 4");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Sector 7")]
    [InlineData("Voluntari")]
    [InlineData("Sector 12")]
    public async Task UnknownDistrict_SuggestsTheCityHallOfBucharest(string? district) =>
        Names(await SuggestAsync(district, IssueProblemType.Waste)).Should().Equal("Primăria Municipiului București");

    [Theory]
    [InlineData("Sector 3")]
    [InlineData(" sector 3 ")]
    [InlineData("SECTORUL 3")]
    [InlineData("Sector3")]
    [InlineData("3")]
    public async Task District_IsReadInItsUsualForms(string district) =>
        Names(await SuggestAsync(district, IssueProblemType.Other)).Should().Equal("Primăria Sector 3");

    [Fact]
    public async Task InactiveOrMissingAuthorities_AreSkipped()
    {
        await using (CivitiDbContext context = _dbFactory.CreateContext())
        {
            await context.Authorities.Where(a => a.Name == "Poliția Locală S3").ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false));
            await context.Authorities.Where(a => a.Name == "Directia Parcari").ExecuteDeleteAsync();
        }

        Names(await SuggestAsync("Sector 3", IssueProblemType.IllegalParking)).Should().Equal("Primăria Sector 3");
    }

    [Fact]
    public async Task LiveIds_AreFoundToo()
    {
        // The live database holds the same authorities under other ids.
        AuthoritySuggestionRules.KnownAuthority hall = AuthoritySuggestionRules.For("Sector 6", IssueProblemType.Other, null).Single().Authority;
        await using (CivitiDbContext context = _dbFactory.CreateContext())
        {
            Authority seeded = await context.Authorities.SingleAsync(a => a.Id == hall.SeededId);
            context.Authorities.Remove(seeded);
            await context.SaveChangesAsync();
            context.Authorities.Add(new Authority
            {
                Id = hall.LiveId,
                Name = "Primăria Sectorului 6",
                Email = "alt@example.com",
                County = "București",
                City = "București",
                District = "Sector 6",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await context.SaveChangesAsync();
        }

        Names(await SuggestAsync("Sector 6", IssueProblemType.Other)).Should().Equal("Primăria Sectorului 6");
    }

    [Fact]
    public async Task Endpoint_IsPublic_AndIgnoresUnknownValues()
    {
        await using EndpointTestHost host = await EndpointTestHost.StartAsync(
            services =>
            {
                services.AddScoped<CivitiDbContext>(_ => _dbFactory.CreateContext());
                services.AddScoped<IAuthorityService, AuthorityService>();
            },
            app => app.MapAuthorityEndpoints());

        using HttpResponseMessage known = await host.Client.GetAsync("/api/authorities/suggested?district=Sector%206&problemType=pothole&category=safety");
        var unknown = await host.Client.GetStringAsync("/api/authorities/suggested?district=Sector%206&problemType=graffiti&category=7");
        var nothing = await host.Client.GetStringAsync("/api/authorities/suggested");

        known.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await known.Content.ReadAsStringAsync();
        body.Should().StartWith("[{").And.Contain("\"preselected\":true").And.Contain("\"preselected\":false");
        body.Should().Contain("\"id\":\"a0000000-0000-0000-0000-000000006001\"").And.Contain("\"district\":\"Sector 6\"").And.Contain("\"district\":null");
        unknown.Should().Contain("a0000000-0000-0000-0000-000000006001").And.NotContain("},{");
        nothing.Should().Contain("a0000000-0000-0000-0000-000000000001").And.NotContain("},{");
    }
}
