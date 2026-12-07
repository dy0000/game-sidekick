# DST dedicated-server scenarios

Run a scenario against a DST installation with Python:

```powershell
python scripts/dst-engine-check.py "D:/Games/Don't Starve Together" scripts/dst-scenarios/core/player-commands.lua
```

The runner reads the first line of each Lua file. `hub=true` starts a private local Hub; `fixture=none` needs no model fixture. The `caves-scene` and `caves-relay` fixtures use a second shard. `caves-relay` also checks the relayed Hub traffic. `--client-room` allows time to join from a Steam client. `--model-profile` is optional and available only for the isolated dialogue scenario.

| Scenario | Hub fixture | Checks |
| --- | --- | --- |
| [caves/autoplan-and-shard-transfer.lua](caves/autoplan-and-shard-transfer.lua) | caves-scene | Check autonomous planning and transfer between surface and caves. |
| [caves/hub-order-relay.lua](caves/hub-order-relay.lua) | caves-relay | Relay Hub orders, acknowledgements and observations across shards. |
| [caves/transfer-recovery.lua](caves/transfer-recovery.lua) | caves-scene | Recover companion transfer across reload or owner movement. |
| [core/camp-logistics.lua](core/camp-logistics.lua) | none | Manage camp supplies and facilities. |
| [core/fire-farming-and-revival.lua](core/fire-farming-and-revival.lua) | none | Respond to fire, tend crops, replant and revive. |
| [core/free-roam-and-follow.lua](core/free-roam-and-follow.lua) | none | Switch between autonomous work and following the owner. |
| [core/gear-seasons-and-bosses.lua](core/gear-seasons-and-bosses.lua) | none | Handle equipment, seasonal danger and boss encounters. |
| [core/kitchen-save.lua](core/kitchen-save.lua) | none | Persist kitchen work through a save and reload. |
| [core/outing-roasting-and-farming.lua](core/outing-roasting-and-farming.lua) | none | Propose outings and exercise roasting, beebox and watering actions. |
| [core/overnight-order.lua](core/overnight-order.lua) | none | Resume a work order after overnight survival. |
| [core/owner-delivery.lua](core/owner-delivery.lua) | none | Deliver verified supplies to the requesting player. |
| [core/owner-rejoin.lua](core/owner-rejoin.lua) | none | Reconnect a saved companion to its owner on rejoin. |
| [core/player-commands.lua](core/player-commands.lua) | none | Handle player commands and ordered work. |
| [core/travel-safety.lua](core/travel-safety.lua) | none | Check survival and travel safety under threats. |
| [core/withdraw-and-build.lua](core/withdraw-and-build.lua) | none | Withdraw building supplies and place camp structures. |
| [core/wood-order.lua](core/wood-order.lua) | none | Gather and deliver a requested quantity of wood. |
| [model/autonomous-decisions.lua](model/autonomous-decisions.lua) | workflow | Drive autonomous decisions and player replies with model fixtures. |
| [model/dialogue.lua](model/dialogue.lua) | dialogue | Use model dialogue with an isolated synthetic companion. |
| [model/multi-companion-banter.lua](model/multi-companion-banter.lua) | banter | Check offline and model dialogue between multiple companions. |
| [ui/chat-hud-and-minimap.lua](ui/chat-hud-and-minimap.lua) | none | Exercise public chat routing, the HUD and minimap. |
| [ui/client-room.lua](ui/client-room.lua) | none | Open a private room for manual client HUD verification. |
| [ui/supplies-gear-warmth-and-fishing.lua](ui/supplies-gear-warmth-and-fishing.lua) | none | Exercise supplies, equipment, warmth, fishing and HUD controls. |
