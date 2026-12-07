-- @scenario hub=true fixture=workflow : Drive autonomous decisions and player replies with model fixtures.
local Outings = GLOBAL.require("sidekick/outings")
-- Run with --hub. The loopback model decides from the engine snapshot; the partner executes normally.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    local G, mgr = GLOBAL, GLOBAL.SidekickManager
    local owner, p, rock, stage, task
    local timeout = world:DoTaskInTime(85, function()
        error("model workflow stalled at " .. tostring(stage) .. ": " .. tostring(p and p.sidekick_job))
    end)
    local function place(prefab, pos, count)
        local e = G.SpawnPrefab(prefab)
        e.Transform:SetPosition(pos:Get())
        e.entity:SetCanSleep(false)
        if count then e.components.stackable:SetStackSize(count) end
        return e
    end
    local function site(origin, angle, radius)
        return origin + assert(G.FindWalkableOffset(origin, angle, radius, 24, true, false, function(pt)
            return world.Map:IsDeployPointClear(pt, nil, 1.5)
        end), "no clear workflow fixture site at radius " .. radius)
    end
    local function say(text)
        G.Networking_Say(owner.GUID, owner.userid, "Model workflow fixture", owner.prefab, "小麦，" .. text,
            {1, 1, 1, 1}, false, false)
    end
    local function model_said(text)
        local count = 0
        for _, line in ipairs(p.sidekick_conversation) do
            if line.speaker == "partner" and line.text == text and line.source == "model" then count = count + 1 end
        end
        return count == 1
    end

    task = world:DoPeriodicTask(.15, function()
        if not stage then
            if not mgr:IsModelActive() then return end
            local start = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
            owner = place("wilson", start + assert(G.FindWalkableOffset(start, 0, 4, 16, true)))
            owner.userid = "v7-workflow-owner"
            assert(mgr:SummonPartner(owner, "小麦"))
            p = mgr:FindPartner("小麦", owner)
            local perms = p.sidekick_perms
            perms.gather, perms.chop, perms.mine, perms.store, perms.fuel_fire = false, false, false, false, false
            p.sidekick_paused = true
            local origin = p:GetPosition()
            -- Keep the two actual choices isolated from worldgen landmarks.
            local nearby = Outings.ProposeLandmark(p)
            while nearby do
                nearby:Remove()
                nearby = Outings.ProposeLandmark(p)
            end
            place("pond", site(origin, 2, 7))
            rock = place("rock2", site(origin, 0, 15))
            place("treasurechest", site(origin, 4, 6))
            local inv = p.components.inventory
            assert(inv:GiveItem(place("log", origin, 2)) and inv:GiveItem(place("rocks", origin, 12)))
            say("今天去哪儿？")
            assert(not p.sidekick_proposal, "public chat created a synchronous local proposal")
            stage = "proposal"
        elseif stage == "proposal" and p.sidekick_proposal then
            local prop = p.sidekick_proposal
            assert(prop.kind == "rock2" and prop.entity == rock and p.sidekick_directive == nil
                and model_said("池塘先留给青蛙吧，那边的金矿更值得跑一趟。"), "model proposal or dialogue was replaced")
            say("好呀，就去金矿那边")
            stage = "accept"
        elseif stage == "accept" and p.sidekick_directive == "outing" then
            assert(p.sidekick_outing.kind == "rock2" and not p.sidekick_proposal
                and model_said("说定了，我去金矿边等你。"), "model did not accept its proposal")
            stage = "arrive"
        elseif stage == "arrive" and p.sidekick_directive == nil then
            assert(p:GetDistanceSqToInst(rock) <= 16 and not p.sidekick_outing, "partner didn't walk to the gold rock")
            world:PushEvent("ms_setphase", "night")
            stage = "night"
        elseif stage == "night" and world.state.phase == "night" then
            world:PushEvent("ms_setphase", "day")
            stage = "firepit"
        elseif stage == "firepit" then
            local firepit = G.FindEntity(owner, 22, function(e) return e.prefab == "firepit" end)
            if not firepit or p.sidekick_directive ~= nil then return end
            assert(not p.sidekick_build_target and model_said("木箱有了，咱们再搭个石火坑，今晚就有个亮堂地方。"),
                "real fire pit was not built on the model's dawn directive")
            p.sidekick_perms.gather, p.sidekick_perms.chop = true, true
            say("帮我弄 4 根木头")
            assert(not p.sidekick_order, "public chat created a synchronous local order")
            stage = "order"
        elseif stage == "order" and p.sidekick_order then
            local order = p.sidekick_order
            assert(order.item == "log" and order.kind == "chop" and order.total == 4 and order.remaining == 4
                and model_said("我给你凑齐四根，攒好了拿来。"), "model's counted order or dialogue was replaced")
            place("log", site(p:GetPosition(), 1, 5), 4)
            stage = "delivery"
        elseif stage == "delivery" and not p.sidekick_order then
            local _, count = owner.components.inventory:Has("log", 1)
            assert(count == 4 and p.sidekick_directive == nil, "partner did not deliver exactly four logs")
            task:Cancel()
            timeout:Cancel()
            print("[SIDEKICK_SCENARIO_PASS] model chose the farther gold rock, guided the outing, built a dawn fire pit, and delivered four logs")
        end
    end)
end)
