using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace EMailCP.Tests.Fakes;

/// <summary>A tiny line based server on localhost, so the tests use the real network and protocol code.</summary>
public abstract class FakeServer : IDisposable
{
    protected static readonly Encoding Latin1 = Encoding.Latin1;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    protected FakeServer()
    {
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    public const string User = "user@example.com";
    public const string Password = "mail-password";

    /// <summary>Access tokens that start with this are valid.</summary>
    public const string Token = "good-token";

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public ConcurrentQueue<string> Commands { get; } = new();

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _ = Task.Run(async () =>
            {
                using (client)
                await using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Latin1))
                await using (var writer = new StreamWriter(stream, Latin1) { NewLine = "\r\n", AutoFlush = true })
                {
                    await ServeAsync(reader, writer);
                }
            });
        }
    }

    protected abstract Task ServeAsync(StreamReader reader, StreamWriter writer);

    protected async Task<string?> ReadAsync(StreamReader reader)
    {
        var line = await reader.ReadLineAsync();
        if (line is not null)
        {
            Commands.Enqueue(line);
        }

        return line;
    }

    protected static bool IsValidPlainLogin(string base64)
    {
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        if (text.StartsWith("user=", StringComparison.Ordinal))
        {
            return text.StartsWith($"user={User}\u0001auth=Bearer {Token}", StringComparison.Ordinal);
        }

        var parts = text.Split('\0');
        return parts[^2] == User && parts[^1] == Password;
    }

    public void Dispose()
    {
        // The token source is left to the garbage collector, so a test may stop the server before the end.
        _stop.Cancel();
        _listener.Stop();
        GC.SuppressFinalize(this);
    }
}
