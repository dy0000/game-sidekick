GLOBAL.setmetatable(env, { __index = function(_, k) return GLOBAL.rawget(GLOBAL, k) end })

PrefabFiles = {
    "sidekick_partner",
}

Assets = {
    Asset("ATLAS", "modicon.xml"),
    Asset("IMAGE", "modicon.tex"),
}

local Policy = GLOBAL.require("sidekick/policy")
local Commands = GLOBAL.require("sidekick/commands")
local SidekickManager = GLOBAL.require("sidekick/manager")
local SyncPayload = GLOBAL.require("sidekick/sync_payload")
local ShardRelay = GLOBAL.require("sidekick/shard_relay")
GLOBAL.require("sidekick/orders")

local CFG_AUTO_SUMMON = GetModConfigData("auto_summon") ~= false
local CFG_PARTNER_COUNT = tonumber(GetModConfigData("partner_count")) or 1
local CFG_APPEARANCE = GetModConfigData("partner_appearance") or "wilson"
local CFG_PERSONA = GetModConfigData("default_persona") or "生存伙伴"
local CFG_ALLOW_COMBAT = GetModConfigData("allow_combat_default") == true
local CFG_HUB_PORT = tonumber(GetModConfigData("hub_port"))

SidekickManager:Configure(CFG_AUTO_SUMMON, CFG_PERSONA, CFG_APPEARANCE, CFG_ALLOW_COMBAT)

ShardRelay.Configure(function(name, shard, ...)
    return SendModRPCToShard(GetShardModRPC(modname, name), shard, ...)
end)
for name, handler in pairs(ShardRelay.handlers) do
    AddShardModRPCHandler(modname, name, handler)
end

AddPrefabPostInit("forest_network", SyncPayload.InitPartnerSummary)
AddPrefabPostInit("cave_network", SyncPayload.InitPartnerSummary)
AddPrefabPostInit("world", function(world)
    ShardRelay.InitWorld(world, CFG_HUB_PORT, CFG_PARTNER_COUNT)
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
        local _, msg = SidekickManager:RequestSummon(caller)
        if msg then GLOBAL.TheNet:SystemMessage("[AI伙伴] " .. msg) end
        return
    end
    if rest == "状态" or rest == "status" then
        SidekickManager:PrunePartners()
        if #SidekickManager.partners == 0 then
            GLOBAL.TheNet:SystemMessage("[AI伙伴] 当前没有在线伙伴，输入 /ai 召唤 即可拉一位到身边！")
            return
        end
        for _, p in ipairs(SidekickManager.partners) do
            local hp = math.floor(p.components.health.currenthealth + 0.5)
            local hg = math.floor(p.components.hunger.current + 0.5)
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
    if rest == "解散" or rest == "dismiss" then
        SidekickManager:BumpTurn(p)
        local _, msg = SidekickManager:DismissPartner(p)
        GLOBAL.TheNet:SystemMessage("[AI伙伴] " .. msg)
        return
    end

    SidekickManager:PlayerMessage(p, rest, DIRECT_SLASH[rest], caller)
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
                    if SidekickManager:CanDirectPartner(player, p) then SidekickManager:PlayerMessage(p, rest, false, player) end
                end
            end
            return
        end
    end
    local target
    for _, p in ipairs(SidekickManager.partners) do
        local prefix = p.sidekick_name
        if SidekickManager:CanDirectPartner(player, p) and message:sub(1, #prefix) == prefix and
            (not target or #prefix > #target.sidekick_name or (prefix == target.sidekick_name and not target.sidekick_owner)) then
            target = p
        end
    end
    if target then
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
        local ok, msg = SidekickManager:RequestSummon(player)
        if ok == false then GLOBAL.TheNet:SystemMessage("[AI伙伴] " .. msg) end
        return
    end
    local text = UI_CHAT_ACTIONS[op]
    local build = op:match("^build:([%w_]+)$")
    if not text and not Commands.BUILD_LABELS[build] and op ~= "cycle_build"
        and op ~= "pause" and op ~= "resume" and op ~= "dismiss" and op ~= "set_perms" then return end
    if type(peer_id) ~= "string" or peer_id == "" then return end
    local p = SidekickManager:FindPartner(peer_id)
    if not p or p.sidekick_id ~= peer_id or not SidekickManager:CanDirectPartner(player, p) then return end
    if text then
        SidekickManager:PlayerMessage(p, text, true, player)
    elseif Commands.BUILD_LABELS[build] then
        SidekickManager:BuildForPlayer(p, build)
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
