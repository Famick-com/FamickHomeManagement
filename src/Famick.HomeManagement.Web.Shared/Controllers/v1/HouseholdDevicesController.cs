using Famick.HomeManagement.Core.DTOs.Devices;
using Famick.HomeManagement.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Famick.HomeManagement.Web.Shared.Controllers.v1;

/// <summary>
/// The devices signed in to the household through the device-code flow, such as a TV dashboard.
/// </summary>
[ApiController]
[Route("api/v1/devices")]
[Authorize]
public class HouseholdDevicesController : ApiControllerBase
{
    private readonly IHouseholdDeviceService _devices;

    public HouseholdDevicesController(
        IHouseholdDeviceService devices,
        ITenantProvider tenantProvider,
        ILogger<HouseholdDevicesController> logger)
        : base(tenantProvider, logger)
    {
        _devices = devices;
    }

    /// <summary>
    /// Lists the household's devices, most recently approved first
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<HouseholdDeviceDto>), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        return ApiResponse(await _devices.ListAsync(cancellationToken));
    }

    /// <summary>
    /// Renames a device
    /// </summary>
    [HttpPut("{id}")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(typeof(HouseholdDeviceDto), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Rename(
        Guid id,
        [FromBody] RenameHouseholdDeviceRequest request,
        CancellationToken cancellationToken)
    {
        HouseholdDeviceDto? device;
        try
        {
            device = await _devices.RenameAsync(id, request.Name, cancellationToken);
        }
        catch (ArgumentException)
        {
            // Blank, or nothing left once control characters are removed
            return ValidationErrorResponse(new() { [nameof(request.Name)] = ["A device needs a name."] });
        }

        return device is null ? NotFoundResponse("Device not found") : ApiResponse(device);
    }

    /// <summary>
    /// Revokes a device. Its next request is refused, and it has to be signed in again
    /// </summary>
    [HttpDelete("{id}")]
    [Authorize(Policy = "RequireEditor")]
    [ProducesResponseType(204)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
    {
        return await _devices.RevokeAsync(id, cancellationToken)
            ? EmptyApiResponse()
            : NotFoundResponse("Device not found");
    }
}
