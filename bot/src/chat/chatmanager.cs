using Tobenate.Net.Packets;
using Tobenate.Util;

namespace Tobenate.Chat;

/// <param name="IsConsole">typed into this process (the console window or the website), never a player in game. a player can
/// pick any name on an offline server, "console" included, so the name is never what grants console rights.</param>
public sealed record ChatMessage(string? Sender, string Text, bool IsSystem, bool IsConsole = false);

/// <summary>sends and receives chat; keeps the "last seen messages" offset the server expects us to advance.</summary>
public sealed class ChatManager
{
    private readonly Action<byte[]> _send;
    private int _pendingAck;
    private readonly Queue<string> _outbox = new();
    private int _cooldown;

    public event Action<ChatMessage>? MessageReceived;

    public ChatManager(Action<byte[]> send) => _send = send;

    /// <summary>queue a chat line (or a /command). messages go out at a human-like rate.</summary>
    public void Say(string text)
    {
        if (!string.IsNullOrWhiteSpace(text)) _outbox.Enqueue(text);
    }

    /// <summary>called every game tick; releases at most one queued message per cooldown period.</summary>
    public void Tick()
    {
        if (_cooldown > 0) _cooldown--;
        if (_cooldown == 0 && _outbox.Count > 0)
        {
            SendNow(_outbox.Dequeue());
            _cooldown = 10;   // half a second between messages, well under the server's spam limits
        }
    }

    private void SendNow(string text)
    {
        if (text.StartsWith('/'))
        {
            _send(PlayPackets.ChatCommand(text[1..]));
        }
        else
        {
            if (text.Length > 256) text = text[..256];
            // ServerboundChatPacket carries the offset of messages seen since the last ack
            _send(PlayPackets.Chat(text, _pendingAck));
            _pendingAck = 0;
        }
        Log.Chat($"<me> {text}");
    }

    /// <summary>a signed player message arrived; the server tracks it until we advance the window.</summary>
    public void OnSignedMessage()
    {
        _pendingAck++;
        if (_pendingAck > 64)
        {
            _send(PlayPackets.ChatAck(_pendingAck));
            _pendingAck = 0;
        }
    }

    public void OnMessage(ChatMessage msg)
    {
        Log.Chat(msg.Sender != null ? $"<{msg.Sender}> {msg.Text}" : msg.Text);
        MessageReceived?.Invoke(msg);
    }

    public void Reset()
    {
        _pendingAck = 0;
        _outbox.Clear();
    }
}
