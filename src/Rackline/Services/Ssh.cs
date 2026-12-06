using System.IO;
using System.Text;
using Rackline.Infrastructure;
using Rackline.Models;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Rackline.Services;

/// <summary>Builds SSH.NET clients from a device + credential profile, with trust-on-first-use host keys.</summary>
public static class SshConnector
{
    /// <summary>
    /// Host key policy. Called with (stored fingerprint or null, presented fingerprint); returns true to trust.
    /// The caller is responsible for persisting a newly trusted key.
    /// </summary>
    public delegate bool HostKeyPolicy(string? stored, string presented);

    public static SshClient Create(string host, int port, Device? device, CredentialProfile cred, HostKeyPolicy policy, Action<string> onTrusted)
    {
        var user = cred.Username;
        // RouterOS: "+ct" disables colours and terminal auto-detection, which keeps output clean.
        if (device != null && Vendors.Detect(device) == "MikroTik" && !user.Contains('+')) user += "+ct";

        var methods = new List<AuthenticationMethod>();
        if (cred.PrivateKeyPath is { Length: > 0 } keyPath)
        {
            if (!File.Exists(keyPath)) throw new FileNotFoundException(L.T("Nie znaleziono pliku klucza prywatnego."), keyPath);
            var passphrase = Secrets.Unprotect(cred.PassphraseEnc);
            var key = passphrase.Length > 0 ? new PrivateKeyFile(keyPath, passphrase) : new PrivateKeyFile(keyPath);
            methods.Add(new PrivateKeyAuthenticationMethod(user, key));
        }
        var password = Secrets.Unprotect(cred.PasswordEnc);
        if (password.Length > 0)
        {
            methods.Add(new PasswordAuthenticationMethod(user, password));
            var kbd = new KeyboardInteractiveAuthenticationMethod(user);
            kbd.AuthenticationPrompt += (_, e) => { foreach (var p in e.Prompts) p.Response = password; };
            methods.Add(kbd);
        }
        if (methods.Count == 0) methods.Add(new NoneAuthenticationMethod(user));

        var info = new ConnectionInfo(host, port, user, methods.ToArray()) { Timeout = TimeSpan.FromSeconds(10) };
        var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        client.HostKeyReceived += (_, e) =>
        {
            var presented = "SHA256:" + e.FingerPrintSHA256;
            var stored = device?.HostKey;
            if (stored == presented) { e.CanTrust = true; return; }
            e.CanTrust = policy(stored, presented);
            if (e.CanTrust) onTrusted(presented);
        };
        return client;
    }

    public static string Describe(Exception ex) => ex switch
    {
        SshAuthenticationException => L.T("Uwierzytelnienie nie powiodło się — sprawdź użytkownika, hasło lub klucz."),
        SshConnectionException c when c.Message.Contains("Key exchange negotiation failed") => L.T("Nie udało się uzgodnić szyfrowania z urządzeniem."),
        SshConnectionException when ex.Message.Contains("host key", StringComparison.OrdinalIgnoreCase) => L.T("Odrzucono klucz hosta."),
        SshOperationTimeoutException => L.T("Przekroczono czas połączenia."),
        System.Net.Sockets.SocketException s => L.T($"Brak połączenia ({s.SocketErrorCode})."),
        FileNotFoundException f => f.Message,
        _ => ex.Message,
    };
}

/// <summary>
/// Line-oriented terminal screen: processes CR/LF, backspace, tabs and common ANSI/VT100 control
/// sequences (erase line, cursor left/right, insert/delete chars, clear screen); colours are dropped.
/// </summary>
public sealed class TerminalBuffer
{
    private const int MaxLines = 5000;
    private readonly List<string> _lines = new();
    private readonly StringBuilder _current = new();
    private int _col;
    private int _escState; // 0 none, 1 after ESC, 2 CSI, 3 OSC, 4 charset designator
    private readonly StringBuilder _csi = new();

    public event Action<string>? LineCommitted;
    public long Version { get; private set; }

    public void Feed(string data)
    {
        foreach (var ch in data) Process(ch);
        Version++;
    }

    public void Clear()
    {
        _lines.Clear();
        _current.Clear();
        _col = 0;
        Version++;
    }

    /// <summary>Full text and the caret offset (position of the cursor in the current line).</summary>
    public (string Text, int Caret) Snapshot()
    {
        var sb = new StringBuilder();
        foreach (var l in _lines) sb.Append(l).Append('\n');
        var lineStart = sb.Length;
        sb.Append(_current);
        return (sb.ToString(), lineStart + Math.Min(_col, _current.Length));
    }

    public IEnumerable<string> AllLines() => _lines.Append(_current.ToString());

