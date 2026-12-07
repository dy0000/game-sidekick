require("behaviours/chaseandattack")
require("behaviours/doaction")
require("behaviours/follow")
require("behaviours/standstill")
require("behaviours/wander")

local Policy = require("sidekick/policy")
local Kitchen = require("sidekick/kitchen")
local Outings = require("sidekick/outings")

local PICKABLE_PREFABS = {
    grass = true,
    sapling = true,
    sapling_moon = true,
    berrybush = true,
    berrybush2 = true,
    berrybush_juicy = true,
    carrot_planted = true,
    reeds = true,
}

local LOOT_PREFABS = shallowcopy(Kitchen.MATERIALS)
for prefab in pairs({
    berries = true,
    berries_juicy = true,
    carrot = true,
    seeds = true,
    ice = true,
    meat = true,
    smallmeat = true,
}) do LOOT_PREFABS[prefab] = true end

local FUEL_PREFABS = {
    log = true,
    twigs = true,
    cutgrass = true,
    charcoal = true,
    nitre = true,
}

local WARM_FIRE = { campfire = true, firepit = true }
local COLD_FIRE = { coldfire = true, coldfirepit = true }

local function GetLeader(inst)
    local current = inst.components.follower and inst.components.follower.leader
    if current and current:IsValid() and not current:HasTag("playerghost") then
        return current
    end
    for _, player in ipairs(AllPlayers or {}) do
        if player:IsValid() and not player:HasTag("playerghost")
            and (not inst.sidekick_owner or player.userid == inst.sidekick_owner) then
            inst.components.follower:SetLeader(player)
            return player
        end
    end
end

local function GiveSuppliesAction(inst)
    local handoff, inv = inst.sidekick_give_target, inst.components.inventory
    local items = inv:FindItems(function(item)
        return not inv:IsItemEquipped(item) and (handoff.item == item.prefab or (not handoff.item
            and not item.components.equippable and not item.components.tool
            and (Kitchen.MATERIALS[item.prefab] or item.components.edible)))
    end)
    if #items == 0 then
        inst.sidekick_give_target = nil
        inst:FinishDirective("我包里暂时没有这个物资呀！")
        return nil
    end
    local target
    if handoff.recipient then
        for _, player in ipairs(AllPlayers) do
            if player.userid == handoff.recipient and not IsEntityDeadOrGhost(player) then
                target = player
                break
            end
        end
    else
        target = GetLeader(inst)
    end
    if not target then
        inst.sidekick_give_target = nil
        inst:FinishDirective("你现在不方便收货，物资我先替你收着啦！")
        return nil
    end
    if inst:GetDistanceSqToInst(target) > 9 then
        local action = BufferedAction(inst, target, ACTIONS.WALKTO)
        action.arrivedist = 3
        inst:SetSidekickJob("带物资去交货")
        return action
    end
    local dest, remaining = target.components.inventory, handoff.count or math.huge
    for _, item in ipairs(items) do
        local stack = item.components.stackable
        local count = math.min(remaining, stack and stack:StackSize() or 1)
        local accepted = dest:CanAcceptCount(item, count)
        if accepted > 0 then dest:GiveItem(Kitchen.Take(inst, item, accepted)) end
        if accepted < count then
            local dropped = Kitchen.Take(inst, item, count - accepted)
            dropped.sidekick_handoff_until = GetTime() + 10
            inv:DropItem(dropped, true, true, target:GetPosition())
        end
        remaining = remaining - count
        if remaining == 0 then break end
    end
    inst.sidekick_give_target = nil
    inst:FinishDirective("给你啦！")
end

local function GetCampPos(inst)
    local fire = FindEntity(inst, 35, function(ent)
        return WARM_FIRE[ent.prefab] or COLD_FIRE[ent.prefab]
    end)
    if fire then
        return fire:GetPosition()
    end
    local known = inst.components.knownlocations and inst.components.knownlocations:GetLocation("home")
    if known then
        return known
    end
    local leader = GetLeader(inst)
    return leader and leader:GetPosition() or inst:GetPosition()
end

local function FindSupply(inst, predicate, count)
    local inv = inst.components.inventory
    local item = inv:FindItem(predicate)
    if item then return item end
    local walk, taken = Kitchen.Withdraw(inst, predicate, count)
    if taken > 0 then return inv:FindItem(predicate) end
    return nil, walk
end

local function FindEdibleInBag(inst)
    return FindSupply(inst, function(item)
        return item.components.edible ~= nil
            and (item.components.edible.healthvalue or 0) >= 0
            and (item.components.edible.hungervalue or 0) > 0
            and item.prefab ~= "monstermeat"
            and inst.components.eater:CanEat(item)
    end, 1)
end

local function EatFoodAction(inst)
    local hp_pct = inst.components.health and inst.components.health:GetPercent() or 1
    local hunger_pct = inst.components.hunger and inst.components.hunger:GetPercent() or 1
    if not Policy.ShouldEatFood(hunger_pct, hp_pct) then
        return nil
    end
    local food, walk = FindEdibleInBag(inst)
    if walk then return walk end
    if food then
        inst:SetSidekickJob("进食补给")
        return BufferedAction(inst, food, ACTIONS.EAT)
    end
    return nil
