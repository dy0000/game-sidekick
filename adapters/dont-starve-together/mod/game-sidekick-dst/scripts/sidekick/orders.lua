-- Execute parsed player commands and apply acknowledged Hub orders.
local GLOBAL = _G
local SidekickManager = require("sidekick/manager")
local Outings = require("sidekick/outings")
local Supplies = require("sidekick/supplies")
local Commands = require("sidekick/commands")
local BUILD_LABELS, ACTIVITY_LABELS, PRODUCTS = Commands.BUILD_LABELS, Commands.ACTIVITY_LABELS, Commands.PRODUCTS

local Orders = {}

function Orders.NewOrderCache()
    return { recent = {}, by_id = {} }
end

function Orders.FinishOrder(cache, id, accepted, detail, actor_id, actor_name, reason)
    local entry = cache.by_id[id]
    if not entry or entry[1] ~= nil then return end
    entry[1], entry[2], entry[3], entry[4], entry[5] = accepted, detail, actor_id, actor_name, reason
    return unpack(entry, 1, 5)
end

function Orders.RunOrder(cache, order, apply)
    local id = order.order_id
    if not id then return apply(order) end
    local entry = cache.by_id[id]
    if entry then return unpack(entry, 1, 5) end
    cache.by_id[id] = {}
    table.insert(cache.recent, id)
    if #cache.recent > 256 then
        cache.by_id[table.remove(cache.recent, 1)] = nil
    end
    return Orders.FinishOrder(cache, id, apply(order))
end

local order_cache = Orders.NewOrderCache()

function SidekickManager:ApplyHubOrder(order)
    return Orders.RunOrder(order_cache, order, function(value) return self:ApplyOrder(value) end)
end

function SidekickManager:FinishHubOrder(order_id, accepted, detail, actor_id, actor_name, reason)
    return Orders.FinishOrder(order_cache, order_id, accepted, detail, actor_id, actor_name, reason)
end

local function StopPartner(p)
    p:ClearBufferedAction()
    p.components.combat:DropTarget()
    p.components.locomotor:Clear()
    p.components.locomotor:Stop()
    if p.sg:HasStateTag("fishing") then p.sg:GoToState("idle") end
end

local function ChooseBuild(p, prefab)
    SidekickManager:ClearOuting(p)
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
        SidekickManager:ClearOuting(p)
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
    if SidekickManager:ClearOuting(p) or p.sidekick_directive ~= activity then StopPartner(p) end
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

local function ChooseWorkOrder(p, product, count, goal)
    local label, item, kind = product[1], product[2], product[3]
    SidekickManager:ClearOuting(p)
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
        SidekickManager:ClearOuting(p)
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
    SidekickManager:ClearOuting(p)
    p.sidekick_paused = true
    StopPartner(p)
    p:SetSidekickJob("已暂停")
end

local function ResumePartner(p)
    if SidekickManager:ClearOuting(p) then StopPartner(p) end
    p.sidekick_paused = false
    p:SetSidekickJob(p.sidekick_directive and (p.sidekick_goal or ACTIVITY_LABELS[p.sidekick_directive]) or "自主求生")
    return "好，继续刚才的安排。", true
end


local function SetPermission(p, key, enabled)
    if p.sidekick_perms[key] == nil then return false, "未知权限：" .. key end
    p.sidekick_perms[key] = enabled
    if key == "combat" and not enabled then p.components.combat:DropTarget() end
    return true, key .. "=" .. (enabled and "开" or "关")
end

function SidekickManager:ApplyOfflineDirective(p, text, caller_userid)
    local op, arg, value = Commands.Parse(text)
    if op == "outing" then
        return ApplyOutingCommand(p, arg)
    elseif op == "inventory" then
        local _, n = p.components.inventory:Has(arg, 1)
        return "我包里有 " .. n .. " 个" .. Supplies.Name(arg) .. "。", true
    elseif op == "build" then
        return ChooseBuild(p, arg)
    elseif op == "cook_permission" then
        p.sidekick_perms.cook = arg
        return value, true
    elseif op == "combat_off" then
        SetPermission(p, "combat", false)
        return "好嘞，已关闭主动战斗，专心后勤！", true
    elseif op == "combat_on" then
        if self:ClearOuting(p) then StopPartner(p) end
        p.sidekick_paused = false
        SetPermission(p, "combat", true)
        return "放心，协助战斗已开启，附近有怪我会帮你一起清！", true
    elseif op == "pause" then
        PausePartner(p)
        return "好嘞，我先原地歇着！", true
    elseif op == "resume" then
        return ResumePartner(p)
    elseif op == "activity" then
        if arg == "cook" then p.sidekick_perms.cook = true end
        return ChooseActivity(p, arg, value)
    elseif op == "order" then
        return ChooseWorkOrder(p, arg, value, text)
    elseif op then
        return ApplySupplyOrWork(p, op, arg, value, caller_userid)
    end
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

