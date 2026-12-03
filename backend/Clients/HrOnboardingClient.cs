using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyApplication.Api.Dtos;
using MyApplication.Api.Integration;

// Matthew Romano - Dec 6th, 2026 - HR Staffing Client

namespace MyApplication.Api.Clients;

/// <summary>
/// Direct integration with the Staff/HR team's deployed OpenAPI v1 contract.
/// HR owns employee records; this client never reads HR's database.
/// Kept separate from the older StaffHrClient until its legacy routes are migrated.
/// </summary>
public sealed class HrOnboardingClient(HttpClient http, IConfiguration config)
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    // Sets up json format for saving staff record
    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    // Async funtions to handle staffing departures/onboarding
    public async Task<JsonElement> GetDepartmentsAsync(CancellationToken ct)
        => await SendAsync(HttpMethod.Get, "departments", null, ct);

    public async Task<JsonElement> GetServicesAsync(string departmentCode, CancellationToken ct)
        => await SendAsync(HttpMethod.Get,
            $"departments/{Uri.EscapeDataString(departmentCode)}/services", null, ct);

    public async Task<HrOnboardStaffResponse> OnboardAsync(HrOnboardStaffRequest input, CancellationToken ct)
    {
        if (!input.Profession.HasValue || !input.Mobility.HasValue ||
            !Enum.IsDefined(input.Profession.Value) || !Enum.IsDefined(input.Mobility.Value))
            throw new ArgumentException("Select a valid profession and movement type.");

        if (!input.EmploymentType.HasValue || !Enum.IsDefined(input.EmploymentType.Value))
            throw new ArgumentException("Select a valid employment type.");

        // Do not invent titles such as 'Firefighter - Driving'.
        // HR must agree to the exact titles and the HR serviceId must be discovered first.
        var roleKey = $"{input.Profession.Value}{input.Mobility.Value}";
        var roleTitle = config[$"Hr:RoleTitles:{roleKey}"];
        if (string.IsNullOrWhiteSpace(roleTitle))
            throw new ExternalServiceException(
                $"HR role title mapping for {roleKey} has not been configured.", 503);

        var body = new
        {
            firstName = input.FirstName,
            lastName = input.LastName,
            preferredName = input.PreferredName,
            email = input.Email,
            dateOfBirth = input.DateOfBirth,
            phone = input.Phone,
            citizenId = input.CitizenId,
            hireDate = input.HireDate,
            employmentType = input.EmploymentType,
            homeDepartmentCode = input.HomeDepartmentCode,
            initialAssignment = new
            {
                serviceId = input.ServiceId,
                roleTitle
            }
        };

        var profile = await SendAsync(HttpMethod.Post, "staff", body, ct);
        if (!profile.TryGetProperty("staffNumber", out var number) ||
            string.IsNullOrWhiteSpace(number.GetString()))
        {
            // HR might already have created the employee. Do not retry POST blindly.
            throw new ExternalServiceException(
                "HR created an unexpected response without staffNumber; reconcile by email before retrying.", 502);
        }

        return new HrOnboardStaffResponse(number.GetString()!, roleTitle,
            input.Profession.Value, input.Mobility.Value);
    }

    private async Task<JsonElement> SendAsync(
        HttpMethod method, string path, object? payload, CancellationToken ct)
    {
        if (http.BaseAddress is null)
            throw new ExternalServiceException("Services:HrBaseUrl is not configured.", 503);

        // The HR OpenAPI requires Entra ID tokens. Our Registration token is NOT
        // assumed to be valid for that API. This temporary secret must be replaced
        // by Entra token acquisition before production deployment.
        var token = config["Hr:EntraAccessToken"];
        if (string.IsNullOrWhiteSpace(token))
            throw new ExternalServiceException(
                "HR Entra bearer token is not configured (Hr:EntraAccessToken).", 503);

        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (payload != null)
            request.Content = JsonContent.Create(payload, options: JsonOptions);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                // Keep expected HR validation/conflict statuses, but avoid exposing
                // upstream internal details or logging employee PII.
                var code = status is 400 or 401 or 403 or 404 or 409 or 422 ? status : 502;
                throw new ExternalServiceException(
                    $"HR service returned HTTP {status}. Check HR's response/contract and credentials.", code);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return json.RootElement.Clone();
        }
        catch (HttpRequestException)
        {
            throw new ExternalServiceException("HR service connection failed.", 503);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ExternalServiceException("HR service request timed out.", 504);
        }
        catch (JsonException)
        {
            throw new ExternalServiceException("HR returned invalid JSON; do not retry a POST blindly.", 502);
        }
    }
}