end

local function HealAction(inst)
    if inst.components.health:GetPercent() >= 0.65 then return nil end
    local supply, walk = FindSupply(inst, function(item)
        if item.prefab == "healingsalve" or item.prefab == "bandage" then return true end
        local edible = item.components.edible
        return edible and edible.healthvalue >= 15 and inst.components.eater:CanEat(item)
    end, 1)
    if walk then return walk end
    if supply then
        if supply.components.healer then
            inst:SetSidekickJob("用药疗伤")
            return BufferedAction(inst, inst, ACTIONS.HEAL, supply)
        end
        inst:SetSidekickJob("进食疗伤")
        return BufferedAction(inst, supply, ACTIONS.EAT)
    end
end

local function RetreatToCampAction(inst)
    local hp_pct = inst.components.health and inst.components.health:GetPercent() or 1
    if not Policy.ShouldRetreatLowHp(hp_pct) then
        return nil
    end
    if inst.components.combat.target then inst.components.combat:DropTarget() end
    local target_pos = GetCampPos(inst)
    if inst:GetDistanceSqToPoint(target_pos) > 16 then
        inst:SetSidekickJob("低血撤回营地")
        return BufferedAction(inst, nil, ACTIONS.WALKTO, nil, target_pos)
    end
    return nil
end

local function FuelCampfireAction(inst)
    if not inst.sidekick_perms.fuel_fire then return nil end
    local state = TheWorld.state
    local summer = state.season == "summer"
    local directed = inst.sidekick_directive == "fuel_fire"
    local limit = (directed or Policy.IsDarkPhase(state.phase)) and 0.45 or 0.35
    local function find(fires)
        return FindEntity(inst, 24, function(e)
            local fueled = fires[e.prefab] and e.components.fueled
            return fueled and fueled:GetPercent() < limit
        end)
    end
    local fire = summer and find(COLD_FIRE)
    if not fire and not (summer and state.phase == "day") then fire = find(WARM_FIRE) end
    if fire then
        local fueled = fire.components.fueled
        local fuel, walk = FindSupply(inst, function(item)
            return FUEL_PREFABS[item.prefab] and fueled:CanAcceptFuelItem(item)
        end, 2)
        if walk then return walk end
        if fuel then
            inst:SetSidekickJob("给火堆添柴")
            local action = BufferedAction(inst, fire, ACTIONS.ADDFUEL, fuel)
            action:AddSuccessAction(function()
                if inst.sidekick_directive == "fuel_fire" then inst.sidekick_directive = nil end
            end)
            return action
        end
    end
    if directed then
        local camp = GetCampPos(inst)
        if not fire and inst:GetDistanceSqToPoint(camp) > 16 * 16 then
            inst:SetSidekickJob("返回营地添柴")
            return BufferedAction(inst, nil, ACTIONS.WALKTO, nil, camp)
        end
        inst.sidekick_directive = nil
    end
end

local function SmotherSmolderAction(inst)
    local target = FindEntity(inst, 22, function(e)
        return not (WARM_FIRE[e.prefab] or COLD_FIRE[e.prefab])
            and e.components.burnable and e.components.burnable:IsSmoldering()
    end, { "smolder" }, { "INLIMBO" })
    if target then
        inst:SetSidekickJob("扑灭冒烟防烧家")
        return BufferedAction(inst, target, ACTIONS.SMOTHER)
    end
end

local function ReviveGhostAction(inst)
    local ghost = FindEntity(inst, 24, function(player)
        return player:IsValid() and player:IsOnPassablePoint()
    end, { "player", "playerghost" }, { "INLIMBO", "reviving" })
    if not ghost then return nil end
    local heart, walk = FindSupply(inst, function(item) return item.prefab == "reviver" end, 1)
    if walk then return walk end
    if not heart then
        local ready
        ready, walk = inst:EnsureCraftMaterials("reviver")
        if walk then return walk end
        if ready then heart = inst:CraftItem("reviver") end
    end
    if heart then
        inst:SetSidekickJob("用救赎之心复活队友")
        local action = BufferedAction(inst, ghost, ACTIONS.GIVE, heart)
        action.validfn = function() return ghost:HasTag("playerghost") and not ghost:HasTag("reviving") end
        return action
    end
end

local function BuildStructure(inst)
    local prefab, camp = inst.sidekick_build_target, GetCampPos(inst)
    local ready, walk = inst:EnsureCraftMaterials(prefab)
    if walk then return walk end
    if not ready then
        if inst:GetDistanceSqToPoint(camp) > 16 * 16 then
            inst:SetSidekickJob("返回营地取建造材料")
            return BufferedAction(inst, nil, ACTIONS.WALKTO, nil, camp)
        end
        inst:SetSidekickJob("建造材料不足，等待补给")
        return nil
    end
    local recipe = AllRecipes[prefab]
    local function clear(pt)
        return TheWorld.Map:CanDeployRecipeAtPoint(pt, recipe, 0, inst)
    end
    local offset = FindWalkableOffset(camp, 0, 4, 12, true, false, clear)
        or FindWalkableOffset(camp, 0, 7, 12, true, false, clear)
    if not offset then
        inst:SetSidekickJob("营地没有空地可以建造")
        return nil
    end
    local pt = camp + offset
    inst:SetSidekickJob("前往营地空地建造")
    local action = BufferedAction(inst, nil, ACTIONS.WALKTO, nil, pt)
    action.arrivedist = 3
    action:AddSuccessAction(function()
        if inst.sidekick_directive == "build" and inst.sidekick_build_target == prefab
            and clear(pt) and inst:CraftItem(prefab, false, pt) then
            inst.sidekick_directive, inst.sidekick_build_target = nil, nil
            inst.sidekick_goal = "自主求生"
            inst:SetSidekickJob("自主求生")
            inst:SayLine("建好啦！")
        end
    end)
    return action
