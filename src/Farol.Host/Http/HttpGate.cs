using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Farol.Host.Http;

/// <summary>
/// The checks every request passes before anything else sees it, in this order (spec 006, AC-144): the <c>Host</c>, against
/// DNS rebinding; no <c>Origin</c>, which browsers send and MCP clients do not; the token.
/// </summary>
internal sealed class HttpGate(string token, int port)
{
    private const string Scheme = "Bearer ";
    private readonly byte[] _token = Hash(token);

    private readonly HashSet<string> _hosts = new(
        new[] { "localhost", "127.0.0.1", "[::1]" }.SelectMany(h => port == 80 ? [h, $"{h}:80"] : new[] { $"{h}:{port}" }),
        StringComparer.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (Refusal(context.Request) is not var (status, reason))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = status;
        if (status == StatusCodes.Status401Unauthorized)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }

        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(reason, context.RequestAborted);
    }

    private (int Status, string Reason)? Refusal(HttpRequest request)
    {
        if (request.Headers.Host is not [{ } host] || !_hosts.Contains(host))
        {
            return (StatusCodes.Status403Forbidden, "Farol answers only requests to its own loopback address and port.");
        }

        if (request.Headers.ContainsKey("Origin"))
        {
            return (StatusCodes.Status403Forbidden, "Farol does not answer browsers: requests with an Origin are refused.");
        }

        return request.Headers.Authorization is [{ } authorization]
            && authorization.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            && CryptographicOperations.FixedTimeEquals(Hash(authorization[Scheme.Length..].Trim()), _token)
                ? null
                : (StatusCodes.Status401Unauthorized, "Farol needs its token in the Authorization: Bearer header.");
    }

    /// <summary>Hashed, so that the comparison tells nothing about the token's length either.</summary>
    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
