using Famick.HomeManagement.Core.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Famick.HomeManagement.Web.Shared.OAuth;

/// <summary>
/// Answers 404 while the host doesn't run the OAuth server, ahead of the other filters, so nobody is
/// asked to confirm their sign-in for something that is off.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class RequireOAuthServerAttribute : Attribute, IAuthorizationFilter, IOrderedFilter
{
    public int Order => -1;

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (context.HttpContext.RequestServices.GetService<IOAuthConsentService>() is null)
        {
            context.Result = new NotFoundResult();
        }
    }
}
