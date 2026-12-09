using System.ComponentModel.DataAnnotations;

// Matthew Romano - December 3rd, 2026 - HR Staffing Enums

namespace MyApplication.Api.Dtos;

// Emergency-specific classifications. Their HR role titles must be confirmed with HR.
public enum EmergencyProfession
{
    Firefighter,
    Paramedic
}

public enum EmergencyMobility
{
    Driving,
    Walking
}

// HR's documented employment types; do not confuse these with emergency roles.
public enum HrEmploymentType
{
    FullTime,
    PartTime,
    Contract,
    Seasonal
}

// Input accepted by the Emergency Services API. No financial/medical data is held here.
public sealed class HrOnboardStaffRequest
{
    [Required, MaxLength(100)] public string? FirstName { get; set; }
    [Required, MaxLength(100)] public string? LastName { get; set; }
    [EmailAddress, Required] public string? Email { get; set; }
    [Required] public DateOnly? DateOfBirth { get; set; }
    [Required] public DateOnly? HireDate { get; set; }
    [Required] public HrEmploymentType? EmploymentType { get; set; }
    [Required] public string? HomeDepartmentCode { get; set; }
    [Range(1, int.MaxValue)] public int ServiceId { get; set; }
    [Required] public EmergencyProfession? Profession { get; set; }
    [Required] public EmergencyMobility? Mobility { get; set; }

    public string? PreferredName { get; set; }
    public string? Phone { get; set; }
    public string? CitizenId { get; set; }
}

// The response confirms HR created the employee and issued its authoritative staff number.
public sealed record HrOnboardStaffResponse(
    string StaffNumber,
    string RoleTitle,
    EmergencyProfession Profession,
    EmergencyMobility Mobility);
