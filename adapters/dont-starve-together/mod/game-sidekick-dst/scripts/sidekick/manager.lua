-- The shared manager for this Lua VM (also exposed to engine scenarios).
local GLOBAL = _G
local Policy = require("sidekick/policy")

local SidekickManager = {
    partners = {},
    claims = Policy.NewClaimTable(),
    auto_summon = true,
    default_persona = "生存伙伴",
    bridge = nil,
    pending_summons = {},
    remote_shards = {},
}

GLOBAL.SidekickManager = SidekickManager

function SidekickManager:Configure(auto_summon, persona, appearance, combat)
    self.auto_summon, self.default_persona = auto_summon, persona
    self.appearance, self.combat_default = appearance, combat
end

function SidekickManager:BumpTurn(p)
    p.sidekick_turn = (p.sidekick_turn or 0) + 1
end

function SidekickManager:IsHubConnected()
    return (self.bridge and self.bridge.connected) or self.hub_connected == true
end

function SidekickManager:IsModelActive()
    return self:IsHubConnected() and self.hub_model_enabled == true
end

function SidekickManager:IsHostOwner(player)
    return player and player.userid and GLOBAL.TheNet:GetIsServerOwner(player.userid)
end

function SidekickManager:RegisterPartner(inst)
    if not inst or not inst:IsValid() then return end
    for _, existing in ipairs(self.partners) do
        if existing == inst then return end
    end
    table.insert(self.partners, inst)
    if GLOBAL.TheWorld:HasTag("cave") then self:PublishCavesSnapshot() end
    self:SendHubEvent("peer_online", inst.sidekick_id, inst.sidekick_name, inst.sidekick_name .. " 已来到营地报道！")
end

function SidekickManager:UnregisterPartner(inst)
    if not inst then return end
    self.claims:ReleasePartner(inst.sidekick_id)
    for i = #self.partners, 1, -1 do
        if self.partners[i] == inst or not self.partners[i]:IsValid() then
            table.remove(self.partners, i)
        end
    end
end

function SidekickManager:PrunePartners()
    for i = #self.partners, 1, -1 do
        if not self.partners[i] or not self.partners[i]:IsValid() then
            table.remove(self.partners, i)
        end
    end
end

function SidekickManager:FindHostPlayer()
    local first
    for _, p in ipairs(GLOBAL.AllPlayers or {}) do
        if p:IsValid() then
            if self:IsHostOwner(p) then return p end
            if not first and not p:HasTag("playerghost") then first = p end
        end
    end
    return first or (GLOBAL.AllPlayers or {})[1]
end

function SidekickManager:RemoteHostShard(local_host)
    if self:IsHostOwner(local_host) then return nil end
    local fallback
    for shard, snapshot in pairs(self:RemoteSnapshots()) do
        if snapshot.host_is_owner then return shard end
        if not local_host and snapshot.host then fallback = shard end
    end
    return fallback
end

function SidekickManager:SetAutoSummon(enabled, silent)
    self.auto_summon = enabled == true
    if not silent and GLOBAL.TheNet then
        GLOBAL.TheNet:SystemMessage("[AI伙伴] 进房自动召唤已" .. (self.auto_summon and "开启" or "关闭"))
    end
end

function SidekickManager:UpdateDefaultPersona(name)
    if type(name) == "string" and #name > 0 then
        self.default_persona = name
    end
end

-- A travelling partner may appear in several records until both shards save.
function SidekickManager:PartnerRoster()
    self:PrunePartners()
    local ledger = GLOBAL.TheWorld.components.sidekick_transfers
    local roster = {}
    for _, p in ipairs(self.partners) do roster[p.sidekick_id] = p.sidekick_name end
    for id, p in pairs(ledger.waiting) do roster[id] = p.sidekick_name end
    for id, entry in pairs(ledger.outgoing) do
        if self.bridge and not entry.delivered then roster[id] = entry.payload.sidekick_name end
    end
    for _, remote in pairs(ledger.remote_rosters) do
        for id, name in pairs(remote) do roster[id] = name end
    end
    for ticket, pending in pairs(self.pending_summons) do
        if pending.deadline > GLOBAL.GetStaticTime() then
            roster[ticket] = pending.name
        else
            self.pending_summons[ticket] = nil
        end
    end
    return roster
