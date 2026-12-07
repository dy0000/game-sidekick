-- Camp logistics with vanilla containers, drying racks and crock pots.
local Policy = require("sidekick/policy")
local Kitchen = {}

local MEATS = { "smallmeat", "meat", "monstermeat", "pondfish", "fish" }
local EGGS = { "bird_egg" }
local VEGGIES = { "carrot", "corn", "pumpkin", "eggplant", "potato", "tomato", "red_cap", "green_cap", "blue_cap" }
local PRODUCE = JoinArrays({ "berries", "berries_juicy" }, VEGGIES)
local FILLERS = JoinArrays(PRODUCE, { "ice", "honey" })
local ROASTABLE = {
    berries = true, berries_juicy = true, carrot = true, smallmeat = true, meat = true,
    pondfish = true, fish = true, monstermeat = true,
}
Kitchen.MATERIALS = {
    log = true, rocks = true, flint = true, cutgrass = true, twigs = true, goldnugget = true,
    nitre = true, silk = true, charcoal = true, houndstooth = true,
    pigskin = true, spidergland = true, stinger = true, poop = true, ash = true,
    pinecone = true, acorn = true, boards = true, cutstone = true, rope = true, gears = true,
    bluegem = true, redgem = true, bird_egg = true, monstermeat = true,
    beefalowool = true, lightbulb = true, pondfish = true, fish = true, honey = true, spoiled_food = true,
}

local STORAGE = { icebox = true, treasurechest = true, dragonflychest = true }

local function OpenStorage(ent)
    local container = STORAGE[ent.prefab] and ent.components.container
    return container and container:CanOpen() and container or nil
end

function Kitchen.Available(inst, prefab)
    local _, count = inst.components.inventory:Has(prefab, 1)
    return count
end

function Kitchen.FindRoastingFood(inst)
    return inst.components.inventory:FindItem(function(item)
        return ROASTABLE[item.prefab] and item.components.cookable ~= nil
    end)
end

function Kitchen.HasReadyFood(inst)
    return inst.components.inventory:FindItem(function(item)
        local edible = item.components.edible
        return edible and edible.healthvalue >= 0 and edible.hungervalue > 0 and inst.components.eater:CanEat(item)
            and (item:HasTag("preparedfood") or item.prefab:find("cooked", 1, true) or item.prefab:match("_dried$"))
    end) ~= nil
end

local function Take(source, item, count)
    if item.components.stackable and item.components.stackable:StackSize() > count then
        return item.components.stackable:Get(count)
    end
    return source:RemoveItem(item, true)
end

function Kitchen.Take(inst, item, count)
    return Take(inst.components.inventory, item, count)
end

-- Returns a walk action, or transfers from one adjacent container and returns the count.
function Kitchen.Withdraw(inst, predicate, max_count)
    local inv = inst.components.inventory
    local container, items
    local chest = FindEntity(inst, 32, function(ent)
        container = OpenStorage(ent)
        if not container then return false end
        items = container:FindItems(function(item)
            return predicate(item) and inv:CanAcceptCount(item) > 0
        end)
        return #items > 0
    end)
    if not chest then return nil, 0 end
    if inst:GetDistanceSqToInst(chest) > 9 then
        inst:SetSidekickJob("去箱子取补给")
        return BufferedAction(inst, chest, ACTIONS.WALKTO), 0
    end
    local taken = 0
    for _, item in ipairs(items) do
        local size = item.components.stackable and item.components.stackable:StackSize() or 1
        local count = math.min(size, inv:CanAcceptCount(item, max_count - taken))
        if count > 0 then
            inv:GiveItem(Take(container, item, count))
            taken = taken + count
            if taken == max_count then break end
        end
    end
    return nil, taken
end

function Kitchen.WithdrawPrefab(inst, prefab, missing)
    while missing > 0 do
        local action, taken = Kitchen.Withdraw(inst, function(item) return item.prefab == prefab end, missing)
        if action or taken == 0 then return missing, action end
        missing = missing - taken
    end
    return 0
end

