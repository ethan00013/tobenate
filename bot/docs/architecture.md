# architecture

## threads

* **network thread** (`net/connection.cs`): reads frames, decompresses, raises `PacketReceived`.
  `core/bot.cs` routes by protocol state: login and configuration packets are handled right there (the state machine
  must advance before the next packet is read, and compression must switch on immediately); play packets are queued.
* **tick thread** (`core/tickloop.cs`): 20 tps, drift corrected. drains the play queue, then runs one game tick.

## one game tick (`Bot.Tick`)

1. handle queued play packets (`net/handlers/playhandler.cs`)
2. once the chunk under the player exists: send `PlayerLoaded` (like the client's level load tracker)
3. every behaviour sets the input keys / look target (`behaviors/`, and the ai `Brain` - see [ai.md](ai.md)). digging,
   placing, attacking and item use send their packets here, before the movement packets, like the vanilla client
4. `LookController.Tick` turns the head
5. `PlayerPhysics.Tick(input)` simulates the tick
6. `MovementSender.SendChanges` sends input / sprint / position packets (same logic as `LocalPlayer.sendChanges`)
7. `InventoryManager.Tick` runs the next step of an inventory click script; digger / placer / item user cooldowns tick
8. `ChatManager.Tick` releases one queued chat line (rate limited), world memory is saved every few seconds
9. `ClientTickEnd` is sent

## protocol

packet ids are the registration order in `GameProtocols` / `ConfigurationProtocols` / `LoginProtocols` /
`HandshakeProtocols`; `tools/genids` turns that into `net/protocol/packetids.cs` so ids are never typed by hand.
field layouts are read from each packet's `STREAM_CODEC` in the decompiled source. things that differ from older
versions and are easy to get wrong (all verified against 26.3):

* protocol version **777**; `ClientboundLoginFinished` = game profile + session uuid.
* paged long arrays in paletted containers have **no length prefix**; the size is implied by the bit width.
* `ServerboundMovePlayer*` carry one flag byte (bit0 on ground, bit1 horizontal collision); sneaking is sent in
  `ServerboundPlayerInput`, not in a player command.
* entity movement uses `VecDelta` (1/4096 block steps, optionally several chained steps) and `PositionPath`.
* chat: unsigned messages carry an empty acknowledged set and checksum 0; the server only needs `ChatAck` offsets so its
  tracking window keeps advancing.
* the player entity type id is 159 (checked against the live server); the bot also recognises players by tab list uuid.
* item stacks: clientbound data component patches are **not length prefixed**, so every component an item can carry has
  to be decoded to find the next one (`items/itemstackreader.cs`); an unknown one ends that update, not the connection.
* container clicks are sent with an empty changed-slot map and `carried = EMPTY`; the server applies the click and
  sends back every slot that differs (and the cursor only when it is not empty), so the local cursor resets to empty on
  every click. scripts wait for those updates before the next click.
* the arm swing is `ServerboundPunchPacket` (empty); attacking is `ServerboundAttackPacket(entityId)`; attacking an item or
  xp orb gets the client kicked.
* `ClientboundSetTimePacket` carries world clocks (registry ids from configuration registry data), not a day time long.
* digging must add up progress per tick exactly like the client: the server rejects a finished break below 70%.

## physics

`physics/playerphysics.cs` is a line by line port of the client player. the call chain is
`LocalPlayer.aiStep -> LivingEntity.aiStep -> travel -> (travelInAir | travelInFluid) -> Entity.move -> collide`.
details that matter for "feels like a player":

* float vs double arithmetic matches the original (speed attributes, `0.98F` input scaling, vanilla's lookup-table sin/cos)
* `Entity.collide` uses the 26.x step-up algorithm (candidate step heights from collider y coordinates)
* block friction comes from the supporting block (`CollisionGetter.findSupportingBlock`), not just the block below
* `Player.getFlyingSpeed` (0.026 while sprinting in the air) - this alone separates sprint-jump from a plain sprint
* sneaking on an edge uses `Player.maybeBackOffFromEdge`

## world data

`data/blocks.json` is produced by `tools/blockdump/BlockDump.java`, which boots the real game registries
(`Bootstrap.bootStrap()`) and writes, for each of the 35,723 block states, its collision boxes, block friction / speed /
jump factors, fluid kind and level. regenerate it when the game version changes.

careful: booting the registries does **not** bind tags (no data pack is loaded), so `state.is(SomeTag)` is always false
there. fluid kinds are therefore classified by fluid type and climbable blocks by name; an earlier version used
`FluidTags.WATER` and every water/lava state came out as "other fluid" (no swimming, no lava avoidance).

`tools/gamedump` adds `data/game.json` (items with tool rules / food / armor / attack stats, block hardness and tool
requirements, per state flags and properties, entity types, static registry ids) and, from the jar's data pack,
`recipes.json`, `tags.json` and `loot.json`. run `bash tools/gamedump/run.sh`.

## adding a behaviour

implement `IBehavior` (`behaviors/ibehavior.cs`): `Tick(bot, ref input)` runs every tick before physics. set keys on
`input`, aim with `bot.Look`, talk with `bot.Chat.Say`. register it in the `Bot` constructor.

for survival work, write a task instead (`ai/tasks/bottask.cs`): `Update` runs every tick, `Run(child)` hands control
to a sub task until it finishes, and `brain.Planner` / `brain.Knowledge` answer "how do i get x" and "what do i have".
see [ai.md](ai.md).
