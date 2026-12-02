using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace OmpSimple.Email;

public sealed class EmailResultSenderOptions
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public string Username { get; set; } = "";
    public string? Password { get; set; }
    public string From { get; set; } = "";
    public string SubjectPrefix { get; set; } = "OMP result: ";

    public void Validate()
    {
        if (!Enabled) return;
        if (string.IsNullOrWhiteSpace(Host)) throw new InvalidOperationException("EmailResultSender Host is required.");
        if (Port <= 0) throw new InvalidOperationException("EmailResultSender Port must be positive.");
        if (string.IsNullOrWhiteSpace(Username)) throw new InvalidOperationException("EmailResultSender Username is required.");
        if (string.IsNullOrWhiteSpace(Password)) throw new InvalidOperationException("EmailResultSender password is missing. Set EmailResultSender:Password as a user secret.");
        if (string.IsNullOrWhiteSpace(From)) throw new InvalidOperationException("EmailResultSender From is required.");
    }
}

public sealed class EmailResultSender
{
    private readonly EmailResultSenderOptions _options;

    public EmailResultSender(EmailResultSenderOptions options) => _options = options;

    public async Task SendAsync(EmailJob job, string resultPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(resultPath)) throw new FileNotFoundException("Result attachment not found.", resultPath);

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(_options.From));
        message.To.Add(MailboxAddress.Parse(job.Recipient));
        message.Subject = BuildSubject(job.Subject);
        if (!string.IsNullOrWhiteSpace(job.MessageId))
        {
            message.InReplyTo = job.MessageId;
            var references = string.Join(" ", new[] { job.References, job.MessageId }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            message.Headers.Replace(HeaderId.References, references);
        }

        var body = new BodyBuilder
        {
            TextBody = "OMP processing complete. The result workbook is attached."
        };
        body.Attachments.Add(resultPath);
        message.Body = body.ToMessageBody();

        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(_options.Host, _options.Port, SecureSocketOptions.StartTls, cancellationToken);
        await smtp.AuthenticateAsync(_options.Username, _options.Password!, cancellationToken);
        await smtp.SendAsync(message, cancellationToken);
        await smtp.DisconnectAsync(true, cancellationToken);
    }

    private string BuildSubject(string originalSubject)
    {
        var subject = string.IsNullOrWhiteSpace(originalSubject) ? "quotation" : originalSubject.Trim();
        return subject.StartsWith(_options.SubjectPrefix, StringComparison.OrdinalIgnoreCase)
            ? subject
            : _options.SubjectPrefix + subject;
    }
}
