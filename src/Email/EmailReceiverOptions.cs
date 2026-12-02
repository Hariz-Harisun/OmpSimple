namespace OmpSimple.Email;

public sealed class EmailReceiverOptions
{
    public bool Enabled { get; set; } = true;
    public string Host { get; set; } = "imap.gmail.com";
    public int Port { get; set; } = 993;
    public bool UseTls { get; set; } = true;
    public string Username { get; set; } = "";
    public string? Password { get; set; }
    public string Folder { get; set; } = "INBOX";
    public int MaxFileSizeMb { get; set; } = 20;
    public int PollIntervalSeconds { get; set; } = 0;
    public int IdleRefreshSeconds { get; set; } = 1500;
    public int MailboxTimeoutSeconds { get; set; } = 120;
    public List<string> SenderAllowlist { get; set; } = [];
    public string InputPath { get; set; } = "input";
    public string StagingPath { get; set; } = "state/email/staging";
    public string FailPath { get; set; } = "state/email/fail";
    public string ProcessedPath { get; set; } = "state/email-processed.json";
    public string JobsPath { get; set; } = "state/email-jobs.json";

    public EmailResultSenderOptions ResultSender { get; set; } = new();

    public void ResolvePaths(string baseDirectory)
    {
        InputPath = Path.GetFullPath(InputPath, baseDirectory);
        StagingPath = Path.GetFullPath(StagingPath, baseDirectory);
        FailPath = Path.GetFullPath(FailPath, baseDirectory);
        ProcessedPath = Path.GetFullPath(ProcessedPath, baseDirectory);
        JobsPath = Path.GetFullPath(JobsPath, baseDirectory);
    }

    public void Validate()
    {
        if (!Enabled) throw new InvalidOperationException("EmailReceiver is disabled.");
        ValidateMailbox();
    }

    public void ValidateMailbox()
    {
        if (string.IsNullOrWhiteSpace(Host)) throw new InvalidOperationException("EmailReceiver Host is required.");
        if (Port <= 0 || !UseTls) throw new InvalidOperationException("EmailReceiver requires a positive TLS port.");
        if (string.IsNullOrWhiteSpace(Username)) throw new InvalidOperationException("EmailReceiver Username is required.");
        if (string.IsNullOrWhiteSpace(Password)) throw new InvalidOperationException("EmailReceiver password is missing. Set EmailReceiver:Password as a user secret.");
        if (string.IsNullOrWhiteSpace(Folder)) throw new InvalidOperationException("EmailReceiver Folder is required.");
        if (SenderAllowlist.Count == 0) throw new InvalidOperationException("EmailReceiver SenderAllowlist must contain at least one sender.");
        if (MaxFileSizeMb <= 0 || PollIntervalSeconds < 0 || IdleRefreshSeconds <= 0 || MailboxTimeoutSeconds <= 0) throw new InvalidOperationException("EmailReceiver size, idle refresh, and mailbox timeout settings must be positive; PollIntervalSeconds may be zero when IMAP IDLE is enabled.");
    }
}