function Kitchen.StoreToChestAction(inst)
    if not Policy.ShouldStoreInventory(inst.sidekick_perms, inst:FreeBagSlots(), inst.sidekick_directive) then return nil end
    local inv = inst.components.inventory
    local food = inv:FindItem(function(i) return i.components.perishable ~= nil end)
    local material = inv:FindItem(function(i) return Kitchen.MATERIALS[i.prefab] end)
    if not (food or material) then
        if inst.sidekick_directive == "store" then inst.sidekick_directive = nil end
        return nil
    end

    local function accepts(e, item)
        local container = e.components.container
        return container and container:CanOpen() and not container:IsFull() and container:CanAcceptCount(item) > 0
    end
    local chest = food and FindEntity(inst, 32, function(e)
        return e.prefab == "icebox" and accepts(e, food)
    end)
    local item = food
    if not chest then
        chest = FindEntity(inst, 32, function(e)
            if e.prefab == "treasurechest" or e.prefab == "dragonflychest" then
                item = food and accepts(e, food) and food or material and accepts(e, material) and material
                return item
            end
        end)
    end
    if chest then
        inst:SetSidekickJob("把物资存进箱子")
        return BufferedAction(inst, chest, ACTIONS.STORE, item)
    end
    if inst.sidekick_directive == "store" then
        local home = inst.components.knownlocations and inst.components.knownlocations:GetLocation("home")
        if home and inst:GetDistanceSqToPoint(home) > 16 * 16 then
            inst:SetSidekickJob("返回营地存箱")
            return BufferedAction(inst, nil, ACTIONS.WALKTO, nil, home)
        end
    end
end

function Kitchen.DryMeat(inst)
    if not inst.sidekick_perms.store then return nil end
    if inst:FreeBagSlots() > 0 then
        local jerky
        local done = FindEntity(inst, 22, function(e)
            if e.prefab ~= "meatrack" then return false end
            local dryer, rack = e.components.dryer, e.components.dryingrack
            if dryer then return dryer:IsDone() end
            if rack then
                jerky = rack:GetContainer():FindItem(function(item)
                    return item.prefab == "meat_dried" or item.prefab == "smallmeat_dried"
                        or item.prefab == "monstermeat_dried"
                end)
                return jerky ~= nil
            end
        end)
        if done then
            inst:SetSidekickJob("收取晾好的肉干")
            local action = BufferedAction(inst, done, ACTIONS.HARVEST, jerky)
            if jerky then
                action.validfn = function() return jerky.components.inventoryitem.owner == done end
            end
            return action
        end
    end
    local meat = inst.components.inventory:FindItem(function(i) return i.prefab == "meat" or i.prefab == "smallmeat" end)
    local rack = meat and FindEntity(inst, 22, function(e)
        if e.prefab ~= "meatrack" then return false end
        local dryer, rack = e.components.dryer, e.components.dryingrack
        if dryer then return dryer:CanDry(meat) end
        if rack then
            local container = rack:GetContainer()
            return container:CanOpen() and container:CanAcceptCount(meat) > 0
        end
    end)
    if rack then
        inst:SetSidekickJob("把鲜肉晾成肉干")
        -- Modern three-slot racks start drying when an item enters the container.
        return BufferedAction(inst, rack, rack.components.dryingrack and ACTIONS.STORE or ACTIONS.DRY, meat)
    end
end

