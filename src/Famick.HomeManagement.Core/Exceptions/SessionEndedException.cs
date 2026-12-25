namespace Famick.HomeManagement.Core.Exceptions;

/// <summary>
/// Thrown when a request acts for a sign-in session that has since been signed out, although its
/// access token has not yet expired.
/// </summary>
public class SessionEndedException : AuthenticationException
{
    public SessionEndedException() : base("This session has been signed out")
    {
    }
}
