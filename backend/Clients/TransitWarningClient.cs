using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MyApplication.Api.Integration;
using MyApplication.Api.Models;
using MyApplication.Api.Dtos;

namespace MyApplication.Api.Clients;

/// <summary>
/// Talks to the Public Transport service: road-restricting incidents (ES-FR-015) and weather notices.
/// </summary>
public interface ITransitWarningClient
{
    /// <summary>Returns true if Transit accepted the notice (any 2xx response).</summary>
    Task<bool> SendWarningNoticeAsync(TransitWarningNotice notice);

    /// <summary>
    /// ES-FR-015 / SH-C13 / PT-FR-019: creates a new road closure for one of our incidents
    /// (POST /api/transport/v1/road-closures). Returns the numeric id Transit gave it (0 if Transit
    /// accepted it but sent no id back), or null if Transit refused it or couldn't be reached.
    /// </summary>
    Task<long?> CreateRoadClosureAsync(TransitRoadClosure closure);

    /// <summary>
    /// ES-FR-015: changes or resolves an existing closure by Transit's id
    /// (PATCH /api/transport/v1/road-closures/{id}). True if Transit accepted it.
    /// </summary>
    Task<bool> UpdateRoadClosureAsync(long closureId, TransitRoadClosureUpdate update);

    /// <summary>
    /// ES-FR-015: Transit's ids of our still-active closures for one incident, found with the public
    /// GET /road-closures?source_service=emergency&amp;status=active and matched on external_reference
    /// (our incident ID). Usually zero or one. Null if Transit couldn't be asked.
    /// </summary>
    Task<IReadOnlyList<long>?> FindActiveRoadClosuresAsync(string incidentId);
}

/// <summary>
/// Sends notices to Public Transport the same way our other integrations work:
///   - through the API gateway (SH-A03), or Transit's own URL until the gateway exists
///   - with the Bearer token from our Registration login (SH-S07). Transit's Integration Guide requires it
///     on POST /road-closures (no cookie or CSRF token). If we can't get a token the call still goes out
///     without one and Transit's 401 is logged, rather than not sending at all.
///
/// It never throws: if Transit or its URL isn't available it logs why and
/// returns false, so our own work still succeeds when Transit is down (SH-A07).
/// </summary>
public class TransitWarningClient : ITransitWarningClient
{
    /// <summary>
    /// Weather notices (team board extra, not a requirement). Transit's Swagger (Nov 25) has NO weather
    /// endpoint, so these are refused until Transit adds one. The weather requirement is the other way
    /// round: Transit reads GET /api/emergency/v1/weather-warnings?active=true from us (SH-C12, ES-FR-022).
    /// </summary>
    public const string DefaultPath = "api/transit/v1/disruptions/weather-notices";

    /// <summary>
    /// Road closures from our incidents: Transit's updated Swagger (Nov 26), PT-FR-019.
    /// Replaces the earlier api/transport/v1/integrations/emergency/incidents endpoint.
    /// Can be changed with "Services:TransitRoadClosurePath".
    /// </summary>
    public const string DefaultRoadClosurePath = "api/transport/v1/road-closures";

    private readonly HttpClient _http;
    private readonly IServiceTokenProvider _tokens;
    private readonly IConfiguration _config;
    private readonly ILogger<TransitWarningClient> _logger;

    public TransitWarningClient(
        HttpClient http,
        IServiceTokenProvider tokens,
        IConfiguration config,
        ILogger<TransitWarningClient> logger)
    {
        _http = http;
        _tokens = tokens;
        _config = config;
        _logger = logger;
    }

    ///<summary>sends warning notice to transit client and gets response </summary>
    public async Task<bool> SendWarningNoticeAsync(TransitWarningNotice notice) =>
        (await SendAsync(HttpMethod.Post, PathOr("Services:TransitWarningPath", DefaultPath), notice,
            $"warning {notice.WarningId}")).Ok;

    private string ClosuresPath => PathOr("Services:TransitRoadClosurePath", DefaultRoadClosurePath).TrimEnd('/');

