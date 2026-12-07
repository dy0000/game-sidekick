-- @scenario hub=true fixture=banter : Check offline and model dialogue between multiple companions.
-- Run with --hub. Verifies two DST partners exchange grounded Hub-coordinated banter
-- without looping or overwriting an active player directive.
local Orders = GLOBAL.require("sidekick/orders")

AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    local G, mgr = GLOBAL, GLOBAL.SidekickManager
    local owner, p1, p2, stage, task, settled_at
    local timeout = world:DoTaskInTime(70, function()
        error("v8 multi-ai banter stalled at " .. tostring(stage))
    end)
    local function place(prefab, pos)
        local e = G.SpawnPrefab(prefab)
        e.Transform:SetPosition(pos:Get())
        e.entity:SetCanSleep(false)
        return e
    end
    local function count_model_line(p, text)
        local n = 0
        for _, line in ipairs(p.sidekick_conversation) do
            if line.speaker == "partner" and line.source == "model" and line.text == text then
                n = n + 1
            end
        end
        return n
    end

    local line1 = "你在砍树，我去附近看看石头。"
    local line2 = "收到，我先把这边木头砍完。"

    task = world:DoPeriodicTask(.15, function()
        if not stage then
            if not mgr:IsModelActive() then return end
            local start = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
            owner = place("wilson", start + assert(G.FindWalkableOffset(start, 0, 4, 16, true)))
            owner.userid = "v8-banter-owner"
            assert(mgr:SummonPartner(owner, "小麦"))
            assert(mgr:SummonPartner(owner, "阿渔"))
            p1 = assert(mgr:FindPartner("小麦", owner))
            p2 = assert(mgr:FindPartner("阿渔", owner))
            -- Keep p1 autonomous (free) and give p2 an explicit player directive ("chop").
            local _, ok = Orders.ChooseActivity(p2, "chop")
            assert(ok and p2.sidekick_directive == "chop", "failed to assign player chop directive to p2")
            assert(p1.sidekick_directive == nil, "p1 should start in autonomous mode")
            stage = "wait_banter"
        elseif stage == "wait_banter" then
            if count_model_line(p1, line1) == 1 and count_model_line(p2, line2) == 1 then
                assert(p1.sidekick_directive == "mine",
                    "free initiator p1 did not adopt coordinated mine directive: " .. tostring(p1.sidekick_directive))
                assert(p2.sidekick_directive == "chop",
                    "banter overwrote p2 active player directive: " .. tostring(p2.sidekick_directive))
                -- Pause p2 so < 2 running peers remain and verify no 3rd ping-pong turn occurs.
                Orders.PausePartner(p2)
                settled_at = G.GetTime()
                stage = "verify_no_loop"
            end
        elseif stage == "verify_no_loop" and G.GetTime() - settled_at >= 2.0 then
            assert(count_model_line(p1, line1) == 1, "p1 repeated banter line")
            assert(count_model_line(p2, line2) == 1, "p2 repeated banter line")
            local model_total = 0
            for _, p in ipairs({ p1, p2 }) do
                for _, line in ipairs(p.sidekick_conversation) do
                    if line.speaker == "partner" and line.source == "model" then
                        model_total = model_total + 1
                    end
                end
            end
            assert(model_total == 2, "expected strictly 2 model banter lines, got " .. tostring(model_total))
            task:Cancel()
            timeout:Cancel()
            print("[SIDEKICK_SCENARIO_PASS] two DST partners exchanged grounded peer banter without looping or overwriting player orders")
        end
    end)
end)