local function SelectIngredients(inst, supplies)
    local available = {}
    local function try(groups)
        local chosen, used = {}, {}
        for _, group in ipairs(groups) do
            for _, prefab in ipairs(group) do
                if available[prefab] == nil then
                    available[prefab] = Kitchen.Available(inst, prefab) + (supplies and supplies[prefab] or 0)
                end
                if available[prefab] > (used[prefab] or 0) then
                    used[prefab] = (used[prefab] or 0) + 1
                    chosen[#chosen + 1] = prefab
                    break
                end
            end
        end
        if #chosen == 4 then return chosen end
    end
    -- Vanilla bacon and eggs requires meat value > 1; two morsels alone only give 1.
    return try({ MEATS, EGGS, VEGGIES, FILLERS })
        or try({ { "meat" }, MEATS, EGGS, EGGS })
        or try({ MEATS, FILLERS, FILLERS, FILLERS })
        or try({ PRODUCE, FILLERS, FILLERS, FILLERS })
end

function Kitchen.HarvestDonePot(inst)
    if not (inst.sidekick_perms and inst.sidekick_perms.cook) or inst:FreeBagSlots() == 0 then
        return nil
    end
    local pot = FindEntity(inst, 22, function(e)
        return e:IsValid() and e.prefab == "cookpot" and e.components.stewer and e.components.stewer:IsDone()
    end)
    if not pot then return nil end
    local action = BufferedAction(inst, pot, ACTIONS.HARVEST)
    action:AddSuccessAction(function()
        if inst.sidekick_directive == "cook" then
            inst.sidekick_directive = nil
        end
        inst:SetSidekickJob("料理已出锅")
        inst:SayLine("饭做好啦，我先收进包里！")
    end)
    inst:SetSidekickJob("收取料理锅")
    return action
end

function Kitchen.FindUsablePot(inst)
    return FindEntity(inst, 22, function(e)
        local stewer, container = e.components.stewer, e.components.container
        return e.prefab == "cookpot" and stewer and container
            and (stewer:IsCooking() or (not stewer:IsDone() and container:IsEmpty()))
    end)
end

function Kitchen.Cook(inst)
    if not (inst.sidekick_perms and inst.sidekick_perms.cook) then
        inst.sidekick_directive = nil
        return nil
    end

    local harvest = Kitchen.HarvestDonePot(inst)
    if harvest then return harvest end

    local pot = Kitchen.FindUsablePot(inst)
    if not pot then
        local home = inst.components.knownlocations and inst.components.knownlocations:GetLocation("home")
        if home and inst:GetDistanceSqToPoint(home) > 16 * 16 then
            inst:SetSidekickJob("返回营地找烹饪锅")
            return BufferedAction(inst, nil, ACTIONS.WALKTO, nil, home)
        end
        inst:SetSidekickJob("附近没有空闲的烹饪锅")
        inst.sidekick_directive = nil
        return nil
    end

    if pot.components.stewer:IsCooking() then
        inst:SetSidekickJob("料理正在锅里煮")
        return nil
    end

    local ingredients = SelectIngredients(inst)
    if not ingredients then
        local supplies = {}
        local x, y, z = inst.Transform:GetWorldPosition()
        for _, ent in ipairs(TheSim:FindEntities(x, y, z, 32, nil, { "INLIMBO" })) do
            local container = OpenStorage(ent)
            if container then
                container:ForEachItem(function(item)
                    local size = item.components.stackable and item.components.stackable:StackSize() or 1
                    supplies[item.prefab] = (supplies[item.prefab] or 0) + size
                end)
            end
        end
        local plan = SelectIngredients(inst, supplies)
        if plan then
            local needed = {}
            for _, prefab in ipairs(plan) do needed[prefab] = (needed[prefab] or 0) + 1 end
            for prefab, count in pairs(needed) do
                local _, action = Kitchen.WithdrawPrefab(inst, prefab, count - Kitchen.Available(inst, prefab))
                if action then return action end
            end
            ingredients = SelectIngredients(inst)
        end
    end
    local inv, container = inst.components.inventory, pot.components.container
    if ingredients then
        if inst:GetDistanceSqToInst(pot) > 6.25 then
            inst:SetSidekickJob("前往营地烹饪锅")
            return BufferedAction(inst, pot, ACTIONS.WALKTO)
        end
        for slot, prefab in ipairs(ingredients) do
            local item = inv:FindItem(function(i) return i.prefab == prefab end)
            container:GiveItem(Kitchen.Take(inst, item, 1), slot, nil, false)
        end
        pot.components.stewer:StartCooking(inst)
        inst:SetSidekickJob("料理正在锅里煮")
        return nil
    end

    inst:SetSidekickJob("食材不足，暂时不能开锅")
    inst.sidekick_directive = nil
    return nil
end

return Kitchen
