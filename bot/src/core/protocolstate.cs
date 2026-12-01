namespace Tobenate.Core;

/// <summary>which phase of the minecraft protocol the connection is in.</summary>
public enum ProtocolState
{
    Handshaking,
    Login,
    Configuration,
    Play,
    Disconnected
}
