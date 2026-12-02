using System.Text.Json;

namespace OmpSimple.Email;

public sealed record EmailReceiveResult(int Received, int Accepted, int Rejected, int Duplicates);

public sealed class EmailReceiverService : IAsyncDisposable
{
    private readonly EmailReceiverOptions _options;
    private readonly BomFileValidator _validator = new();
    private readonly EmailJobStore _jobs;
    private readonly Action<string> _log;
    private readonly MailKitMailbox _mailbox;
    private readonly SemaphoreSlim _mailboxGate = new(1, 1);

    public EmailReceiverService(EmailReceiverOptions options, Action<string>? log = null)
    {
        _options = options;
        _jobs = new EmailJobStore(options.JobsPath);
        _log = log ?? Console.WriteLine;
        _mailbox = new MailKitMailbox(options, _log);
    }

    public async Task<EmailReceiveResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_options.InputPath);
        Directory.CreateDirectory(_options.StagingPath);
        Directory.CreateDirectory(_options.FailPath);
        await _mailboxGate.WaitAsync(cancellationToken);
        var counts = new Counts();
        try
        {
            if (!_mailbox.IsConnected)
            {
                _log($"Email cycle started; connecting to {_options.Host}:{_options.Port}...");
                await _mailbox.ConnectAsync(cancellationToken);
            }
            else
            {
                _log("Email cycle reusing the existing IMAP connection...");
            }

            _log($"Email cycle connected; checking folder '{_options.Folder}'...");
            var messages = await _mailbox.GetMessagesAsync(_options.SenderAllowlist, cancellationToken);
            _log($"Email cycle found {messages.Count} message(s).");
            foreach (var message in messages)
            {
                if (!_options.SenderAllowlist.Any(sender => string.Equals(sender, message.Sender, StringComparison.OrdinalIgnoreCase))) continue;
                var attachments = message.Attachments.Where(a => string.Equals(Path.GetExtension(a.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase)).ToList();
                if (attachments.Count == 0) continue;
                var failed = false;
                for (var attachmentIndex = 0; attachmentIndex < attachments.Count; attachmentIndex++)
                {
                    var attachment = attachments[attachmentIndex];
                    var attachmentKey = BuildAttachmentKey(message, attachment, attachmentIndex);
                    counts.Received++;
                    var staging = Path.Combine(_options.StagingPath, StagingName(message.Sender, attachment.FileName));
                    var existingJob = _jobs.FindByAttachmentKey(attachmentKey)
                        ?? _jobs.FindLegacy(message.MessageId, attachment.FileName);
                    if (existingJob is not null && !(_jobs.CanRedeliver(existingJob)))
                    {
                        _log($"duplicate email attachment {attachment.FileName} from {message.Sender}");
                        counts.Duplicates++;
                        continue;
                    }
                    try
                    {
                        await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                            await _mailbox.DownloadAsync(message, attachment, output, cancellationToken);
                        var hash = await FileHasher.Sha256Async(staging, cancellationToken);
                        var canRedeliver = existingJob is not null && _jobs.CanRedeliver(existingJob);
                        if (canRedeliver)
                            _log($"redelivering previously completed {attachment.FileName} from {message.Sender}");
                        var validation = _validator.Validate(staging, _options);
                        if (!validation.IsValid)
                        {
                            MoveToFail(staging, attachment.FileName, message, validation.Reason!);
                            counts.Rejected++; continue;
                        }
                        var destination = UniqueInputPath(attachment.FileName);
                        var temporary = destination + ".part";
                        await using (var source = new FileStream(staging, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                        await using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                            await source.CopyToAsync(target, cancellationToken);
                        File.Move(temporary, destination); File.Delete(staging);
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
                            message.References,
                            attachmentKey));
                        counts.Accepted++;
                        _log($"accepted {attachment.FileName} to {destination}");
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failed = true; _log($"attachment failed; email remains unread {attachment.FileName}: {exception.Message}"); break;
                    }
                }
                if (!failed)
                    await _mailbox.MarkReadAsync(message, cancellationToken);
            }
        }
        catch
        {
            await DisconnectMailboxAsync();
            throw;
        }
        finally
        {
            _mailboxGate.Release();
        }
        _log($"Email cycle complete: received {counts.Received}, accepted {counts.Accepted}, rejected {counts.Rejected}, duplicates {counts.Duplicates}");
        return new EmailReceiveResult(counts.Received, counts.Accepted, counts.Rejected, counts.Duplicates);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectMailboxAsync();
        await _mailbox.DisposeAsync();
        _mailboxGate.Dispose();
    }

    public async Task WaitForMailboxChangeAsync(CancellationToken cancellationToken)
    {
        await _mailboxGate.WaitAsync(cancellationToken);
        try
        {
            if (!_mailbox.IsConnected)
            {
                _log($"Email cycle started; connecting to {_options.Host}:{_options.Port}...");
                await _mailbox.ConnectAsync(cancellationToken);
            }
            await _mailbox.WaitForMailboxChangeAsync(cancellationToken);
        }
        catch
        {
            await DisconnectMailboxAsync();
            throw;
        }
        finally
        {
            _mailboxGate.Release();
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(cancellationToken);
                await WaitForMailboxChangeAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                _log($"Email receiver cycle failed: {exception.Message}");
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(_options.PollIntervalSeconds, 5)), cancellationToken);
            }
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

    private string UniqueInputPath(string originalName)
    {
        var name = Sanitize(originalName);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var candidate = Path.Combine(_options.InputPath, name);
        if (!File.Exists(candidate) && !_jobs.HasInputPath(candidate)) return candidate;

        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        candidate = Path.Combine(_options.InputPath, $"{stem}_{stamp}{extension}");
        var suffix = 0;
        while (File.Exists(candidate) || _jobs.HasInputPath(candidate))
            candidate = Path.Combine(_options.InputPath, $"{stem}_{stamp}-{++suffix}{extension}");
        return candidate;
    }

    private static string UniquePath(string folder, string name)
    {
        Directory.CreateDirectory(folder); var candidate = Path.Combine(folder, name); if (!File.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(name); var extension = Path.GetExtension(name); var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff"); candidate = Path.Combine(folder, $"{stem}_{stamp}{extension}"); var suffix = 0;
        while (File.Exists(candidate)) candidate = Path.Combine(folder, $"{stem}_{stamp}-{++suffix}{extension}"); return candidate;
    }

    private static string BuildAttachmentKey(MailboxMessage message, MailboxAttachment attachment, int attachmentIndex)
    {
        var messageId = string.IsNullOrWhiteSpace(message.MessageId) ? message.Uid : message.MessageId.Trim();
        var partId = string.IsNullOrWhiteSpace(attachment.PartId) ? $"index:{attachmentIndex}" : attachment.PartId.Trim();
        return $"{messageId}|{partId}";
    }

    private async Task DisconnectMailboxAsync()
    {
        if (!_mailbox.IsConnected) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await _mailbox.DisconnectAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { _log("IMAP disconnect timed out after 5s."); }
    }

    private static string StagingName(string sender, string name) => DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff") + "_" + Sanitize(sender) + "_" + Sanitize(name);
    private static string Sanitize(string value) { var name = Path.GetFileName(value).Replace("..", "", StringComparison.Ordinal); foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_'); return string.IsNullOrWhiteSpace(name) ? "attachment.xlsx" : name; }
    private sealed class Counts { public int Received; public int Accepted; public int Rejected; public int Duplicates; }
}