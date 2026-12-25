-- Shard state, transferred companions and Hub event/order relay.
local GLOBAL = _G
local SidekickManager = require("sidekick/manager")
local SidekickBridge = require("sidekick/bridge")

local ShardRelay = { handlers = {} }
local SendShard

function ShardRelay.Configure(sender)
    SendShard = sender
end

function SidekickManager:ForwardOrder(shard, order)
    if GLOBAL.Shard_IsWorldAvailable(shard) then
        -- Reserve on Master until the cave reports the new roster.
        if order.op == "summon" then
            local name, err = self:SummonName(order.name)
            if not name then return false, err, "host", "房主", "partner_limit" end
            self.summon_seq = (self.summon_seq or 0) + 1
            order.ticket = self.bridge.session_id .. ":" .. self.summon_seq
            order.name = name
            self.pending_summons[order.ticket] = {name=name, deadline=GLOBAL.GetStaticTime() + 15}
        end
        SendShard("sidekick_relay_order", shard, GLOBAL.json.encode(order))
        return nil
    end
    return false, nil, "host", "房主", "shard_forward_failed"
end

function SidekickManager:RequestSummon(player)
    if self.bridge then return self:SummonPartner(player) end
    if not GLOBAL.Shard_IsWorldAvailable(GLOBAL.SHARDID.MASTER) then
        return false, "地表暂未连接，无法确认伙伴名额。"
    end
    SendShard("sidekick_request_summon", GLOBAL.SHARDID.MASTER, player.userid)
end

ShardRelay.handlers.sidekick_request_summon = function(shard, userid)
    if not SidekickManager.bridge or type(userid) ~= "string" then return end
    local ok, msg = SidekickManager:ForwardOrder(tostring(shard), {op="summon", caller_userid=userid})
    if ok == false then GLOBAL.TheNet:SystemMessage("[AI伙伴] " .. (msg or "洞穴暂未连接。")) end
end

function SidekickManager:SendHubEvent(kind, actor_id, actor_name, text, extra)
    if self.bridge then
        self.bridge:QueueEvent(kind, actor_id, actor_name, text, extra)
    elseif GLOBAL.TheWorld:HasTag("cave") and GLOBAL.Shard_IsWorldAvailable(GLOBAL.SHARDID.MASTER) then
        SendShard("sidekick_relay_event", GLOBAL.SHARDID.MASTER, GLOBAL.json.encode({
            kind = kind, actor_id = actor_id, actor_name = actor_name, text = text, extra = extra,
        }))
    end
end

function SidekickManager:PublishHubStatus()
    for shard in pairs(GLOBAL.Shard_GetConnectedShards()) do
        SendShard("sidekick_hub_status", shard, self:IsHubConnected(), self:IsModelActive())
    end
end

function SidekickManager:RemoteSnapshots()
    local now = GLOBAL.GetStaticTime()
    for shard, snapshot in pairs(self.remote_shards) do
        if now - snapshot.received > 8 or not GLOBAL.Shard_IsWorldAvailable(shard) then
            self.remote_shards[shard] = nil
        end
    end
    return self.remote_shards
end

function SidekickManager:PublishCavesSnapshot(ticket)
    if not GLOBAL.Shard_IsWorldAvailable(GLOBAL.SHARDID.MASTER) then
        self.hub_connected, self.hub_model_enabled = false, false
        return
    end
    local payload, host = self:BuildSyncPayload()
    local ledger = GLOBAL.TheWorld.components.sidekick_transfers
    local waiting, travelling = {}, {}
    for id, p in pairs(ledger.waiting) do waiting[id] = p.sidekick_name end
    for id, entry in pairs(ledger.outgoing) do
        travelling[id] = {name=entry.payload.sidekick_name, generation=entry.generation}
    end
    local active = #payload.peers > 0 or host ~= nil or next(waiting) ~= nil or next(travelling) ~= nil
    if active or self.caves_sync_active ~= false or ticket then
        SendShard("sidekick_caves_sync", GLOBAL.SHARDID.MASTER, GLOBAL.json.encode({
            peers = payload.peers, host = host and payload.host, host_is_owner = self:IsHostOwner(host) == true,
            online_count = payload.game_data.online_count, waiting = waiting, travelling = travelling, ticket = ticket,
        }))
    end
    self.caves_sync_active = active