    /// <summary>creates a road closure at transit and returns its id (ES-FR-015, PT-FR-019)</summary>
    public async Task<long?> CreateRoadClosureAsync(TransitRoadClosure closure)
    {
        var (ok, reply) = await SendAsync(HttpMethod.Post, ClosuresPath, closure,
            $"road closure for incident {closure.ExternalId}");
        if (!ok) return null;

        var id = ReadId(reply);
        if (id is null)
            _logger.LogWarning("Transit created the road closure for incident {Incident} but sent no id back.", closure.ExternalId);
        else
            _logger.LogInformation("Transit created road closure {ClosureId} for incident {Incident}.", id, closure.ExternalId);
        return id ?? 0;
    }

    /// <summary>changes or resolves a road closure at transit by its id (ES-FR-015)</summary>
    public async Task<bool> UpdateRoadClosureAsync(long closureId, TransitRoadClosureUpdate update) =>
        (await SendAsync(HttpMethod.Patch, $"{ClosuresPath}/{closureId}", update,
            $"road closure {closureId} ({update.Status ?? "update"})")).Ok;

    /// <summary>finds transit's ids for our active closures on one incident (public GET, no token)</summary>
    public async Task<IReadOnlyList<long>?> FindActiveRoadClosuresAsync(string incidentId)
    {
        if (_http.BaseAddress is null)
        {
            _logger.LogWarning("Transit/gateway URL not configured – can't look up road closures.");
            return null;
        }

        var path = $"{ClosuresPath}?source_service={TransitRoadClosure.Source}&status=active";
        try
        {
            using var response = await _http.GetAsync(path);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Transit refused the road-closure lookup: HTTP {Status}", (int)response.StatusCode);
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var rows = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
                : doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("items", out var items) ? items
                : default;
            var ids = new List<long>();
            if (rows.ValueKind != JsonValueKind.Array) return ids;

            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var reference = Text(row, "external_reference") ?? Text(row, "external_id");
                var status = Text(row, "status");
                if (!string.Equals(reference, incidentId, StringComparison.OrdinalIgnoreCase)) continue;
                if (status is not null && !string.Equals(status, "active", StringComparison.OrdinalIgnoreCase)) continue;
                if (ReadId(row) is { } id) ids.Add(id);
            }
            return ids;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Could not look up road closures at Transit");
            return null;
        }
    }

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Transit's numeric "id" from a closure (as a number or a numeric string).</summary>
    private static long? ReadId(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id)) return null;
        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var n)) return n;
        if (id.ValueKind == JsonValueKind.String &&
            long.TryParse(id.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }

    private static long? ReadId(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ReadId(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string PathOr(string key, string fallback)
    {
        var path = _config[key];
        return string.IsNullOrWhiteSpace(path) ? fallback : path;
    }

    /// <summary>Sends body to Transit; Ok is true on any 2xx, and Reply is Transit's response text.</summary>
    private async Task<(bool Ok, string? Reply)> SendAsync<T>(HttpMethod method, string path, T body, string what)
    {
        // The address comes from "Services:TransitBaseUrl" or "Services:GatewayBaseUrl" (set in Program.cs).
        if (_http.BaseAddress is null)
        {
            _logger.LogWarning("Transit/gateway URL not configured – {What} was not sent to Public Transport.", what);
            return (false, null);
        }

        string? token = null;
        try
        {
            token = await _tokens.GetTokenAsync(CancellationToken.None);
        }
        catch (ExternalServiceException ex)
        {
            _logger.LogWarning("No service-account token ({Reason}) – sending {What} without one; Transit will likely answer 401.", ex.Message, what);
        }

        using var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(body)
        };
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        try
        {
            using var response = await _http.SendAsync(request);
            var reason = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
            {
                return (true, reason);
            }

            if (reason.Length > 300) reason = reason[..300];
            // 401: token missing, invalid or expired. 403: the Registration account lacks a role Transit allows.
            // 400: a bad field value or timestamp, or a JSON field Transit doesn't know (they reject unknown fields).
            _logger.LogWarning("Transit rejected {What}: HTTP {Status} {Reason}", what, (int)response.StatusCode, reason);
            return (false, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // TaskCanceledException = the 5 second timeout ran out (SH-A07).
            _logger.LogWarning(ex, "Could not reach Transit for {What}", what);
            return (false, null);
        }
    }
}