end

function SidekickManager:SummonName(custom_name)
    local count, names = 0, {}
    for _, name in pairs(self:PartnerRoster()) do
        count = count + 1
        names[name] = true
    end
    if count >= 4 then return nil, "地表和洞穴合计最多同时陪伴 4 位 AI 伙伴啦！" end
    local slot = 0
    while names[Policy.DefaultPartnerName(slot)] do slot = slot + 1 end
    local custom = type(custom_name) == "string" and #custom_name > 0 and not names[custom_name]
    return custom and custom_name or Policy.DefaultPartnerName(slot), slot
end

function SidekickManager:SummonPartner(host_player, custom_name)
    local name, slot = self:SummonName(custom_name)
    if not name then return false, slot end
    local host = host_player or self:FindHostPlayer()
    if not host or not host:IsValid() then
        return false, "等待房主进入世界后再召唤 AI 伙伴。"
    end

    local idx = #self.partners
    local partner = GLOBAL.SpawnPrefab("sidekick_partner")
    if not partner then
        return false, "生成 AI 伙伴实体失败。"
    end

    local x, _, z = host.Transform:GetWorldPosition()
    local angle = idx * 1.6
    partner.Transform:SetPosition(x + math.cos(angle) * 2.5, 0, z + math.sin(angle) * 2.5)
    partner.sidekick_owner = host.userid
    partner.sidekick_name = name
    partner.sidekick_persona = self.default_persona
    partner.sidekick_perms = Policy.DefaultPermissions(self.combat_default)
    partner.sidekick_directive = nil
    partner.sidekick_goal = "自主采集资源、照看营地火堆，和队友分工求生。"
    partner.components.named:SetName(partner.sidekick_name)
    partner:ApplyAppearance(Policy.DefaultPartnerBuild(slot, self.appearance))
    partner.components.follower:SetLeader(host)
    partner.components.knownlocations:RememberLocation("home", host:GetPosition())

    self:RegisterPartner(partner)
    GLOBAL.TheWorld.components.sidekick_transfers.auto_summoned_once = true
    partner:SayLine("嗨！" .. partner.sidekick_name .. " 报到，我先在附近收集点物资，有事随时叫我！")
    return true, "已召唤 AI 伙伴「" .. partner.sidekick_name .. "」到你身边！"
end

function SidekickManager:DismissPartner(target)
    local name = target.sidekick_name
    target:SayLine("先回营地歇会儿啦，有需要再叫我！")
    target:DoTaskInTime(0.6, function()
        if target:IsValid() then
            target.components.inventory:DropEverything()
            target:Remove()
        end
    end)
    return true, "已让 AI 伙伴「" .. name .. "」暂别营地。"
end

function SidekickManager:FindPartner(peer_id, caller)
    self:PrunePartners()
    if #self.partners == 0 then
        return nil, "当前没有在线伙伴，输入 /ai 召唤 即可拉一位过来。"
    end
    local named = type(peer_id) == "string" and #peer_id > 0
    local fallback
    for _, p in ipairs(self.partners) do
        if not caller or self:CanDirectPartner(caller, p) then
            if named and p.sidekick_id == peer_id then return p end
            if not named or p.sidekick_name == peer_id then
                if not fallback or (not fallback.sidekick_owner and p.sidekick_owner and caller) then
                    fallback = p
                end
            end
        end
    end
    if fallback then return fallback end
    if named then return nil, "找不到可指挥的伙伴「" .. peer_id .. "」，输入 /ai 状态 查看。" end
    return nil, "当前没有可指挥的伙伴，输入 /ai 召唤 即可拉一位过来。"
end

function SidekickManager:CanDirectPartner(player, p)
    return not p.sidekick_owner or p.sidekick_owner == player.userid
end

function SidekickManager:ClearOuting(p)
    p.sidekick_proposal, p.sidekick_outing = nil, nil
    if p.sidekick_directive == "outing" then
        p:FinishDirective()
        return true
    end
end

return SidekickManager
