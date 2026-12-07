-- @scenario hub=false fixture=none : Manage camp supplies and facilities.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local G = GLOBAL
        local home = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local function place(prefab, angle, radius)
            local offset = assert(G.FindWalkableOffset(home, angle, radius, 12, true))
            local e = G.SpawnPrefab(prefab)
            e.Transform:SetPosition((home + offset):Get())
            e.entity:SetCanSleep(false)
            return e
        end
        local p = place("sidekick_partner", 0, 2)
        G.DefaultBurntStructureFn(place("treasurechest", 2.6, 3))
        local icebox = place("icebox", 0, 6).components.container
        local chest = place("treasurechest", 2, 6).components.container
        local inv, perms = p.components.inventory, p.sidekick_perms
        local function give(prefab, count)
            local item = G.SpawnPrefab(prefab)
            if count then item.components.stackable:SetStackSize(count) end
            inv:GiveItem(item)
        end
        perms.gather, perms.chop, perms.mine, perms.cook = false, false, false, true
        p.sidekick_directive = "store"
        give("berries", 3)
        give("log", 2)
        local stage, task = "sort"
        local dryer, rack, plant, stewer
        local timeout = world:DoTaskInTime(75, function()
            error("camp logistics stalled at " .. stage .. ": " .. p.sidekick_job)
        end)
        local function cook()
            stewer = place("cookpot", 3.2, 5).components.stewer
            give("smallmeat")
            give("bird_egg")
            give("carrot")
            give("ice")
            p.sidekick_directive = "cook"
        end
        task = world:DoPeriodicTask(0.15, function()
            if stage == "sort" and icebox:Has("berries", 3) and chest:Has("log", 2) then
                assert(not chest:Has("berries", 1) and not icebox:Has("log", 1))
                for slot = 1, icebox.numslots do
                    if not icebox:GetItemInSlot(slot) then icebox:GiveItem(G.SpawnPrefab("carrot"), slot) end
                end
                give("bird_egg")
                p.sidekick_directive, stage = "store", "fallback"
            elseif stage == "fallback" and chest:Has("bird_egg", 1) then
                p.sidekick_directive, stage = nil, "dry"
                dryer = place("meatrack", 4, 5).components.dryingrack
                rack = dryer:GetContainer()
                give("smallmeat")
            elseif stage == "dry" and rack:Has("smallmeat", 1) then
                assert(not inv:Has("smallmeat", 1))
                dryer:LongUpdate(G.TUNING.TOTAL_DAY_TIME * 2)
                assert(rack:Has("smallmeat_dried", 1))
                stage = "jerky"
            elseif stage == "jerky" and inv:Has("smallmeat_dried", 1) then
                assert(rack:IsEmpty())
                local point = home + assert(G.FindWalkableOffset(home, 5, 7, 12, true))
                local tx, ty = world.Map:GetTileCoordsAtPoint(point:Get())
                world.Map:SetTile(tx, ty, G.WORLD_TILES.FARMING_SOIL)
                plant = G.SpawnPrefab("farm_plant_carrot")
                plant.Transform:SetPosition(point:Get())
                assert(plant:HasTag("tendable_farmplant"))
                perms.gather, stage = true, "tend"
            elseif stage == "tend" and not plant:HasTag("tendable_farmplant") then
                assert(plant:IsValid())
                perms.gather, stage = false, "pierogi"
                cook()
            elseif stage == "pierogi" and stewer:IsCooking() then
                assert(stewer.product == "perogies", "expected vanilla pierogi, got " .. stewer.product)
                stewer:LongUpdate(G.TUNING.BASE_COOK_TIME)
                stage = "harvest-pierogi"
            elseif stage == "harvest-pierogi" and inv:Has("perogies", 1) then
                give("smallmeat")
                give("meat")
                give("bird_egg", 2)
                p.sidekick_directive, stage = "cook", "bacon"
            elseif stage == "bacon" and stewer:IsCooking() then
                assert(stewer.product == "baconeggs", "expected vanilla bacon and eggs, got " .. stewer.product)
                stewer:LongUpdate(G.TUNING.BASE_COOK_TIME * 2)
                stage = "harvest-bacon"
            elseif stage == "harvest-bacon" and inv:Has("baconeggs", 1) then
                assert(not stewer:IsDone() and p.sidekick_directive == nil)
                task:Cancel()
                timeout:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] icebox/chest and full fallback, dried and harvested jerky, tended a crop, cooked and harvested pierogi and bacon and eggs")
            end
        end)
    end)
end)
