-- @scenario hub=true fixture=dialogue : Use model dialogue with an isolated synthetic companion.
-- In-game chat through the normal RPC, local Hub and SidekickBrain.
-- The runner provides a loopback protocol fixture unless a live model was opted in.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    local mgr = GLOBAL.SidekickManager
    local owner, p, stage, task
    local cmd = GLOBAL.MOD_RPC_HANDLERS[modname][GLOBAL.MOD_RPC[modname].ai_command.id]
    task = world:DoPeriodicTask(0.5, function()
        if not mgr.bridge.connected then return end
        if not p then
            local pos = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
            owner = GLOBAL.SpawnPrefab("wilson")
            owner.userid = "dialogue-fixture"
            owner.Transform:SetPosition(pos.x+3, 0, pos.z)
            owner.entity:SetCanSleep(false)
            owner.components.inventory:Equip(GLOBAL.SpawnPrefab("torch"))
            assert(mgr:SummonPartner(owner, "阿渔"))
            p = mgr:FindPartner("阿渔", owner)
            mgr:ApplyOrder({op="pause", peer_id=p.sidekick_id})
            p.components.inventory:Equip(GLOBAL.SpawnPrefab("spear"))
            local rocks = GLOBAL.SpawnPrefab("rocks")
            rocks.components.stackable:SetStackSize(3)
            p.components.inventory:GiveItem(rocks)

            local x, _, z = p.Transform:GetWorldPosition()
            local fire = GLOBAL.SpawnPrefab("firepit")
            fire.Transform:SetPosition(x + .5, 0, z)
            local hound = GLOBAL.SpawnPrefab("hound")
            hound.Transform:SetPosition(x+4, 0, z)
            hound:StopBrain()
            hound.components.combat:SetRetargetFunction(nil, nil)
            hound.components.combat:SetTarget(owner)
            cmd(owner, "你看我手里正拿着什么？")
            stage = "inspect"
            return
        end

        local last = p.sidekick_conversation[#p.sidekick_conversation]
        if stage == "inspect" and last.speaker == "partner" then
            assert(last.source == "model" and last.text:find("火把") and p.sidekick_directive == nil,
                "scene question did not produce model speech while preserving activity")
            if not SIDEKICK_LIVE_MODEL then
                assert(last.text:find("石头") and last.text:find("长矛") and last.text:find("火坑") and last.text:find("猎狗"),
                    "fixture reply did not reflect supplies, hands, landmark and threat")
            end
            cmd(owner, "那就一起行动，跟着我走。")
            stage = "invite"
        elseif stage == "invite" and last.speaker == "partner" then
            assert(last.source == "model" and p.sidekick_directive == "follow" and not p.sidekick_paused,
                "model response did not enter TogetherMode")
            local pos = p:GetPosition()
            local moved
            for i = 0, 15 do
                local dx, dz = math.cos(i*math.pi/8), math.sin(i*math.pi/8)
                local clear = true
                for d = 2, 16 do
                    if not world.Map:IsPassableAtPoint(pos.x+dx*d, 0, pos.z+dz*d) then clear = false; break end
                end
                if clear then
                    owner.Transform:SetPosition(pos.x+dx*16, 0, pos.z+dz*16)
                    moved = true
                    break
                end
            end
            assert(moved, "no follow route")
            stage = "walk"
        elseif stage == "walk" and p:GetDistanceSqToInst(owner) < 8*8 then
            if SIDEKICK_LIVE_MODEL then
                task:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] configured provider read the scene and switched to following")
            else
                cmd(owner, "各自行动")
                stage = "release"
            end
        elseif stage == "release" and last.speaker == "partner" then
            assert(last.source == "model" and p.sidekick_directive == nil, "model response did not release TogetherMode")
            task:Cancel()
            print("[SIDEKICK_SCENARIO_PASS] live engine scene reached the Hub and model fixture; replies switched follow on and off")
        end
    end)
end)
