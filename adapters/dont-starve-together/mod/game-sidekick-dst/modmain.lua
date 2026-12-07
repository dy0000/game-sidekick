GLOBAL.setmetatable(env, { __index = function(_, k) return GLOBAL.rawget(GLOBAL, k) end })

PrefabFiles = {
    "sidekick_partner",
}

Assets = {
    Asset("ATLAS", "modicon.xml"),
    Asset("IMAGE", "modicon.tex"),
}

local Policy = GLOBAL.require("sidekick/policy")
local Outings = GLOBAL.require("sidekick/outings")
local SidekickBridge = GLOBAL.require("sidekick/bridge")
local Supplies = GLOBAL.require("sidekick/supplies")

local CFG_AUTO_SUMMON = GetModConfigData("auto_summon") ~= false
local CFG_PARTNER_COUNT = tonumber(GetModConfigData("partner_count")) or 1
local CFG_APPEARANCE = GetModConfigData("partner_appearance") or "wilson"
local CFG_PERSONA = GetModConfigData("default_persona") or "生存伙伴"
local CFG_ALLOW_COMBAT = GetModConfigData("allow_combat_default") == true
local CFG_HUB_PORT = tonumber(GetModConfigData("hub_port"))

local SidekickManager = {
    partners = {},
    claims = Policy.NewClaimTable(),
    auto_summon = CFG_AUTO_SUMMON,
    default_persona = CFG_PERSONA,
    bridge = nil,
    auto_summoned_once = false,
    remote_shards = {},
}

GLOBAL.SidekickManager = SidekickManager

local function SendShard(name, shard, ...)
    SendModRPCToShard(GetShardModRPC(modname, name), shard, ...)
end

function SidekickManager:IsHubConnected()
    return (self.bridge and self.bridge.connected) or self.hub_connected == true
end

function SidekickManager:IsModelActive()
    return self:IsHubConnected() and self.hub_model_enabled == true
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

local function IsHostOwner(player)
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
            if IsHostOwner(p) then return p end
            if not first and not p:HasTag("playerghost") then first = p end
        end
    end
    return first or (GLOBAL.AllPlayers or {})[1]
end

function SidekickManager:RemoteHostShard(local_host)
    if IsHostOwner(local_host) then return nil end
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

