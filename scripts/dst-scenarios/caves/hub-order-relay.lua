-- @scenario hub=true fixture=caves-relay : Relay Hub orders, acknowledgements and observations across shards.
-- Enter a synthetic shard player like v3; the mod's native transfer RPC moves the partner.
-- The Python harness uses the real WebUI endpoints against the Master Hub.
local G, mgr = GLOBAL, GLOBAL.SidekickManager
local userid, id = "round3-cave-owner", "round3-cave-partner"
local owner, source, stage

local function enter(spawn)
    local pos = spawn:GetPosition()
    local off = assert(G.FindWalkableOffset(pos, 0, 4, 12, true))
    owner = G.SpawnPrefab("wilson")
    owner.userid = userid
    owner.Transform:SetPosition((pos + off):Get())
    owner.entity:SetCanSleep(false)
end

AddShardModRPCHandler(modname, "v5_fixture_enter_caves", function()
    assert(G.TheWorld:HasTag("cave") and not mgr.bridge)
    for _, e in pairs(G.Ents) do
        if e.prefab == "cave_exit" then
            enter(e)
            stage = "arrival"
            return
        end
    end
    error("missing cave entrance")
end)

AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    local timeout = world:DoTaskInTime(90, function() error("Caves relay stalled at " .. tostring(stage)) end)
    local task
    task = world:DoPeriodicTask(.25, function()
        local function done(text)
            timeout:Cancel()
            task:Cancel()
            print("[SIDEKICK_SCENARIO_PASS] " .. text)
        end
        if world:HasTag("cave") then
            local p = mgr.partners[1]
            if stage == "arrival" and p and mgr:IsModelActive() then
                assert(p.sidekick_id == id and p.sidekick_owner == userid and p.sidekick_directive == "follow"
                    and p.components.follower.leader == owner and p.components.inventory:Has("rocks", 3))
                assert(math.abs(p.components.temperature:GetCurrent() - 19) < 2, "Caves did not restore partner temperature")
                local command = G.GetModRPCHandler(modname, "ai_command")
                command(owner, "洞穴里看得清吗？")
                stage = "model"
            elseif stage == "model" or stage == "reply" then
                local spoken = {}
                for _, line in ipairs(p.sidekick_conversation) do
                    if line.speaker == "partner" then spoken[line.text] = line.source end
                end
                if stage == "model" and spoken["这里是洞穴，我包里有三块石头。"] == "model" then
                    G.GetModRPCHandler(modname, "ai_command")(owner, "记住 洞穴营地有三块石头")
                    stage = "reply"
                elseif stage == "reply" and spoken["这里是洞穴，我包里有三块石头。"] == "model"
                    and spoken["记下来啦：洞穴营地有三块石头"]
                    and spoken["背包里就三块石头，先留着铺路吧。"] == "model" then
                    done("Caves kept one transferred partner with its temperature and spoke live inventory, model and memory replies")
                end
            end
            return
        end
        if not stage then
            local cave = next(G.Shard_GetConnectedShards())
            if not (cave and mgr:IsHubConnected()) then return end
            enter(G.TheSim:FindFirstEntityWithTag("multiplayer_portal"))
            assert(mgr:SummonPartner(owner))
            source = mgr.partners[1]
            source.sidekick_id, source.sidekick_directive, source.sidekick_paused = id, "follow", true
            local rock = G.SpawnPrefab("rocks")
            rock.components.stackable:SetStackSize(3)
            assert(source.components.inventory:GiveItem(rock))
            source.components.temperature:SetTemperature(19)
            owner:Remove()
            SendModRPCToShard(GetShardModRPC(modname, "v5_fixture_enter_caves"), cave)
            stage = "transfer"
        elseif stage == "transfer" and not source:IsValid() then
            assert(#mgr.partners == 0)
            done("Master retained the single HTTP session after native Cave transfer")
        end
    end)
end)
