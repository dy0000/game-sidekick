-- @scenario hub=false fixture=none : Gather and deliver a requested quantity of wood.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(1, function()
        local portal = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal")
        local x, _, z = portal.Transform:GetWorldPosition()
        local function place(prefab, dx, dz)
            local e = GLOBAL.SpawnPrefab(prefab)
            e.Transform:SetPosition(x+dx, 0, z+dz)
            e.entity:SetCanSleep(false)
            return e
        end
        local p, chest = place("sidekick_partner", 2, 0), place("treasurechest", 3, 0)
        place("evergreen_tall", 4, 1)
        place("evergreen_tall", 2, 4)
        place("evergreen_tall", 5, 3)
        p.components.knownlocations:RememberLocation("home", chest:GetPosition())
        assert(not p:EnsureTool("axe"), "empty inventory must not create a tool")
        p.components.inventory:GiveItem(GLOBAL.SpawnPrefab("twigs"))
        p.components.inventory:GiveItem(GLOBAL.SpawnPrefab("flint"))
        local mgr = GLOBAL.SidekickManager
        mgr:ApplyOfflineDirective(p, "帮我砍 6 个木头")
        assert(p.sidekick_order and p.sidekick_order.remaining == 6)
        local delivered, task
        task = world:DoPeriodicTask(0.25, function()
            local inv = p.components.inventory
            if not delivered and not p.sidekick_order then
                local _, stored = chest.components.container:Has("log", 1)
                assert(stored == 6 and p.sidekick_directive == nil, "exact delivery and free activity")
                assert(not inv:Has("flint", 1) and not inv:Has("twigs", 1), "tool ingredients consumed")
                local tool = inv:GetEquippedItem(GLOBAL.EQUIPSLOTS.HANDS)
                assert(tool and tool.prefab == "axe" and tool.components.finiteuses:GetPercent() < 1, "used a real axe")
                local pos = p:GetPosition()
                place("carrot", pos.x - x + 1, pos.z - z)
                delivered = true
            elseif delivered and inv:Has("carrot", 1) then
                assert(p.sidekick_order == nil and p.sidekick_directive == nil, "post-delivery work was not autonomous")
                print("[SIDEKICK_SCENARIO_PASS] crafted an axe, delivered six logs and kept working independently")
                task:Cancel()
            end
        end)
    end)
end)