end

local function BuildNearbyFire(inst, prefab)
    local pos = inst:GetPosition()
    local offset = FindWalkableOffset(pos, inst.Transform:GetRotation() * DEGREES, 2.5, 8, true, false, function(pt)
        return TheWorld.Map:CanDeployRecipeAtPoint(pt, AllRecipes[prefab], 0, inst)
    end)
    return offset and inst:CraftItem(prefab, false, pos + offset)
end

local function BuildNightFire(inst)
    if TheWorld.state.phase ~= "night" or FindEntity(inst, 18, function(e)
        return (WARM_FIRE[e.prefab] or COLD_FIRE[e.prefab]) and not e.components.fueled:IsEmpty()
    end) then return end
    if (TheWorld.state.season == "summer" and BuildNearbyFire(inst, "coldfire"))
        or BuildNearbyFire(inst, "campfire") then
        inst:SetSidekickJob("在野外生火")
    end
end

local function TemperatureFires(inst)
    local temp = inst.components.temperature:GetCurrent()
    return (temp < 10 and WARM_FIRE) or (temp > 60 and COLD_FIRE) or nil
end

local function FindLitFire(inst, radius, fires)
    return FindEntity(inst, radius, function(e)
        return fires[e.prefab] and not e.components.fueled:IsEmpty()
    end)
end

local function RoastFoodAction(inst, urgent_only)
    local perms = inst.sidekick_perms
    if not (perms.gather or perms.cook) then return end
    local urgent = inst.components.hunger:GetPercent() < 0.5 and not Kitchen.HasReadyFood(inst)
    if urgent_only and not urgent then return end
    local raw = Kitchen.FindRoastingFood(inst)
    if not raw or (not urgent and Kitchen.FindUsablePot(inst)) then return end
    local fire = FindEntity(inst, 18, function(e)
        return WARM_FIRE[e.prefab] and e.components.cooker and e.components.cooker:CanCook(raw, inst)
    end)
    if fire then
        inst:SetSidekickJob("在火堆烤食物")
        return BufferedAction(inst, fire, ACTIONS.COOK, raw)
    end
end

local function RegulateTemperatureAction(inst)
    local fires = TemperatureFires(inst)
    if not fires then return nil end
    local fire = FindLitFire(inst, 28, fires)
    if not fire then
        fire = BuildNearbyFire(inst, fires == WARM_FIRE and "campfire" or "coldfire")
    end
    if fire and inst:GetDistanceSqToInst(fire) > 3.5 * 3.5 then
        inst:SetSidekickJob(fires == WARM_FIRE and "前往火堆取暖" or "前往冷火降温")
        local action = BufferedAction(inst, fire, ACTIONS.WALKTO)
        action.arrivedist = 3
        return action
    end
end

local function StayNearTemperatureFire(inst)
    local fires = TemperatureFires(inst)
    if fires and FindLitFire(inst, 3.5, fires) then
        inst:SetSidekickJob(fires == WARM_FIRE and "在火堆旁取暖" or "在冷火旁降温")
        return true
    end
end

local function ClaimAllowed(inst, ent)
    if not ent or not ent:IsValid() then return false end
    local mgr = _G and _G.SidekickManager
    if mgr and mgr.claims then
        return not mgr.claims:IsClaimedByOther(inst.sidekick_id, ent.GUID, GetTime())
    end
    return true
end

local function AcquireClaim(inst, ent)
    local mgr = _G and _G.SidekickManager
    if mgr and mgr.claims and ent then
        mgr.claims:Acquire(inst.sidekick_id, ent.GUID, GetTime(), 12)
    end
end

local function HarvestBeeboxAction(inst)
    if not inst.sidekick_perms.gather or inst.components.health:GetPercent() < 0.6 or inst:FreeBagSlots() <= 1 then
        return
    end
    local box = FindEntity(inst, 22, function(e)
        local harvestable = e.components.harvestable
        return e.prefab == "beebox" and harvestable and harvestable:CanBeHarvested()
            and (harvestable.produce or 0) >= 6 and ClaimAllowed(inst, e)
    end)
    if box then
        AcquireClaim(inst, box)
        inst:SetSidekickJob("收蜂箱蜂蜜")
        return BufferedAction(inst, box, ACTIONS.HARVEST)
    end
end

