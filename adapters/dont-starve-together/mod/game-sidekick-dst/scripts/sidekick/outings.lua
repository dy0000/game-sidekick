-- Lightweight environment perception and recent conversation memory for a DST AI partner.
local Outings = {}

local LANDMARKS = {
    berrybush = "浆果丛",
    berrybush2 = "浆果丛",
    berrybush_juicy = "多汁浆果丛",
    spiderden = "蜘蛛巢",
    pond = "池塘",
    pond_mos = "池塘",
    resurrectionstone = "试金石",
    firepit = "石头火坑",
    coldfirepit = "冷火坑",
    cookpot = "烹饪锅",
    meatrack = "晾肉架",
    wormhole = "虫洞",
    pigking = "猪王",
    rock2 = "金矿岩",
    walrus_camp = "海象营地",
    beebox = "蜂箱",
    beefalo = "皮弗娄牛",
    cave_entrance = "洞穴入口",
    cave_entrance_open = "洞穴入口",
}

local DESTINATIONS = {
    pond = true, pond_mos = true, wormhole = true, pigking = true, spiderden = true,
    rock2 = true, walrus_camp = true, beebox = true, beefalo = true,
    resurrectionstone = true, cave_entrance = true, cave_entrance_open = true,
}

local CAMP_STRUCTURES = {
    firepit = true, coldfirepit = true, cookpot = true, icebox = true, treasurechest = true,
    dragonflychest = true, researchlab = true, lightning_rod = true, meatrack = true, beebox = true,
}

local COMMANDS = {
    ["今天去哪"] = "propose", ["今天去哪儿"] = "propose", ["去哪儿"] = "propose",
    ["附近有什么"] = "propose", ["探路提议"] = "propose",
    ["走吧"] = "accept", ["好"] = "accept", ["好的"] = "accept", ["行"] = "accept",
    ["可以"] = "accept", ["一起去"] = "accept", ["去看看"] = "accept",
    ["换个地方"] = "change", ["换一个"] = "change",
    ["算了"] = "cancel", ["不去"] = "cancel", ["取消"] = "cancel",
}

function Outings.Parse(text)
    local t = text:gsub("^%s+", ""):gsub("[%s!?.,]+$", "")
    for _, mark in ipairs({ "。", "！", "？", "，" }) do t = t:gsub(mark .. "$", "") end
    return COMMANDS[t]
end

local function IsDestination(e)
    return DESTINATIONS[e.prefab] and (not e.components.health or not e.components.health:IsDead())
end

local function NearbyEntities(p)
    local x, y, z = p.Transform:GetWorldPosition()
    return TheSim:FindEntities(x, y, z, 48, nil, { "INLIMBO" })
end

function Outings.ProposeLandmark(p, skip_kinds, preferred_kind)
    local nearest, distance
    for _, e in ipairs(NearbyEntities(p)) do
        if IsDestination(e) and (preferred_kind == e.prefab
            or (not preferred_kind and not (skip_kinds and skip_kinds[e.prefab]))) then
            local d = p:GetDistanceSqToInst(e)
            if not distance or d < distance then nearest, distance = e, d end
        end
    end
    if nearest then return nearest, LANDMARKS[nearest.prefab], math.floor(math.sqrt(distance) + 0.5) end
end

local DISCOVERIES = { pigking = true, spiderden = true, rock2 = true, walrus_camp = true }
local STORAGE = { icebox = true, treasurechest = true, dragonflychest = true }

-- Enemies actively attacking the partner or their leader.
function Outings.Threat(p)
    local owner = p.components.follower and p.components.follower.leader
    return FindEntity(p, 16, function(e)
        local target = e.components.combat and e.components.combat.target
        return target ~= nil and (target == p or target == owner)
            and e.components.health ~= nil and not e.components.health:IsDead()
    end, { "_combat" }, { "player", "sidekick_partner", "INLIMBO" }, { "monster", "hostile", "epic" })
end

-- Proactive hostile scan when combat support is authorized: prioritize active attackers, then nearby monsters.
function Outings.FindCombatTarget(p)
    local active = Outings.Threat(p)
    if active then return active end
    return FindEntity(p, 14, function(e)
        return e:IsValid()
            and e.components.health ~= nil and not e.components.health:IsDead()
            and e.components.combat ~= nil
    end, { "_combat" }, { "player", "sidekick_partner", "companion", "INLIMBO" }, { "monster", "hostile", "epic" })
end

