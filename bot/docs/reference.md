# decompiled source reference

minecraft has shipped unobfuscated jars since 26.1, so decompiling gives real names. the decompiled 26.3 sources live in

```
work/mc26.3/src/client/   ~7300 classes (everything the client has, includes shared server code)
work/mc26.3/src/server/   the dedicated server
```

regenerate / switch version: `powershell -File bot/tools/decompile/decompile.ps1 -Version 26.3`
(downloads the jars from mojang, unpacks the server bundler, decompiles with vineflower).

## where to look

| question | file (under `src/client/net/minecraft/`) |
| --- | --- |
| packet ids per state | `network/protocol/{handshake,login,configuration,game}/*Protocols.java` (registration order = id) |
| a packet's fields | `network/protocol/game/<Name>Packet.java` -> `STREAM_CODEC` |
| helper codecs | `network/codec/ByteBufCodecs.java`, `network/FriendlyByteBuf.java`, `network/LpVec3.java`, `network/protocol/game/VecDelta.java` |
| what the client sends each tick | `client/player/LocalPlayer.java` (`sendChanges`, `sendPosition`, `aiStep`) |
| how packets are handled | `client/multiplayer/ClientPacketListener.java` |
| player movement | `world/entity/Entity.java` (`move`, `collide`), `LivingEntity.java` (`aiStep`, `travel*`), `player/Player.java` |
| chunk / block formats | `world/level/chunk/LevelChunkSection.java`, `PalettedContainer.java`, `network/protocol/game/ClientboundLevelChunkPacketData.java` |
| chat | `network/chat/*`, `client/multiplayer/ClientPacketListener.java` (`sendChat`) |
| server side validation (why it kicked us) | `src/server/.../ServerGamePacketListenerImpl.java`, `network/chat/LastSeenMessagesValidator.java` |

`docs/packet_ids.txt` is the generated id table for quick lookup; `src/net/protocol/packetids.cs` is the same data as c# constants.

## regenerating generated files

```
python -I tools/genids/gen_cs.py   work/mc26.3/src/client  src/net/protocol/packetids.cs
python -I tools/genids/gen_ids.py  work/mc26.3/src/client  docs/packet_ids.txt
```

block data (needs the server jar and its `libraries` folder on the classpath):

```
javac -cp <server-26.3.jar;libraries/*> -d tools/blockdump/out tools/blockdump/BlockDump.java
java  -cp tools/blockdump/out;<server-26.3.jar;libraries/*> BlockDump data/blocks.json
```

## testing against a server

```
cd work/testserver && tail -f /dev/null | java -jar server.jar nogui   # online-mode=false, port 25566, rcon 25576 (password: rcon.password in its server.properties)
                                                     # (stdin must stay open: the server stops on EOF)
python tools/dev/rcon.py "op tobenate"
run.bat --port 25566 --debug
```

`tools/dev/rcon.py "data get entity tobenate Pos"` shows what the server believes the bot's state is, which is the ground
truth for checking physics. a flat test platform plus the console commands `!walk <s> !sprint <s> !hop <s> !back <s>
!strafel <s> !stop` (console only) print the distance covered, see the numbers in the readme.
