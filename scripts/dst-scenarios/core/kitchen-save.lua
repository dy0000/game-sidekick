-- @scenario hub=false fixture=none : Persist kitchen work through a save and reload.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local mgr = GLOBAL.SidekickManager
        -- The same scenario runs again after a genuine save and process exit.
        if #mgr.partners > 0 then
            assert(#mgr.partners == 1, "duplicated partner")
            local p = mgr.partners[1]
            assert(p.sidekick_id == "kitchen-keeper" and p.sidekick_owner == "owner-1", "lost identity")
            assert(p.sidekick_perms.cook and not p.sidekick_perms.mine, "lost permissions")
            local inv = p.components.inventory
            local _, meals = inv:Has("meatballs", 1)
            assert(meals == 1 and inv:Has("boards", 1) and not inv:Has("smallmeat", 1), "inventory did not survive")
            assert(p.sidekick_directive == nil, "completed meal was replayed")
            print("[SIDEKICK_SCENARIO_PASS] cooked and harvested one meal; identity, permissions and inventory survived restart")
            return
        end
        local portal = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal")
        local x, _, z = portal.Transform:GetWorldPosition()
        local pot = GLOBAL.SpawnPrefab("cookpot")
        pot.Transform:SetPosition(x+4, 0, z)
        pot.entity:SetCanSleep(false)
        local p = GLOBAL.SpawnPrefab("sidekick_partner")
        p.Transform:SetPosition(x+3, 0, z)
        p.sidekick_id, p.sidekick_owner = "kitchen-keeper", "owner-1"
        mgr:RegisterPartner(p)
        mgr:ApplyOrder({op="set_perms", peer_id=p.sidekick_id, key="mine", enabled=false})
        mgr:ApplyOrder({op="set_perms", peer_id=p.sidekick_id, key="cook", enabled=true})
        local berries = GLOBAL.SpawnPrefab("berries")
        berries.components.stackable:SetStackSize(3)
        p.components.inventory:GiveItem(berries)
        p.components.inventory:GiveItem(GLOBAL.SpawnPrefab("smallmeat"))
        p.components.inventory:GiveItem(GLOBAL.SpawnPrefab("boards"))
        mgr:PlayerMessage(p, "做一锅肉丸")
        local cooking, task
        local inv = p.components.inventory
        task = world:DoPeriodicTask(0.25, function()
            if not cooking and pot.components.stewer:IsCooking() then
                assert(pot.components.stewer.product == "meatballs", "wrong recipe")
                assert(not inv:Has("smallmeat", 1) and not inv:Has("berries", 1), "did not use the partner's ingredients")
                cooking = true
            elseif inv:Has("meatballs", 1) then
                assert(cooking and not pot.components.stewer:IsDone() and p.sidekick_directive == nil, "meal was not harvested")
                task:Cancel()
                print("[SIDEKICK_SCENARIO_RELOAD]")
            end
        end)
    end)
end)
