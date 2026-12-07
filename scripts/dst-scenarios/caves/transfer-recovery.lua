-- @scenario hub=true fixture=caves-scene : Recover companion transfer across reload or owner movement.
-- Lose the first delivery, save/restart both shards, then keep the owner
-- offline until Caves has saved the waiting inventory and Master has its ACK.
local G, mgr = GLOBAL, GLOBAL.SidekickManager
local uid, id, anchor = "handoff-owner", "handoff-traveller", "handoff-resident"
local stage, owner
local function player(userid)
    local p = G.SpawnPrefab("wilson")
    p.userid = userid
    p.entity:SetCanSleep(false)
    return p
end
local function tell(shard, message)
    SendModRPCToShard(GetShardModRPC(modname, "handoff_fixture"), shard, message)
end
AddShardModRPCHandler(modname, "handoff_fixture", function(from, message)
    local ledger = G.TheWorld.components.sidekick_transfers
    if message == "enter" then
        local temp = player("fixture-resident")
        assert(mgr:SummonPartner(temp))
        local resident = mgr.partners[1]
        resident.sidekick_id, resident.sidekick_owner, resident.sidekick_paused = anchor, uid, true
        temp:Remove()
        -- Simulate packet loss up to the first shutdown. The source must keep the entire partner.
        ledger.Receive = function() return false end
        owner = player(uid)
    elseif message == "leave" then
        owner:Remove()
        tell(from, "reload")
    elseif message == "reload" then
        print("[SIDEKICK_SCENARIO_RELOAD] first transfer lost; source has the only traveller inventory")
    elseif message == "collect" then
        assert(ledger.waiting[id], "saved waiting payload missing")
        owner = player(uid)
        stage = "collect"
    elseif message == "done" then
        print("[SIDEKICK_SCENARIO_PASS] source recovered its outbox across restart and retired it only after destination save")
    end
end)
AddPrefabPostInit("world", function(w)
    if not w.ismastersim then return end
    local ledger = w.components.sidekick_transfers
    w:DoPeriodicTask(.5, function()
        if w:HasTag("cave") then
            if not stage and ledger.waiting[id] then
                assert(not owner and mgr:FindPartner(anchor) and not mgr:FindPartner(id))
                stage = "saving"
                w:PushEvent("ms_save")
            elseif stage == "collect" and mgr:FindPartner(id) then
                local moved = mgr:FindPartner(id)
                local _, n = moved.components.inventory:Has("rocks", 1)
                assert(n == 7 and #mgr.partners == 2 and moved.sidekick_owner == uid and mgr:FindPartner(anchor))
                stage = "done"
                tell(G.SHARDID.MASTER, "done")
                print("[SIDEKICK_SCENARIO_PASS] rejoined owner received seven rocks and both distinct partners after a lost packet and restart")
            end
            return
        end
        local cave = next(G.Shard_GetConnectedShards())
        if not cave then return end
        if not stage then
            if ledger.outgoing[id] then
                stage = "await-save"
            else
                owner = player(uid)
                assert(mgr:SummonPartner(owner))
                local p = mgr.partners[1]
                p.sidekick_id, p.sidekick_paused = id, true
                local rocks = G.SpawnPrefab("rocks")
                rocks.components.stackable:SetStackSize(7)
                p.components.inventory:GiveItem(rocks)
                owner:Remove()
                stage = "sending"
                tell(cave, "enter")
            end
        elseif stage == "sending" and ledger.outgoing[id] then
            stage = "shutdown"
            tell(cave, "leave")
        elseif stage == "await-save" and not ledger.outgoing[id] then
            assert(not mgr:FindPartner(id))
            stage = "collect"
            tell(cave, "collect")
        end
    end)
end)
