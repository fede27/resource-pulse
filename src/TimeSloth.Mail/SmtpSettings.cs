using MimeKit;

namespace TimeSloth.Mail;

/// <summary>The <c>Mail</c> configuration section.</summary>
public sealed class SmtpSettings
{
    public const string SectionName = "Mail";

    /// <summary>Empty means that this process sends no mail.</summary>
    public string? Host { get; init; }
    public int Port { get; init; } = 465;
    public string? User { get; init; }
    public string? Password { get; init; }
    public string? From { get; init; }
    public string FromName { get; init; } = "TimeSloth";

    /// <summary>No TLS and no credentials needed: only for a mail sink on this machine.</summary>
    public bool AllowPlaintext { get; init; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host);

    /// <summary>A half-configured sender must stop the process, not fail one mail at a time.</summary>
    public void Validate()
    {
        if (AllowPlaintext && Host is not ("localhost" or "127.0.0.1"))
            throw new InvalidOperationException(
                "Mail:AllowPlaintext is only for a mail sink on localhost: the credentials and the mail would travel in clear.");
        if (!MailboxAddress.TryParse(From, out _))
            throw new InvalidOperationException("Mail:From must be the address the mails are sent from.");
        if (!AllowPlaintext && (string.IsNullOrEmpty(User) || string.IsNullOrEmpty(Password)))
            throw new InvalidOperationException("Mail:User and Mail:Password are required.");
    }
}
