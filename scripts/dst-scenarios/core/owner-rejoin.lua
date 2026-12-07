-- @scenario hub=false fixture=none : Reconnect a saved companion to its owner on rejoin.
-- A native Wilson prefab raises the normal engine join/leave events on
-- both sides of a dedicated-server restart. The user ID is a QA fixture.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    local mgr = GLOBAL.SidekickManager
    local userid = "rejoin-fixture"
    local function enter()
        local pos = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local owner = GLOBAL.SpawnPrefab("wilson")
        owner.userid = userid
        owner.Transform:SetPosition(pos.x + 4, 0, pos.z)
        owner.entity:SetCanSleep(false)
        return owner
    end
    world:DoTaskInTime(2, function()
        local p = mgr.partners[1]
        if not p then
            local owner = enter()
            mgr:UpdateDefaultPersona("战斗伙伴")
            assert(mgr:SummonPartner(owner, "阿渔"))
            p = mgr:FindPartner("阿渔", owner)
            mgr:ApplyOrder({op="set_goal", peer_id=p.sidekick_id, text="巡查北边树林"})
            mgr:ApplyOrder({op="pause", peer_id=p.sidekick_id})
            local boards = GLOBAL.SpawnPrefab("boards")
            boards.components.stackable:SetStackSize(3)
            p.components.inventory:GiveItem(boards)
            p.sidekick_id = "rejoin-partner"
            assert(p.components.follower.leader == owner)
            owner:Remove()
            assert(p.components.follower.leader == nil, "leaving did not clear the old leader")
            print("[SIDEKICK_SCENARIO_RELOAD]")
            return
        end

        assert(#mgr.partners == 1 and p.sidekick_id == "rejoin-partner" and p.sidekick_owner == userid
            and p.sidekick_name == "阿渔", "wrong restored partner")
        assert(p.sidekick_persona == "战斗伙伴" and p.sidekick_goal == "巡查北边树林", "lost persona or goal")
        local _, boards = p.components.inventory:Has("boards", 1)
        assert(boards == 3 and p.components.follower.leader == nil, "lost inventory or restored a stale leader")
        mgr:SetAutoSummon(true, true)
        local owner = enter()
        world:DoTaskInTime(4, function()
            assert(p.components.follower.leader == owner and #mgr.partners == 1, "rejoin failed to reconnect the original partner")
            print("[SIDEKICK_SCENARIO_PASS] same partner, inventory, persona and goal after leave, restart and rejoin")
        end)
    end)
end)