local function PickupLootAction(inst, wanted)
    local perms = inst.sidekick_perms
    if not (perms and perms.gather) or inst:FreeBagSlots() <= 1 then
        return nil
    end
    local item = FindEntity(inst, 20, function(ent)
        return ent:IsValid()
            and ent.components.inventoryitem
            and ent.components.inventoryitem.canbepickedup
            and not ent.components.inventoryitem:IsHeld()
            and (not ent.sidekick_handoff_until or GetTime() >= ent.sidekick_handoff_until)
            and LOOT_PREFABS[ent.prefab] == true
            and (not wanted or ent.prefab == wanted)
            and ClaimAllowed(inst, ent)
    end)
    if item then
        AcquireClaim(inst, item)
        inst:SetSidekickJob("拾取" .. (item:GetDisplayName() or "物资"))
        return BufferedAction(inst, item, ACTIONS.PICKUP)
    end
    return nil
end

local function GatherAction(inst, wanted)
    local perms = inst.sidekick_perms
    if not (perms and perms.gather) or inst:FreeBagSlots() <= 1 then
        return nil
    end
    local target = FindEntity(inst, 24, function(ent)
        return ent:IsValid()
            and (PICKABLE_PREFABS[ent.prefab] or (ent:HasTag("farm_plant") and not ent:HasTag("farm_plant_killjoy")))
            and ent.components.pickable
            and ent.components.pickable:CanBePicked()
            and (not wanted or ent.components.pickable.product == wanted)
            and ClaimAllowed(inst, ent)
    end)
    if target then
        AcquireClaim(inst, target)
        inst:SetSidekickJob("采集" .. (target:GetDisplayName() or "资源"))
        return BufferedAction(inst, target, ACTIONS.PICK)
    end
    return nil
end

local function WaterFarmAction(inst)
    if not inst.sidekick_perms.gather then return end
    local farming = TheWorld.components.farming_manager
    if not farming then return end
    local function has_water(item)
        return item and (item.prefab == "wateringcan" or item.prefab == "premiumwateringcan")
            and item.components.finiteuses:GetPercent() > 0
    end
    local inv = inst.components.inventory
    local held = inv:GetEquippedItem(EQUIPSLOTS.HANDS)
    local can = has_water(held) and held or inv:FindItem(has_water)
    if not can then return end
    local pos
    local plant = FindEntity(inst, 20, function(e)
        local x, y, z = e.Transform:GetWorldPosition()
        if TheWorld.Map:GetTileAtPoint(x, y, z) == WORLD_TILES.FARMING_SOIL
            and not farming:IsSoilMoistAtPoint(x, y, z) then
            pos = Vector3(x, y, z)
            return true
        end
    end, nil, nil, { "farm_plant", "soil" })
    if plant and (can == held or inv:Equip(can)) then
        inst:SetSidekickJob("给农田浇水")
        return BufferedAction(inst, nil, ACTIONS.POUR_WATER_GROUNDTILE, can, pos)
    end
end

local function TendFarmAction(inst)
    if not inst.sidekick_perms.gather then return nil end
    local plant = FindEntity(inst, 24, function(e)
        return e.components.farmplanttendable and ClaimAllowed(inst, e)
    end, { "tendable_farmplant" })
    if plant then
        AcquireClaim(inst, plant)
        inst:SetSidekickJob("照料农田")
        return BufferedAction(inst, plant, ACTIONS.INTERACT_WITH)
    end
end

local FERTILIZABLE = { berrybush = true, berrybush2 = true, berrybush_juicy = true, grass = true }
local FERTILIZERS = { poop = true, rot = true, spoiled_food = true }
local function FertilizeAction(inst)
    if not inst.sidekick_perms.gather then return nil end
    local fertilizer = inst.components.inventory:FindItem(function(item)
        return FERTILIZERS[item.prefab] and item.components.fertilizer
    end)
    if not fertilizer then return nil end
    local plant = FindEntity(inst, 22, function(e)
        return FERTILIZABLE[e.prefab] and e.components.pickable:IsBarren() and ClaimAllowed(inst, e)
    end, { "barren" })
    if plant then
        AcquireClaim(inst, plant)
        inst:SetSidekickJob("给草木施肥")
        return BufferedAction(inst, plant, ACTIONS.FERTILIZE, fertilizer)
    end
end

local function PlantFarmAction(inst)
    if not inst.sidekick_perms.gather then return nil end
    local seed = inst.components.inventory:FindItem(function(item) return item.prefab == "seeds" end)
    if not seed then return nil end
    local soil = FindEntity(inst, 20, function(e)
        return e.prefab == "farm_soil" and ClaimAllowed(inst, e)
    end, { "soil" }, { "NOCLICK" })
    if soil then
        AcquireClaim(inst, soil)
        inst:SetSidekickJob("在耕地种下种子")
        -- DEPLOY for seeds is the plantkin ability to plant without a mound.
        return BufferedAction(inst, soil, ACTIONS.PLANTSOIL, seed)
    end
end

local function TreeSeed(inst)
    return inst.components.inventory:FindItem(function(item)
        return item.prefab == "pinecone" or item.prefab == "acorn"
    end)
end

