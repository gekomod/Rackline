using System.Text;
using Rackline.Infrastructure;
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
    // Informational "%" lines: IOS creating a missing access VLAN, warnings, and syslog messages (%FACILITY-SEVERITY-MNEMONIC:).
    private static readonly System.Text.RegularExpressions.Regex Info =
        new(@"^%\s*(Access VLAN does not exist|Warning)|^%[A-Z0-9_]+-\d-[A-Z0-9_]+:", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static IEnumerable<string> ErrorLines(string output) =>
        output.Split('\n').Select(l => l.Trim()).Where(l =>
            l.StartsWith('%') && !Info.IsMatch(l) || l.StartsWith("Command rejected", StringComparison.OrdinalIgnoreCase));

    /// <summary>Any reply line starting with "%" (except informational ones) or "Command rejected" — Catalyst, Small Business and AlliedWare Plus.</summary>
    public static bool IsError(string output) => ErrorLines(output).Any();

    // A device prompt on the last line: "sw#", "sw>", "sw(config-if)#", or a question waiting for an answer.
    private static readonly System.Text.RegularExpressions.Regex Prompt =
        new(@"^[^\s#>]+(\([^)]*\))?[#>]$|\[confirm\]$|\(y/n\)|\[Y/n\]|assword:$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool EndsWithPrompt(string text, System.Text.RegularExpressions.Regex? prompt = null) =>
        (prompt ?? Prompt).IsMatch(text.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "");

    /// <summary>Reads for <paramref name="ms"/>, then keeps reading until a prompt appears (slow links), at most <paramref name="timeoutMs"/>.</summary>
    public static string ReadReply(ICliShell shell, int ms, int timeoutMs, System.Text.RegularExpressions.Regex? prompt = null)
    {
        var sb = new StringBuilder(shell.Read(ms));
        var end = DateTime.Now.AddMilliseconds(timeoutMs);
        while (!EndsWithPrompt(sb.ToString(), prompt) && DateTime.Now < end)
            sb.Append(shell.Read(200));
        return sb.ToString();
    }

    /// <summary>Sends each line, answers yes/no and [confirm] prompts, and throws before sending the next line when a reply is an error.</summary>
    /// <param name="stepMs">Minimum wait per line; the reply is then read until the prompt shows (0 = only what is buffered, for tests).</param>
    /// <param name="prompt">The device prompt (default: IOS-like "sw#", "sw(config)#"; FortiOS needs its own, 3.21.1).</param>
    public static string Run(ICliShell shell, IEnumerable<string> lines, Func<string, bool> isError, int stepMs = 800, System.Text.RegularExpressions.Regex? prompt = null)
    {
        var timeout = stepMs == 0 ? 0 : Math.Max(stepMs * 10, 10000);
        // Drain what is buffered (login banner, a prompt left by the previous call); no prompt wait here, it was already consumed.
        var all = new StringBuilder(shell.Read(stepMs * 2));
        foreach (var line in lines)
        {
            shell.WriteLine(line);
            var reply = ReadReply(shell, stepMs, timeout, prompt);
            if (reply.TrimEnd().EndsWith("[confirm]", StringComparison.Ordinal)) { shell.WriteLine(""); reply += ReadReply(shell, stepMs * 2, timeout, prompt); }
            else if (reply.Contains("(y/n)", StringComparison.OrdinalIgnoreCase) || reply.Contains("[Y/n]", StringComparison.OrdinalIgnoreCase)) { shell.WriteLine("y"); reply += ReadReply(shell, stepMs * 2, timeout, prompt); }
            all.Append(reply);
            if (isError(reply))
            {
                var last = ErrorLines(reply).LastOrDefault() ?? reply.Trim();
                throw new InvalidOperationException(L.T($"Przełącznik odrzucił „{line}”: {last}"));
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
