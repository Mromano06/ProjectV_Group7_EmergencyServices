using System.Net;
using System.Net.Http.Json;
using MyApplication.Api.Dtos;

namespace MyApplication.Api.Tests.Integration;

/// <summary>
/// ES-FR-015 / SH-C13 / PT-FR-019: marking an incident as road-restricting tells Public Transport
/// (POST /api/transport/v1/road-closures, which returns Transit's id). Sending again while it's still
/// open updates that closure, and DELETE resolves it, both with PATCH /road-closures/{id} (Transit, Dec 2).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Area", "External services")]
public class RoadRestrictionApiTests : IClassFixture<EmergencyApiFactory>
{
    private readonly EmergencyApiFactory _factory;
    private readonly HttpClient _admin;
    private readonly HttpClient _dispatcher;
    private readonly HttpClient _viewer;

    public RoadRestrictionApiTests(EmergencyApiFactory factory)
    {
        _factory = factory;
        _admin = factory.CreateClientAs(Roles.Admin);
        _dispatcher = factory.CreateClientAs(Roles.Dispatcher);
        _viewer = factory.CreateClientAs(Roles.Viewer);
    }

    private static string Url(Guid incidentId) => $"/api/emergency/v1/incidents/{incidentId}/road-restriction";

    private static object Restriction(DateTime? endsAt = null) => new
    {
        affectedArea = "King St W between Victoria and Water",
        restrictionType = "Full closure",
        estimatedEndAt = endsAt ?? DateTime.UtcNow.AddHours(3)
    };

    private List<TransitRoadClosure> SentFor(Guid incidentId) =>
        _factory.Transit.SentClosures.Where(n => n.ExternalId == incidentId.ToString()).ToList();

    private List<FakeTransitClient.SentUpdate> UpdatesFor(Guid incidentId) =>
        _factory.Transit.SentUpdates.Where(u => u.IncidentId == incidentId.ToString()).ToList();

    // TC-API-RR-01
    [Fact]
    [Trait("Requirement", "ES-FR-015")]
    public async Task Dispatcher_MarksIncidentRoadRestricting_AndTransitGetsTheIncident()
    {
        var incident = await _dispatcher.CreateIncidentAsync(type: "Fire", severity: "High"); // "100 King St W"
        var endsAt = DateTime.UtcNow.AddHours(3);

        var response = await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction(endsAt));