local function ReplantTreeAction(inst)
    if not inst.sidekick_perms.chop then return nil end
    local seed = TreeSeed(inst)
    if not seed then return nil end
    local deployable, spot = seed.components.deployable
    local stump = FindEntity(inst, 20, function(e)
        if FindEntity(e, 4, function(nearby)
            return nearby.prefab == "pinecone_sapling" or nearby.prefab == "acorn_sapling"
        end) then return false end
        local pos = e:GetPosition()
        local offset = FindWalkableOffset(pos, e:GetAngleToPoint(inst:GetPosition()) * DEGREES, 2.5, 8, true, false,
            function(pt) return deployable:CanDeploy(pt, nil, inst) end)
        if offset then spot = pos + offset end
        return offset ~= nil
    end, { "stump" })
    if stump then
        inst:SetSidekickJob("补种树苗")
        local action = BufferedAction(inst, nil, ACTIONS.DEPLOY, seed, spot)
        -- Unlike a player, the partner itself blocks planting within the deploy radius.
        action.arrivedist = deployable:DeploySpacingRadius() + inst:GetPhysicsRadius(0)
        return action
    end
end

local function DigStumpAction(inst)
    if not inst.sidekick_perms.chop then return nil end
    local directed = inst.sidekick_directive == "dig"
    local inv = inst.components.inventory
    local hand = inv:GetEquippedItem(EQUIPSLOTS.HANDS)
    if not directed and (TreeSeed(inst) or (not (hand and hand.prefab == "shovel") and not inv:Has("shovel", 1))) then
        return nil
    end
    local stump = FindEntity(inst, 24, function(e)
        local workable = e.components.workable
        return workable and workable:CanBeWorked() and workable:GetWorkAction() == ACTIONS.DIG and ClaimAllowed(inst, e)
    end, { "stump" })
    if not stump then
        if directed then inst:FinishDirective("附近没有树桩需要挖啦！") end
        return nil
    end
    local shovel, walk = inst:EnsureTool("shovel")
    if walk then return walk end
    if not shovel then
        if directed then inst:FinishDirective("暂时缺材料做铲子，我先继续自主求生啦！") end
        return nil
    end
    AcquireClaim(inst, stump)
    inst:SetSidekickJob("挖树桩")
    return BufferedAction(inst, stump, ACTIONS.DIG, shovel)
end

local function FishPondAction(inst)
    local pond = FindEntity(inst, 32, function(e)
        return (e.prefab == "pond" or e.prefab == "pond_mos") and e.components.fishable:GetFishPercent() > 0
            and ClaimAllowed(inst, e)
    end, { "fishable" })
    if not pond then
        inst:FinishDirective("附近没有能钓到鱼的池塘，我先继续干别的啦！")
        return nil
    end
    local rod, walk = inst:EnsureTool("fishingrod")
    if walk then return walk end
    if not rod then
        inst:FinishDirective("暂时缺材料做钓竿，我先继续自主求生啦！")
        return nil
    end
    AcquireClaim(inst, pond)
    inst:SetSidekickJob("池塘钓鱼")
    return BufferedAction(inst, pond, ACTIONS.FISH, rod)
end

local function ChopAction(inst)
    local perms = inst.sidekick_perms
    if not (perms and perms.chop) or inst:FreeBagSlots() <= 1 then
        return nil
    end
    local tree = FindEntity(inst, 24, function(ent)
        return ent:IsValid()
            and ent.components.workable
            and ent.components.workable:CanBeWorked()
            and ent.components.workable:GetWorkAction() == ACTIONS.CHOP
            and not ent:HasTag("stump")
            and not ent:HasTag("burnt")
            and ClaimAllowed(inst, ent)
    end)
    if tree then
        local tool, walk = inst:EnsureTool("axe")
        if walk then return walk end
        if not tool then return nil end
        AcquireClaim(inst, tree)
        inst:SetSidekickJob("砍树囤木头")
        return BufferedAction(inst, tree, ACTIONS.CHOP, tool)
    end
    return nil
end

local function MineAction(inst)
    local perms = inst.sidekick_perms
    if not (perms and perms.mine) or inst:FreeBagSlots() <= 1 then
        return nil
    end
    local rock = FindEntity(inst, 24, function(ent)
        return ent:IsValid()
            and ent.components.workable
            and ent.components.workable:CanBeWorked()
            and ent.components.workable:GetWorkAction() == ACTIONS.MINE
            and ClaimAllowed(inst, ent)
    end)
    if rock then
        local tool, walk = inst:EnsureTool("pickaxe")
        if walk then return walk end
        if not tool then return nil end
        AcquireClaim(inst, rock)
        inst:SetSidekickJob("挖矿采石")
        return BufferedAction(inst, rock, ACTIONS.MINE, tool)
    end
    return nil
end

local function AutonomousWork(inst)
    local work = inst.sidekick_work
    local gather_first = work.gathered <= work.chopped + work.mined
    if gather_first then
        local action = GatherAction(inst)
        if action then return action end
    end
    local first, second = ChopAction, MineAction
    if work.mined < work.chopped then first, second = second, first end
    return first(inst) or second(inst) or (not gather_first and GatherAction(inst)) or nil
