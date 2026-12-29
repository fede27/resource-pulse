namespace TimeSloth.Mail;

/// <summary>A mail ready to leave. The sender is a setting, not a choice of the caller.</summary>
public sealed record OutgoingMail(string To, string Subject, string Text, string Html);

public interface IMailSender
{
    /// <summary>
    /// Hands the mail to the server. Returning means the server took charge of it, not
    /// that it was read; every refusal is an exception.
    /// </summary>
    Task SendAsync(OutgoingMail mail, CancellationToken ct = default);
}
