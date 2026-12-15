using Famick.HomeManagement.Core.DTOs.Authentication;
using Famick.HomeManagement.Core.DTOs.Setup;

namespace Famick.HomeManagement.UI.Services;

/// <summary>
/// HTTP API client abstraction for communicating with the backend.
/// </summary>
public interface IApiClient
{
    /// <summary>
    /// Login with email and password.
    /// </summary>
    Task<ApiResult<LoginResponse>> LoginAsync(LoginRequest request);

    /// <summary>
    /// Attempts Home Assistant Ingress single sign-on: posts to the server's
    /// ha-ingress endpoint, which (only behind HA Ingress) authenticates via the
    /// Supervisor-injected headers and returns a normal session. On success the
    /// tokens are stored just like a password login. Returns a failure result
    /// (404 outside Ingress, 401 if not an Ingress-authenticated request) without
    /// throwing, so callers can silently fall back to the login page.
    /// </summary>
    Task<ApiResult<LoginResponse>> TryHaIngressSsoAsync();

    /// <summary>
    /// Refresh the access token using a refresh token.
    /// </summary>
    Task<ApiResult<RefreshTokenResponse>> RefreshTokenAsync(string refreshToken);

    /// <summary>
    /// Gets a new access token from the session cookie. Concurrent callers share one refresh.
    /// Returns whether there is a session.
    /// </summary>
    Task<bool> RefreshSessionAsync();

    /// <summary>
    /// Phase 2.5 — re-authenticate the currently logged-in user with their
    /// password to refresh <c>auth_time</c> on a newly issued access token.
    /// Used by the step-up reauth flow after a 403 <c>STEP_UP_REQUIRED</c>.
    /// Does NOT rotate the refresh token.
    /// </summary>
    Task<ApiResult<ReauthResponse>> ReauthAsync(string password);

    /// <summary>
    /// Logout and revoke the current refresh token.
    /// </summary>
    Task<ApiResult> LogoutAsync();

    /// <summary>
    /// Logout from all devices.
    /// </summary>
    Task<ApiResult> LogoutAllAsync();

    /// <summary>
    /// Register a new user account.
    /// </summary>
    Task<ApiResult<RegisterResponse>> RegisterAsync(RegisterRequest request);

    /// <summary>
    /// Request a password reset email.
    /// </summary>
    Task<ApiResult<ForgotPasswordResponse>> ForgotPasswordAsync(ForgotPasswordRequest request);

    /// <summary>
    /// Validate a password reset token.
    /// </summary>
    Task<ApiResult<ValidateResetTokenResponse>> ValidateResetTokenAsync(string token);

    /// <summary>
    /// Reset password using a valid token.
    /// </summary>
    Task<ApiResult<ResetPasswordResponse>> ResetPasswordAsync(ResetPasswordRequest request);

    /// <summary>
    /// Check if initial setup is required.
    /// </summary>
    Task<ApiResult<SetupStatusResponse>> GetSetupStatusAsync();

    /// <summary>
    /// Send a GET request to the specified endpoint.
    /// </summary>
    Task<ApiResult<T>> GetAsync<T>(string endpoint);

    /// <summary>
    /// Send a GET request without expecting a response body.
    /// </summary>
    Task<ApiResult> GetAsync(string endpoint);

    /// <summary>
    /// Send a POST request with a body to the specified endpoint.
    /// </summary>
    Task<ApiResult<TResponse>> PostAsync<TRequest, TResponse>(string endpoint, TRequest request);

    /// <summary>
    /// POSTs <paramref name="request"/> and returns the response body as bytes, for endpoints that
    /// answer with a file (label sheets). Goes through the same sign-in handling as other calls.
    /// </summary>
    Task<ApiResult<byte[]>> PostForFileAsync<TRequest>(string endpoint, TRequest request);

    /// <summary>
    /// GETs a file, with the name the server gave it, for endpoints that answer with a download
    /// (the contacts' address export). Goes through the same sign-in handling as other calls.
    /// </summary>
    Task<ApiResult<DownloadedFile>> GetForFileAsync(string endpoint);

