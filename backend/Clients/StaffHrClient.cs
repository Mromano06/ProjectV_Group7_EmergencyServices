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
    /// Gets staff counts based on position (asks staff gateway route)
    /// </summary>
    /// <param name="ct">token</param>
    /// <returns>json results body</returns>
    /// <exception cref="ExternalServiceException"></exception>
    public async Task<IReadOnlyList<ProfessionCount>> GetCountsAsync(CancellationToken ct)
    {
        using var request = await NewRequestAsync(HttpMethod.Get, "api/hr/v1/staff?department=emergency", ct);
        var root = await SendJsonAsync(request, ct);
        // Contract adapter assumption: HR returns [{"profession":"Paramedic", ...}, ...]
        // or {"staff":[...]}. Adapt only this method once HR confirms its payload.
        JsonElement rows = root;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("staff", out var staff)) rows = staff;
        if (rows.ValueKind != JsonValueKind.Array)
            throw new ExternalServiceException("Unexpected HR staff response schema.", 502);
        return rows.EnumerateArray()
            .Select(e => e.TryGetProperty("profession", out var p) ? p.GetString() : null)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .GroupBy(p => p!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProfessionCount(g.Key, g.Count()))
            .OrderBy(x => x.Profession).ToList();
    }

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