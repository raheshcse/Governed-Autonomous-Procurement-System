using System.Text;

namespace Procurement.IdentityAdmin;

/// <summary>What the commands need from the screen and keyboard. Tests use their own.</summary>
public interface ITerminal
{
    void WriteLine(string text);

    void WriteError(string text);

    /// <summary>Reads a password from the keyboard without showing it. Null when there is no keyboard.</summary>
    string? ReadSecret(string prompt);
}

public sealed class ConsoleTerminal : ITerminal
{
    public void WriteLine(string text) => Console.WriteLine(text);

    public void WriteError(string text) => Console.Error.WriteLine(text);

    public string? ReadSecret(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            return null; // a password from a pipe or a file would stand in a script or in the shell's history
        }

        Console.Write(prompt);
        var typed = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return typed.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                typed.Length = Math.Max(0, typed.Length - 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                typed.Append(key.KeyChar);
            }
        }
    }
}
