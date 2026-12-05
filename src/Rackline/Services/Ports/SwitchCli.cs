using System.Text;
using Renci.SshNet;

namespace Rackline.Services.Ports;

/// <summary>Line-oriented interactive shell (an SSH shell stream, or a fake in tests).</summary>
public interface ICliShell
{
    void WriteLine(string s);
    /// <summary>Everything received within <paramref name="ms"/> milliseconds (0 = what is already buffered).</summary>
    string Read(int ms);
}

/// <summary>Runs switch CLI lines one by one and stops at the first one the switch rejects.</summary>
public static class SwitchCli
{
    public static bool IsError(string output) =>
        output.Contains("% Invalid", StringComparison.OrdinalIgnoreCase) || output.Contains("% Incomplete", StringComparison.OrdinalIgnoreCase)
        || output.Contains("% Error", StringComparison.OrdinalIgnoreCase) || output.Contains("% Ambiguous", StringComparison.OrdinalIgnoreCase)
        || output.Contains("% Unknown command", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sends each line, answers yes/no and [confirm] prompts, and throws before sending the next line when a reply is an error.</summary>
    public static string Run(ICliShell shell, IEnumerable<string> lines, Func<string, bool> isError, int stepMs = 800)
    {
        var all = new StringBuilder(shell.Read(stepMs * 2));
        foreach (var line in lines)
        {
            shell.WriteLine(line);
            var reply = shell.Read(stepMs);
            if (reply.TrimEnd().EndsWith("[confirm]", StringComparison.Ordinal)) { shell.WriteLine(""); reply += shell.Read(stepMs * 2); }
            else if (reply.Contains("(y/n)", StringComparison.OrdinalIgnoreCase) || reply.Contains("[Y/n]", StringComparison.OrdinalIgnoreCase)) { shell.WriteLine("y"); reply += shell.Read(stepMs * 2); }
            all.Append(reply);
            if (isError(reply))
            {
                var last = reply.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('%')) ?? reply.Trim();
                throw new InvalidOperationException($"Przełącznik odrzucił „{line}”: {last}");
            }
        }
        return all.ToString();
    }

    /// <summary>Opens an interactive shell on a connected SSH client.</summary>
    public static ICliShell Open(SshClient client) => new StreamShell(client.CreateShellStream("vt100", 200, 50, 0, 0, 8192));

    private sealed class StreamShell : ICliShell
    {
        private readonly ShellStream _s;
        public StreamShell(ShellStream s) => _s = s;
        public void WriteLine(string s) => _s.WriteLine(s);
        public string Read(int ms)
        {
            var sb = new StringBuilder();
            var end = DateTime.Now.AddMilliseconds(ms);
            do { if (_s.DataAvailable) sb.Append(_s.Read()); else if (ms > 0) Thread.Sleep(100); }
            while (DateTime.Now < end || _s.DataAvailable);
            return sb.ToString();
        }
    }
}
