namespace Famick.HomeManagement.Web.Shared.Authentication;

/// <summary>
/// Lets a household device credential call this endpoint. Devices are refused everywhere else,
/// so an endpoint stays closed to them until someone adds this deliberately.
/// </summary>
/// <remarks>
/// It only lifts the device gate. The endpoint's own <c>[Authorize]</c> rules, and the
/// household's subscription, still apply.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
public sealed class AllowHouseholdDeviceAttribute : Attribute
{
}
