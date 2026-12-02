using System.Diagnostics;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace OmpSimple.Email;

public sealed record MailboxAttachment(string PartId, string FileName, long Size);
public sealed record MailboxMessage(string Uid, string MessageId, string Sender, string ReplyTo, string Subject, string References, IReadOnlyList<MailboxAttachment> Attachments);

public sealed class MailKitMailbox : IAsyncDisposable
{
    private readonly EmailReceiverOptions _options;
    private readonly ImapClient _client = new();
    private readonly Dictionary<(string Uid, string PartId), BodyPart> _parts = [];
    private readonly Action<string> _log;
    private IMailFolder? _folder;

    public bool IsConnected => _client.IsConnected;

    public MailKitMailbox(EmailReceiverOptions options, Action<string>? log = null)
    {
        _options = options;
        _log = log ?? Console.WriteLine;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        await _client.ConnectAsync(_options.Host, _options.Port, SecureSocketOptions.SslOnConnect, cancellationToken);
        _log($"IMAP Connect: {timer.Elapsed.TotalSeconds:F1}s");

        timer.Restart();
        await _client.AuthenticateAsync(_options.Username, _options.Password!, cancellationToken);
        _log($"IMAP Authenticate: {timer.Elapsed.TotalSeconds:F1}s");

        timer.Restart();
        var folder = await ResolveFolderAsync(cancellationToken);
        _log($"IMAP Resolve folder: {timer.Elapsed.TotalSeconds:F1}s");
        _folder = folder;

        timer.Restart();
        await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        _log($"IMAP Open folder: {timer.Elapsed.TotalSeconds:F1}s");
    }

    public async Task<IReadOnlyList<MailboxMessage>> GetMessagesAsync(IReadOnlyCollection<string> allowedSenders, CancellationToken cancellationToken)
    {
        var folder = RequireFolder();
        var senderQueries = allowedSenders
            .Where(sender => !string.IsNullOrWhiteSpace(sender))
            .Select(sender => SearchQuery.FromContains(sender.Trim()))
            .ToArray();
        SearchQuery senderQuery = senderQueries.Length == 0 ? SearchQuery.NotSeen : senderQueries[0];
        for (var index = 1; index < senderQueries.Length; index++)
            senderQuery = SearchQuery.Or(senderQuery, senderQueries[index]);
        var query = senderQueries.Length == 0
            ? SearchQuery.NotSeen
            : SearchQuery.And(SearchQuery.NotSeen, senderQuery);

        var timer = Stopwatch.StartNew();
        var ids = await folder.SearchAsync(query, cancellationToken);
        _log($"IMAP Search unread sender: {timer.Elapsed.TotalSeconds:F1}s ({ids.Count} message IDs)");

        timer.Restart();
        var summaries = await folder.FetchAsync(ids, MessageSummaryItems.Envelope | MessageSummaryItems.BodyStructure | MessageSummaryItems.Headers, cancellationToken);
        _log($"IMAP Fetch metadata: {timer.Elapsed.TotalSeconds:F1}s ({summaries.Count} messages)");
        var messages = new List<MailboxMessage>();
        foreach (var summary in summaries)
        {
            var uid = summary.UniqueId.ToString();
            var attachments = new List<MailboxAttachment>();
            if (summary.Body is not null)
            {
                foreach (var part in Flatten(summary.Body))
                {
                    if (part is not BodyPartBasic basic || string.IsNullOrWhiteSpace(basic.FileName)) continue;
                    _parts[(uid, basic.PartSpecifier)] = basic;
                    attachments.Add(new MailboxAttachment(basic.PartSpecifier, basic.FileName, basic.Octets));
                }
            }
            var sender = summary.Envelope?.From?.Mailboxes.FirstOrDefault()?.Address ?? "";
            var replyTo = summary.Envelope?.ReplyTo?.Mailboxes.FirstOrDefault()?.Address ?? sender;
            var messageId = summary.Headers?[HeaderId.MessageId] ?? summary.Envelope?.MessageId ?? "<uid-" + uid + ">";
            var references = summary.Headers?[HeaderId.References] ?? "";
            messages.Add(new MailboxMessage(uid, messageId, sender, replyTo, summary.Envelope?.Subject ?? "", references, attachments));
        }
        return messages;
    }

    public async Task WaitForMailboxChangeAsync(CancellationToken cancellationToken)
    {
        var folder = RequireFolder();
        using var done = new CancellationTokenSource();
        using var refresh = new CancellationTokenSource(TimeSpan.FromSeconds(_options.IdleRefreshSeconds));
        using var registration = refresh.Token.Register(static state => ((CancellationTokenSource)state!).Cancel(), done);
        EventHandler<EventArgs> changed = (_, _) => done.Cancel();
        folder.CountChanged += changed;
        folder.UnreadChanged += changed;
        try
        {
            _log($"IMAP IDLE waiting; refresh every {_options.IdleRefreshSeconds}s...");
            await _client.IdleAsync(done.Token, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Mailbox event or refresh timer ended IDLE normally.
        }
        finally
        {
            folder.CountChanged -= changed;
            folder.UnreadChanged -= changed;
            done.Cancel();
        }
    }

    public async Task DownloadAsync(MailboxMessage message, MailboxAttachment attachment, Stream destination, CancellationToken cancellationToken)
    {
        var folder = RequireFolder();
        if (!_parts.TryGetValue((message.Uid, attachment.PartId), out var part)) throw new InvalidOperationException("Attachment summary is unavailable.");
        var entity = await folder.GetBodyPartAsync(new UniqueId(uint.Parse(message.Uid)), part, cancellationToken);
        if (entity is not MimePart mimePart || mimePart.Content is null) throw new InvalidOperationException("Attachment body is not MIME content.");
        await mimePart.Content.DecodeToAsync(destination, cancellationToken);
    }

    public Task MarkReadAsync(MailboxMessage message, CancellationToken cancellationToken) =>
        RequireFolder().AddFlagsAsync(new UniqueId(uint.Parse(message.Uid)), MessageFlags.Seen, true, cancellationToken);

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        if (!_client.IsConnected) return;
        var timer = Stopwatch.StartNew();
        await _client.DisconnectAsync(true, cancellationToken);
        _log($"IMAP Disconnect: {timer.Elapsed.TotalSeconds:F1}s");
    }

    public ValueTask DisposeAsync() { _client.Dispose(); return ValueTask.CompletedTask; }

    private async Task<IMailFolder> ResolveFolderAsync(CancellationToken cancellationToken)
    {
        try { return await _client.GetFolderAsync(_options.Folder, cancellationToken); }
        catch (FolderNotFoundException)
        {
            var target = _options.Folder.Trim();
            foreach (var personal in _client.PersonalNamespaces)
            {
                var root = await _client.GetFolderAsync(personal.Path, cancellationToken);
                var folders = await root.GetSubfoldersAsync(false, cancellationToken);
                var match = folders.FirstOrDefault(folder => string.Equals(folder.Name, target, StringComparison.OrdinalIgnoreCase) || string.Equals(folder.FullName, target, StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
            }
            throw new FolderNotFoundException("IMAP folder not found: '" + _options.Folder + "'. Enable Gmail label 'Show in IMAP'.");
        }
    }

    private IMailFolder RequireFolder() => _folder ?? throw new InvalidOperationException("Mailbox is not connected.");
    private static IEnumerable<BodyPart> Flatten(BodyPart part)
    {
        if (part is BodyPartMultipart multipart) foreach (var child in multipart.BodyParts.SelectMany(Flatten)) yield return child;
        else yield return part;
    }
}