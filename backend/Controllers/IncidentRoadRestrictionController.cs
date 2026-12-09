using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MyApplication.Api.Clients;
using MyApplication.Api.Data;
using MyApplication.Api.Dtos;
using MyApplication.Api.Enums;
using MyApplication.Api.Models;

namespace MyApplication.Api.Controllers;

/// <summary>
/// ES-FR-015 / SH-C13 / PT-FR-019: tell Public Transport about incidents that block roads, so they can
/// re-route buses, using Transit's road-closures API (updated Dec 2) with our Registration Bearer token (SH-S07).
/// Transit keeps our incident ID as external_reference, so we look up the incident's active closure first:
///   POST   = no active closure -> create one (POST /road-closures, Transit returns its id)
///            already active    -> update it (PATCH /road-closures/{id}) instead of making a duplicate
///   DELETE = resolve the active closure (PATCH /road-closures/{id} with { "status": "resolved" })
/// </summary>
[ApiController]
[Route("api/emergency/v1/incidents/{incidentId:guid}/road-restriction")]
[Authorize(Roles = "emergency:Admin,emergency:Dispatcher,emergency:Responder")]
public sealed class IncidentRoadRestrictionController(
    EmergencyDbContext db, ITransitWarningClient transit, IConfiguration config,
    ILogger<IncidentRoadRestrictionController> logger)
    : OperationsControllerBase
{
    public const string ActiveStatus = "active";
    public const string ClearedStatus = "resolved";

    /// <summary>Sends (or updates) this incident's road restriction to Public Transport.</summary>
    /// <param name="incidentId">the incident blocking the road</param>
    /// <param name="request">affected area, restriction type and estimated end time</param>
    /// <param name="ct">token</param>
    [HttpPost]
    public async Task<IActionResult> Send(Guid incidentId, RoadRestrictionRequest request, CancellationToken ct)
    {
        var endsAt = request.EstimatedEndAt!.Value.ToUniversalTime();
        if (endsAt <= DateTime.UtcNow)
            return Error(400, "ends_in_past", "EstimatedEndAt must be in the future.");

        var incident = await db.Incidents.AsNoTracking().FirstOrDefaultAsync(i => i.Id == incidentId, ct);
        if (incident is null) return Error(404, "incident_not_found", "Incident not found.");
        if (incident.Status is IncidentStatus.Resolved or IncidentStatus.Closed)
            return Error(409, "incident_inactive", "The incident is resolved or closed; there is no restriction to report.");

        var now = DateTime.UtcNow;
        var notice = Build(incident, request.AffectedArea.Trim(), request.RestrictionType.Trim(), ActiveStatus, now, endsAt);

        // Already open at Transit (sent before and not resolved)? Update it rather than create a second one.
        var existing = await transit.FindActiveRoadClosuresAsync(incident.Id.ToString());
        if (existing is null) return TransitUnavailable("road restriction");

        bool accepted;
        if (existing.Count == 0)
        {
            accepted = await transit.CreateRoadClosureAsync(notice) is not null;
        }
        else
        {
            accepted = true;
            var update = TransitRoadClosureUpdate.From(notice);
            foreach (var closureId in existing)
                accepted &= await transit.UpdateRoadClosureAsync(closureId, update);
        }
        if (!accepted) return TransitUnavailable("road restriction");

        logger.LogInformation("Road restriction for incident {IncidentId} {Action} at Transit by {User}",
            incident.Id, existing.Count == 0 ? "created" : "updated", CurrentUserId());
        return Ok(new RoadRestrictionResult(incident.Id, true, now, ActiveStatus));
    }

    /// <summary>Clears this incident's road restriction at Public Transport (the road is open again).</summary>
    /// <param name="incidentId">the incident that was blocking the road</param>
    /// <param name="ct">token</param>
    [HttpDelete]
    public async Task<IActionResult> Clear(Guid incidentId, CancellationToken ct)
    {
        var incident = await db.Incidents.AsNoTracking().FirstOrDefaultAsync(i => i.Id == incidentId, ct);
        if (incident is null) return Error(404, "incident_not_found", "Incident not found.");

        var now = DateTime.UtcNow;
        var existing = await transit.FindActiveRoadClosuresAsync(incident.Id.ToString());
        if (existing is null) return TransitUnavailable("update");

        // Nothing open at Transit for this incident: the road already counts as open there.
        if (existing.Count == 0)
        {
            logger.LogInformation("No active road closure at Transit for incident {IncidentId}; nothing to resolve.", incident.Id);
            return Ok(new RoadRestrictionResult(incident.Id, false, now, ClearedStatus));
        }

        var accepted = true;
        foreach (var closureId in existing)
            accepted &= await transit.UpdateRoadClosureAsync(closureId, TransitRoadClosureUpdate.Resolved());
        if (!accepted) return TransitUnavailable("update");

        logger.LogInformation("Road restriction for incident {IncidentId} cleared at Transit by {User}", incident.Id, CurrentUserId());
        return Ok(new RoadRestrictionResult(incident.Id, true, now, ClearedStatus));
    }

    private IActionResult TransitUnavailable(string what) =>
        Error(502, "transit_unavailable",
            $"Public Transport did not accept the {what}. Try again; the incident itself is unchanged.");

    /// <summary>Our incident in the shape of Transit's POST /road-closures body.</summary>
    private TransitRoadClosure Build(Incident incident, string affectedArea, string restrictionType,
        string status, DateTime startUtc, DateTime endUtc)
    {
        // SH-I06: Transit requires the shared address object. Incidents keep a free-text address,
        // so split it; if it names no city, use Services:TransitDefaultCity (the city we serve).
        var address = SharedAddress.Parse(incident.Location.Address);
        var defaultCity = config["Services:TransitDefaultCity"];
        if (string.IsNullOrWhiteSpace(address.City) && !string.IsNullOrWhiteSpace(defaultCity))
            address = address with { City = defaultCity.Trim() };

        // The street also goes in affected_segments so Transit (and other teams reading their closures) can match it.
        var street = address.StreetName;
        var radius = config.GetValue<double?>("Services:TransitIncidentRadiusMeters") ?? 250;

        return new TransitRoadClosure(
            ExternalId: incident.Id.ToString(),
            SourceService: TransitRoadClosure.Source,
            Title: $"{incident.Type} emergency – {restrictionType}",
            Description: $"{restrictionType}: {affectedArea}. {incident.Type} incident, {incident.Severity} severity. " +
                         "Reported by Emergency Services.",
            Type: "road_closure",
            Status: status,
            Address: address,
            AffectedArea: affectedArea,
            AffectedSegments: string.IsNullOrWhiteSpace(street) || street == "Unknown location" ? [] : [street],
            Latitude: incident.Location.Latitude,
            Longitude: incident.Location.Longitude,
            RadiusMeters: radius,
            StartTime: TransitRoadClosure.Rfc3339(startUtc),
            ValidUntil: TransitRoadClosure.UnixSeconds(endUtc)); // absolute epoch seconds, never a duration
    }
}