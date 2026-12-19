using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;

namespace EMailCP.Web;

/// <summary>
/// Limits password and code attempts per user name and address. A guesser is stopped here, long before the lock on
/// the whole account, so a stranger cannot keep the real user out by entering wrong passwords.
/// </summary>
public sealed class SignInThrottle : IDisposable
{
    public const int Attempts = 10;
    public const string Message = "Too many attempts. Wait 15 minutes and try again.";

    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key, static _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Attempts,
            Window = TimeSpan.FromMinutes(15),
        }));

    /// <summary>Counts the attempt before it is checked, so parallel requests cannot slip through.</summary>
    /// <param name="step">Separate counters for the password, the code and so on.</param>
    public bool TryEnter(HttpContext context, string step, string? userName)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var lease = _limiter.AttemptAcquire(
            $"{step}|{ClientAddress.Of(context.Connection.RemoteIpAddress)}|{userName?.ToUpperInvariant()}");
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}

public static class ClientAddress
{
    /// <summary>One visitor for counting. An IPv6 customer gets at least a /64, so that whole range is one visitor.</summary>
    public static string Of(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
            : address.ToString();
    }
}
