using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Rackline.Server.Cloud;

/// <summary>The cloud's own e-mails to the people signing up (never a company's notification settings).</summary>
public interface ICloudMailer
{
    /// <summary>The 6-digit code that confirms a sign-up.</summary>
    Task SendCodeAsync(string email, string code, string language);
    /// <summary>A sign-up on an e-mail that already has an account: the answer to the form looks the same, the mail says so.</summary>
    Task SendAlreadyRegisteredAsync(string email, string language);
}

/// <summary>Texts of the cloud's e-mails, Polish or English (the language chosen in the sign-up form).</summary>
public static class CloudMail
{
    public static (string Subject, string Body) Code(string code, string language) => language == "en"
        ? ("Rackline — confirmation code", $"Your Rackline cloud confirmation code: {code}\n\nIt is valid for 30 minutes. If you did not sign up for Rackline, ignore this message.")
        : ("Rackline — kod potwierdzający", $"Kod potwierdzający konto w chmurze Rackline: {code}\n\nKod jest ważny 30 minut. Jeśli to nie Ty zakładasz konto Rackline, zignoruj tę wiadomość.");

    public static (string Subject, string Body) AlreadyRegistered(string language) => language == "en"
        ? ("Rackline — you already have an account", "Someone (perhaps you) tried to sign up for the Rackline cloud with this e-mail address, which already has an account.\n\nSign in in the Rackline app with this address. If you forgot the password, ask your company's Rackline administrator. If it was not you, ignore this message.")
        : ("Rackline — masz już konto", "Ktoś (może Ty) próbował założyć konto w chmurze Rackline na ten adres e-mail, który ma już konto.\n\nZaloguj się w aplikacji Rackline tym adresem. Jeśli nie pamiętasz hasła, poproś administratora Rackline w swojej firmie. Jeśli to nie Ty, zignoruj tę wiadomość.");
}

/// <summary>SMTP of the cloud: Rackline:Cloud:Smtp:{Host, Port, User, Password, From, Ssl}.</summary>
public sealed class SmtpCloudMailer : ICloudMailer
{
    private readonly IConfiguration _config;
    public SmtpCloudMailer(IConfiguration config) => _config = config;

    public Task SendCodeAsync(string email, string code, string language) => SendAsync(email, CloudMail.Code(code, language));
    public Task SendAlreadyRegisteredAsync(string email, string language) => SendAsync(email, CloudMail.AlreadyRegistered(language));

    private async Task SendAsync(string to, (string Subject, string Body) mail)
    {
        var s = _config.GetSection("Rackline:Cloud:Smtp");
        var host = s["Host"] is { Length: > 0 } h ? h : throw new InvalidOperationException("Rackline:Cloud:Smtp:Host is not set: the cloud cannot send sign-up codes.");
        var msg = new MimeMessage();
        msg.From.Add(MailboxAddress.Parse(s["From"] is { Length: > 0 } f ? f : s["User"] ?? ""));
        msg.To.Add(MailboxAddress.Parse(to));
        msg.Subject = mail.Subject;
        msg.Body = new TextPart("plain") { Text = mail.Body };
        using var smtp = new SmtpClient { Timeout = 20000 };
        var ssl = s.GetValue("Ssl", false);
        await smtp.ConnectAsync(host, s.GetValue("Port", ssl ? 465 : 587), ssl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls);
        if (s["User"] is { Length: > 0 } user) await smtp.AuthenticateAsync(user, s["Password"] ?? "");
        await smtp.SendAsync(new MailKit.SendRequest(msg));
        await smtp.DisconnectAsync(true);
    }
}

/// <summary>Rackline:Cloud:Mailer=log — the code goes only to the console log (secrets category), for a cloud without SMTP under test.</summary>
public sealed class LogCloudMailer : ICloudMailer
{
    private readonly ILogger _log;
    public LogCloudMailer(ILogger secretLog) => _log = secretLog;

    public Task SendCodeAsync(string email, string code, string language)
    {
        _log.LogWarning("Rackline cloud sign-up code for {Email}: {Code}", email, code);
        return Task.CompletedTask;
    }

    public Task SendAlreadyRegisteredAsync(string email, string language)
    {
        _log.LogWarning("Rackline cloud: sign-up on {Email}, which already has an account", email);
        return Task.CompletedTask;
    }
}