        var result = await response.ExpectAsync<RoadRestrictionResult>(HttpStatusCode.OK);
        Assert.Equal("active", result.Status);
        var sent = Assert.Single(SentFor(incident.Id));
        Assert.Equal("road_closure", sent.Type);
        Assert.Equal("emergency", sent.SourceService);
        Assert.Contains("Fire incident, High severity", sent.Description);
        Assert.Equal("active", sent.Status);
        Assert.Equal("100", sent.Address.StreetNumber);                             // SH-I06 address (required)
        Assert.Equal("King St W", sent.Address.StreetName);
        Assert.Equal("King St W between Victoria and Water", sent.AffectedArea);   // location + affected area
        Assert.Equal(new[] { "King St W" }, sent.AffectedSegments);
        Assert.Contains("Full closure", sent.Title);                               // restriction type
        Assert.Equal(TestData.CityLat, sent.Latitude);
        Assert.Equal(TestData.CityLon, sent.Longitude);
        Assert.Equal(TransitRoadClosure.UnixSeconds(endsAt), sent.ValidUntil);     // valid-until (required), epoch seconds
        Assert.True(sent.ValidUntil >= 1_000_000_000);                             // never read as a duration
        Assert.EndsWith("Z", sent.StartTime);
    }

    // TC-API-RR-08
    [Fact]
    [Trait("Requirement", "ES-FR-015")]
    public async Task SendingAgain_PatchesTheSameClosure_InsteadOfCreatingAnother()
    {
        var incident = await _dispatcher.CreateIncidentAsync();
        await (await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction())).ExpectAsync(HttpStatusCode.OK);

        var later = DateTime.UtcNow.AddHours(6);
        await (await _dispatcher.PostAsJsonAsync(Url(incident.Id), new
        {
            affectedArea = "King St W at Water St only",
            restrictionType = "Lane closure",
            estimatedEndAt = later
        })).ExpectAsync(HttpStatusCode.OK);

        Assert.Single(SentFor(incident.Id));                          // created once (POST always creates now)
        var update = Assert.Single(UpdatesFor(incident.Id)).Update;    // then PATCH /road-closures/{id}
        Assert.Equal("King St W at Water St only", update.AffectedArea);
        Assert.Contains("Lane closure", update.Title);
        Assert.Equal(TransitRoadClosure.UnixSeconds(later), update.ValidUntil);
        Assert.Equal("active", update.Status);
    }

    // TC-API-RR-09
    [Fact]
    [Trait("Requirement", "ES-FR-015")]
    public async Task ClearingTheRestriction_PatchesTheClosureToResolved()
    {
        var incident = await _dispatcher.CreateIncidentAsync();
        await (await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction())).ExpectAsync(HttpStatusCode.OK);

        var result = await (await _dispatcher.DeleteAsync(Url(incident.Id)))
            .ExpectAsync<RoadRestrictionResult>(HttpStatusCode.OK);

        Assert.Equal("resolved", result.Status);
        Assert.True(result.SentToTransit);
        var cleared = Assert.Single(UpdatesFor(incident.Id));
        Assert.Equal("resolved", cleared.Update.Status);                            // just { "status": "resolved" }
        Assert.Null(cleared.Update.Title);
        Assert.Equal("resolved", _factory.Transit.StatusOf(cleared.ClosureId));     // Transit's closure is resolved
    }

    // TC-API-RR-14
    [Fact]
    [Trait("Requirement", "ES-FR-015")]
    public async Task ResolvingTheIncident_AlsoReopensTheRoadAtTransit()
    {
        // The card (and its Reopen road button) leaves the console once the incident is resolved,
        // so the API must reopen the road by itself.
        var station = await _admin.CreateStationAsync();
        var unit = await _admin.CreateUnitAsync(station.Id);
        var incident = await _dispatcher.CreateIncidentAsync();
        await (await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction())).ExpectAsync(HttpStatusCode.OK);

        await _dispatcher.ResolveAsync(incident.Id, unit.Id);

        var resolved = Assert.Single(UpdatesFor(incident.Id));
        Assert.Equal("resolved", resolved.Update.Status);
        Assert.Equal("resolved", _factory.Transit.StatusOf(resolved.ClosureId));
    }

    // TC-API-RR-15
    [Fact]
    [Trait("Requirement", "SH-A07")]
    public async Task ResolvingTheIncident_WhenTransitIsDown_StillResolvesIt()
    {
        var station = await _admin.CreateStationAsync();
        var unit = await _admin.CreateUnitAsync(station.Id);
        var incident = await _dispatcher.CreateIncidentAsync();
        await (await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction())).ExpectAsync(HttpStatusCode.OK);
        _factory.Transit.ShouldSucceed = false;
        try
        {
            await _dispatcher.ResolveAsync(incident.Id, unit.Id); // expects 200 for every step
        }
        finally
        {
            _factory.Transit.ShouldSucceed = true;
        }
    }

    // TC-API-RR-11
    [Fact]
    [Trait("Requirement", "ES-FR-015")]
    public async Task ClearingWhenNothingIsOpenAtTransit_Returns200_WithoutSending()
    {
        var incident = await _dispatcher.CreateIncidentAsync();

        var result = await (await _dispatcher.DeleteAsync(Url(incident.Id)))
            .ExpectAsync<RoadRestrictionResult>(HttpStatusCode.OK);

        Assert.Equal("resolved", result.Status);
        Assert.False(result.SentToTransit);                                         // nothing to resolve
        Assert.Empty(UpdatesFor(incident.Id));
    }

    // TC-API-RR-12
    [Fact]
    [Trait("Requirement", "ES-FR-015")]
    public async Task SendingAfterTheRoadReopened_CreatesANewClosure()
    {
        var incident = await _dispatcher.CreateIncidentAsync();
        await (await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction())).ExpectAsync(HttpStatusCode.OK);
        await (await _dispatcher.DeleteAsync(Url(incident.Id))).ExpectAsync(HttpStatusCode.OK);

        await (await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction())).ExpectAsync(HttpStatusCode.OK);

        Assert.Equal(2, SentFor(incident.Id).Count);                                // the old one stays resolved
    }

    // TC-API-RR-13
    [Fact]
    [Trait("Requirement", "SH-A07")]
    public async Task ClearingWhenTransitIsDown_Returns502()
    {
        var incident = await _dispatcher.CreateIncidentAsync();
        await (await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction())).ExpectAsync(HttpStatusCode.OK);
        _factory.Transit.ShouldSucceed = false;
        try
        {
            var response = await _dispatcher.DeleteAsync(Url(incident.Id));

            Assert.Equal("transit_unavailable", await response.ExpectErrorAsync(HttpStatusCode.BadGateway));
        }
        finally
        {
            _factory.Transit.ShouldSucceed = true;
        }
    }

    // TC-API-RR-10
    [Fact]
    [Trait("Requirement", "ES-NFR-003")]
    public async Task ClearingForAnUnknownIncident_Returns404()
    {
        var response = await _dispatcher.DeleteAsync(Url(Guid.NewGuid()));

        Assert.Equal("incident_not_found", await response.ExpectErrorAsync(HttpStatusCode.NotFound));
    }

    // TC-API-RR-02
    [Fact]
    [Trait("Requirement", "SH-A07")]
    public async Task WhenTransitIsDown_Returns502_WithAClearMessage()
    {
        var incident = await _dispatcher.CreateIncidentAsync();
        _factory.Transit.ShouldSucceed = false;
        try
        {
            var response = await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction());

            Assert.Equal("transit_unavailable", await response.ExpectErrorAsync(HttpStatusCode.BadGateway));
        }
        finally
        {
            _factory.Transit.ShouldSucceed = true;
        }
    }

    // TC-API-RR-03
    [Fact]
    [Trait("Requirement", "ES-NFR-004")]
    public async Task EndTimeInThePast_Returns400_AndNothingIsSent()
    {
        var incident = await _dispatcher.CreateIncidentAsync();

        var response = await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction(DateTime.UtcNow.AddMinutes(-5)));

        Assert.Equal("ends_in_past", await response.ExpectErrorAsync(HttpStatusCode.BadRequest));
        Assert.Empty(SentFor(incident.Id));
    }

    // TC-API-RR-04
    [Fact]
    [Trait("Requirement", "ES-NFR-004")]
    public async Task MissingAreaOrType_Returns400()
    {
        var incident = await _dispatcher.CreateIncidentAsync();

        var response = await _dispatcher.PostAsJsonAsync(Url(incident.Id),
            new { estimatedEndAt = DateTime.UtcNow.AddHours(1) });

        Assert.Equal("validation_failed", await response.ExpectErrorAsync(HttpStatusCode.BadRequest));
    }

    // TC-API-RR-05
    [Fact]
    [Trait("Requirement", "ES-NFR-003")]
    public async Task UnknownIncident_Returns404()
    {
        var response = await _dispatcher.PostAsJsonAsync(Url(Guid.NewGuid()), Restriction());

        Assert.Equal("incident_not_found", await response.ExpectErrorAsync(HttpStatusCode.NotFound));
    }

    // TC-API-RR-06
    [Fact]
    [Trait("Requirement", "ES-FR-015")]
    public async Task ResolvedIncident_Returns409()
    {
        var station = await _admin.CreateStationAsync();
        var unit = await _admin.CreateUnitAsync(station.Id);
        var incident = await _dispatcher.CreateIncidentAsync();
        await _dispatcher.ResolveAsync(incident.Id, unit.Id);

        var response = await _dispatcher.PostAsJsonAsync(Url(incident.Id), Restriction());

        Assert.Equal("incident_inactive", await response.ExpectErrorAsync(HttpStatusCode.Conflict));
    }

    // TC-API-RR-07
    [Fact]
    [Trait("Requirement", "SH-S03")]
    public async Task Viewer_CannotSendRestrictions()
    {
        var incident = await _dispatcher.CreateIncidentAsync();

        var response = await _viewer.PostAsJsonAsync(Url(incident.Id), Restriction());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}