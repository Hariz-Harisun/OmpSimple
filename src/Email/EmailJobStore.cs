using System.Text.Json;

namespace OmpSimple.Email;

public sealed record EmailJob(
    string InputPath,
    string FileHash,
    string Recipient,
    string MessageId,
    string Subject,
    string OriginalFileName,
    DateTimeOffset ReceivedAt,
    string Sender = "",
    string ReplyTo = "",
    string References = "",
    string AttachmentKey = "");

public sealed class EmailJobState
{
    public EmailJob Job { get; set; } = null!;
    public string? ResultPath { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}

public sealed class EmailJobStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private List<EmailJobState> _jobs;

    public EmailJobStore(string path)
    {
        _path = path;
        _jobs = Load(path);
    }

    public void Add(EmailJob job)
    {
        lock (_gate)
        {
            if (_jobs.Any(existing => string.Equals(existing.Job.InputPath, job.InputPath, StringComparison.OrdinalIgnoreCase)))
                return;
            _jobs.Add(new EmailJobState { Job = job });
            Save();
        }
    }

    public EmailJobState? FindByInputPath(string inputPath)
    {
        var fullPath = Path.GetFullPath(inputPath);
        lock (_gate)
        {
            return _jobs.FirstOrDefault(state => string.Equals(Path.GetFullPath(state.Job.InputPath), fullPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool HasInputPath(string inputPath)
    {
        var fullPath = Path.GetFullPath(inputPath);
        lock (_gate)
        {
            return _jobs.Any(state => string.Equals(Path.GetFullPath(state.Job.InputPath), fullPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    public EmailJobState? FindByMessageId(string messageId)
    {
        lock (_gate)
        {
            return _jobs.FirstOrDefault(state => string.Equals(state.Job.MessageId, messageId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public EmailJobState? FindByAttachmentKey(string attachmentKey)
    {
        lock (_gate)
        {
            return _jobs.FirstOrDefault(state => string.Equals(state.Job.AttachmentKey, attachmentKey, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool ContainsHash(string hash)
    {
        lock (_gate)
        {
            return _jobs.Any(state => string.Equals(state.Job.FileHash, hash, StringComparison.OrdinalIgnoreCase));
        }
    }

    public EmailJobState? FindByHash(string hash)
    {
        lock (_gate)
        {
            return _jobs.FirstOrDefault(state => string.Equals(state.Job.FileHash, hash, StringComparison.OrdinalIgnoreCase));
        }
    }

    public EmailJobState? FindLegacy(string messageId, string originalFileName)
    {
        lock (_gate)
        {
            return _jobs.FirstOrDefault(state =>
                string.IsNullOrWhiteSpace(state.Job.AttachmentKey) &&
                string.Equals(state.Job.MessageId, messageId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(state.Job.OriginalFileName, originalFileName, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool CanRedeliver(EmailJobState state)
    {
        lock (_gate)
        {
            return state.SentAt is not null && !File.Exists(state.Job.InputPath);
        }
    }

    public void AddOrReset(EmailJob job)
    {
        lock (_gate)
        {
            var existing = !string.IsNullOrWhiteSpace(job.AttachmentKey)
                ? _jobs.FirstOrDefault(state => string.Equals(state.Job.AttachmentKey, job.AttachmentKey, StringComparison.OrdinalIgnoreCase))
                : _jobs.FirstOrDefault(state => string.Equals(state.Job.FileHash, job.FileHash, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                _jobs.Add(new EmailJobState { Job = job });
            }
            else
            {
                existing.Job = job;
                existing.ResultPath = null;
                existing.SentAt = null;
            }
            Save();
        }
    }

    public IReadOnlyList<EmailJobState> Pending
    {
        get { lock (_gate) return _jobs.Where(state => state.SentAt is null && !string.IsNullOrWhiteSpace(state.ResultPath)).ToList(); }
    }

    public void UpdateInputPath(string oldPath, string newPath)
    {
        var oldFullPath = Path.GetFullPath(oldPath);
        lock (_gate)
        {
            var state = _jobs.FirstOrDefault(existing =>
                string.Equals(Path.GetFullPath(existing.Job.InputPath), oldFullPath, StringComparison.OrdinalIgnoreCase));
            if (state is null) return;
            state.Job = state.Job with { InputPath = Path.GetFullPath(newPath) };
            Save();
        }
    }

    public void SetResult(EmailJobState state, string resultPath)
    {
        lock (_gate)
        {
            state.ResultPath = Path.GetFullPath(resultPath);
            state.SentAt = null;
            Save();
        }
    }

    public void MarkSent(EmailJobState state)
    {
        lock (_gate)
        {
            state.SentAt = DateTimeOffset.UtcNow;
            Save();
        }
    }

    private void Save()
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temporary, JsonSerializer.Serialize(_jobs, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, _path, overwrite: true);
    }

    private static List<EmailJobState> Load(string path)
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<EmailJobState>>(File.ReadAllText(path)) ?? []; }
        catch (JsonException) { return []; }
    }
}
