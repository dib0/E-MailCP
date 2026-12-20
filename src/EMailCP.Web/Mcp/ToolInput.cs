using System.Security.Claims;
using EMailCP.Core.Mail;
using ModelContextProtocol;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace EMailCP.Web.Mcp;

/// <summary>What all tools need to translate between MCP and the core services.</summary>
internal static class ToolInput
{
    public static Guid UserId(ClaimsPrincipal user) =>
        Guid.TryParse(user.GetClaim(Claims.Subject), out var id) ? id : throw new McpException("Not signed in.");

    public static Guid ParseId(string value, string name) =>
        Guid.TryParse(value, out var id) ? id : throw new McpException($"{name} is not a valid id.");

    public static string? OrNull(string value) => value.Length == 0 ? null : value;

    /// <summary>The model gets to see why a request is refused. Other errors stay hidden and end up in the log.</summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (RuleException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    public static async Task<string> ClientNameAsync(
        IOpenIddictApplicationManager applications, ClaimsPrincipal user, CancellationToken ct)
    {
        var clientId = user.GetClaim(Claims.ClientId);
        var application = string.IsNullOrEmpty(clientId) ? null : await applications.FindByClientIdAsync(clientId, ct);
        return application is null ? "" : await applications.GetDisplayNameAsync(application, ct) ?? "";
    }
}
