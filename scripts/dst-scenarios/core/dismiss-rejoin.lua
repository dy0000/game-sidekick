-- @scenario hub=false fixture=none : Dismissing the last companion must survive a full server restart.
local G, manager = GLOBAL, GLOBAL.SidekickManager
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local restored = world.components.sidekick_transfers.auto_summoned_once
        manager:SetAutoSummon(true, true)
        local owner = G.SpawnPrefab("wilson")
        owner.userid = "dismiss-fixture"
        local pos = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        owner.Transform:SetPosition(pos.x + 4, 0, pos.z)
        owner.entity:SetCanSleep(false)
        world:DoTaskInTime(4, function()
            if restored then
                assert(#manager.partners == 0, "dismissed companion reappeared")
                print("[SIDEKICK_SCENARIO_PASS] no auto-summon after dismissal, save and restart")
                return
            end
            assert(#manager.partners == 1 and manager.partners[1].sidekick_owner == owner.userid)
            G.GetModRPCHandler(modname, "ai_command")(owner, "解散")
            world:DoTaskInTime(1, function()
                assert(#manager.partners == 0 and world.components.sidekick_transfers.auto_summoned_once)
                owner:Remove()
                print("[SIDEKICK_SCENARIO_RELOAD] all companions dismissed")
            end)
        end)
    end)
end)
