using System.Text.Json;

namespace OmpSimple.Email;

public sealed record EmailReceiveResult(int Received, int Accepted, int Rejected, int Duplicates);

public sealed class EmailReceiverService
{
    private readonly EmailReceiverOptions _options;
    private readonly BomFileValidator _validator = new();
    private readonly ProcessedStore _processed;
    private readonly EmailJobStore _jobs;
    private readonly Action<string> _log;

    public EmailReceiverService(EmailReceiverOptions options, Action<string>? log = null)
    {
        _options = options;
        _processed = new ProcessedStore(options.ProcessedPath);
        _jobs = new EmailJobStore(options.JobsPath);
        _log = log ?? Console.WriteLine;
    }

    public async Task<EmailReceiveResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_options.InputPath);
        Directory.CreateDirectory(_options.StagingPath);
        Directory.CreateDirectory(_options.FailPath);
        var counts = new Counts();
        await using var mailbox = new MailKitMailbox(_options);
        await mailbox.ConnectAsync(cancellationToken);
        try
        {
            foreach (var message in await mailbox.GetUnreadAsync(cancellationToken))
            {
                if (!_options.SenderAllowlist.Any(sender => string.Equals(sender, message.Sender, StringComparison.OrdinalIgnoreCase))) continue;
                var attachments = message.Attachments.Where(a => string.Equals(Path.GetExtension(a.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase)).ToList();
                if (attachments.Count == 0) continue;
                var failed = false;
                foreach (var attachment in attachments)
                {
                    counts.Received++;
                    var staging = Path.Combine(_options.StagingPath, StagingName(message.Sender, attachment.FileName));
                    try
                    {
                        await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                            await mailbox.DownloadAsync(message, attachment, output, cancellationToken);
                        var hash = await FileHasher.Sha256Async(staging, cancellationToken);
                        var existingJob = _jobs.FindByHash(hash);
                        var canRedeliver = existingJob is not null && _jobs.CanRedeliver(existingJob);
                        if ((_processed.Contains(hash) || existingJob is not null) && !canRedeliver)
                        {
                            _log($"duplicate {attachment.FileName} from {message.Sender}");
                            File.Delete(staging); counts.Duplicates++; continue;
                        }
                        if (canRedeliver)
                            _log($"redelivering previously completed {attachment.FileName} from {message.Sender}");
                        var validation = _validator.Validate(staging, _options);
                        if (!validation.IsValid)
                        {
                            MoveToFail(staging, attachment.FileName, message, validation.Reason!);
                            _processed.Add(hash); counts.Rejected++; continue;
                        }
                        var destination = UniquePath(_options.InputPath, Sanitize(attachment.FileName));
                        var temporary = destination + ".part";
                        await using (var source = new FileStream(staging, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                        await using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                            await source.CopyToAsync(target, cancellationToken);
                        File.Move(temporary, destination); File.Delete(staging); _processed.Add(hash);
                        _jobs.AddOrReset(new EmailJob(
                            destination,
                            hash,
                            message.ReplyTo,
                            message.MessageId,
                            message.Subject,
                            attachment.FileName,
                            DateTimeOffset.UtcNow,
                            message.Sender,
                            message.ReplyTo,
                            message.References));
                        counts.Accepted++;
                        _log($"accepted {attachment.FileName} to {destination}");
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failed = true; _log($"attachment failed; email remains unread {attachment.FileName}: {exception.Message}"); break;
                    }
                }
                if (!failed) await mailbox.MarkReadAsync(message, cancellationToken);
            }
        }
        finally { await mailbox.DisconnectAsync(cancellationToken); }
        _log($"Email cycle complete: received {counts.Received}, accepted {counts.Accepted}, rejected {counts.Rejected}, duplicates {counts.Duplicates}");
        return new EmailReceiveResult(counts.Received, counts.Accepted, counts.Rejected, counts.Duplicates);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(cancellationToken); await Task.Delay(TimeSpan.FromSeconds(_options.PollIntervalSeconds), cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception) { _log($"Email receiver cycle failed: {exception.Message}"); await Task.Delay(TimeSpan.FromSeconds(_options.PollIntervalSeconds), cancellationToken); }
        }
    }

    private async Task<string?> FindInputFileByHashAsync(string hash, CancellationToken cancellationToken)
    {
        foreach (var path in Directory.EnumerateFiles(_options.InputPath, "*.xlsx"))
            if (string.Equals(await FileHasher.Sha256Async(path, cancellationToken), hash, StringComparison.OrdinalIgnoreCase)) return path;
        return null;
    }

    private void MoveToFail(string staging, string originalName, MailboxMessage message, string reason)
    {
        var destination = UniquePath(_options.FailPath, Sanitize(originalName)); File.Move(staging, destination);
        File.WriteAllText(destination + ".reason.json", JsonSerializer.Serialize(new { Timestamp = DateTimeOffset.UtcNow, message.Sender, message.Subject, FileName = originalName, Reason = reason }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string UniquePath(string folder, string name)
    {
        Directory.CreateDirectory(folder); var candidate = Path.Combine(folder, name); if (!File.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(name); var extension = Path.GetExtension(name); var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff"); candidate = Path.Combine(folder, $"{stem}_{stamp}{extension}"); var suffix = 0;
        while (File.Exists(candidate)) candidate = Path.Combine(folder, $"{stem}_{stamp}-{++suffix}{extension}"); return candidate;
    }

    private static string StagingName(string sender, string name) => DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff") + "_" + Sanitize(sender) + "_" + Sanitize(name);
    private static string Sanitize(string value) { var name = Path.GetFileName(value).Replace("..", "", StringComparison.Ordinal); foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_'); return string.IsNullOrWhiteSpace(name) ? "attachment.xlsx" : name; }
    private sealed class Counts { public int Received; public int Accepted; public int Rejected; public int Duplicates; }
}