end

function SidekickManager:SerializePartner(p)
    local payload = {
        hp_pct = p.components.health:GetPercent(),
        hunger_pct = p.components.hunger:GetPercent(),
        temp = p.components.temperature:GetCurrent(),
        items = {},
    }
    p:OnSave(payload)
    local inv = p.components.inventory
    local function add(item, slot, equipped)
        local record = item:GetSaveRecord()
        record.slot, record.equipped = slot, equipped
        record.count = item.components.stackable and item.components.stackable:StackSize() or 1
        table.insert(payload.items, record)
    end
    for slot, item in pairs(inv.itemslots) do add(item, slot) end
    for slot, item in pairs(inv.equipslots) do add(item, slot, true) end
    if inv.activeitem then add(inv.activeitem) end
    return payload
end

function SidekickManager:SpawnTransferredPartner(payload, player)
    self:PrunePartners()
    for _, p in ipairs(self.partners) do
        if p.sidekick_id == payload.sidekick_id then return end
    end
    local p = GLOBAL.SpawnPrefab("sidekick_partner")
    local pos = player:GetPosition()
    local offset = GLOBAL.FindWalkableOffset(pos, player.Transform:GetRotation() * GLOBAL.DEGREES, 2.5, 8, true)
    p.Transform:SetPosition((offset and pos + offset or pos):Get())
    p:OnLoad(payload)
    -- A saved landmark position only makes sense on its original shard.
    if p.sidekick_directive == "outing" then self:ClearOuting(p) end
    local data = { items = {}, equip = {} }
    for _, record in ipairs(payload.items) do
        if record.equipped then
            data.equip[record.slot] = record
        elseif record.slot then
            data.items[record.slot] = record
        else
            data.activeitem = record
        end
    end
    p.components.inventory:OnLoad(data)
    p.components.health:SetPercent(payload.hp_pct)
    p.components.hunger:SetPercent(payload.hunger_pct)
    if type(payload.temp) == "number" then p.components.temperature:SetTemperature(payload.temp) end
    p.components.follower:SetLeader(player)
    p.components.knownlocations:RememberLocation("home", pos)
    self:RegisterPartner(p)
    p:SayLine(GLOBAL.TheWorld:HasTag("cave") and "我也跟着进洞穴啦！" or "回到地面啦！")
    return p
end

local function RemoveTransferredItem(item)
    local container = item.components.container
    if container then container:ForEachItem(RemoveTransferredItem) end
    item:Remove()
end

local function SendTransfer(entry)
    SendShard("sidekick_receive_transfer", entry.to, entry.generation, GLOBAL.json.encode(entry.payload))
end

local function AcceptWaiting(ledger, player)
    for id, payload in pairs(ledger.waiting) do
        if payload.sidekick_owner == player.userid then
            SidekickManager:SpawnTransferredPartner(payload, player)
            ledger.waiting[id] = nil
        end
    end
end

ShardRelay.handlers.sidekick_request_transfer = function(from_shard, userid)
    if tostring(from_shard) == GLOBAL.TheShard:GetShardId() or type(userid) ~= "string" then return end
    local ledger = GLOBAL.TheWorld.components.sidekick_transfers
    -- An owner may have left before the previous delivery reached this shard.
    for _, payload in pairs(ledger.waiting) do
        if payload.sidekick_owner == userid then SendTransfer(ledger:Send(payload, from_shard)) end
    end
    SidekickManager:PrunePartners()
    for i = #SidekickManager.partners, 1, -1 do
        local p = SidekickManager.partners[i]
        if p.sidekick_owner == userid then
            local entry = ledger:Send(SidekickManager:SerializePartner(p), from_shard)
            SendTransfer(entry)
            -- The outbox now owns the items; the source must not keep a playable copy.
            p.components.inventory:ForEachItem(RemoveTransferredItem)
            p:Remove()
        end
    end
