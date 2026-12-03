using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MyApplication.Api.Clients;
using MyApplication.Api.Dtos;
using MyApplication.Api.Integration;
using MyApplication.Api.Models;

// Matthew Romano - Dec 6th, 2026 - HR Staffing Controller

namespace MyApplication.Api.Controllers;

// New, contract-verified HR onboarding endpoints. Existing StaffController is unchanged.
[ApiController]
[Route("api/emergency/v1/staff")]
[Authorize(Roles = "emergency:Admin,emergency:Dispatcher,emergency:Viewer")]
public sealed class HrOnboardingController(HrOnboardingClient hr) : ControllerBase
{
    /// <summary>Discover real HR department codes before onboarding staff.</summary>
    [HttpGet("hr-departments")]
    public async Task<IActionResult> Departments(CancellationToken ct)
    {
        try { return Ok(await hr.GetDepartmentsAsync(ct)); }
        catch (ExternalServiceException ex) { return Fail(ex); }
    }

    /// <summary>Discover valid HR service identifiers under a department.</summary>
    [HttpGet("hr-departments/{code}/services")]
    public async Task<IActionResult> Services(string code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return BadRequest(new ErrorResponse(
            "missing_department", "Department code is required.", HttpContext.TraceIdentifier));
        try { return Ok(await hr.GetServicesAsync(code, ct)); }
        catch (ExternalServiceException ex) { return Fail(ex); }
    }

    /// <summary>
    /// Admin-only: request HR to onboard one employee with a confirmed role title.
    /// The HR service saves the employee and returns its staff number.
    /// </summary>
    [HttpPost("onboard")]
    [Authorize(Roles = "emergency:Admin")]
    [ProducesResponseType(typeof(HrOnboardStaffResponse), StatusCodes.Status201Created)]
    public async Task<IActionResult> Onboard([FromBody] HrOnboardStaffRequest input, CancellationToken ct)
    {
        if (!input.DateOfBirth.HasValue || !input.HireDate.HasValue ||
            input.HireDate <= input.DateOfBirth)
            return BadRequest(new ErrorResponse("invalid_dates",
                "Valid birth and hire dates are required.", HttpContext.TraceIdentifier));

        try
        {
            var created = await hr.OnboardAsync(input, ct);
            return StatusCode(StatusCodes.Status201Created, created);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ErrorResponse("invalid_staff_request", ex.Message,
                HttpContext.TraceIdentifier));
        }
        catch (ExternalServiceException ex) { return Fail(ex); }
    }

    private ObjectResult Fail(ExternalServiceException ex) => StatusCode(ex.HttpStatus,
        new ErrorResponse("hr_integration_error", ex.Message,
            Activity.Current?.Id ?? HttpContext.TraceIdentifier));
}
