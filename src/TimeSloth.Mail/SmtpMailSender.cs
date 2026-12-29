using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace TimeSloth.Mail;

/// <summary>One connection per mail: we send a handful a day, not a campaign.</summary>
public sealed class SmtpMailSender(SmtpSettings settings) : IMailSender
{
    public async Task SendAsync(OutgoingMail mail, CancellationToken ct = default)
    {
        var from = MailboxAddress.Parse(settings.From!);
        from.Name = settings.FromName;

        var message = new MimeMessage
        {
            Subject = mail.Subject,
            Body = new BodyBuilder { TextBody = mail.Text, HtmlBody = mail.Html }.ToMessageBody()
        };
        message.From.Add(from);
        message.To.Add(MailboxAddress.Parse(mail.To));

        using var client = new SmtpClient { Timeout = 20_000 };

        // 465 and Scaleway's 2465 speak TLS from the first byte; the others must
        // upgrade. Never "when available": that lets a middleman strip it.
        await client.ConnectAsync(settings.Host!, settings.Port,
            settings.AllowPlaintext ? SecureSocketOptions.None
            : settings.Port is 465 or 2465 or 587 ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls, ct);
        if (!string.IsNullOrEmpty(settings.User))
            await client.AuthenticateAsync(settings.User, settings.Password ?? string.Empty, ct);

        // A recipient the server refuses is an exception here, not a quiet partial result.
        await client.SendAsync(new SendRequest(message), ct);

        // The mail is gone: a server that hangs up badly must not have it sent twice.
        try { await client.DisconnectAsync(quit: true, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { }
    }
}