    /// <summary>
    /// Send a POST request without expecting a response body.
    /// </summary>
    Task<ApiResult> PostAsync<TRequest>(string endpoint, TRequest request);

    /// <summary>
    /// Send a PUT request with a body to the specified endpoint.
    /// </summary>
    Task<ApiResult<TResponse>> PutAsync<TRequest, TResponse>(string endpoint, TRequest request);

    /// <summary>
    /// Send a PUT request without expecting a response body.
    /// </summary>
    Task<ApiResult> PutAsync<TRequest>(string endpoint, TRequest request);

    /// <summary>
    /// Send a POST request without a body to the specified endpoint.
    /// </summary>
    Task<ApiResult> PostAsync(string endpoint);

    /// <summary>
    /// Send a DELETE request to the specified endpoint.
    /// </summary>
    Task<ApiResult> DeleteAsync(string endpoint);

    /// <summary>
    /// Send a DELETE request that answers with a body.
    /// A 204 comes back as a success carrying no <c>Data</c> — see <see cref="ApiResult{T}.NoContent"/>.
    /// </summary>
    Task<ApiResult<TResponse>> DeleteAsync<TResponse>(string endpoint);

    /// <summary>
    /// Send a PUT request without a body to the specified endpoint.
    /// </summary>
    Task<ApiResult> PutAsync(string endpoint);

    /// <summary>
    /// Send a POST request with multipart form data (for file uploads).
    /// </summary>
    Task<ApiResult<TResponse>> PostMultipartAsync<TResponse>(string endpoint, MultipartFormDataContent content);
}

/// <summary>
/// A file the server sent, and the name it suggested in <c>Content-Disposition</c>, if any.
/// </summary>
public record DownloadedFile(byte[] Content, string? FileName);

/// <summary>
/// Result wrapper for API calls.
/// </summary>
public class ApiResult
{
    public bool IsSuccess { get; set; }
    public string? ErrorMessage { get; set; }
    public int StatusCode { get; set; }

    /// <summary>
    /// Machine-readable error code from the server (e.g., SUBSCRIPTION_TIER_INSUFFICIENT, SUBSCRIPTION_EXPIRED).
    /// </summary>
    public string? ErrorCode { get; set; }

    /// <summary>
    /// The parsed error response, for callers that need more than the message and code.
    /// </summary>
    public System.Text.Json.JsonElement? ErrorBody { get; set; }

    /// <summary>
    /// Whether this error is a subscription tier enforcement error (403 with subscription code).
    /// </summary>
    public bool IsSubscriptionError => ErrorCode is "SUBSCRIPTION_TIER_INSUFFICIENT" or "SUBSCRIPTION_EXPIRED";

    public static ApiResult Success() => new() { IsSuccess = true, StatusCode = 200 };
    public static ApiResult Failure(string message, int statusCode = 400) => new() { IsSuccess = false, ErrorMessage = message, StatusCode = statusCode };
    public static ApiResult FailureWithCode(string message, string code, int statusCode = 400)
        => new() { IsSuccess = false, ErrorMessage = message, ErrorCode = code, StatusCode = statusCode };
}

/// <summary>
/// Result wrapper for API calls with data.
/// </summary>
public class ApiResult<T> : ApiResult
{
    public T? Data { get; set; }

    public static ApiResult<T> Success(T data) => new() { IsSuccess = true, Data = data, StatusCode = 200 };

    /// <summary>
    /// A successful response that deliberately carries no body (204). Distinct from a failure:
    /// endpoints that answer 204 to mean "this no longer exists" need callers to see success with
    /// a null <see cref="Data"/>, not an error.
    /// </summary>
    public static ApiResult<T> NoContent() => new() { IsSuccess = true, Data = default, StatusCode = 204 };
    public new static ApiResult<T> Failure(string message, int statusCode = 400) => new() { IsSuccess = false, ErrorMessage = message, StatusCode = statusCode };
    public new static ApiResult<T> FailureWithCode(string message, string code, int statusCode = 400)
        => new() { IsSuccess = false, ErrorMessage = message, ErrorCode = code, StatusCode = statusCode };
}