end

local function OutingGuideAction(inst)
    local outing = inst.sidekick_outing
    if not outing or not inst.sidekick_perms.follow then
        inst.sidekick_outing = nil
        inst:FinishDirective(outing and "跟随权限关着，开启后再一起去吧！" or nil)
        return
    end
    local destination = Vector3(outing.x, 0, outing.z)
    local function arrive()
        if inst.sidekick_outing == outing and inst:GetDistanceSqToPoint(destination) <= 16 then
            inst.sidekick_outing = nil
            inst:FinishDirective("到啦，就是这里（" .. outing.label .. "）！")
            return true
        end
    end
    if arrive() then return end
    inst:SetSidekickJob("带路前往" .. outing.label)
    local action = BufferedAction(inst, nil, ACTIONS.WALKTO, nil, destination)
    action.arrivedist = 3.5
    action:AddSuccessAction(arrive)
    return action
end

local function ReturnToCampAction(inst)
    local pos = GetCampPos(inst)
    if inst:GetDistanceSqToPoint(pos) > 16 then
        inst:SetSidekickJob("返回营地火堆")
        return BufferedAction(inst, nil, ACTIONS.WALKTO, nil, pos)
    end
    inst:SetSidekickJob("在营地守火待命")
    return nil
end

-- Gather materials needed to craft a basic flint tool if missing.
local function GatherToolMaterialAction(inst, flint_need, twigs_need)
    local inv = inst.components.inventory
    if not inv:Has("flint", flint_need or 1) then
        local flint = PickupLootAction(inst, "flint")
        if flint then return flint end
    end
    if not inv:Has("twigs", twigs_need or 2) then
        local twigs = PickupLootAction(inst, "twigs") or GatherAction(inst, "twigs")
        if twigs then return twigs end
    end
    return nil
end

local function WorkOrder(inst)
    local o, inv = inst.sidekick_order, inst.components.inventory
    if not o then return nil end
    local count = Kitchen.Available(inst, o.item)
    if count >= o.remaining or (count > 0 and inst:FreeBagSlots() <= 1) then
        local target = GetLeader(inst)
        if not target and inst.sidekick_perms.store then
            target = FindEntity(inst, 28, function(e)
                return (e.prefab == "treasurechest" or e.prefab == "dragonflychest") and e.components.container
            end)
        end
        if not target then
            inst:SetSidekickJob("物资已备好，等待交货")
            return nil
        end
        if inst:GetDistanceSqToInst(target) > 9 then
            inst:SetSidekickJob("带物资去交货")
            return BufferedAction(inst, target, ACTIONS.WALKTO)
        end
        local dest = target.components.container or target.components.inventory
        local item = inv:FindItem(function(i) return i.prefab == o.item end)
        if not item then return nil end
        local stack = item.components.stackable
        local size = stack and stack:StackSize() or 1
        local n = math.min(size, count, o.remaining, dest:CanAcceptCount(item))
        if n <= 0 then
            inst:SetSidekickJob("收货方背包已满，先留在我包里")
            return nil
        end
        dest:GiveItem(Kitchen.Take(inst, item, n))
        o.remaining = o.remaining - n
        if o.remaining <= 0 then
            local msg = "已交付 " .. o.total .. " 个" .. o.label .. "，我继续忙其他的啦！"
            inst.sidekick_order, inst.sidekick_directive = nil, nil
            inst:SetSidekickJob("自主求生")
            inst:SayLine(msg)
        end
        return nil
    end

    local action = PickupLootAction(inst, o.item)
    if not action then
        if o.kind == "chop" then
            action = ChopAction(inst) or GatherToolMaterialAction(inst, 1, 1)
        elseif o.kind == "mine" then
            action = MineAction(inst) or GatherToolMaterialAction(inst, 2, 2)
        else
            action = GatherAction(inst, o.item)
        end
    end
    return action
end

local function CombatSupport(inst)
    local combat = inst.components.combat
    local target = inst.sidekick_perms.combat and inst.components.health:GetPercent() >= 0.40 and Outings.FindCombatTarget(inst)
    if not target then
        if combat.target then combat:DropTarget() end
        return false
    end
    if not (target:HasTag("epic") and inst:EquipGear("hambat", EQUIPSLOTS.HANDS, true)) then
        inst:EquipGear("spear", EQUIPSLOTS.HANDS, true)
    end
    inst:EquipGear("armorwood", EQUIPSLOTS.BODY, true)
    inst:EquipGear("footballhat", EQUIPSLOTS.HEAD, true)
    if target ~= combat.target then
        combat:SetAttackPeriod(target:HasTag("epic") and 1.5 or 0.6)
        combat:SetTarget(target)
    end
    inst:SetSidekickJob("协助战斗：" .. (target:GetDisplayName() or target.prefab))
    return true
end

local function BossAttackWindow(inst)
    local combat = inst.components.combat
    local target = combat.target
    return target and target:HasTag("epic")
        and (combat:InCooldown() or (target.sg and target.sg:HasStateTag("attack")))
end

