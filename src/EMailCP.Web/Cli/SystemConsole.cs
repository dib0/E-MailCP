using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace EMailCP.Web.Cli;

/// <summary>The terminal, replaceable in tests.</summary>
public interface IConsole
{
    TextWriter Out { get; }
    TextWriter Error { get; }

    /// <summary>False when input is piped, for example from a password manager.</summary>
    bool IsInteractive { get; }

    string? ReadSecret(string prompt);
}

[ExcludeFromCodeCoverage(Justification = "Needs a real keyboard.")]
public sealed class SystemConsole : IConsole
{
    public TextWriter Out => Console.Out;
    public TextWriter Error => Console.Error;
    public bool IsInteractive => !Console.IsInputRedirected;

    public string? ReadSecret(string prompt)
    {
        if (!IsInteractive)
        {
            return Console.In.ReadLine();
        }

        Console.Error.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return text.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                text.Length = Math.Max(0, text.Length - 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
    }
}
