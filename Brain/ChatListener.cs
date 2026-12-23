using System.Collections.Concurrent;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace DeepSeekWorker.Brain;

/// <summary>
/// Parsed chat command directed at the AI worker via the configured trigger prefix.
/// </summary>
public sealed record IncomingChatCommand(
    long SenderId,
    string SenderName,
    string RawMessage,
    string CommandText,
    bool IsPrivate);

/// <summary>
/// Listens to multiplayer ChatBox messages (from host and all farmhands),
/// filters strictly by <see cref="ModConfig.TriggerPrefix"/>, and sends safe replies
/// visible to everyone in the session.
/// </summary>
public sealed class ChatListener
{
    private const int MinTicksBetweenOutgoingMessages = 15; // ~0.25s rate limit
    private const int MaxChatChunkLength = 150;
    private const int MaxOutgoingQueueSize = 20;
    private const double DuplicateSuppressSeconds = 5.0;

    private static ChatListener? _instance;
    private static bool _isSendingBotMessage;

    private readonly IMonitor _monitor;
    private readonly Func<ModConfig> _getConfig;
    private readonly ConcurrentQueue<IncomingChatCommand> _incomingQueue = new();
    private readonly ConcurrentQueue<string> _outgoingQueue = new();
    private readonly object _dedupLock = new();

    private string _lastEnqueuedNormalized = string.Empty;
    private DateTime _lastEnqueuedUtc = DateTime.MinValue;
    private int _ticksSinceLastSend = MinTicksBetweenOutgoingMessages;

    public ChatListener(IMonitor monitor, Func<ModConfig> getConfig)
    {
        _monitor = monitor;
        _getConfig = getConfig;
        _instance = this;
    }

    /// <summary>Patch <see cref="ChatBox.receiveChatMessage"/> to intercept all incoming chat.</summary>
    public void ApplyPatches(Harmony harmony)
    {
        var receiveMethod = AccessTools.Method(
            typeof(ChatBox),
            nameof(ChatBox.receiveChatMessage),
            new[]
            {
                typeof(long),
                typeof(int),
                typeof(LocalizedContentManager.LanguageCode),
                typeof(string)
            });

        if (receiveMethod == null)
        {
            _monitor.Log("Could not find ChatBox.receiveChatMessage to patch!", LogLevel.Error);
            return;
        }

        harmony.Patch(
            original: receiveMethod,
            postfix: new HarmonyMethod(typeof(ChatListener), nameof(ChatBox_ReceiveChatMessage_Postfix)));

        _monitor.Log("ChatListener patched ChatBox.receiveChatMessage successfully.", LogLevel.Info);
    }

    /// <summary>
    /// Thread-safe method to enqueue a chat message to be broadcast to all players in multiplayer.
    /// </summary>
    public void EnqueueReply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        string normalized = text.Replace("\r", " ").Replace("\n", " ").Trim();
        if (normalized.Length == 0)
            return;

        // Anti-spam guard: suppress identical consecutive chat messages within 5s & cap queue size so chat can never flood/freeze!
        lock (_dedupLock)
        {
            DateTime now = DateTime.UtcNow;
            if (string.Equals(_lastEnqueuedNormalized, normalized, StringComparison.Ordinal) &&
                (now - _lastEnqueuedUtc).TotalSeconds < DuplicateSuppressSeconds)
            {
                return;
            }
            _lastEnqueuedNormalized = normalized;
            _lastEnqueuedUtc = now;
        }

        while (_outgoingQueue.Count >= MaxOutgoingQueueSize)
            _outgoingQueue.TryDequeue(out _);

        string prefix = _getConfig().ReplyPrefix ?? string.Empty;
        int maxPayload = Math.Max(40, MaxChatChunkLength - prefix.Length);