function Outings.Scene(p)
    local inv, supplies = p.components.inventory, {}
    local function tally(item)
        supplies[item.prefab] = (supplies[item.prefab] or 0)
            + (item.components.stackable and item.components.stackable:StackSize() or 1)
    end
    inv:ForEachItemSlot(tally)
    local pack = inv:GetOverflowContainer()
    if pack then pack:ForEachItem(tally) end
    local gear = {}
    for slot, item in pairs(inv.equipslots) do gear[slot] = item.prefab end
    local scene = {
        supplies = supplies,
        bag_summary = p:BagSummary(6),
        holding = gear[EQUIPSLOTS.HANDS],
        gear = gear,
        wetness = math.floor(p.components.moisture:GetMoisture() + 0.5),
        temperature = math.floor(p.components.temperature:GetCurrent() + 0.5),
        activity = p.sidekick_directive or "autonomous",
        nearby_landmarks = {},
        camp_structures = {},
    }
    local owner = p.components.follower and p.components.follower.leader
    if owner and owner:IsValid() and p:GetDistanceSqToInst(owner) <= 30 * 30 then
        local act = owner:GetBufferedAction()
        local held = owner.components.inventory and owner.components.inventory:GetEquippedItem(EQUIPSLOTS.HANDS)
        scene.nearby_teammate = {
            name = owner:GetDisplayName(),
            distance = math.floor(math.sqrt(p:GetDistanceSqToInst(owner)) + 0.5),
            action = act and act.action and act.action.id or nil,
            holding = held and held.prefab or nil,
        }
    end
    local threat = Outings.FindCombatTarget(p)
    if threat then
        local target = threat.components.combat.target
        scene.threat = {
            kind = threat.prefab,
            label = threat:GetDisplayName() or threat.prefab,
            target = target == p and "partner" or (target and target == owner and "teammate" or "nearby"),
            distance = math.floor(math.sqrt(p:GetDistanceSqToInst(threat)) + 0.5),
        }
    end
    local landmark, landmark_dist
    local nearest, structures = {}, {}
    for _, e in ipairs(NearbyEntities(p)) do
        local kind = e.prefab
        local dist = p:GetDistanceSqToInst(e)
        if IsDestination(e) and (not nearest[kind] or dist < nearest[kind].dist) then
            nearest[kind] = { kind = kind, label = LANDMARKS[kind], dist = dist }
        end
        if dist <= 32 * 32 and CAMP_STRUCTURES[kind] and not structures[kind] then
            structures[kind] = true
            table.insert(scene.camp_structures, kind)
        end
        if dist <= 22 * 22 and (not landmark_dist or dist < landmark_dist)
            and (LANDMARKS[kind] or e:HasTag("epic")) then
            landmark, landmark_dist = e, dist
        end
    end
    local destinations = {}
    for _, target in pairs(nearest) do table.insert(destinations, target) end
    table.sort(destinations, function(a, b) return a.dist < b.dist end)
    for i = 1, math.min(5, #destinations) do
        local target = destinations[i]
        scene.nearby_landmarks[i] = {
            kind = target.kind, label = target.label, distance = math.floor(math.sqrt(target.dist) + 0.5),
        }
    end
    table.sort(scene.camp_structures)
    if landmark then
        scene.landmark = {
            kind = landmark.prefab,
            label = LANDMARKS[landmark.prefab] or landmark:GetDisplayName(),
            distance = math.floor(math.sqrt(landmark_dist) + 0.5),
        }
    end
    local prop = p.sidekick_proposal
    if prop then scene.pending_proposal = { kind = prop.kind, label = prop.label } end
    local outing = p.sidekick_directive == "outing" and p.sidekick_outing
    if outing then scene.active_outing = { kind = outing.kind, label = outing.label } end
    local chest = FindEntity(p, 28, function(e) return STORAGE[e.prefab] and e.components.container end)
    if chest then
        scene.storage = { kind = chest.prefab, full = chest.components.container:IsFull() }
    end
    return scene
end

function Outings.Remember(p, speaker, text, source)
    local lines = p.sidekick_conversation or {}
    lines[#lines + 1] = { speaker = speaker, text = text, source = source }
    if #lines > 8 then table.remove(lines, 1) end
    p.sidekick_conversation = lines
end

local function ObservePlanTrigger(p)
    local home = p.components.knownlocations:GetLocation("home")
    if p:FreeBagSlots() <= 2 and home and p:GetDistanceSqToPoint(home) > 28 * 28
        and not FindEntity(p, 28, function(e) return STORAGE[e.prefab] or e.prefab == "firepit" or e.prefab == "coldfirepit" end) then
        return "bag_full", "背包快满了，离营地较远"
    end
    local day = TheWorld.state.cycles
    local seen = p.sidekick_discoveries
    if not seen or seen.day ~= day then
        seen = { day = day }
        p.sidekick_discoveries = seen
    end
    local landmark = FindEntity(p, 22, function(e)
        return not seen[e.prefab] and (DISCOVERIES[e.prefab] or
            (e:HasTag("epic") and e.components.health and not e.components.health:IsDead()))
    end)
    if landmark then
        seen[landmark.prefab] = true
        return "discovery", landmark.prefab
    end
end

function Outings.CanAutoPlan(p)
    local directive = p.sidekick_directive
    return not (p.sidekick_paused or p.sidekick_order or directive == "follow" or directive == "give"
        or directive == "fish" or directive == "dig" or directive == "build" or directive == "outing"
        or p.components.health:IsDead())
end

function Outings.AutoPlan(p, reason, detail)
    local manager = SidekickManager
    local now = GetTime()
    if not (manager and manager:IsModelActive()) or not Outings.CanAutoPlan(p)
        or (reason == "periodic" and p.sidekick_directive ~= nil)
        or now < (p.sidekick_next_plan or 0) then return end

    if not reason then reason, detail = ObservePlanTrigger(p) end
    if not reason then return end
    p.sidekick_next_plan = now + 60
    local text = detail and (reason .. ": " .. detail) or reason
    manager:SendHubEvent("auto_plan", p.sidekick_id, p.sidekick_name, text, {
        mode = "plan", peer_id = p.sidekick_id, peer_name = p.sidekick_name, reason = text, turn = p.sidekick_turn or 0,
    })
end

function Outings.DuskNotice(p)
    if p.sidekick_paused then return end
    local note = "天快黑啦，我照看着火堆和附近物资，你也注意安全！"
    local manager = SidekickManager
    if manager and manager:IsModelActive() then
        manager:SendHubEvent("companion_notice", p.sidekick_id, p.sidekick_name, note, {
            peer_id = p.sidekick_id,
            peer_name = p.sidekick_name,
            mode = "notice",
            turn = p.sidekick_turn or 0,
        })
    else
        p:SayLine(note)
    end
end

return Outings
