using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using MyApplication.Api.Dtos;

namespace MyApplication.Api.Integration;

/// <summary>
/// Sends incident status changes to Security's original 911 call.
/// Notifications are best-effort after the incident DB write: failures are logged, not treated
/// as failures of the original dispatch. Durable delivery would require an outbox/retry job.
/// </summary>
public sealed class SecurityCallStatusClient(HttpClient http, IConfiguration config,
    ILogger<SecurityCallStatusClient> logger)
{
    public async Task NotifyAsync(IncidentDetailDto incident, CancellationToken ct)
    {
        if (incident.SourceCallId is not Guid sourceCallId) return;

        // Only these values were confirmed in Security's status contract.
        var notes = incident.Status switch
        {
            "Dispatched" => "Emergency responders have been dispatched.",
            "OnScene" => "Emergency responders are on scene.",
            "Resolved" => "The emergency incident has been resolved.",
            _ => null
        };
        if (notes is null) return;

        if (http.BaseAddress is null)
        {
            logger.LogWarning("Security status update skipped for {IncidentId}: Services:SecurityBaseUrl is not configured.", incident.Id);
            return;
        }

        var key = config["Security:Outbound:SigningKey"];
        if (string.IsNullOrWhiteSpace(key)) key = config["Security:Jwt:SharedSecret"];
        if (string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) < 32)
        {
            logger.LogWarning("Security status update skipped for {IncidentId}: Security outbound signing key missing or too short.", incident.Id);
            return;
        }

        // Security said it accepts HS256 with the team's shared secret. Issuer/audience need
        // to be supplied when their verifier requires them; do not guess production values.
        var issuer = config["Security:Outbound:Issuer"];
        var audience = config["Security:Outbound:Audience"];
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            issuer: string.IsNullOrWhiteSpace(issuer) ? null : issuer,
            audience: string.IsNullOrWhiteSpace(audience) ? null : audience,
            claims: [new Claim("service", "emergency")],
            notBefore: now,
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));

        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Put,
                $"api/security/v1/calls/{sourceCallId:D}/status");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                new JwtSecurityTokenHandler().WriteToken(token));
            message.Content = JsonContent.Create(new
            {
                status = incident.Status,
                externalReferenceId = incident.Id.ToString("D"),
                notes
            });
            using var response = await http.SendAsync(message, ct);
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("Security rejected status {Status} for incident {IncidentId}: HTTP {HttpStatus}.",
                    incident.Status, incident.Id, (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Timed out updating Security call {CallId} for incident {IncidentId}.", sourceCallId, incident.Id);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Cannot reach Security to update call {CallId} for incident {IncidentId}.", sourceCallId, incident.Id);
        }
    }
}
