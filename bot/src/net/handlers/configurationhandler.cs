using Tobenate.Core;
using Tobenate.Net.Io;
using Tobenate.Net.Packets;
using Tobenate.Net.Protocol;
using Tobenate.Nbt;
using Tobenate.Text;
using Tobenate.Util;

namespace Tobenate.Net.Handlers;

/// <summary>handles clientbound packets of the configuration state (runs on the network thread).</summary>
public sealed class ConfigurationHandler
{
    private readonly Bot _bot;

    public ConfigurationHandler(Bot bot) => _bot = bot;

    public void Handle(InboundPacket p)
    {
        var r = p.Reader();
        switch (p.Id)
        {
            case ClientboundConfiguration.KeepAlive:
                _bot.Send(ConfigurationPackets.KeepAlive(r.ReadLong()));
                break;

            case ClientboundConfiguration.Ping:
                _bot.Send(ConfigurationPackets.Pong(r.ReadInt()));
                break;

            case ClientboundConfiguration.Disconnect:
                _bot.Disconnect("kicked during configuration: " + TextComponent.ToPlain(NbtReader.ReadNetwork(r)));
                break;

            case ClientboundConfiguration.SelectKnownPacks:
            {
                // answer with the same packs: we are a vanilla 26.3 client, so the server may skip sending registry contents
                int n = r.ReadVarInt();
                var packs = new List<KnownPack>(n);
                for (int i = 0; i < n; i++) packs.Add(new KnownPack(r.ReadString(), r.ReadString(), r.ReadString()));
                _bot.Send(ConfigurationPackets.SelectKnownPacks(packs));
                break;
            }

            case ClientboundConfiguration.RegistryData:
            {
                // ClientboundRegistryDataPacket: registry id, then (entry id, optional nbt data) in network id order
                string registry = r.ReadString();
                int n = r.ReadVarInt();
                var names = new List<string>(n);
                for (int i = 0; i < n; i++)
                {
                    names.Add(Items.SyncedRegistries.Strip(r.ReadString()));
                    if (r.ReadBool()) NbtReader.ReadNetwork(r);
                }
                Items.SyncedRegistries.Set(registry, names);
                Log.Debug($"registry {registry}: {n} entries");
                break;
            }

            case ClientboundConfiguration.FinishConfiguration:
                _bot.Send(ConfigurationPackets.FinishConfiguration());
                _bot.EnterPlay();
                Log.Info("configuration finished, entering play");
                break;

            case ClientboundConfiguration.CookieRequest:
            {
                string key = r.ReadString();
                _bot.Send(new PacketWriter(ServerboundConfiguration.CookieResponse).WriteString(key).WriteBool(false).ToArray());
                break;
            }

            case ClientboundConfiguration.ResourcePackPush:
            {
                // pretend to accept and load the pack: ACCEPTED, DOWNLOADED, SUCCESSFULLY_LOADED
                var id = r.ReadUuid();
                foreach (int action in new[] { 3, 4, 0 })
                    _bot.Send(new PacketWriter(ServerboundConfiguration.ResourcePack).WriteUuid(id).WriteVarInt(action).ToArray());
                break;
            }

            case ClientboundConfiguration.CodeOfConduct:
                Log.Info("server code of conduct: " + r.ReadString());
                _bot.Send(ConfigurationPackets.AcceptCodeOfConduct());
                break;

            case ClientboundConfiguration.Transfer:
                _bot.Disconnect("server requested a transfer to " + r.ReadString() + ":" + r.ReadVarInt() + " (not supported)");
                break;

            default:
                // registry data, tags, enabled features, server links... not needed for a headless client
                Log.Debug($"ignored configuration packet 0x{p.Id:X2}");
                break;
        }
    }
}