    private void Process(char ch)
    {
        switch (_escState)
        {
            case 1:
                _escState = ch switch { '[' => 2, ']' => 3, '(' or ')' => 4, _ => 0 };
                _csi.Clear();
                return;
            case 2:
                if (ch is >= '@' and <= '~') { Csi(ch, _csi.ToString()); _escState = 0; }
                else _csi.Append(ch);
                return;
            case 3:
                if (ch is '\a' or '\\') _escState = 0;
                return;
            case 4:
                _escState = 0;
                return;
        }

        switch (ch)
        {
            case '\x1b': _escState = 1; break;
            case '\n': Commit(); break;
            case '\r': _col = 0; break;
            case '\b': if (_col > 0) _col--; break;
            case '\t': do Put(' '); while (_col % 8 != 0); break;
            case '\a': case '\0': case '\x0f': case '\x0e': break;
            default:
                if (ch >= ' ' && ch != '\x7f') Put(ch);
                break;
        }
    }

    private void Put(char ch)
    {
        if (_col < _current.Length) _current[_col] = ch;
        else
        {
            if (_col > _current.Length) _current.Append(' ', _col - _current.Length);
            _current.Append(ch);
        }
        _col++;
    }

    private void Commit()
    {
        var line = _current.ToString().TrimEnd();
        _lines.Add(line);
        LineCommitted?.Invoke(line);
        if (_lines.Count > MaxLines) _lines.RemoveRange(0, _lines.Count - MaxLines);
        _current.Clear();
        _col = 0;
    }

    private void Csi(char cmd, string args)
    {
        var p = args.TrimStart('?').Split(';');
        int N(int i, int def) => i < p.Length && int.TryParse(p[i], out var v) && v > 0 ? v : def;
        switch (cmd)
        {
            case 'K': // erase in line
                var mode = N(0, 0);
                if (args.Length == 0 || args == "0") { if (_col < _current.Length) _current.Length = _col; }
                else if (mode == 1) for (int i = 0; i < Math.Min(_col, _current.Length); i++) _current[i] = ' ';
                else if (mode == 2) _current.Clear();
                break;
            case 'D': _col = Math.Max(0, _col - N(0, 1)); break;
            case 'C': _col += N(0, 1); break;
            case 'G': _col = N(0, 1) - 1; break;
            case 'P': // delete chars
                if (_col < _current.Length) _current.Remove(_col, Math.Min(N(0, 1), _current.Length - _col));
                break;
            case '@': // insert blanks
                if (_col <= _current.Length) _current.Insert(_col, new string(' ', N(0, 1)));
                break;
            case 'J':
                if (args == "2" || args == "3") { _lines.Clear(); _current.Clear(); _col = 0; }
                break;
            case 'H': case 'f':
                if (args.Length == 0) _col = 0;
                break;
        }
    }
}

/// <summary>An interactive SSH shell session.</summary>
public sealed class SshTerminal : IDisposable
{
    private SshClient? _client;
    private ShellStream? _shell;
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();

    public event Action<string>? DataReceived;
    public event Action<string?>? Closed;

    public bool IsConnected => _client?.IsConnected == true && _shell != null;
    public string? Cipher { get; private set; }
    public string? ServerVersion { get; private set; }

    public async Task ConnectAsync(SshClient client, int columns = 200, int rows = 50)
    {
        _client = client;
        await Task.Run(() => client.Connect());
        Cipher = client.ConnectionInfo.CurrentServerEncryption;
        ServerVersion = client.ConnectionInfo.ServerVersion;
        _shell = client.CreateShellStream("vt100", (uint)columns, (uint)rows, 0, 0, 1 << 16);
        _shell.DataReceived += (_, e) =>
        {
            var chars = new char[_decoder.GetCharCount(e.Data, 0, e.Data.Length)];
            _decoder.GetChars(e.Data, 0, e.Data.Length, chars, 0);
            DataReceived?.Invoke(new string(chars));
        };
        _shell.Closed += (_, _) => Closed?.Invoke(null);
        _shell.ErrorOccurred += (_, e) => Closed?.Invoke(SshConnector.Describe(e.Exception));
        client.ErrorOccurred += (_, e) => Closed?.Invoke(SshConnector.Describe(e.Exception));
    }

    public void Send(string data)
    {
        if (_shell == null) return;
        try
        {
            _shell.Write(data);
            _shell.Flush();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SshException or IOException)
        {
            Closed?.Invoke(SshConnector.Describe(ex));
        }
    }

    public void Dispose()
    {
        try { _shell?.Dispose(); } catch { }
        try { if (_client?.IsConnected == true) _client.Disconnect(); } catch { }
        try { _client?.Dispose(); } catch { }
        _shell = null;
        _client = null;
    }
}