end

ShardRelay.handlers.sidekick_receive_transfer = function(from_shard, generation, body)
    if tostring(from_shard) == GLOBAL.TheShard:GetShardId() or type(generation) ~= "number" or type(body) ~= "string" then return end
    local ok, payload = pcall(GLOBAL.json.decode, body)
    if not ok or type(payload) ~= "table" or type(payload.sidekick_owner) ~= "string"
        or type(payload.sidekick_id) ~= "string" or type(payload.items) ~= "table" then return end
    local ledger, id = GLOBAL.TheWorld.components.sidekick_transfers, payload.sidekick_id
    if not ledger:Receive(payload, generation) then
        ledger:CheckSaved()
        if (ledger.durable[id] or 0) >= generation then
            SendShard("sidekick_transfer_saved", from_shard, id, generation)
        end
        return
    end
    local userid = payload.sidekick_owner
    if SidekickManager.bridge then
        local remote = ledger.remote_rosters[tostring(from_shard)]
        if remote then remote[id] = nil end
    else
        SidekickManager:PublishCavesSnapshot()
    end
    for _, player in ipairs(GLOBAL.AllPlayers) do
        if player.userid == userid and player:IsValid() then
            AcceptWaiting(ledger, player)
            return
        end
    end
    SendShard("sidekick_locate_owner", nil, userid)
end

ShardRelay.handlers.sidekick_locate_owner = function(from, userid)
    for _, player in ipairs(GLOBAL.AllPlayers) do
        if player.userid == userid and player:IsValid() then
            SendShard("sidekick_request_transfer", from, userid)
            return
        end
    end
end

ShardRelay.handlers.sidekick_transfer_saved = function(from, id, generation)
    local outgoing = GLOBAL.TheWorld.components.sidekick_transfers.outgoing
    local entry = outgoing[id]
    if entry and entry.to == tostring(from) and entry.generation == generation then outgoing[id] = nil end
end

ShardRelay.handlers.sidekick_hub_status = function(shard, connected, model_enabled)
    if tostring(shard) == GLOBAL.SHARDID.MASTER and GLOBAL.TheWorld:HasTag("cave") then
        SidekickManager.hub_connected = connected == true
        SidekickManager.hub_model_enabled = model_enabled == true
    end
end

