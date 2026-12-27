using LanVoice.Core.Protocol;

namespace LanVoice.Core.Session;

/// <summary>
/// Server-side chat state: the last <see cref="Capacity"/> messages with edits, deletions and reactions.
/// All methods are thread-safe and return the new state of the affected message (null = rejected).
/// </summary>
public sealed class ChatStore
{
    public const int MaxTextLength = 4000;
    public const int MaxReactionsPerMessage = 20;
    public const int MaxEmojiLength = 16;

    private readonly object _sync = new();
    private readonly LinkedList<ChatMessageInfo> _order = new();
    private readonly Dictionary<long, LinkedListNode<ChatMessageInfo>> _byId = new();
    private readonly Action<ChatAttachment>? _onAttachmentEvicted;
    private long _nextId;

    public ChatStore(int capacity = 100, Action<ChatAttachment>? onAttachmentEvicted = null)
    {
        Capacity = Math.Max(1, capacity);
        _onAttachmentEvicted = onAttachmentEvicted;
    }

    public int Capacity { get; }

    public IReadOnlyList<ChatMessageInfo> Snapshot()
    {
        lock (_sync)
            return _order.ToList();
    }

    public ChatMessageInfo? Get(long messageId)
    {
        lock (_sync)
            return _byId.TryGetValue(messageId, out var node) ? node.Value : null;
    }

    public ChatMessageInfo? Post(ushort fromPeerId, string nickname, string? text, ChatAttachment? attachment, long? replyToId = null)
    {
        string cleaned = CleanText(text);
        if (cleaned.Length == 0 && attachment == null)
            return null;

        List<ChatAttachment>? evicted = null;
        ChatMessageInfo info;
        lock (_sync)
        {
            long? reply = replyToId is long r && _byId.ContainsKey(r) ? r : null;
            info = new ChatMessageInfo(
                ++_nextId,
                fromPeerId,
                nickname,
                cleaned,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                attachment,
                reply);

            _byId[info.MessageId] = _order.AddLast(info);
            while (_order.Count > Capacity)
            {
                var oldest = _order.First!.Value;
                _byId.Remove(oldest.MessageId);
                _order.RemoveFirst();
                if (oldest.Attachment != null && _onAttachmentEvicted != null)
                {
                    evicted ??= [];
                    evicted.Add(oldest.Attachment);
                }
            }
        }

        if (evicted != null && _onAttachmentEvicted != null)
        {
            foreach (var att in evicted)
                _onAttachmentEvicted(att);
        }
        return info;
    }

    /// <summary>Only the author may edit; attachment-only messages may get a caption.</summary>
    public ChatMessageInfo? Edit(ushort peerId, long messageId, string? text)
    {
        string cleaned = CleanText(text);
        lock (_sync)
        {
            if (!_byId.TryGetValue(messageId, out var node) || node.Value.FromPeerId != peerId)
                return null;
            if (cleaned.Length == 0 && node.Value.Attachment == null)
                return null;
            if (cleaned == node.Value.Text)
                return null;

            node.Value = node.Value with { Text = cleaned, IsEdited = true };
            return node.Value;
        }
    }

    /// <summary>The author or the host (moderator) may delete. Returns a tombstone with IsDeleted = true.</summary>
    public ChatMessageInfo? Delete(ushort peerId, bool isHost, long messageId)
    {
        ChatAttachment? deletedAttachment;
        ChatMessageInfo tombstone;
        lock (_sync)
        {
            if (!_byId.TryGetValue(messageId, out var node))
                return null;
            if (node.Value.FromPeerId != peerId && !isHost)
                return null;

            deletedAttachment = node.Value.Attachment;
            tombstone = node.Value with { Text = "", Attachment = null, Reactions = null, IsDeleted = true };
            _order.Remove(node);
            _byId.Remove(messageId);
        }

        if (deletedAttachment != null)
            _onAttachmentEvicted?.Invoke(deletedAttachment);
        return tombstone;
    }

    /// <summary>Adds the reaction if the peer has not reacted with this emoji yet, removes it otherwise.</summary>
    public ChatMessageInfo? ToggleReaction(ushort peerId, long messageId, string? emoji)
    {
        if (!IsValidEmoji(emoji))
            return null;

        lock (_sync)
        {
            if (!_byId.TryGetValue(messageId, out var node))
                return null;

            var reactions = (node.Value.Reactions ?? []).Select(r => r with { PeerIds = [.. r.PeerIds] }).ToList();
            var existing = reactions.FirstOrDefault(r => r.Emoji == emoji);
            if (existing == null)
            {
                if (reactions.Count >= MaxReactionsPerMessage)
                    return null;
                reactions.Add(new ChatReaction(emoji!, [peerId]));
            }
            else if (existing.PeerIds.Contains(peerId))
            {
                existing.PeerIds.Remove(peerId);
                if (existing.PeerIds.Count == 0)
                    reactions.Remove(existing);
            }
            else
            {
                existing.PeerIds.Add(peerId);
            }

            node.Value = node.Value with { Reactions = reactions.Count == 0 ? null : reactions };
            return node.Value;
        }
    }

    /// <summary>The host or message author may pin or unpin a message.</summary>
    public ChatMessageInfo? TogglePin(ushort peerId, bool isHost, long messageId)
    {
        lock (_sync)
        {
            if (!_byId.TryGetValue(messageId, out var node))
                return null;
            if (node.Value.FromPeerId != peerId && !isHost)
                return null;

            node.Value = node.Value with { IsPinned = !node.Value.IsPinned };
            return node.Value;
        }
    }

    public static string CleanText(string? text)
    {
        string cleaned = (text ?? "").Replace("\r\n", "\n").Trim();
        return cleaned.Length > MaxTextLength ? cleaned[..MaxTextLength] : cleaned;
    }

    public static bool IsValidEmoji(string? emoji) =>
        !string.IsNullOrEmpty(emoji) &&
        emoji.Length <= MaxEmojiLength &&
        !emoji.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || char.IsAsciiLetterOrDigit(c));
}
