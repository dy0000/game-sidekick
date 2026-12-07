local Policy = require("sidekick/policy")
local Kitchen = require("sidekick/kitchen")
local Outings = require("sidekick/outings")
local Supplies = require("sidekick/supplies")
local brain = require("brains/sidekick_partner_brain")

local assets = {}

local function UpdateTorchLight(inst)
    if not TheWorld or not TheWorld.state then
        return
    end
    local phase = TheWorld.state.phase
    local need_light = phase == "dusk" or phase == "night"
    if inst.Light then
        inst.Light:Enable(need_light)
    end
end

local function FreeBagSlots(inst)
    local inv = inst.components.inventory
    local pack = inv:GetOverflowContainer()
    return inv.maxslots - inv:NumItems() + (pack and pack.numslots - pack:NumItems() or 0)
end

local function BagSummary(inst, max_items)
    local inv = inst.components.inventory
    local items = inv:FindItems(function(item) return not inv:IsItemEquipped(item) end)
    if #items == 0 then
        for _, item in pairs(inv.equipslots) do items[#items + 1] = item end
    end
    local totals, prefabs, parts = {}, {}, {}
    for _, item in ipairs(items) do
        local prefab = item.prefab
        if not totals[prefab] then prefabs[#prefabs + 1] = prefab end
        totals[prefab] = (totals[prefab] or 0) + (item.components.stackable and item.components.stackable:StackSize() or 1)
    end
    table.sort(prefabs, function(a, b)
        if totals[a] == totals[b] then return a < b end
        return totals[a] > totals[b]
    end)
    local limit = max_items or 5
    for i = 1, math.min(limit, #prefabs) do
        local prefab = prefabs[i]
        parts[i] = Supplies.Name(prefab) .. "×" .. totals[prefab]
    end
    if #prefabs > limit then parts[#parts + 1] = "另有" .. (#prefabs - limit) .. "种" end
    local contents = #parts > 0 and table.concat(parts, "、") or "空空的"
    return contents .. "（还剩 " .. inst:FreeBagSlots() .. " 个空位）", #items > 0
end

local CRAFTABLE = {
    axe = true, pickaxe = true, spear = true, armorwood = true, backpack = true,
    umbrella = true, campfire = true, coldfire = true, shovel = true, hammer = true, reviver = true,
    firepit = true, coldfirepit = true, treasurechest = true, researchlab = true,
    cookpot = true, icebox = true, lightning_rod = true,
    footballhat = true, hambat = true, winterhat = true, lantern = true, fishingrod = true, heatrock = true,
}
-- The current vanilla cold fire pit also needs two electrical doodads.
local REFINED = { rope = true, boards = true, cutstone = true, transistor = true }

local function CraftRecipe(inst, prefab)
    if prefab == "reviver" and inst.components.health.currenthealth <= 80 then return nil end
    return (CRAFTABLE[prefab] or REFINED[prefab]) and AllRecipes[prefab]
end

local function CraftCosts(inst, recipe, withdraw)
    local costs = {}
    local function reserve(name, amount)
        local reserved = costs[name] or 0
        -- A thermal stone may use a bag pickaxe or the materials for a spare one.
        if not REFINED[name] and not (recipe.product == "heatrock" and name == "pickaxe") then
            costs[name] = reserved + amount
            return
        end
        local missing = math.max(0, reserved + amount - Kitchen.Available(inst, name))
        if withdraw and missing > 0 then
            local action
            missing, action = Kitchen.WithdrawPrefab(inst, name, missing)
            if action then return action end
        end
        local use = reserved + amount - missing
        if use > 0 then costs[name] = use end
        -- Fold only the missing intermediates into the final bill of materials.
        if missing > 0 then
            for _, ingredient in ipairs(AllRecipes[name].ingredients) do
                local action = reserve(ingredient.type, ingredient.amount * missing)
                if action then return action end
            end
        end
    end
    for _, ingredient in ipairs(recipe.ingredients) do
        local action = reserve(ingredient.type, ingredient.amount)
        if action then return nil, action end
    end
    return costs
end

local function EnsureCraftMaterials(inst, prefab)
    local recipe = CraftRecipe(inst, prefab)
    if not recipe then return false end
    local costs, walk = CraftCosts(inst, recipe, true)
    if walk then return false, walk end
    local ready = true
    for name, amount in pairs(costs) do
        local missing = amount - Kitchen.Available(inst, name)
        if missing > 0 then
            missing, walk = Kitchen.WithdrawPrefab(inst, name, missing)
            if walk then return false, walk end
            if missing > 0 then ready = false end
        end
    end
    return ready
end

local function CraftItem(inst, prefab, equip_after, pos)
    local recipe = CraftRecipe(inst, prefab)
    if not recipe or (recipe.placer and not pos) then return nil end
    local inv, costs = inst.components.inventory, CraftCosts(inst, recipe)
    for name, amount in pairs(costs) do
        if not inv:Has(name, amount) then return nil end
    end
    local item = SpawnPrefab(recipe.product)
    if not item then return nil end
    for name, amount in pairs(costs) do inv:ConsumeByName(name, amount) end
    if prefab == "reviver" then
        inst:PushEvent("consumehealthcost")
        inst.components.health:DoDelta(-recipe.character_ingredients[1].amount, false, "builder", true, nil, true)
    end
    if pos then
        item.Transform:SetPosition(pos:Get())
        item:PushEvent("onbuilt", { builder = inst })
    elseif equip_after then
        if not inv:Equip(item) then
            inv:GiveItem(item)
            return nil
        end
    else
        inv:GiveItem(item)
    end
    return item
end

local function EquipGear(inst, prefab, slot, craft)
    local inv = inst.components.inventory
    local equipped = inv:GetEquippedItem(slot)
    if equipped and equipped.prefab == prefab then return equipped end
    local item = inv:FindItem(function(i) return i.prefab == prefab end)
    if item then
        return inv:Equip(item) and item or nil
    end
    return craft and CraftItem(inst, prefab, true) or nil
end

local function EnsureTool(inst, prefab)
    local tool = EquipGear(inst, prefab, EQUIPSLOTS.HANDS)
    if tool then return tool end
    local ready, walk = EnsureCraftMaterials(inst, prefab)
    if walk then return nil, walk end
    return ready and CraftItem(inst, prefab, true) or nil
end

local function SetSidekickJob(inst, label)
    inst.sidekick_job = tostring(label or "自主求生")
end

local function SayLine(inst, text, source, mode)
    if not text or #text == 0 then
        return
    end
    if inst.components.talker then
        inst.components.talker:Say(text)
        Outings.Remember(inst, "partner", text, source or "local")
        local manager = SidekickManager
        if mode ~= "banter" and manager and manager:IsHubConnected() then -- The Hub already recorded banter.
            manager:SendHubEvent("peer_chat", inst.sidekick_id, inst.sidekick_name, text,
                { data = { source = source or "local", used_model = source == "model" } })
        end
    end
end

local function FinishDirective(inst, text)
    inst.sidekick_directive = nil
    inst.sidekick_goal = "自主求生"
    inst:SetSidekickJob(inst.sidekick_goal)
    inst:SayLine(text)
end

local function ApplyAppearance(inst, build_name)
    local b = table.contains(Policy.DEFAULT_BUILDS, build_name) and build_name or "wilson"
    inst.sidekick_build = b
    inst.AnimState:SetBuild(b)
    inst.MiniMapEntity:SetIcon(b .. ".png")
    inst.sidekick_mapicon.MiniMapEntity:SetIcon(b .. ".png")
end

local function OnSave(inst, data)
    data.sidekick_id = inst.sidekick_id
    data.sidekick_turn = inst.sidekick_turn
    data.sidekick_owner = inst.sidekick_owner
    data.sidekick_name = inst.sidekick_name
    data.sidekick_build = inst.sidekick_build
    data.sidekick_persona = inst.sidekick_persona
    data.sidekick_goal = inst.sidekick_goal
    data.sidekick_conversation = inst.sidekick_conversation
    data.sidekick_order = inst.sidekick_order
    data.sidekick_paused = inst.sidekick_paused
    data.sidekick_directive = inst.sidekick_directive
    data.sidekick_outing = inst.sidekick_outing
    data.sidekick_build_target = inst.sidekick_build_target
    data.sidekick_give_target = inst.sidekick_give_target
    data.sidekick_perms = inst.sidekick_perms
    data.sidekick_work = inst.sidekick_work
    data.sidekick_discoveries = inst.sidekick_discoveries
end

local function OnLoad(inst, data)
    if not data then
        return
    end
    if data.sidekick_id then inst.sidekick_id = data.sidekick_id end
    inst.sidekick_turn = data.sidekick_turn or 0
    inst.sidekick_owner = data.sidekick_owner
    if data.sidekick_name then
        inst.sidekick_name = data.sidekick_name
        inst.components.named:SetName(inst.sidekick_name)
    end
    if data.sidekick_build then ApplyAppearance(inst, data.sidekick_build) end
    if data.sidekick_persona then inst.sidekick_persona = data.sidekick_persona end
    if data.sidekick_goal then inst.sidekick_goal = data.sidekick_goal end
    inst.sidekick_conversation = data.sidekick_conversation
    inst.sidekick_order = data.sidekick_order
    inst.sidekick_discoveries = data.sidekick_discoveries
    inst.sidekick_paused = data.sidekick_paused == true
    -- Migrate old "explore"/"wait" tailgating directives back to autonomous survival.
    if data.sidekick_directive ~= "explore" and data.sidekick_directive ~= "wait" and data.sidekick_directive ~= "scout" then
        inst.sidekick_directive = data.sidekick_directive
    end
    if inst.sidekick_directive == "outing" then
        inst.sidekick_outing = data.sidekick_outing
    end
    inst.sidekick_build_target = data.sidekick_build_target
    inst.sidekick_give_target = data.sidekick_give_target
    inst.sidekick_perms = Policy.NormalizePermissions(data.sidekick_perms)
    if type(data.sidekick_work) == "table" then
        inst.sidekick_work = data.sidekick_work
    end
end

local function fn()
    local inst = CreateEntity()

    inst.entity:AddTransform()
    inst.entity:AddAnimState()
    inst.entity:AddSoundEmitter()
    inst.entity:AddDynamicShadow()
    inst.entity:AddLight()
    inst.entity:AddMiniMapEntity()
    inst.entity:AddNetwork()
    inst.MiniMapEntity:SetIcon("wilson.png")
    inst.MiniMapEntity:SetPriority(10)
    inst.MiniMapEntity:SetCanUseCache(false)
    inst.MiniMapEntity:SetDrawOverFogOfWar(true)

    MakeCharacterPhysics(inst, 75, 0.5)
    inst.DynamicShadow:SetSize(1.3, 0.6)
    inst.Transform:SetFourFaced()

    inst.AnimState:SetBank("wilson")
    inst.AnimState:SetBuild("wilson")
    inst.AnimState:PlayAnimation("idle_loop", true)

    -- Personal dusk/night torch glow so AI partners survive Charlie reliably.
    inst.Light:SetFalloff(0.6)
    inst.Light:SetIntensity(0.75)
    inst.Light:SetRadius(3.2)
    inst.Light:SetColour(235 / 255, 165 / 255, 70 / 255)
    inst.Light:Enable(false)

    inst:AddTag("character")
    inst:AddTag("scarytoprey")
    inst:AddTag("sidekick_partner")
    inst:AddTag("companion")

    inst:AddComponent("talker")
    inst.components.talker.fontsize = 32
    inst.components.talker.font = TALKINGFONT
    inst.components.talker.offset = Vector3(0, -400, 0)

    inst.entity:SetPristine()
    if not TheWorld.ismastersim then
        return inst
    end
    inst.entity:SetCanSleep(false)

    -- The partner entity itself is culled outside the client's view range.
    -- The vanilla global marker tracks it on the entire shard.
    inst.sidekick_mapicon = SpawnPrefab("globalmapicon")
    inst.sidekick_mapicon:TrackEntity(inst)
    inst.sidekick_mapicon.MiniMapEntity:SetPriority(10)

    inst.sidekick_id = "dst_partner_" .. TheShard:GetShardId() .. "_" .. tostring(inst.GUID)
    inst.sidekick_name = "小麦"
    inst.sidekick_build = "wilson"
    inst.sidekick_persona = "生存伙伴"
    inst.sidekick_goal = "自主采集资源、照看营地火堆，和队友分工求生。"
    inst.sidekick_job = "自主求生"
    inst.sidekick_paused = false
    inst.sidekick_directive = nil
    inst.sidekick_perms = Policy.DefaultPermissions(false)
    inst.sidekick_work = { gathered = 0, chopped = 0, mined = 0, stored = 0, fueled = 0 }

    inst:AddComponent("named")
    inst.components.named:SetName(inst.sidekick_name)

    inst:AddComponent("inspectable")
    inst.components.inspectable:SetDescription("和你一起在永恒领域自主分工求生的 AI 好伙伴！")

    inst:AddComponent("knownlocations")
    inst:AddComponent("entitytracker")

    inst:AddComponent("health")
    inst.components.health.nofadeout = true
    inst.components.health:SetMaxHealth(150)
    inst.components.health:StartRegen(0.5, 5)

    -- Vanilla ghost traders grant the giver sanity after consuming a heart.
    inst:AddComponent("sanity")
    inst:StopUpdatingComponent(inst.components.sanity)

    inst:AddComponent("hunger")
    inst.components.hunger:SetMax(150)
    inst.components.hunger:SetRate(TUNING.WILSON_HUNGER_RATE * 0.5)

    inst:AddComponent("inventory")
    inst.components.inventory.maxslots = 15
    inst:AddComponent("moisture")
    inst:AddComponent("temperature")
    -- Give the brain time to find fire before taking the full player damage rate.
    local temperature = inst.components.temperature
    temperature.inherentinsulation = TUNING.INSULATION_MED
    temperature.inherentsummerinsulation = TUNING.INSULATION_MED
    temperature:SetFreezingHurtRate(temperature.hurtrate * 0.5)

    -- Any co-op player can hand supplies, food, or tools to the AI partner.
    inst:AddComponent("trader")
    inst.components.trader.deleteitemonaccept = false
    inst.components.trader:SetAcceptTest(function(partner, item, giver, count)
        return giver ~= nil and item.components.inventoryitem ~= nil
            and partner.components.inventory:CanAcceptCount(item) >= (count or 1)
    end)

    inst:AddComponent("eater")
    inst.components.eater:SetDiet({ FOODGROUP.OMNI }, { FOODGROUP.OMNI })

    inst:AddComponent("locomotor")
    inst.components.locomotor.walkspeed = TUNING.WILSON_WALK_SPEED
    inst.components.locomotor.runspeed = TUNING.WILSON_RUN_SPEED

    inst:AddComponent("combat")
    inst.components.combat:SetDefaultDamage(28)
    inst.components.combat:SetAttackPeriod(0.6)
    inst.components.combat:SetRange(2.2)
    inst.components.combat:SetKeepTargetFunction(function(self_inst, target)
        return target ~= nil
            and target:IsValid()
            and target.components.health
            and not target.components.health:IsDead()
            and self_inst:GetDistanceSqToInst(target) < 256
    end)

    inst:AddComponent("follower")

    inst.FreeBagSlots = FreeBagSlots
    inst.BagSummary = BagSummary
    inst.CraftItem = CraftItem
    inst.EnsureCraftMaterials = EnsureCraftMaterials
    inst.EquipGear = EquipGear
    inst.EnsureTool = EnsureTool
    inst.SetSidekickJob = SetSidekickJob
    inst.SayLine = SayLine
    inst.FinishDirective = FinishDirective
    inst.ApplyAppearance = ApplyAppearance

    inst:WatchWorldState("phase", function()
        UpdateTorchLight(inst)
        if TheWorld.state.phase == "dusk" then
            Outings.DuskNotice(inst)
        elseif TheWorld.state.phase == "day" then
            Outings.AutoPlan(inst, "dawn")
        end
    end)
    UpdateTorchLight(inst)
    inst:DoPeriodicTask(20, Outings.AutoPlan)
    inst:DoPeriodicTask(90, function() Outings.AutoPlan(inst, "periodic") end)

    -- Track verified work milestones
    inst:ListenForEvent("picksomething", function()
        inst.sidekick_work.gathered = (inst.sidekick_work.gathered or 0) + 1
    end)
    inst:ListenForEvent("finishedwork", function(_, data)
        if data and data.action == ACTIONS.CHOP then
            inst.sidekick_work.chopped = (inst.sidekick_work.chopped or 0) + 1
        elseif data and data.action == ACTIONS.MINE then
            inst.sidekick_work.mined = (inst.sidekick_work.mined or 0) + 1
        elseif data and data.action == ACTIONS.DIG and inst.sidekick_directive == "dig" then
            inst:FinishDirective("树桩挖掉啦！")
        end
    end)

    -- Friendly camp revival instead of permanently deleting the partner on death
    inst:ListenForEvent("death", function()
        inst.components.combat:DropTarget()
        inst:ClearBufferedAction()
        inst.components.locomotor:Clear()
        inst:DoTaskInTime(5, function()
            if not inst:IsValid() then return end
            local leader = inst.components.follower and inst.components.follower.leader
            local pos = inst.components.knownlocations:GetLocation("home") or (leader and leader:IsValid() and leader:GetPosition())
            if pos then
                inst.Transform:SetPosition(pos.x + 2, 0, pos.z + 2)
            end
            inst.components.health:SetPercent(0.65)
            inst.components.hunger:SetPercent(0.70)
            inst.components.temperature:SetTemperature(35)
            inst.sg:GoToState("idle")
            SayLine(inst, "嘶……差点交代在那儿，我回营地缓过来了！")
        end)
    end)

    inst:SetStateGraph("SGsidekick_partner")
    inst:SetBrain(brain)

    inst.OnSave = OnSave
    inst.OnLoad = OnLoad

    inst:DoTaskInTime(0.2, function()
        if inst:IsValid() and not inst.components.knownlocations:GetLocation("home") then
            inst.components.knownlocations:RememberLocation("home", inst:GetPosition())
        end
        if _G and _G.SidekickManager then
            _G.SidekickManager:RegisterPartner(inst)
        end
    end)

    inst:ListenForEvent("onremove", function()
        if _G and _G.SidekickManager then
            _G.SidekickManager:UnregisterPartner(inst)
        end
    end)

    return inst
end

return Prefab("sidekick_partner", fn, assets, { "globalmapicon" })