local function KiteBossAction(inst)
    local target = inst.components.combat.target
    if not BossAttackWindow(inst) or inst:GetDistanceSqToInst(target) >= 4.8 * 4.8 then return nil end
    local pos, boss = inst:GetPosition(), target:GetPosition()
    local offset = FindWalkableOffset(pos, target:GetAngleToPoint(pos) * DEGREES, 5.5, 8, true, false, function(pt)
        return distsq(pt, boss) > 4.8 * 4.8
    end)
    if offset then
        inst:SetSidekickJob("拉开距离躲避首领")
        return BufferedAction(inst, nil, ACTIONS.WALKTO, nil, pos + offset)
    end
end

local function PrepareForWork(inst)
    if inst.sg:HasStateTag("busy") then return end
    local inv = inst.components.inventory
    if not inv:GetEquippedItem(EQUIPSLOTS.BODY) and inst:FreeBagSlots() <= 5 then
        inst:EquipGear("backpack", EQUIPSLOTS.BODY, true)
    end
    local state = TheWorld.state
    local head = inv:GetEquippedItem(EQUIPSLOTS.HEAD)
    if state.season == "winter" then
        if not (head and head.components.insulator) then
            head = inst:EquipGear("beefalohat", EQUIPSLOTS.HEAD) or inst:EquipGear("winterhat", EQUIPSLOTS.HEAD, true) or head
        end
        if not inv:Has("heatrock", 1) then inst:CraftItem("heatrock") end
    end
    local action = inst:GetBufferedAction() or inst.components.locomotor.bufferedaction
    local work = action and action.action
    if work == ACTIONS.CHOP or work == ACTIONS.MINE or work == ACTIONS.FISH or work == ACTIONS.DIG
        or work == ACTIONS.POUR_WATER_GROUNDTILE then return end
    local lantern
    if TheWorld:HasTag("cave") or state.isnight then
        lantern = inst:EquipGear("lantern", EQUIPSLOTS.HANDS, true)
        if lantern and lantern.components.fueled:GetPercent() < 0.25 then
            local bulb = inv:FindItem(function(item) return item.prefab == "lightbulb" end)
            if bulb then lantern.components.fueled:TakeFuelItem(Kitchen.Take(inst, bulb, 1), inst) end
        end
    end
    if state.israining and not (state.season == "winter" and head and head.components.insulator) then
        if not inst:EquipGear("eyebrellahat", EQUIPSLOTS.HEAD) then
            inst:EquipGear("strawhat", EQUIPSLOTS.HEAD)
            if not lantern then inst:EquipGear("umbrella", EQUIPSLOTS.HANDS, true) end
        end
    end
end

local SidekickPartnerBrain = Class(Brain, function(self, inst)
    Brain._ctor(self, inst)
end)