local HANDLERS = {}
HANDLERS.summon = { world = true, run = function(self, order)
        local host = self:FindHostPlayer()
        local shard = self.bridge and self:RemoteHostShard(host)
        if shard then
            return self:ForwardOrder(shard, order) -- The executing shard supplies the acknowledgement.
        end
        if order.caller_userid then
            host = nil
            for _, player in ipairs(GLOBAL.AllPlayers) do
                if player.userid == order.caller_userid and player:IsValid() then host = player; break end
            end
            if not host then return false, "请求召唤的玩家已离开。", "host", "房主" end
        end
        local ok, msg = self:SummonPartner(host, order.name)
        return ok, msg, "host", "房主"
end }

HANDLERS.set_auto_summon = { world = true, run = function(self, order)
        self:SetAutoSummon(order.enabled == true, false)
        return true, self.auto_summon and "已开启进房自动召唤" or "已关闭进房自动召唤", "host", "房主"
end }

HANDLERS.dismiss = { bump_turn = true, run = function(self, _order, p)
        local ok, msg = self:DismissPartner(p)
        return ok, msg
end }

HANDLERS.pause = { bump_turn = true, run = function(_, _order, p)
        PausePartner(p)
        p:SayLine("好嘞，我先停下来歇会儿～")
        return true, "已暂停 " .. p.sidekick_name
end }

HANDLERS.resume = { bump_turn = true, run = function(_, _order, p)
        local reply = ResumePartner(p)
        p:SayLine(reply)
        return true, "已恢复 " .. p.sidekick_name
end }

HANDLERS.set_goal = { bump_turn = true, run = function(self, order, p)
        local reply, accepted = self:ApplyOfflineDirective(p, order.text)
        if not reply and Outings.Parse(tostring(order.text or "")) then
            return false, "当前没有待处理的探路提议。"
        end
        if not reply then
            if order.op == "set_goal" and self:ClearOuting(p) then StopPartner(p) end
            if p.sidekick_directive ~= "outing" then p.sidekick_goal = tostring(order.text or p.sidekick_goal) end
        end
        p:SayLine(reply or "收到你的安排啦，我这就看着办！")
        return accepted ~= false, reply or "新目标已生效"
end }

HANDLERS.set_perms = { run = function(_, order, p)
        return SetPermission(p, tostring(order.key or ""), order.enabled == true)
end }

HANDLERS.player_chat = { run = function(self, order, p)
        local prefix = order.mode == "remember" and "记住 " or (order.mode == "forget" and "忘掉 " or "")
        self:PlayerMessage(p, prefix .. tostring(order.text or ""), false)
        return true, "已把消息转给 " .. p.sidekick_name
end }

HANDLERS.brain_reply = { run = function(self, order, p)
        if order.turn ~= (p.sidekick_turn or 0) then
            return false, "玩家已更新安排，忽略先前的回应。"
        end
        if order.mode == "chat" and not order.used_model and order.fallback_text then
            local reply, accepted = ApplyLocalChat(self, p, order.fallback_text, order.caller_userid)
            p:SayLine(reply, "local")
            return accepted ~= false, reply
        end
        local banter = order.mode == "banter"
        local autonomous = order.mode == "plan" or banter
        if (banter and p.sidekick_paused) or (order.mode == "plan" and not Outings.CanAutoPlan(p)) then
            return false, "当前分工不适用自动计划"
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
                return false, "当前没有待处理的探路提议。"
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
                    return false, "请求同行的玩家已离开。"
                end
                reply, accepted = ChooseActivity(p, d)
                if accepted and caller then p.components.follower:SetLeader(caller) end
            end
        elseif d ~= "" then
            return false, "未知行动指令：" .. d
        end
        if accepted ~= false and type(order.reply) == "string" and order.reply ~= "" then
            p:SayLine(order.reply, order.used_model and "model" or "local", order.mode)
        elseif reply then
            p:SayLine(reply, "local")
        end
        return accepted ~= false, (accepted == false and reply) or "已收到回复与行动指令"
end }

HANDLERS.advise = HANDLERS.set_goal

function SidekickManager:ApplyOrder(order, target)
    local op = tostring(order.op or "")
    local handler = HANDLERS[op]
    if handler and handler.world then return handler.run(self, order) end

    local p, err = target
    if not p then p, err = self:FindPartner(order.peer_id) end
    if not p and self.bridge then
        local peer_id = order.peer_id
        for shard, snapshot in pairs(self:RemoteSnapshots()) do
            for _, peer in ipairs(snapshot.peers) do
                if not peer_id or peer_id == "" or peer_id == peer.actor_id then
                    order.peer_id = peer.actor_id
                    return self:ForwardOrder(shard, order)
                end
            end
        end
    end
    if not p then
        return false, err or "找不到目标 AI 伙伴", "host", "房主"
    end

    if not handler then return false, "未知指令：" .. op, p.sidekick_id, p.sidekick_name end
    if handler.bump_turn then self:BumpTurn(p) end
    local ok, detail = handler.run(self, order, p)
    return ok, detail, p.sidekick_id, p.sidekick_name
end

function SidekickManager:BuildForPlayer(p, prefab)
    self:BumpTurn(p)
    local reply = ChooseBuild(p, prefab)
    p:SayLine(reply)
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

    self:BumpTurn(p)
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

Orders.ChooseActivity = ChooseActivity
Orders.PausePartner = PausePartner

return Orders