ShardRelay.handlers.sidekick_caves_sync = function(shard, body)
    if not SidekickManager.bridge then return end
    local snapshot = GLOBAL.json.decode(body)
    local ledger = GLOBAL.TheWorld.components.sidekick_transfers
    local roster = snapshot.waiting or {}
    for _, peer in ipairs(snapshot.peers) do roster[peer.actor_id] = peer.name end
    for id, transfer in pairs(snapshot.travelling or {}) do
        if transfer.generation > (ledger.latest[id] or 0) then roster[id] = transfer.name end
    end
    for id in pairs(roster) do
        local entry = ledger.outgoing[id]
        -- Inventory stays in the outbox until a durable ACK.
        if entry and entry.to == tostring(shard) then entry.delivered = true end
    end
    ledger.remote_rosters[tostring(shard)] = roster
    if next(roster) then ledger.auto_summoned_once = true end
    if snapshot.ticket then SidekickManager.pending_summons[snapshot.ticket] = nil end
    snapshot.received = GLOBAL.GetStaticTime()
    SidekickManager.remote_shards[tostring(shard)] = (#snapshot.peers > 0 or snapshot.host) and snapshot or nil
end

ShardRelay.handlers.sidekick_relay_event = function(_, body)
    if not SidekickManager.bridge then return end
    local event = GLOBAL.json.decode(body)
    SidekickManager:SendHubEvent(event.kind, event.actor_id, event.actor_name, event.text, event.extra)
end

ShardRelay.handlers.sidekick_relay_order = function(shard, body)
    if tostring(shard) ~= GLOBAL.SHARDID.MASTER or not GLOBAL.TheWorld:HasTag("cave") then return end
    local order = GLOBAL.json.decode(body)
    local ok, detail, actor_id, actor_name, reason = SidekickManager:ApplyHubOrder(order)
    if order.op == "summon" then
        SidekickManager:PublishCavesSnapshot(order.ticket)
        if not order.order_id then GLOBAL.TheNet:SystemMessage("[AI伙伴] " .. detail) end
    end
    if order.order_id and ok ~= nil then
        SendShard("sidekick_relay_ack", shard, order.order_id, ok, detail, actor_id, actor_name, reason)
    end
end

ShardRelay.handlers.sidekick_relay_ack = function(_, order_id, accepted, detail, actor_id, actor_name, reason)
    local bridge = SidekickManager.bridge
    if bridge then
        local ok = SidekickManager:FinishHubOrder(order_id, accepted, detail, actor_id, actor_name, reason)
        if ok ~= nil then bridge:QueueAck(order_id, ok, detail, actor_id, actor_name, reason) end
    end
end

function ShardRelay.InitWorld(world, hub_port, partner_count)
    if not world.ismastersim then return end
    world:AddComponent("sidekick_transfers")
    local ledger = world.components.sidekick_transfers
    local connected = {}
    world:DoStaticPeriodicTask(10, function()
        local now = {}
        for shard in pairs(GLOBAL.Shard_GetConnectedShards()) do
            now[shard] = true
            if not connected[shard] then
                for _, player in ipairs(GLOBAL.AllPlayers) do
                    if player.userid then SendShard("sidekick_request_transfer", shard, player.userid) end
                end
            end
        end
        connected = now
        for _, entry in pairs(ledger.outgoing) do
            if GLOBAL.Shard_IsWorldAvailable(entry.to) then SendTransfer(entry) end
        end
    end)
    if world.ismastershard and not world:HasTag("cave") then
        SidekickManager.bridge = SidekickBridge.New(SidekickManager, hub_port)
        SidekickManager.bridge:Start(world)
        world:DoStaticPeriodicTask(2, function() SidekickManager:PublishHubStatus() end)
    elseif world:HasTag("cave") then
        world:DoStaticPeriodicTask(2, function() SidekickManager:PublishCavesSnapshot() end)
    end

    world:ListenForEvent("ms_playerjoined", function(_, player)
        local userid = player.userid
        AcceptWaiting(ledger, player)
        if userid and next(GLOBAL.Shard_GetConnectedShards()) then
            SendShard("sidekick_request_transfer", nil, userid)
        end
        world:DoTaskInTime(3.0, function()
            if not player or not player:IsValid() then return end
            SidekickManager:PrunePartners()
            for _, p in ipairs(SidekickManager.partners) do
                local follower = p.components.follower
                if player.userid and (p.sidekick_owner == player.userid or (not p.sidekick_owner and not follower.leader)) then
                    follower:SetLeader(player)
                end
            end
            if not world.ismastershard or world:HasTag("cave")
                or ledger.auto_summoned_once or not SidekickManager.auto_summon then
                return
            end
            if next(SidekickManager:PartnerRoster()) then
                ledger.auto_summoned_once = true
                return
            end
            local count = math.max(1, math.min(3, partner_count))
            for _ = 1, count do
                SidekickManager:SummonPartner(player)
            end
        end)
    end)

    world:WatchWorldState("cycles", function()
        SidekickManager:PrunePartners()
        local day = (world.state.cycles or 0) + 1
        for _, p in ipairs(SidekickManager.partners) do
            local w = p.sidekick_work or {}
            local summary = string.format(
                "第 %d 天收工总结：采集 %d · 砍树 %d · 挖矿 %d",
                math.max(1, day - 1),
                w.gathered or 0,
                w.chopped or 0,
                w.mined or 0
            )
            SidekickManager:SendHubEvent("work_summary", p.sidekick_id, p.sidekick_name, summary)
            p.sidekick_work = { gathered = 0, chopped = 0, mined = 0, stored = 0, fueled = 0 }
        end
    end)
end


return ShardRelay
