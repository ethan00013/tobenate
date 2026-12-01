using Tobenate.Core;
using Tobenate.Net.Io;
using Tobenate.Net.Packets;
using Tobenate.Net.Protocol;
using Tobenate.Util;

namespace Tobenate.Net.Handlers;

/// <summary>handles clientbound packets of the login state (runs on the network thread).</summary>
public sealed class LoginHandler
{
    private readonly Bot _bot;

    public LoginHandler(Bot bot) => _bot = bot;

    public void Handle(InboundPacket p)
    {
        var r = p.Reader();
        switch (p.Id)
        {
            case ClientboundLogin.LoginDisconnect:
                // login disconnects carry a json text component
                _bot.Disconnect("disconnected during login: " + r.ReadString());
                break;

            case ClientboundLogin.Hello:
                // the server wants encryption => it is running in online mode and verifies a microsoft account
                _bot.Disconnect("server is in online-mode (needs a real microsoft account). set online-mode=false in server.properties");
                break;

            case ClientboundLogin.LoginCompression:
                _bot.SetCompression(r.ReadVarInt());
                break;

            case ClientboundLogin.LoginFinished:
                OnLoginFinished(r);
                break;

            case ClientboundLogin.CustomQuery:
            {
                int txn = r.ReadVarInt();
                // we do not understand any login plugin channel: answer "not understood" (empty payload)
                _bot.Send(new PacketWriter(ServerboundLogin.CustomQueryAnswer).WriteVarInt(txn).WriteBool(false).ToArray());
                break;
            }

            case ClientboundLogin.CookieRequest:
            {
                string key = r.ReadString();
                _bot.Send(new PacketWriter(ServerboundLogin.CookieResponse).WriteString(key).WriteBool(false).ToArray());
                break;
            }

            default:
                Log.Debug($"unhandled login packet 0x{p.Id:X2}");
                break;
        }
    }

    private void OnLoginFinished(PacketReader r)
    {
        // GameProfile: uuid, name, properties
        var uuid = r.ReadUuid();
        string name = r.ReadString();
        _bot.Uuid = uuid;
        Log.Info($"logged in as {name} ({uuid})");

        _bot.Send(LoginPackets.LoginAcknowledged());
        _bot.State = ProtocolState.Configuration;

        // what the vanilla client sends as soon as configuration starts
        _bot.Send(ConfigurationPackets.Brand("vanilla"));
        _bot.Send(ConfigurationPackets.ClientInformation(_bot.Config.Language, _bot.Config.ViewDistance));
    }
}
