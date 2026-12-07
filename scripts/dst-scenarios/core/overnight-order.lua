-- @scenario hub=false fixture=none : Resume a work order after overnight survival.
-- Leave the order in progress overnight, then make the first handoff fit only two units.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local mgr = GLOBAL.SidekickManager
        local p = mgr.partners[1]
        local item = "cutgrass"
        local task
        if p then
            local order = p.sidekick_order
            assert(#mgr.partners == 1 and p.sidekick_id == "night-worker" and p.sidekick_owner == "night-owner", "wrong restored partner")
            local home = p.components.knownlocations:GetLocation("home")
            assert(world.state.phase == "night" and p:GetDistanceSqToPoint(home) <= 16, "night retreat was not saved at camp")
            assert(order.remaining == 4 and p.components.inventory:Has(item, 1) and p.components.health:GetPercent() < .35,
                "lost interrupted order, carried grass or low health")
            local chest = GLOBAL.FindEntity(p, 8, function(e) return e.prefab == "treasurechest" end)
            local dest = chest.components.container
            local _, base = dest:Has(item, 1)
            world:PushEvent("ms_setphase", "day")
            p.components.health:SetPercent(1)
            local partial, after
            task = world:DoPeriodicTask(0.2, function()
                local _, stored = dest:Has(item, 1)
                if not partial and stored == base + 2 then
                    assert(order.remaining == 2 and p.components.inventory:Has(item, 2), "partial delivery lost grass")
                    partial = true
                    dest:RemoveItemBySlot(2):Remove()
                elseif not after and p.sidekick_order == nil then
                    assert(partial and stored == base + 4 and p.sidekick_directive == nil, "wrong final delivery")
                    after = GLOBAL.SpawnPrefab("carrot")
                    local pos = p:GetPosition()
                    after.Transform:SetPosition(pos.x + 1, 0, pos.z)
                elseif after and p.components.inventory:Has("carrot", 1) then
                    assert(p.sidekick_directive == nil and p.sidekick_order == nil, "survival work was not autonomous")
                    task:Cancel()
                    print("[SIDEKICK_SCENARIO_PASS] night retreat and restart, partial handoff, exactly four grass, autonomous pickup")
                end
            end)
            return
        end

        local home = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local field
        for i = 0, 15 do
            local dx, dz = math.cos(i * math.pi/8), math.sin(i * math.pi/8)
            local clear = true
            for d = 2, 17 do
                if not world.Map:IsPassableAtPoint(home.x + dx*d, 0, home.z + dz*d) then clear = false; break end
            end
            if clear then field = home + GLOBAL.Vector3(dx*15, 0, dz*15); break end
        end
        assert(field, "no walkable route from camp")
        local function put(prefab, pos)
            local e = GLOBAL.SpawnPrefab(prefab)
            e.Transform:SetPosition(pos:Get())
            return e
        end
        local box = put("treasurechest", home).components.container
        local stack = GLOBAL.SpawnPrefab(item)
        stack.components.stackable:SetStackSize(stack.components.stackable.maxsize - 2)
        box:GiveItem(stack, 1)
        for i = 2, box:GetNumSlots() do box:GiveItem(GLOBAL.SpawnPrefab("axe"), i) end
        put("grass", field)
        for i = 1, 5 do put("grass", field + GLOBAL.Vector3(math.cos(i)*2, 0, math.sin(i)*2)) end

        p = put("sidekick_partner", field)
        p.sidekick_id, p.sidekick_owner = "night-worker", "night-owner"
        p.components.knownlocations:RememberLocation("home", home)
        mgr:PlayerMessage(p, "帮我采 4 个干草")
        local interrupted
        task = world:DoPeriodicTask(0.1, function()
            if not interrupted and p.components.inventory:Has(item, 1) then
                world:PushEvent("ms_setphase", "night")
                p.components.health:SetPercent(.30)
                interrupted = true
            elseif interrupted and p:GetDistanceSqToPoint(home) <= 16 then
                local _, bag = p.components.inventory:Has(item, 1)
                assert(bag > 0 and bag < 4 and p.sidekick_order.remaining == 4, "night did not interrupt collection")
                task:Cancel()
                print("[SIDEKICK_SCENARIO_RELOAD]")
            end
        end)
    end)
end)
