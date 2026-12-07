-- @scenario hub=true fixture=caves-scene : Check autonomous planning and transfer between surface and caves.
-- The fixture RPC only enters a synthetic player on the other shard. The mod's
-- normal ms_playerjoined and native transfer RPCs move the partner both ways.
local G = GLOBAL
local manager = G.SidekickManager
local userid, id = "v3-shard-owner", "v3-shard-partner"
local owner, source, cave_source, source_items, stage

local function enter()
    local start = G.TheSim:FindFirstEntityWithTag("multiplayer_portal")
    if not start then
        for _, e in pairs(G.Ents) do
            if e.prefab == "cave_exit" then start = e; break end
        end
    end
    local pos = assert(start, "missing shard spawn"):GetPosition()
    local offset = assert(G.FindWalkableOffset(pos, 0, 4, 12, true))
    owner = G.SpawnPrefab("wilson")
    owner.userid = userid
    owner.Transform:SetPosition((pos + offset):Get())
    owner.entity:SetCanSleep(false)
    return owner
end

local function check(p, directive)
    assert(#manager.partners == 1 and p.sidekick_id == id and p.sidekick_owner == userid)
    assert(p.sidekick_name == "小麦" and p.sidekick_build == "willow" and p.sidekick_persona == "农场伙伴")
    assert(p.sidekick_goal ~= "" and p.sidekick_directive == directive and p.sidekick_perms.mine
        and not p.sidekick_perms.combat and p.sidekick_paused and p.components.follower.leader == owner)
    assert(math.abs(p.components.health:GetPercent() - .82) < .03
        and math.abs(p.components.hunger:GetPercent() - .74) < .03, "vitals did not round trip")
    local inv = p.components.inventory
    local _, rocks = inv:Has("rocks", 1)
    local _, boards = inv:Has("boards", 1)
    assert(rocks == 3 and boards == 4 and inv:GetOverflowContainer():GetItemInSlot(3).prefab == "boards")
    assert(inv:GetEquippedItem(G.EQUIPSLOTS.HANDS).prefab == "spear"
        and inv:GetEquippedItem(G.EQUIPSLOTS.BODY).prefab == "backpack"
        and inv:GetEquippedItem(G.EQUIPSLOTS.HEAD).prefab == "footballhat")
end

AddShardModRPCHandler(modname, "v3_fixture_enter", function()
    if G.TheWorld:HasTag("cave") then
        assert(not manager.bridge, "cave started a second Hub session")
        stage = "cave-arrival"
    else
        assert(not source:IsValid() and #manager.partners == 0, "surface retained a duplicate")
        for _, item in ipairs(source_items) do assert(not item:IsValid(), "source inventory survived transfer") end
        stage = "surface-return"
    end
    enter()
end)

AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    local task
    local timeout = world:DoTaskInTime(80, function() error("autoplan/transfer stalled at " .. tostring(stage)) end)
    task = world:DoPeriodicTask(0.25, function()
        if world:HasTag("cave") then
            if stage == "cave-arrival" and manager.partners[1] then
                cave_source = manager.partners[1]
                check(cave_source, "mine")
                local rpc = G.MOD_RPC[modname].ai_command
                local cmd = G.MOD_RPC_HANDLERS[modname][rpc.id]
                cmd(owner, "回营地")
                assert(cave_source.sidekick_directive == "camp" and not cave_source.sidekick_paused, "cave /ai not ready")
                cmd(owner, "暂停")
                assert(cave_source.sidekick_paused)
                owner:Remove()
                stage = "cave-departure"
                SendModRPCToShard(GetShardModRPC(modname, "v3_fixture_enter"), G.SHARDID.MASTER)
            elseif stage == "cave-departure" and not cave_source:IsValid() then
                assert(#manager.partners == 0)
                timeout:Cancel()
                task:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] Caves restored the partner, ran local /ai commands, and removed the source on return")
            end
            return
        end

        if not stage then
            local cave_id = next(G.Shard_GetConnectedShards())
            if not (cave_id and manager.bridge.connected) then return end
            enter()
            assert(manager:SummonPartner(owner, "小麦"))
            source = manager.partners[1]
            source.sidekick_id, source.sidekick_persona = id, "农场伙伴"
            source:ApplyAppearance("willow")
            source.sidekick_perms.gather, source.sidekick_perms.chop = false, false
            local inv = source.components.inventory
            local rocks, spear = G.SpawnPrefab("rocks"), G.SpawnPrefab("spear")
            rocks.components.stackable:SetStackSize(3)
            inv:GiveItem(rocks)
            inv:Equip(spear)
            source_items = { rocks, spear }
            assert(source.sidekick_directive == nil)
            world:PushEvent("ms_setphase", "night")
            stage = "night"
        elseif stage == "night" and world.state.phase == "night" then
            world:PushEvent("ms_setphase", "day")
            stage = "plan"
        elseif stage == "plan" and source.sidekick_directive == "mine" then
            local inv = source.components.inventory
            local pack, hat, boards = G.SpawnPrefab("backpack"), G.SpawnPrefab("footballhat"), G.SpawnPrefab("boards")
            inv:Equip(pack)
            inv:Equip(hat)
            boards.components.stackable:SetStackSize(4)
            pack.components.container:GiveItem(boards, 3)
            table.insert(source_items, pack)
            table.insert(source_items, hat)
            table.insert(source_items, boards)
            source.components.health:SetPercent(.82)
            source.components.hunger:SetPercent(.74)
            source.sidekick_paused = true
            owner:Remove()
            stage = "cave-transfer"
            local cave_id = next(G.Shard_GetConnectedShards())
            SendModRPCToShard(GetShardModRPC(modname, "v3_fixture_enter"), cave_id)
        elseif stage == "surface-return" and manager.partners[1] then
            check(manager.partners[1], "camp")
            assert(manager.bridge.connected, "surface Hub session was lost")
            timeout:Cancel()
            task:Cancel()
            print("[SIDEKICK_SCENARIO_PASS] dawn -> Hub -> mock LLM -> mine; native shard round trip restored one partner and all carried/equipped items")
        end
    end)
end)
