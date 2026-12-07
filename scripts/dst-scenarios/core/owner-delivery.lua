-- @scenario hub=false fixture=none : Deliver verified supplies to the requesting player.
-- Character prefabs are real; the two user IDs are fixtures, not Steam clients.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local mgr = GLOBAL.SidekickManager
        local x, _, z = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal").Transform:GetWorldPosition()
        local function place(prefab, dx, dz)
            local e = GLOBAL.SpawnPrefab(prefab)
            e.Transform:SetPosition(x+dx, 0, z+dz)
            e.entity:SetCanSleep(false)
            return e
        end
        local a, b = place("wilson", 5, 1), place("willow", -5, 1)
        a.userid, b.userid = "owner-a", "owner-b"
        local cmd = GLOBAL.MOD_RPC_HANDLERS[modname][GLOBAL.MOD_RPC[modname].ai_command.id]
        cmd(a, "召唤")
        cmd(b, "召唤")
        local p, q = mgr:FindPartner(nil, a), mgr:FindPartner(nil, b)
        assert(p and q and p ~= q, "separate summons")
        -- The owner hands over real materials through DST's normal trader.
        for _, prefab in ipairs({"twigs", "flint"}) do
            local item = GLOBAL.SpawnPrefab(prefab)
            item.components.stackable:SetStackSize(2)
            a.components.inventory:GiveItem(item)
            assert(p.components.trader:AcceptGift(a, item, 2), "give supplies")
        end
        place("rock1", 9, 2)
        place("grass", -8, 2)
        place("grass", -7, 5)
        cmd(a, "帮我挖 2 个石头")
        cmd(b, "帮我采 2 个干草")
        world:DoPeriodicTask(3, function()
            local _, stones = a.components.inventory:Has("rocks", 1)
            local _, grass = b.components.inventory:Has("cutgrass", 1)
            print("Owner deliveries:", stones, grass, p.sidekick_job, q.sidekick_job)
            if not p.sidekick_order and not q.sidekick_order then
                assert(stones == 2 and grass == 2, "exact owner deliveries")
                assert(not a.components.inventory:Has("cutgrass", 1) and not b.components.inventory:Has("rocks", 1),
                    "mixed recipient inventories")
                print("[SIDEKICK_SCENARIO_PASS] summoned two partners, mined and gathered for their separate owners")
            end
        end)
    end)
end)
