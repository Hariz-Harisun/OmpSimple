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
    private IMailFolder? _folder;

    public MailKitMailbox(EmailReceiverOptions options) => _options = options;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await _client.ConnectAsync(_options.Host, _options.Port, SecureSocketOptions.SslOnConnect, cancellationToken);
        await _client.AuthenticateAsync(_options.Username, _options.Password!, cancellationToken);
        var folder = await ResolveFolderAsync(cancellationToken);
        _folder = folder;
        await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
    }

    public async Task<IReadOnlyList<MailboxMessage>> GetUnreadAsync(CancellationToken cancellationToken)
    {
        var folder = RequireFolder();
        var ids = await folder.SearchAsync(SearchQuery.NotSeen, cancellationToken);
        var summaries = await folder.FetchAsync(ids, MessageSummaryItems.Envelope | MessageSummaryItems.BodyStructure | MessageSummaryItems.Headers, cancellationToken);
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
        if (_client.IsConnected) await _client.DisconnectAsync(true, cancellationToken);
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