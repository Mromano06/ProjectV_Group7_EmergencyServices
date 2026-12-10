using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MyApplication.Api.Dtos;
using MyApplication.Api.Integration;

namespace MyApplication.Api.Clients;

/// <summary>
/// ES-FR-026 / SH-C10/11. Never reads an HR database.
/// Hire requests use HR's real API (their Postman collection, Dec 2026): POST /requisitions with an
/// Idempotency-Key header. HR's routes sit at the root of Services:HrBaseUrl, with no "api/hr/v1" prefix.
/// </summary>
public sealed class StaffHrClient(HttpClient http, IServiceTokenProvider tokens, IConfiguration config,
    IHostEnvironment environment)
{
    /// <summary>HR's department code for us.</summary>
    public const string EmsDepartmentCode = "EMS";

    /// <summary>HR's job titles for our professions; override with Hr:RequisitionRoleTitles:{Profession}.</summary>
    private static readonly Dictionary<string, string> DefaultRoleTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Paramedic"] = "Primary Care Paramedic",
        ["Firefighter"] = "Firefighter",
    };

    /// <summary>
    /// SH-C11 / ES-FR-026: our staff counts by profession, read live from HR's GET /rosters/headcount.
    /// HR returns one row per service ({ serviceId, serviceName, departmentCode, active, onDuty });
    /// we keep the EMS rows and name each by profession. Nothing is stored on our side.
    /// </summary>
    /// <param name="ct">token</param>
    /// <returns>one entry per EMS service, e.g. Paramedic 9 active / 0 on duty</returns>
    /// <exception cref="ExternalServiceException"></exception>
    public async Task<IReadOnlyList<ProfessionCount>> GetCountsAsync(CancellationToken ct)
    {
        using var request = await NewRequestAsync(HttpMethod.Get, "rosters/headcount", ct);
        var root = await SendJsonAsync(request, ct);
        if (root.ValueKind != JsonValueKind.Array)
            throw new ExternalServiceException("Unexpected HR headcount response.", 502);

        var counts = new List<ProfessionCount>();
        foreach (var row in root.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            if (!string.Equals(Text(row, "departmentCode"), EmsDepartmentCode, StringComparison.OrdinalIgnoreCase)) continue;
            counts.Add(new ProfessionCount(
                ProfessionFor(Number(row, "serviceId"), Text(row, "serviceName")),
                Number(row, "active") ?? 0,
                Number(row, "onDuty") ?? 0));
        }
        return counts.OrderBy(c => c.Profession).ToList();
    }

    /// <summary>Our name for an HR service: by the configured service id first, then by its name.</summary>
    private string ProfessionFor(int? serviceId, string? serviceName)
    {
        if (serviceId is int id)
            foreach (var profession in new[] { "Paramedic", "Firefighter", "Dispatcher" })
                if (config.GetValue<int?>($"Hr:ServiceIds:{profession}") == id) return profession;

        var name = serviceName ?? "";
        if (name.Contains("Paramedic", StringComparison.OrdinalIgnoreCase)) return "Paramedic";
        if (name.Contains("Fire", StringComparison.OrdinalIgnoreCase)) return "Firefighter";
        if (name.Contains("Dispatch", StringComparison.OrdinalIgnoreCase)) return "Dispatcher";
        return string.IsNullOrWhiteSpace(name) ? $"HR service {serviceId}" : name;
    }

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Number(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    /// <summary>
    /// Handles getting an exisiting request from the staffing client
    /// </summary>
    /// <param name="body">request body</param>
    /// <param name="ct">token</param>
    /// <returns>json results body</returns>
    public async Task<JsonElement> SubmitRequestAsync(StaffChangeRequest body, CancellationToken ct)
    {
        // HR raises a termination by its own staff number (STF-0000000), which we don't store.
        if (!body.Action.Equals("Hire", StringComparison.OrdinalIgnoreCase))
            throw new ExternalServiceException(
                "HR terminations need the employee's HR staff number (STF-…); raise them in HR's system.", 422);

        var roleTitle = config[$"Hr:RequisitionRoleTitles:{body.Profession}"];
        if (string.IsNullOrWhiteSpace(roleTitle) && !DefaultRoleTitles.TryGetValue(body.Profession, out roleTitle))
            roleTitle = body.Profession;

        using var request = await NewRequestAsync(HttpMethod.Post, "requisitions", ct);
        // HR refuses a requisition without this header (400); a fresh key per request means a new requisition.
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Content = JsonContent.Create(new
        {
            type = "Hire",
            departmentCode = EmsDepartmentCode,
            roleTitle,
            positions = 1,
            reasonCode = "VACANCY",
        });
        return await SendJsonAsync(request, ct);
    }

    /// <summary>
    ///  Handles creating a new request to the staff client
    /// </summary>
    /// <param name="method">http method</param>
    /// <param name="path">http path</param>
    /// <param name="ct">token</param>
    /// <returns>proper useable request</returns>
    /// <exception cref="ExternalServiceException"></exception>
    private async Task<HttpRequestMessage> NewRequestAsync(HttpMethod method, string path, CancellationToken ct)
    {
        if (http.BaseAddress is null)
            throw new ExternalServiceException("HR's URL is not configured (Services:HrBaseUrl).");
        var request = new HttpRequestMessage(method, path);

        // Same rules as HrOnboardingClient: HR uses Entra ID tokens; for local demos HR also accepts
        // requests with no token, which we only do when we run in Development and it's switched on.
        var entraToken = config["Hr:EntraAccessToken"];
        if (!string.IsNullOrWhiteSpace(entraToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", entraToken);
        else if (!(environment.IsDevelopment() && config.GetValue<bool>("Hr:AllowAnonymousInDevelopment")))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetTokenAsync(ct));
        return request;
    }

    /// <summary>
    ///  Sends the actual JSON request to given route. returns response
    /// </summary>
    /// <param name="request">http request</param>
    /// <param name="ct">token</param>
    /// <returns>json response</returns>
    /// <exception cref="ExternalServiceException"></exception>
    private async Task<JsonElement> SendJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new ExternalServiceException($"HR service returned HTTP {(int)response.StatusCode}.", 502);
            if (response.Content.Headers.ContentLength == 0) return JsonDocument.Parse("{}").RootElement.Clone();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return json.RootElement.Clone();
        }
        catch (HttpRequestException ex) { throw new ExternalServiceException($"HR service connection failed: {ex.GetType().Name}."); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        { throw new ExternalServiceException("HR service request timed out.", 504); }
    }
}