        for (int offset = 0; offset < normalized.Length; offset += maxPayload)
        {
            int len = Math.Min(maxPayload, normalized.Length - offset);
            string chunk = normalized.Substring(offset, len).Trim();
            if (chunk.Length == 0)
                continue;

            string full = prefix + chunk;
            // Prevent accidental slash-command interpretation in ChatBox.textBoxEnter
            if (full.StartsWith('/'))
                full = " " + full;

            _outgoingQueue.Enqueue(full);
        }
    }

    /// <summary>
    /// Try to dequeue the next incoming command triggered with the configured prefix.
    /// </summary>
    public bool TryDequeueCommand(out IncomingChatCommand? command)
    {
        return _incomingQueue.TryDequeue(out command);
    }

    /// <summary>
    /// Drain outgoing messages on the main game thread with rate limiting.
    /// </summary>
    public void OnUpdateTicked()
    {
        _ticksSinceLastSend++;
        if (_ticksSinceLastSend < MinTicksBetweenOutgoingMessages)
            return;

        if (!Context.IsWorldReady || Game1.chatBox == null)
            return;

        if (_outgoingQueue.TryDequeue(out string? message) && !string.IsNullOrEmpty(message))
        {
            SendImmediateOnMainThread(message);
            _ticksSinceLastSend = 0;
        }
    }

    /// <summary>Clear queued incoming/outgoing chat messages (e.g. on returning to title).</summary>
    public void ClearQueues()
    {
        while (_incomingQueue.TryDequeue(out _)) { }
        while (_outgoingQueue.TryDequeue(out _)) { }
    }

    private void SendImmediateOnMainThread(string message)
    {
        try
        {
            _isSendingBotMessage = true;
            Game1.chatBox?.textBoxEnter(message);
        }
        catch (Exception ex)
        {
            _monitor.Log($"Failed to send chat message '{message}': {ex.Message}", LogLevel.Warn);
        }
        finally
        {
            _isSendingBotMessage = false;
        }
    }

    private static void ChatBox_ReceiveChatMessage_Postfix(
        long sourceFarmer,
        int chatKind,
        LocalizedContentManager.LanguageCode language,
        string message)
    {
        _ = language;
        var inst = _instance;
        if (inst == null || _isSendingBotMessage)
            return;

        var config = inst._getConfig();
        if (!config.Enabled || !Context.IsWorldReady)
            return;

        // Only process regular public chat and private whispers; ignore system/error notifications
        if (chatKind != ChatBox.chatMessage && chatKind != ChatBox.privateMessage)
            return;

        if (string.IsNullOrWhiteSpace(message))
            return;

        long myId = Game1.player?.UniqueMultiplayerID ?? 0;
        if (!config.AllowSelfChatCommands && sourceFarmer == myId)
            return;

        string trimmed = message.Trim();

        // Ignore our own reply prefix defensively
        if (!string.IsNullOrEmpty(config.ReplyPrefix) &&
            trimmed.StartsWith(config.ReplyPrefix.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!TryExtractTriggeredBody(trimmed, config.TriggerPrefix, out string commandBody))
            return;

        Farmer? sender = Game1.GetPlayer(sourceFarmer);
        string senderName = sender?.Name ?? $"Player({sourceFarmer})";

        inst._monitor.Log(
            $"[ChatCmd] From '{senderName}' (id={sourceFarmer}, private={chatKind == ChatBox.privateMessage}): {commandBody}",
            LogLevel.Info);

        inst._incomingQueue.Enqueue(new IncomingChatCommand(
            SenderId: sourceFarmer,
            SenderName: senderName,
            RawMessage: trimmed,
            CommandText: commandBody,
            IsPrivate: chatKind == ChatBox.privateMessage));
    }

    /// <summary>
    /// Checks whether <paramref name="message"/> begins with <paramref name="prefix"/>
    /// at a valid boundary (whitespace, punctuation, end-of-string, or CJK/non-ASCII text).
    /// </summary>
    private static bool TryExtractTriggeredBody(string message, string? prefix, out string body)
    {
        body = string.Empty;
        string effectivePrefix = string.IsNullOrWhiteSpace(prefix) ? "a" : prefix.Trim();

        if (!message.StartsWith(effectivePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        if (message.Length == effectivePrefix.Length)
        {
            body = string.Empty;
            return true;
        }

        char next = message[effectivePrefix.Length];
        // Avoid matching normal English words like "apple" / "about" / "ai" when prefix is "a"
        bool prefixEndsAsciiAlphaNum = effectivePrefix.Length > 0 && IsAsciiAlphaNum(effectivePrefix[^1]);
        if (prefixEndsAsciiAlphaNum && IsAsciiAlphaNum(next))
            return false;

        string rest = message.Substring(effectivePrefix.Length).TrimStart(' ', '\t', ':', '：', ',', '，');
        body = rest.Trim();
        return true;
    }

    private static bool IsAsciiAlphaNum(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
}