function SidekickPartnerBrain:OnStart()
    local root = PriorityNode({
        WhileNode(function() return self.inst.sidekick_paused or self.inst.components.health:IsDead() end, "Paused",
            StandStill(self.inst)),
        WhileNode(function() return self.inst.sg:HasStateTag("fishing") end, "FishingInProgress", StandStill(self.inst)),

        -- 1. Immediate survival
        DoAction(self.inst, RetreatToCampAction, "RetreatLowHp", true),
        DoAction(self.inst, SmotherSmolderAction, "SmotherSmolder", true),
        DoAction(self.inst, HealAction, "Heal", true),
        DoAction(self.inst, function(inst) return RoastFoodAction(inst, true) end, "RoastWhenHungry", true),
        DoAction(self.inst, EatFoodAction, "EatFood", true),
        DoAction(self.inst, RegulateTemperatureAction, "RegulateTemperature", true),
        WhileNode(function() return StayNearTemperatureFire(self.inst) end, "StayNearTemperatureFire", StandStill(self.inst)),

        -- 2. Authorized combat takes priority over routine fire tending.
        WhileNode(function() return CombatSupport(self.inst) end, "CombatSupport",
            PriorityNode({
                DoAction(self.inst, KiteBossAction, "KiteBoss", true),
                WhileNode(function() return BossAttackWindow(self.inst) end, "WaitForBossOpening", StandStill(self.inst)),
                ChaseAndAttack(self.inst, 10, 16),
            }, 0.15)),
        DoAction(self.inst, FuelCampfireAction, "FuelCampfire", true),
        DoAction(self.inst, BuildNightFire, "BuildNightFire"),
        DoAction(self.inst, ReviveGhostAction, "ReviveGhost", true),
        WhileNode(function() return Policy.ShouldRetreatLowHp(self.inst.components.health:GetPercent()) end,
            "RecoverInCamp", StandStill(self.inst)),
        DoAction(self.inst, PrepareForWork, "PrepareForWork"),

        -- 3. Explicit player directives (only follow closely when explicitly asked)
        WhileNode(function() return self.inst.sidekick_directive == "camp" end, "StayAtCamp",
            PriorityNode({ DoAction(self.inst, ReturnToCampAction, "ReturnCamp", true), StandStill(self.inst) }, 0.5)),
        WhileNode(function() return self.inst.sidekick_directive == "order" and self.inst.sidekick_order ~= nil end,
            "QuantityOrder", PriorityNode({ DoAction(self.inst, WorkOrder, "CollectAndDeliver", true), Wander(self.inst) }, 0.5)),
        WhileNode(function() return self.inst.sidekick_directive == "cook" end, "CampKitchen",
            PriorityNode({ DoAction(self.inst, Kitchen.Cook, "CookMeal", true), StandStill(self.inst) }, 1)),
        WhileNode(function() return self.inst.sidekick_directive == "build" end, "CampBuilding",
            PriorityNode({ DoAction(self.inst, BuildStructure, "BuildStructure", true), StandStill(self.inst) }, 0.5)),
        WhileNode(function() return self.inst.sidekick_directive == "give" end, "GiveSupplies",
            PriorityNode({ DoAction(self.inst, GiveSuppliesAction, "GiveSupplies", true), StandStill(self.inst) }, 0.5)),
        WhileNode(function() return self.inst.sidekick_directive == "fish" end, "FishPond",
            PriorityNode({ DoAction(self.inst, FishPondAction, "FishPond", true), StandStill(self.inst) }, 0.5)),
        WhileNode(function() return self.inst.sidekick_directive == "outing" end, "Outing",
            DoAction(self.inst, OutingGuideAction, "GuideToLandmark", true)),
        DoAction(self.inst, function(inst)
            if inst.sidekick_directive == "dig" then return DigStumpAction(inst) end
        end, "DirectedDig", true),
        WhileNode(function()
            return self.inst.sidekick_directive == "follow" and self.inst.sidekick_perms and self.inst.sidekick_perms.follow
        end, "TogetherMode",
            PriorityNode({
                -- Let Follow finish closing the gap before considering side work.
                Follow(self.inst, GetLeader, 3, 6, 10),
                DoAction(self.inst, FertilizeAction, "TogetherFertilize", true),
                DoAction(self.inst, PlantFarmAction, "TogetherPlant", true),
                DoAction(self.inst, PickupLootAction, "TogetherPickup", true),
                DoAction(self.inst, GatherAction, "TogetherGather", true),
            }, 0.5)),

        -- 4. Directed work priorities
        WhileNode(function() return self.inst.sidekick_directive == "chop" end, "DirectedChop",
            PriorityNode({
                DoAction(self.inst, ReplantTreeAction, "ReplantAfterChop", true),
                DoAction(self.inst, PickupLootAction, "PickupAfterChop", true),
                DoAction(self.inst, ChopAction, "ChopTree", true),
                DoAction(self.inst, function(inst) return GatherToolMaterialAction(inst, 1, 1) end, "MaterialsForAxe", true),
            }, 0.5)),
        WhileNode(function() return self.inst.sidekick_directive == "mine" end, "DirectedMine",
            PriorityNode({
                DoAction(self.inst, PickupLootAction, "PickupAfterMine", true),
                DoAction(self.inst, MineAction, "MineRock", true),
                DoAction(self.inst, function(inst) return GatherToolMaterialAction(inst, 2, 2) end, "MaterialsForPickaxe", true),
            }, 0.5)),
        WhileNode(function() return self.inst.sidekick_directive == "gather" end, "DirectedGather",
            PriorityNode({
                DoAction(self.inst, PlantFarmAction, "PlantFarm", true),
                DoAction(self.inst, FertilizeAction, "Fertilize", true),
                DoAction(self.inst, WaterFarmAction, "WaterFarm", true),
                DoAction(self.inst, HarvestBeeboxAction, "HarvestBeebox", true),
                DoAction(self.inst, TendFarmAction, "TendFarm", true),
                DoAction(self.inst, PickupLootAction, "PickupLoot", true),
                DoAction(self.inst, GatherAction, "GatherRes", true),
            }, 0.5)),

        -- 5. Default autonomous survival loop: completely free roaming & self-directed survival.
        DoAction(self.inst, PlantFarmAction, "PlantFarm", true),
        DoAction(self.inst, ReplantTreeAction, "ReplantTree", true),
        DoAction(self.inst, function(inst)
            if not inst.sidekick_directive then return DigStumpAction(inst) end
        end, "AutoDig", true),
        DoAction(self.inst, FertilizeAction, "AutoFertilize", true),
        DoAction(self.inst, Kitchen.StoreToChestAction, "StoreChest", true),
        DoAction(self.inst, Kitchen.HarvestDonePot, "AutoHarvestPot", true),
        DoAction(self.inst, RoastFoodAction, "RoastFood", true),
        DoAction(self.inst, Kitchen.DryMeat, "DryMeat", true),
        DoAction(self.inst, WaterFarmAction, "WaterFarm", true),
        DoAction(self.inst, HarvestBeeboxAction, "HarvestBeebox", true),
        DoAction(self.inst, TendFarmAction, "TendFarm", true),

        DoAction(self.inst, PickupLootAction, "AutoPickup", true),
        DoAction(self.inst, AutonomousWork, "AutoWork", true),

        -- Roam freely anywhere on the map when local tasks are done.
        Wander(self.inst, nil, nil, { minwalktime = 2, randwalktime = 3, minwaittime = 1, randwaittime = 2 }),
    }, 0.5)

    self.bt = BT(self.inst, root)
end

return SidekickPartnerBrain
