using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MyApplication.Api.Clients;
using MyApplication.Api.Dtos;
using MyApplication.Api.Enums;
using MyApplication.Api.Services;
using MyApplication.Api.Integration;

namespace MyApplication.Api.Controllers;

// Matthew Romano - Nov 14th, 2026 - Incident controllers

/// <summary>Base incidents API; assignment routes live in IncidentAssignmentsController.</summary>
[ApiController]
[Route("api/emergency/v1/incidents")]
public sealed class IncidentsController(IIncidentService service, SecurityCallStatusClient security,
    ITransitWarningClient transit, ILogger<IncidentsController> logger) : OperationsControllerBase
{
    /// <summary> Gets the currently assigned status of all existing incidents </summary>
    /// <param name="IncidentStatus">filter for a particular incident status </param>
    /// <param name="IncidentType"> filter for a particular incident type </param>
    [HttpGet]
    [Authorize(Roles = "emergency:Admin,emergency:Dispatcher,emergency:Responder")]
    public async Task<IActionResult> List([FromQuery] IncidentStatus? status, [FromQuery] IncidentType? type,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, CancellationToken ct = default)
        => Ok(await service.ListAsync(status, type, page, pageSize, ct));

    /// <summary>Gets the currently assigned status of a specific existing incident </summary>
    /// <param name="id">id of the incident </param>
    /// <param name="ct"> token </param>
    [HttpGet("{id:guid}")]
    [Authorize(Roles = "emergency:Admin,emergency:Dispatcher,emergency:Responder")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var incident = await service.GetAsync(id, ct);
        return incident is null ? Error(404, "incident_not_found", "Incident not found.") : Ok(incident);
    }

    // Security's JWT is validated with the separately configured SecurityService scheme.

    ///<summary> Requests the creation of a brand new incident </summary>
    ///<param name="request"> request body </param>
    ///<param name="ct"> token </param>
    [HttpPost]
    [Authorize(Policy = "EmergencyIncidentCreate")]
    public async Task<IActionResult> Create([FromBody] IncidentCreateRequest request, CancellationToken ct)
    {
        var fromSecurity = User.Identities.Any(i => i.AuthenticationType == "SecurityService") &&
            User.HasClaim("service", "security");

        // Security will retry on timeouts; a previously accepted source call gets the SAME ID.
        if (fromSecurity && (request.SourceCallId is null || request.SourceCallId == Guid.Empty))
            return Error(400, "missing_source_call", "Security must supply a valid sourceCallId GUID.");
        if (fromSecurity && request.SourceCallId is Guid sourceCallId)
        {
            var existingId = await service.FindIdBySourceCallIdAsync(sourceCallId, ct);
            if (existingId.HasValue) return Ok(new { id = existingId.Value, status = "Accepted" });
        }

        var result = await service.CreateAsync(request, CurrentUserId(), ct);
        if (result.HttpStatus != 201)
        {
            // Handle a duplicate raced in while the original was being created.
            if (fromSecurity && result.HttpStatus == 409 && request.SourceCallId is Guid duplicateCallId)
            {
                var existingId = await service.FindIdBySourceCallIdAsync(duplicateCallId, ct);
                if (existingId.HasValue) return Ok(new { id = existingId.Value, status = "Accepted" });
            }
            return FromService(result);
        }

        // Security specifically expects HTTP 200 and an 'id' or 'emergencyIncidentId'.
        if (fromSecurity) return Ok(new { id = result.Value!.Id, status = "Accepted" });
        return CreatedAtAction(nameof(Get), new { id = result.Value!.Id }, result.Value);
    }

    ///<summary>Requests the status update of an existing incident</summary>
    ///<param name="id"> id of existing incident </param>
    ///<param name="request"> request body </param>
    ///<param name="ct"> token </param>
    [HttpPatch("{id:guid}/status")]
    [Authorize(Roles = "emergency:Admin,emergency:Dispatcher,emergency:Responder")]
    public async Task<IActionResult> Status(Guid id, [FromBody] ChangeIncidentStatusRequest request, CancellationToken ct)
    {
        var result = await service.ChangeStatusAsync(id, request, CurrentUserId(), ct);
        if (result.HttpStatus is >= 200 and < 300 && result.Value is not null)
        {
            await security.NotifyAsync(result.Value, ct);
            if (result.Value.Status == nameof(IncidentStatus.Resolved))
                await ReopenRoadAtTransitAsync(id);
        }
        return FromService(result);
    }

    ///<summary> Requests the creation of a new incident report</summary>
    ///<param name="id"> id of relevant incident </param>
    ///<param name="request"> request </param>
    ///<param name="ct" token </param>
    [HttpPost("{id:guid}/report")]
    [Authorize(Roles = "emergency:Admin,emergency:Responder")]
    public async Task<IActionResult> Report(Guid id, [FromBody] FileAfterActionReportRequest request, CancellationToken ct)
    {
        var result = await service.FileReportAsync(id, request, CurrentUserId(), ct);
        if (result.HttpStatus is >= 200 and < 300)
            await ReopenRoadAtTransitAsync(id); // closed: make sure no road stays closed for it
        return FromService(result);
    }

    /// <summary>
    /// ES-FR-015: once an incident is resolved or closed, any road closure we sent Transit for it is
    /// resolved too (PATCH /road-closures/{id} with status "resolved"). Otherwise the closure would stay
    /// active at Transit after the incident's card (and its "Reopen road" button) leaves the console.
    /// Best-effort: the incident change has already been saved, so a Transit problem is only logged.
    /// </summary>
    private async Task ReopenRoadAtTransitAsync(Guid incidentId)
    {
        var open = await transit.FindActiveRoadClosuresAsync(incidentId.ToString());
        if (open is null)
        {
            logger.LogWarning("Could not check Transit for road closures on incident {IncidentId}; any closure stays until it expires.", incidentId);
            return;
        }
        foreach (var closureId in open)
        {
            if (await transit.UpdateRoadClosureAsync(closureId, TransitRoadClosureUpdate.Resolved()))
                logger.LogInformation("Road closure {ClosureId} for incident {IncidentId} resolved at Transit (incident finished).", closureId, incidentId);
            else
                logger.LogWarning("Transit did not resolve road closure {ClosureId} for incident {IncidentId}.", closureId, incidentId);
        }
    }
}