function SidekickManager:SummonPartner(host_player, custom_name)
    self:PrunePartners()
    if #self.partners >= 4 then
        return false, "营地最多同时陪伴 4 位 AI 伙伴啦！"
    end
    local host = host_player or self:FindHostPlayer()
    if not host or not host:IsValid() then
        return false, "等待房主进入世界后再召唤 AI 伙伴。"
    end

    local idx = #self.partners
    local names = {}
    for _, p in ipairs(self.partners) do names[p.sidekick_name] = true end
    local slot = 0
    while names[Policy.DefaultPartnerName(slot)] do slot = slot + 1 end
    local partner = GLOBAL.SpawnPrefab("sidekick_partner")
    if not partner then
        return false, "生成 AI 伙伴实体失败。"
    end

    local x, _, z = host.Transform:GetWorldPosition()
    local angle = idx * 1.6
    partner.Transform:SetPosition(x + math.cos(angle) * 2.5, 0, z + math.sin(angle) * 2.5)
    partner.sidekick_owner = host.userid
    partner.sidekick_name = (type(custom_name) == "string" and #custom_name > 0 and not names[custom_name])
        and custom_name or Policy.DefaultPartnerName(slot)
    partner.sidekick_persona = self.default_persona
    partner.sidekick_perms = Policy.DefaultPermissions(CFG_ALLOW_COMBAT)
    partner.sidekick_directive = nil
    partner.sidekick_goal = "自主采集资源、照看营地火堆，和队友分工求生。"
    partner.components.named:SetName(partner.sidekick_name)
    partner:ApplyAppearance(Policy.DefaultPartnerBuild(slot, CFG_APPEARANCE))
    partner.components.follower:SetLeader(host)
    partner.components.knownlocations:RememberLocation("home", host:GetPosition())

    self:RegisterPartner(partner)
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
    if type(peer_id) == "string" and #peer_id > 0 then
        for _, p in ipairs(self.partners) do
            if p.sidekick_id == peer_id or p.sidekick_name == peer_id then
                return p
            end
        end
        return nil, "找不到叫「" .. peer_id .. "」的伙伴，输入 /ai 状态 查看。"
    end
    if caller and caller.userid then
        for _, p in ipairs(self.partners) do
            if p.sidekick_owner == caller.userid then
                return p
            end
        end
    end
    return self.partners[1]
end

local function StopPartner(p)
    p:ClearBufferedAction()
    p.components.combat:DropTarget()
    p.components.locomotor:Clear()
    p.components.locomotor:Stop()
    if p.sg:HasStateTag("fishing") then p.sg:GoToState("idle") end
end

local function CanDirectPartner(player, p)
    return not p.sidekick_owner or p.sidekick_owner == player.userid
end

local ACTIVITY_LABELS = {
    free = "自主求生",
    follow = "跟随",
    cook = "烹饪",
    chop = "砍树",
    mine = "采矿",
    gather = "采集",
    store = "存箱",
    fuel_fire = "添柴",
    camp = "回营",
    combat = "协助战斗",
    fish = "池塘钓鱼",
    dig = "挖树桩",
}

local BUILD_LABELS = {
    firepit = "石头火坑", coldfirepit = "冷火坑", treasurechest = "木箱", researchlab = "科学机器",
    cookpot = "烹饪锅", icebox = "冰箱", lightning_rod = "避雷针",
}

local BUILD_PATTERNS = {
    { "冷火坑", "coldfirepit" },
    { "火坑", "firepit" },
    { "箱子", "treasurechest" },
    { "科学机器", "researchlab" },
    { "一本", "researchlab" },
    { "烹饪锅", "cookpot" },
    { "锅", "cookpot" },
    { "冰箱", "icebox" },
    { "避雷针", "lightning_rod" },
}

local function ParseBuildCommand(text)
    if not (text:find("建") or text:find("造")) or text:find("别建") or text:find("不要建") or text:find("别造") or text:find("不要造") then
        return nil
    end
    for _, entry in ipairs(BUILD_PATTERNS) do
        if text:find(entry[1], 1, true) then return entry[2] end
    end
end

local function ClearOuting(p)
    p.sidekick_proposal, p.sidekick_outing = nil, nil
    if p.sidekick_directive == "outing" then
        p:FinishDirective()
        return true
    end
end

local function ChooseBuild(p, prefab)
    ClearOuting(p)
    StopPartner(p)
    p.sidekick_order, p.sidekick_paused, p.sidekick_directive = nil, false, "build"
    p.sidekick_build_target = prefab
    p.sidekick_give_target = nil
    p.sidekick_goal = "建造" .. BUILD_LABELS[prefab]
    p:SetSidekickJob(p.sidekick_goal)
    return "收到，我去建" .. BUILD_LABELS[prefab] .. "！", true
end

local function ChooseActivity(p, activity, reply)
    if activity == "free" or activity == "auto" then
        ClearOuting(p)
        StopPartner(p)
        p.sidekick_order, p.sidekick_paused, p.sidekick_directive = nil, false, nil
        p.sidekick_build_target, p.sidekick_give_target = nil, nil
        p.sidekick_goal = "自主求生"
        p:SetSidekickJob("自主求生")
        return reply or "好嘞，我自己看着附近情况干活！", true
    end
    local perm = activity == "dig" and "chop" or activity
    if activity ~= "camp" and p.sidekick_perms[perm] == false then
        return (ACTIVITY_LABELS[activity] or activity) .. "权限关着，可以在控制台或用 /ai 开启。", false
    end
    if ClearOuting(p) or p.sidekick_directive ~= activity then StopPartner(p) end
    p.sidekick_order, p.sidekick_paused, p.sidekick_directive = nil, false, activity
    p.sidekick_build_target, p.sidekick_give_target = nil, nil
    p.sidekick_goal = ACTIVITY_LABELS[activity] or activity
    p:SetSidekickJob(p.sidekick_goal)
    return reply, true
end

local function ApplyOutingCommand(p, command, preferred_kind)
    local prop = p.sidekick_proposal
    local active = p.sidekick_directive == "outing" and p.sidekick_outing
    if command == "accept" and prop then
        p.sidekick_proposal = nil
        if not p.sidekick_perms.follow then
            return "跟随权限关着，开启后再一起去吧！", false
        end
        local entity = prop.entity
        if not entity:IsValid() or entity:HasTag("INLIMBO")
            or (entity.components.health and entity.components.health:IsDead()) then
            return "刚才提议的地标已经不在了，咱们另找一处吧。", false
        end
        local x, _, z = entity.Transform:GetWorldPosition()
        StopPartner(p)
        p.sidekick_order, p.sidekick_paused, p.sidekick_directive = nil, false, "outing"
        p.sidekick_build_target, p.sidekick_give_target = nil, nil
        p.sidekick_outing = { kind = prop.kind, label = prop.label, x = x, z = z, skipped = prop.skipped }
        p.sidekick_goal = "前往" .. prop.label
        p:SetSidekickJob(p.sidekick_goal)
        return "好嘞，跟我往" .. prop.label .. "那边走！", true
    elseif command == "cancel" and (prop or active) then
        return ChooseActivity(p, "free", "好嘞，那就不去啦，我继续自主干活！")
    elseif command == "propose" or (command == "change" and (prop or active)) then
        local skipped = {}
        if command == "change" then
            local old = prop or active
            skipped = old.skipped or skipped
            skipped[old.kind] = true
            if active then ChooseActivity(p, "free") end
        end
        local e, label, dist = Outings.ProposeLandmark(p, skipped, preferred_kind)
        if not e then
            if preferred_kind then return "附近没找到这个地标，咱们另找一处吧。", false end
            p.sidekick_proposal = nil
            return command == "change" and "附近暂时没看到别的地标啦，先各自活动吧！"
                or "附近转了一圈暂时没看到特别地标，咱们先各自搜集物资吧！", false
        end
        local x, _, z = e.Transform:GetWorldPosition()
        p.sidekick_proposal = { kind = e.prefab, label = label, x = x, z = z, skipped = skipped, entity = e }
        return "我刚看到附近有" .. label .. "（约 " .. dist .. " 步远），要不要一起过去看看？"
            .. "想去就说「走吧」，不想去也可以说「换个地方」或「算了」。", true
    end
end

local PRODUCTS = {
    { "木头", "log", "chop" }, { "原木", "log", "chop" }, { "木材", "log", "chop" },
    { "石头", "rocks", "mine" }, { "石块", "rocks", "mine" }, { "燧石", "flint", "mine" },
    { "干草", "cutgrass", "gather" }, { "草", "cutgrass", "gather" }, { "树枝", "twigs", "gather" },
    { "浆果", "berries", "gather" },
}

local function ChooseWorkOrder(p, product, count, goal)
    local label, item, kind = product[1], product[2], product[3]
    ClearOuting(p)
    StopPartner(p)
    p.sidekick_order = { item = item, kind = kind, label = label, remaining = count, total = count }
    p.sidekick_paused, p.sidekick_directive = false, "order"
    p.sidekick_build_target, p.sidekick_give_target = nil, nil
    p.sidekick_goal = goal or ("收集 " .. count .. " 个" .. label)
    p:SetSidekickJob(p.sidekick_goal)
    return "收到，准备给你搞 " .. count .. " 个" .. label .. "！", true
end

local function ApplySupplyOrWork(p, directive, item, count, caller_userid)
    if directive == "bag" then
        local summary, has_items = p:BagSummary()
        return (has_items and "我包里现在有：" or "我包里现在") .. summary, true
    elseif directive == "give" then
        ClearOuting(p)
        StopPartner(p)
        p.sidekick_order, p.sidekick_paused, p.sidekick_directive = nil, false, "give"
        p.sidekick_build_target = nil
        p.sidekick_give_target = { item = item, count = count, recipient = caller_userid }
        p.sidekick_goal = "交付物资"
        p:SetSidekickJob(p.sidekick_goal)
        return "好，我来给你送物资！", true
    elseif directive == "fish" then
        return ChooseActivity(p, "fish", "好嘞，我去池塘钓鱼！")
    elseif directive == "dig" then
        return ChooseActivity(p, "dig", "好嘞，我去挖树桩！")
    end
end

local function PausePartner(p)
    ClearOuting(p)
    p.sidekick_paused = true
    StopPartner(p)
    p:SetSidekickJob("已暂停")
end

local function ResumePartner(p)
    if ClearOuting(p) then StopPartner(p) end
    p.sidekick_paused = false
    p:SetSidekickJob(p.sidekick_directive and (p.sidekick_goal or ACTIVITY_LABELS[p.sidekick_directive]) or "自主求生")
    return "好，继续刚才的安排。", true
end

local function IsQuestion(text)
    return text:find("吗") or text:find("多少") or text:find("够不够") or text:find("有没有")
        or text:find("几根") or text:find("几个") or text:find("？") or text:find("?", 1, true)
end

local function InventoryQuestion(p, text)
    if not IsQuestion(text) or not (text:find("有") or text:find("包里") or text:find("还剩")
        or text:find("够") or text:find("多少") or text:find("几根") or text:find("几个")) then return end
    local prefab = Supplies.FindMentioned(text)
    if prefab then
        local _, n = p.components.inventory:Has(prefab, 1)
        return "我包里有 " .. n .. " 个" .. Supplies.Name(prefab) .. "。"
    end
end

function SidekickManager:ApplyOfflineDirective(p, text, caller_userid)
    local t = tostring(text or "")
    local directive, item, count = Supplies.Parse(t)
    if directive then return ApplySupplyOrWork(p, directive, item, count, caller_userid) end
    local outing = Outings.Parse(t)
    if outing then return ApplyOutingCommand(p, outing) end
    local inventory = InventoryQuestion(p, t)
    if inventory then return inventory, true end
    if IsQuestion(t) and not (t:find("帮我") or t:find("请你")) then return end
    local build = ParseBuildCommand(t)
    if build then
        return ChooseBuild(p, build)
    elseif t == "开启烹饪" or t == "关闭烹饪" then
        p.sidekick_perms.cook = (t == "开启烹饪")
        return "已" .. t .. "。", true
    elseif t:find("别打") or t:find("不要打") or t:find("别战斗") or t:find("不要战斗")
        or t:find("关闭战斗") or t:find("停止战斗") then
        p.sidekick_perms.combat = false
        p.components.combat:DropTarget()
        return "好嘞，已关闭主动战斗，专心后勤！", true
    elseif t:find("暂停") or t:find("停下") or t:find("别动") then
        PausePartner(p)
        return "好嘞，我先原地歇着！", true
    elseif t == "恢复" or t == "继续" or t == "继续干活" then
        return ResumePartner(p)
    elseif t:find("自由活动") or t:find("各自行动") or t:find("分开行动") or t:find("自己玩") or t:find("自由发挥") then
        return ChooseActivity(p, "free", "收到，咱们分开行动，我自由探索干活去了！")
    end

    local digits = t:match("(%d+)")
    if digits and (t:find("帮我") or t:find("砍") or t:find("挖") or t:find("采") or t:find("收集") or t:find("捡"))
        and not t:find("不要") and not t:find("别") then
        for _, product in ipairs(PRODUCTS) do
            if t:find(product[1], 1, true) then
                return ChooseWorkOrder(p, product, math.max(1, math.min(99, tonumber(digits))), t)
            end
        end
    end

    if t:find("做饭") or t:find("肉丸") or t:find("烹饪") then
        p.sidekick_perms.cook = true
        return ChooseActivity(p, "cook", "好嘞，我去锅边做顿肉丸！")
    elseif t:find("一起行动") or t:find("一起走") or t:find("结伴") or t:find("跟我走") or t:find("跟着我") or t:find("跟随") then
        return ChooseActivity(p, "follow", "好嘞，咱们一起行动，我跟紧你并沿路照应！")
    elseif t:find("回营地") or t:find("回家") or t:find("回火堆") then
        return ChooseActivity(p, "camp", "收到，我回营地火堆边守着！")
    elseif t:find("砍树") or t:find("木头") then
        return ChooseActivity(p, "chop", "明白，我去砍点木头囤起来！")
    elseif t:find("挖矿") or t:find("石头") or t:find("燧石") then
        return ChooseActivity(p, "mine", "好嘞，我去敲点石头和燧石！")
    elseif t:find("采草") or t:find("树枝") or t:find("浆果") or t:find("采集") then
        return ChooseActivity(p, "gather", "交给我，我去采草、树枝和浆果！")
    elseif t:find("存箱") or t:find("放箱") or t:find("整理") then
        return ChooseActivity(p, "store", "好哒，我把包里物资存回箱子！")
    elseif t:find("添柴") then
        return ChooseActivity(p, "fuel_fire", "收到，我去给营地火堆添柴！")
    elseif t:find("打怪") or t:find("猎狗") or t:find("蜘蛛") or t:find("战斗") then
        if ClearOuting(p) then StopPartner(p) end
        p.sidekick_paused = false
        p.sidekick_perms.combat = true
        return "放心，协助战斗已开启，附近有怪我会帮你一起清！", true
    end
    return nil
end

local function FindChatCaller(p, userid)
    if not userid then return end
    local leader = p.components.follower.leader
    if leader and leader:IsValid() and leader.userid == userid then return leader end
    for _, player in ipairs(GLOBAL.AllPlayers) do
        if player:IsValid() and player.userid == userid then return player end
    end
end

local function ApplyLocalChat(manager, p, text, caller_userid)
    local reply, accepted = manager:ApplyOfflineDirective(p, text, caller_userid)
    if accepted and p.sidekick_directive == "follow" then
        local caller = FindChatCaller(p, caller_userid)
        if caller then p.components.follower:SetLeader(caller) end
    end
    return reply or "收到！我先照常帮着采集和照看营地，想自由聊天可以打开本地控制台接入模型。", accepted
end

function SidekickManager:ApplyOrder(order, target)
    local op = tostring(order.op or "")
    if op == "summon" then
        local host = self:FindHostPlayer()
        local shard = self.bridge and self:RemoteHostShard(host)
        if shard then
            SendShard("sidekick_relay_order", shard, GLOBAL.json.encode(order))
            return nil -- The executing shard supplies the acknowledgement.
        end
        local ok, msg = self:SummonPartner(host, order.name)
        return ok, msg, "host", "房主"
    elseif op == "set_auto_summon" then
        self:SetAutoSummon(order.enabled == true, false)
        return true, self.auto_summon and "已开启进房自动召唤" or "已关闭进房自动召唤", "host", "房主"
    end

    local p, err = target
    if not p then p, err = self:FindPartner(order.peer_id) end
    if not p and self.bridge then
        local peer_id = order.peer_id
        for shard, snapshot in pairs(self:RemoteSnapshots()) do
            for _, peer in ipairs(snapshot.peers) do
                if not peer_id or peer_id == "" or peer_id == peer.actor_id then
                    order.peer_id = peer.actor_id
                    SendShard("sidekick_relay_order", shard, GLOBAL.json.encode(order))
                    return nil
                end
            end
        end
    end
    if not p then
        return false, err or "找不到目标 AI 伙伴", "host", "房主"
    end

    if op ~= "brain_reply" and op ~= "player_chat" and op ~= "set_perms" then
        p.sidekick_turn = (p.sidekick_turn or 0) + 1
    end
    if op == "dismiss" then
        local ok, msg = self:DismissPartner(p)
        return ok, msg, p.sidekick_id, p.sidekick_name
    elseif op == "pause" then
        PausePartner(p)
        p:SayLine("好嘞，我先停下来歇会儿～")
        return true, "已暂停 " .. p.sidekick_name, p.sidekick_id, p.sidekick_name
    elseif op == "resume" then
        local reply = ResumePartner(p)
        p:SayLine(reply)
        return true, "已恢复 " .. p.sidekick_name, p.sidekick_id, p.sidekick_name
    elseif op == "set_goal" or op == "advise" then
        local reply, accepted = self:ApplyOfflineDirective(p, order.text)
        if not reply and Outings.Parse(tostring(order.text or "")) then
            return false, "当前没有待处理的探路提议。", p.sidekick_id, p.sidekick_name
        end
        if not reply then
            if op == "set_goal" and ClearOuting(p) then StopPartner(p) end
            if p.sidekick_directive ~= "outing" then p.sidekick_goal = tostring(order.text or p.sidekick_goal) end
        end
        p:SayLine(reply or "收到你的安排啦，我这就看着办！")
        return accepted ~= false, reply or "新目标已生效", p.sidekick_id, p.sidekick_name
    elseif op == "set_perms" then
        local key = tostring(order.key or "")
        if p.sidekick_perms[key] ~= nil then
            p.sidekick_perms[key] = order.enabled == true
            if key == "combat" and not p.sidekick_perms.combat then p.components.combat:DropTarget() end
            return true, key .. "=" .. (order.enabled and "开" or "关"), p.sidekick_id, p.sidekick_name
        end
        return false, "未知权限：" .. key, p.sidekick_id, p.sidekick_name
    elseif op == "player_chat" then
        local prefix = order.mode == "remember" and "记住 " or (order.mode == "forget" and "忘掉 " or "")
        self:PlayerMessage(p, prefix .. tostring(order.text or ""), false)
        return true, "已把消息转给 " .. p.sidekick_name, p.sidekick_id, p.sidekick_name
    elseif op == "brain_reply" then
        if order.turn ~= (p.sidekick_turn or 0) then
            return false, "玩家已更新安排，忽略先前的回应。", p.sidekick_id, p.sidekick_name
        end
        if order.mode == "chat" and not order.used_model and order.fallback_text then
            local reply, accepted = ApplyLocalChat(self, p, order.fallback_text, order.caller_userid)
            p:SayLine(reply, "local")
            return accepted ~= false, reply, p.sidekick_id, p.sidekick_name
        end
        local banter = order.mode == "banter"
        local autonomous = order.mode == "plan" or banter
        if (banter and p.sidekick_paused) or (order.mode == "plan" and not Outings.CanAutoPlan(p)) then
            return false, "当前分工不适用自动计划", p.sidekick_id, p.sidekick_name
        end
        local d = tostring(order.directive or "")
        if banter and d ~= "" and (p.sidekick_directive or not Outings.CanAutoPlan(p)) then d = "" end
        local build = d:match("^build:([%w_]+)$")
        local give, count = d:match("^give:([%w_]+):(%d+)$")
        local item, quantity = d:match("^order:([%w_]+):(%d+)$")
        local outing = d:match("^outing:(%w+)$")
        local landmark = d:match("^outing:propose:([%w_]+)$")
        local reply, accepted
        if build and BUILD_LABELS[build] then
            reply, accepted = ChooseBuild(p, build)
        elseif landmark or outing == "propose" or (outing and not autonomous) then
            reply, accepted = ApplyOutingCommand(p, landmark and "propose" or outing, landmark)
            if not reply then
                return false, "当前没有待处理的探路提议。", p.sidekick_id, p.sidekick_name
            end
        elseif not autonomous and give and (give == "all" or Supplies.IsNamed(give)) then
            local n = tonumber(count)
            reply, accepted = ApplySupplyOrWork(p, "give", give ~= "all" and give or nil,
                n > 0 and math.min(n, 99) or nil, order.caller_userid)
        elseif not autonomous and item then
            for _, product in ipairs(PRODUCTS) do
                if product[2] == item then
                    if p.sidekick_perms[product[3]] == false then
                        reply, accepted = ACTIVITY_LABELS[product[3]] .. "权限关着，暂时接不了这项委托。", false
                    else
                        reply, accepted = ChooseWorkOrder(p, product, math.max(1, math.min(99, tonumber(quantity))))
                    end
                    break
                end
            end
            if not reply then return false, "未知物资：" .. item, p.sidekick_id, p.sidekick_name end
        elseif d == "fish" or d == "dig" or (d == "bag" and not autonomous) then
            reply, accepted = ApplySupplyOrWork(p, d)
        elseif not autonomous and d == "pause" then
            PausePartner(p)
        elseif not autonomous and d == "resume" then
            reply, accepted = ResumePartner(p)
        elseif not autonomous and d == "combat_off" then
            p.sidekick_perms.combat = false
            p.components.combat:DropTarget()
        elseif ACTIVITY_LABELS[d] and (d ~= "follow" or not autonomous) then
            if not autonomous or (p.sidekick_directive or "free") ~= d then
                local caller = d == "follow" and FindChatCaller(p, order.caller_userid)
                if d == "follow" and order.caller_userid and not caller then
                    return false, "请求同行的玩家已离开。", p.sidekick_id, p.sidekick_name
                end
                reply, accepted = ChooseActivity(p, d)
                if accepted and caller then p.components.follower:SetLeader(caller) end
            end
        elseif d ~= "" then
            return false, "未知行动指令：" .. d, p.sidekick_id, p.sidekick_name
        end
        if accepted ~= false and type(order.reply) == "string" and order.reply ~= "" then
            p:SayLine(order.reply, order.used_model and "model" or "local", order.mode)
        elseif reply then
            p:SayLine(reply, "local")
        end
        return accepted ~= false, (accepted == false and reply) or "已收到回复与行动指令", p.sidekick_id, p.sidekick_name
    end

    return false, "未知指令：" .. op, p.sidekick_id, p.sidekick_name
end

local function InitPartnerSummary(net)
    local summary = GLOBAL.net_string(net.GUID, "sidekick.summary", "sidekick_summary_dirty")
    net.sidekick_summary = summary
    if not GLOBAL.TheWorld.ismastersim then return end
    net:DoPeriodicTask(1.5, function()
        SidekickManager:PrunePartners()
        local partners = {}
        for i, p in ipairs(SidekickManager.partners) do
            local health, hunger = p.components.health, p.components.hunger
            partners[i] = {
                id = p.sidekick_id, name = p.sidekick_name, owner = p.sidekick_owner,
                hp = math.floor(health.currenthealth + 0.5), max_hp = health.maxhealth,
                hunger = math.floor(hunger.current + 0.5), max_hunger = hunger.max,
                job = p.sidekick_job, paused = p.sidekick_paused,
                directive = p.sidekick_directive or "free", perms = p.sidekick_perms,
                bag = p:BagSummary(4), build = p.sidekick_build,
            }
        end
        local encoded = GLOBAL.json.encode(partners)
        if encoded ~= summary:value() then summary:set(encoded) end
    end, 0)
end

AddPrefabPostInit("forest_network", InitPartnerSummary)
AddPrefabPostInit("cave_network", InitPartnerSummary)

function SidekickManager:BuildSyncPayload(session_id, events, acks)
    self:PrunePartners()
    local world = GLOBAL.TheWorld
    local host = self:FindHostPlayer()
    local hx, hz = 0, 0
    local host_name = "房主"
    if host and host:IsValid() then
        local x, _, z = host.Transform:GetWorldPosition()
        hx, hz = math.floor(x + 0.5), math.floor(z + 0.5)
        host_name = host:GetDisplayName() or "房主"
    end

    local peers, seen = {}, {}
    for _, p in ipairs(self.partners) do
        local px, _, pz = p.Transform:GetWorldPosition()
        local scene = Outings.Scene(p)
        seen[p.sidekick_id] = true
        table.insert(peers, {
            actor_id = p.sidekick_id,
            name = p.sidekick_name,
            persona = p.sidekick_persona,
            running = not p.sidekick_paused,
            turn = p.sidekick_turn or 0,
            phase = p.sidekick_paused and "paused" or "running",
            shard_id = GLOBAL.TheShard:GetShardId(),
            location = (world and world:HasTag("cave")) and "洞穴" or "地表",
            tile = { math.floor(px + 0.5), math.floor(pz + 0.5) },
            vitals = {
                hp = math.floor((p.components.health and p.components.health.currenthealth or 0) + 0.5),
                max_hp = math.floor((p.components.health and p.components.health.maxhealth or 150) + 0.5),
                energy = math.floor((p.components.hunger and p.components.hunger.current or 0) + 0.5),
                max_energy = math.floor((p.components.hunger and p.components.hunger.max or 150) + 0.5),
            },
            free_slots = p:FreeBagSlots(),
            supplies = scene.supplies,
            bag_summary = scene.bag_summary,
            holding = scene.holding,
            gear = scene.gear,
            wetness = scene.wetness,
            temperature = scene.temperature,
            nearby_teammate = scene.nearby_teammate,
            landmark = scene.landmark,
            nearby_landmarks = scene.nearby_landmarks,
            camp_structures = scene.camp_structures,
            pending_proposal = scene.pending_proposal,
            active_outing = scene.active_outing,
            storage = scene.storage,
            threat = scene.threat,
            activity = scene.activity,
            conversation = p.sidekick_conversation,
            active_job = p.sidekick_job or "自主求生",
            goal = p.sidekick_goal or "",
            permissions = Policy.EnabledPermissionList(p.sidekick_perms),
            verified_ledger = p.sidekick_work,
        })
    end

    local day = (world and world.state and world.state.cycles or 0) + 1
    local season = world and world.state and world.state.season or "autumn"
    local phase = world and world.state and world.state.phase or "day"
    local season_cn = ({ autumn = "秋", winter = "冬", spring = "春", summer = "夏" })[season] or season
    local phase_cn = ({ day = "白天", dusk = "黄昏", night = "黑夜" })[phase] or phase

    local payload = {
        session_id = session_id,
        world_id = tostring(world and world.meta and world.meta.session_identifier or "dst_world"),
        clock = {
            day = day,
            season = season,
            phase = phase,
            raining = world.state.israining,
            date = string.format("第 %d 天 · %s · %s", day, season_cn, phase_cn),
        },
        host = {
            name = host_name,
            location = (world and world:HasTag("cave")) and "洞穴" or "永恒领域",
            tile = { hx, hz },
        },
        peers = peers,
        game_data = {
            online_count = #(GLOBAL.AllPlayers or {}),
            partner_count = #peers,
            auto_summon = self.auto_summon,
            season = season_cn,
            phase = phase_cn,
        },
        events = events,
        acks = acks,
    }
    if self.bridge then
        local snapshots = self:RemoteSnapshots()
        local host_shard = self:RemoteHostShard(host)
        if host_shard then payload.host = snapshots[host_shard].host end
        for _, snapshot in pairs(snapshots) do
            payload.game_data.online_count = payload.game_data.online_count + snapshot.online_count
            for _, peer in ipairs(snapshot.peers) do
                if not seen[peer.actor_id] then
                    peers[#peers + 1] = peer
                    seen[peer.actor_id] = true
                end
            end
        end
        payload.game_data.partner_count = #peers
    end
    return payload, host
end

function SidekickManager:PublishCavesSnapshot()
    if not GLOBAL.Shard_IsWorldAvailable(GLOBAL.SHARDID.MASTER) then
        self.hub_connected, self.hub_model_enabled = false, false
        return
    end
    local payload, host = self:BuildSyncPayload()
    local active = #payload.peers > 0 or host ~= nil
    if active or self.caves_sync_active then
        SendShard("sidekick_caves_sync", GLOBAL.SHARDID.MASTER, GLOBAL.json.encode({
            peers = payload.peers, host = host and payload.host, host_is_owner = IsHostOwner(host) == true,
            online_count = payload.game_data.online_count,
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
    if p.sidekick_directive == "outing" then ClearOuting(p) end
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

AddShardModRPCHandler(modname, "sidekick_request_transfer", function(from_shard, userid)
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
end)

AddShardModRPCHandler(modname, "sidekick_receive_transfer", function(from_shard, generation, body)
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
    for _, player in ipairs(GLOBAL.AllPlayers) do
        if player.userid == userid and player:IsValid() then
            AcceptWaiting(ledger, player)
            return
        end
    end
    SendShard("sidekick_locate_owner", nil, userid)
end)

AddShardModRPCHandler(modname, "sidekick_locate_owner", function(from, userid)
    for _, player in ipairs(GLOBAL.AllPlayers) do
        if player.userid == userid and player:IsValid() then
            SendShard("sidekick_request_transfer", from, userid)
            return
        end
    end
end)

AddShardModRPCHandler(modname, "sidekick_transfer_saved", function(from, id, generation)
    local outgoing = GLOBAL.TheWorld.components.sidekick_transfers.outgoing
    local entry = outgoing[id]
    if entry and entry.to == tostring(from) and entry.generation == generation then outgoing[id] = nil end
end)

AddShardModRPCHandler(modname, "sidekick_hub_status", function(shard, connected, model_enabled)
    if tostring(shard) == GLOBAL.SHARDID.MASTER and GLOBAL.TheWorld:HasTag("cave") then
        SidekickManager.hub_connected = connected == true
        SidekickManager.hub_model_enabled = model_enabled == true
    end
end)

AddShardModRPCHandler(modname, "sidekick_caves_sync", function(shard, body)
    if not SidekickManager.bridge then return end
    local snapshot = GLOBAL.json.decode(body)
    snapshot.received = GLOBAL.GetStaticTime()
    SidekickManager.remote_shards[tostring(shard)] = (#snapshot.peers > 0 or snapshot.host) and snapshot or nil
end)

AddShardModRPCHandler(modname, "sidekick_relay_event", function(_, body)
    if not SidekickManager.bridge then return end
    local event = GLOBAL.json.decode(body)
    SidekickManager:SendHubEvent(event.kind, event.actor_id, event.actor_name, event.text, event.extra)
end)

AddShardModRPCHandler(modname, "sidekick_relay_order", function(shard, body)
    if tostring(shard) ~= GLOBAL.SHARDID.MASTER or not GLOBAL.TheWorld:HasTag("cave") then return end
    local order = GLOBAL.json.decode(body)
    local ok, detail, actor_id, actor_name = SidekickManager:ApplyOrder(order)
    if order.order_id then
        SendShard("sidekick_relay_ack", shard, order.order_id, ok, detail, actor_id, actor_name)
    end
end)

AddShardModRPCHandler(modname, "sidekick_relay_ack", function(_, order_id, accepted, detail, actor_id, actor_name)
    local bridge = SidekickManager.bridge
    if bridge then bridge:QueueAck(order_id, accepted, detail, actor_id, actor_name) end
end)

-- World bootstrap: auto-summon + local Hub sync bridge + daily summary memory
AddPrefabPostInit("world", function(world)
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
        SidekickManager.bridge = SidekickBridge.New(SidekickManager, CFG_HUB_PORT)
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
                or SidekickManager.auto_summoned_once or not SidekickManager.auto_summon then
                return
            end
            if #SidekickManager.partners > 0 then
                SidekickManager.auto_summoned_once = true
                return
            end
            SidekickManager.auto_summoned_once = true
            local count = math.max(1, math.min(3, CFG_PARTNER_COUNT))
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
end)

-- In-game chat command: /ai <召唤|解散|暂停|恢复|状态|记住 ...|忘掉 ...|任意自然语言>
local DIRECT_SLASH = { ["暂停"] = true, ["恢复"] = true, ["继续"] = true, ["继续干活"] = true, ["回营地"] = true }
local function HandleAiCommand(caller, rest)
    if not GLOBAL.TheWorld or not GLOBAL.TheWorld.ismastersim then
        return
    end
    if not caller or type(rest) ~= "string" then return end
    rest = rest:match("^%s*(.-)%s*$")
    if #rest == 0 then
        GLOBAL.TheNet:SystemMessage("[AI伙伴] 用法：/ai 召唤 | /ai 解散 | /ai 暂停 | /ai 恢复 | /ai 状态 | /ai 帮我砍点木头")
        return
    end
    if rest == "召唤" or rest == "summon" then
        local _, msg = SidekickManager:SummonPartner(caller)
        GLOBAL.TheNet:SystemMessage("[AI伙伴] " .. msg)
        return
    end
    if rest == "状态" or rest == "status" then
        SidekickManager:PrunePartners()
        if #SidekickManager.partners == 0 then
            GLOBAL.TheNet:SystemMessage("[AI伙伴] 当前没有在线伙伴，输入 /ai 召唤 即可拉一位到身边！")
            return
        end
        for _, p in ipairs(SidekickManager.partners) do
            local hp = math.floor((p.components.health and p.components.health.currenthealth or 0) + 0.5)
            local hg = math.floor((p.components.hunger and p.components.hunger.current or 0) + 0.5)
            GLOBAL.TheNet:SystemMessage(string.format("[%s] %s · %s · 血量 %d · 饱食 %d · 空槽 %d",
                p.sidekick_name, p.sidekick_paused and "暂停" or "运行中", p.sidekick_job or "自主求生", hp, hg, p:FreeBagSlots()))
        end
        return
    end

    local target, command = rest:match("^@(%S+)%s+(.+)$")
    rest = command or rest
    local p, err = SidekickManager:FindPartner(target, caller)
    if not p then
        GLOBAL.TheNet:SystemMessage("[AI伙伴] " .. err)
        return
    end
    if not CanDirectPartner(caller, p) then return end
    if rest == "解散" or rest == "dismiss" then
        p.sidekick_turn = (p.sidekick_turn or 0) + 1
        local _, msg = SidekickManager:DismissPartner(p)
        GLOBAL.TheNet:SystemMessage("[AI伙伴] " .. msg)
        return
    end

    SidekickManager:PlayerMessage(p, rest, DIRECT_SLASH[rest], caller)
end

function SidekickManager:PlayerMessage(p, rest, direct, caller)
    local mode = "chat"
    local text = rest
    if rest:sub(1, 6) == "记住" then
        mode = "remember"
        text = rest:sub(7):gsub("^%s+", "")
    elseif rest:sub(1, 6) == "忘掉" then
        mode = "forget"
        text = rest:sub(7):gsub("^%s+", "")
    end

    p.sidekick_turn = (p.sidekick_turn or 0) + 1
    Outings.Remember(p, "player", rest)
    local connected = self:IsHubConnected()

    local caller_userid = caller and caller.userid
    if mode == "chat" and (direct or not self:IsModelActive()) then
        local reply = ApplyLocalChat(self, p, text, caller_userid)
        p:SayLine(reply)
        return
    end

    if connected then
        self:SendHubEvent("host_chat", p.sidekick_id, p.sidekick_name, text, {
            peer_id = p.sidekick_id,
            peer_name = p.sidekick_name,
            mode = mode,
            turn = p.sidekick_turn,
            caller_userid = caller_userid,
        })
        return
    end

    p:SayLine("记事本需要先启动本地控制台。")
end

local function PublicChatCommand(message, prefix)
    local rest = message:sub(#prefix + 1):gsub("^[%s,;:]+", "")
    while rest:sub(1, 3) == "，" or rest:sub(1, 3) == "：" or rest:sub(1, 3) == "、" do
        rest = rest:sub(4):gsub("^[%s,;:]+", "")
    end
    return rest
end

local BROADCAST_NAMES = { "大家", "全体", "伙伴们" }
local Networking_Say = GLOBAL.Networking_Say
GLOBAL.Networking_Say = function(guid, userid, name, prefab, message, colour, whisper, isemote, ...)
    Networking_Say(guid, userid, name, prefab, message, colour, whisper, isemote, ...)
    if not GLOBAL.TheWorld or not GLOBAL.TheWorld.ismastersim or whisper or isemote or type(message) ~= "string"
        or message:utf8len() > GLOBAL.MAX_CHAT_INPUT_LENGTH then return end
    local player = GLOBAL.Ents[guid]
    if not player or not player:HasTag("player") or player:HasTag("sidekick_partner")
        or not userid or player.userid ~= userid then return end
    message = message:match("^%s*(.-)%s*$")
    if message:sub(1, 1) == "/" then return end

    SidekickManager:PrunePartners()
    for _, prefix in ipairs(BROADCAST_NAMES) do
        if message:sub(1, #prefix) == prefix then
            local rest = PublicChatCommand(message, prefix)
            if rest ~= "" then
                for _, p in ipairs(SidekickManager.partners) do
                    if CanDirectPartner(player, p) then SidekickManager:PlayerMessage(p, rest, false, player) end
                end
            end
            return
        end
    end
    local target
    for _, p in ipairs(SidekickManager.partners) do
        local prefix = p.sidekick_name
        if message:sub(1, #prefix) == prefix and (not target or #prefix > #target.sidekick_name) then
            target = p
        end
    end
    if target and CanDirectPartner(player, target) then
        local rest = PublicChatCommand(message, target.sidekick_name)
        if rest ~= "" then SidekickManager:PlayerMessage(target, rest, false, player) end
    end
end

local UI_CHAT_ACTIONS = {
    follow = "一起行动", free = "各自行动", camp = "回营地",
    cook = "做饭", store = "存箱", fish = "去钓鱼", give_all = "把物资给我",
}

AddModRPCHandler(modname, "ui_action", function(player, op, peer_id, arg)
    if not GLOBAL.TheWorld or not GLOBAL.TheWorld.ismastersim or not player or not player:HasTag("player")
        or not player.userid then return end
    if type(op) ~= "string" then return end
    if op == "summon" then
        SidekickManager:SummonPartner(player)
        return
    end
    local text = UI_CHAT_ACTIONS[op]
    local build = op:match("^build:([%w_]+)$")
    if not text and not BUILD_LABELS[build] and op ~= "cycle_build"
        and op ~= "pause" and op ~= "resume" and op ~= "dismiss" and op ~= "set_perms" then return end
    if type(peer_id) ~= "string" or peer_id == "" then return end
    local p = SidekickManager:FindPartner(peer_id)
    if not p or p.sidekick_id ~= peer_id or not CanDirectPartner(player, p) then return end
    if text then
        SidekickManager:PlayerMessage(p, text, true, player)
    elseif BUILD_LABELS[build] then
        p.sidekick_turn = (p.sidekick_turn or 0) + 1
        local reply = ChooseBuild(p, build)
        p:SayLine(reply)
    elseif op == "cycle_build" then
        for i, appearance in ipairs(Policy.DEFAULT_BUILDS) do
            if appearance == p.sidekick_build then
                p:ApplyAppearance(Policy.DEFAULT_BUILDS[i % #Policy.DEFAULT_BUILDS + 1])
                break
            end
        end
    elseif op == "set_perms" then
        if type(arg) ~= "string" then return end
        local key, enabled = arg:match("^([a-z_]+):([01])$")
        if key then SidekickManager:ApplyOrder({ op = op, key = key, enabled = enabled == "1" }, p) end
    else
        SidekickManager:ApplyOrder({ op = op }, p)
    end
end)

if not GLOBAL.TheNet:IsDedicated() then
    local SidekickPanel = GLOBAL.require("widgets/sidekick_panel")
    AddClassPostConstruct("screens/playerhud", function(hud)
        local panel = hud:AddChild(SidekickPanel(hud, function(op, peer_id, arg)
            SendModRPCToServer(GetModRPC(modname, "ui_action"), op, peer_id, arg)
        end))
        local OnRawKey = hud.OnRawKey
        function hud:OnRawKey(key, down)
            if key == GLOBAL.KEY_F8 then
                local screen = GLOBAL.TheFrontEnd:GetActiveScreen()
                if not screen or screen.name == "HUD" then
                    if not down then panel:Toggle() end
                    return true
                end
            end
            return OnRawKey(self, key, down)
        end
    end)
end

-- Vanilla only serializes declared positional parameters when forwarding slash
-- commands. Forward the original rest (including spaces) through a mod RPC.
AddModRPCHandler(modname, "ai_command", HandleAiCommand)
AddUserCommand("ai", {
    prettyname = "AI 伙伴指令",
    desc = "召唤、管理或与饥荒 AI 伙伴聊天（例如 /ai 召唤、/ai 帮我砍点木头）",
    permission = GLOBAL.COMMAND_PERMISSION.USER,
    slash = true,
    usermenu = false,
    servermenu = false,
    params = {},
    vote = false,
    localfn = function(params)
        SendModRPCToServer(GetModRPC(modname, "ai_command"), params.rest or "")
    end,
})
