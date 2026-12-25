-- @scenario hub=false fixture=caves-scene : Two cave summons compete for the last global slot.
local G, manager = GLOBAL, GLOBAL.SidekickManager
local stage, owner
local function enter(userid)
    local p = G.SpawnPrefab("wilson")
    p.userid = userid
    p.entity:SetCanSleep(false)
    return p
end
local function tell(shard, message)
    SendModRPCToShard(GetShardModRPC(modname, "limit_fixture"), shard, message)
end
AddShardModRPCHandler(modname, "limit_fixture", function(_, message)
    stage = message
end)
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(75, function() error("partner limit stalled at " .. tostring(stage)) end)
    world:DoPeriodicTask(.5, function()
        if world:HasTag("cave") then
            if stage == "request" then
                owner = enter("limit-caves")
                G.GetModRPCHandler(modname, "ai_command")(owner, "召唤")
                G.GetModRPCHandler(modname, "ui_action")(owner, "summon")
                stage = "wait"
            elseif stage == "check" then
                assert(#manager.partners == 1)
                local p = manager.partners[1]
                assert(p.sidekick_owner == owner.userid and p.sidekick_name == "小禾")
                stage = "done"
                tell(G.SHARDID.MASTER, "done")
                print("[SIDEKICK_SCENARIO_PASS] cave accepted only the fourth companion with the requesting owner")
            end
        else
            local cave = next(G.Shard_GetConnectedShards())
            if not cave or not G.Shard_IsWorldAvailable(tostring(cave)) then return end
            if not stage then
                owner = enter("limit-surface")
                for i = 1, 3 do assert(manager:SummonPartner(owner)) end
                tell(cave, "request")
                stage = "wait"
            elseif stage == "wait" and manager.remote_shards[tostring(cave)] then
                local peers = manager.remote_shards[tostring(cave)].peers
                if #peers == 0 then return end
                if next(manager.pending_summons) then return end
                assert(not manager:SummonPartner(owner))
                stage = "checking"
                world:DoTaskInTime(3, function() tell(cave, "check") end)
            elseif stage == "done" then
                assert(#manager.partners == 3 and not manager:SummonPartner(owner))
                print("[SIDEKICK_SCENARIO_PASS] Master counts three local partners and one in Caves")
                stage = "passed"
            end
        end
    end)
end)
