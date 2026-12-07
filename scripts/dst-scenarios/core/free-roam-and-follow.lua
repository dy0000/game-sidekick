-- @scenario hub=false fixture=none : Switch between autonomous work and following the owner.
-- Exercise the real RPC, locomotor and work targets with live entities.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local mgr = GLOBAL.SidekickManager
        local home = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local far, nearby, far_distance
        for i = 0, 31 do
            local dx, dz = math.cos(i*math.pi/16), math.sin(i*math.pi/16)
            if not nearby then
                local clear = true
                for d = 2, 20 do
                    if not world.Map:IsPassableAtPoint(home.x+dx*d, 0, home.z+dz*d) then clear = false; break end
                end
                if clear then nearby = home + GLOBAL.Vector3(dx*19, 0, dz*19) end
            end
            for d = 272, (far_distance or 64)+8, -8 do
                local x, z = home.x + dx*d, home.z + dz*d
                if world.Map:IsPassableAtPoint(x, 0, z) then
                    far, far_distance = GLOBAL.Vector3(x, 0, z), d
                    break
                end
            end
        end
        assert(far and nearby, "no land for distant player and follow path")

        local owner = GLOBAL.SpawnPrefab("wilson")
        owner.userid = "roam-owner"
        owner.entity:SetCanSleep(false)
        owner.Transform:SetPosition(home:Get())
        mgr:UpdateDefaultPersona("战斗伙伴")
        assert(mgr:SummonPartner(owner, "小麦"))
        local p = mgr:FindPartner("小麦", owner)
        p.Transform:SetPosition(home:Get())
        local function place(prefab, position)
            local e = GLOBAL.SpawnPrefab(prefab)
            e.Transform:SetPosition(position:Get())
            return e
        end
        local function target(inst)
            local loco = inst.components.locomotor
            local action = inst:GetBufferedAction() or (loco.dest and loco.dest.bufferedaction)
            return action and action.action == GLOBAL.ACTIONS.CHOP and action.target or nil
        end
        local cmd = GLOBAL.MOD_RPC_HANDLERS[modname][GLOBAL.MOD_RPC[modname].ai_command.id]
        local plot = home + (nearby - home) * .35
        place("grass", home + (nearby - home) * .12)
        place("evergreen_short", plot)
        place("twigs", home)
        place("flint", home)
        owner.Transform:SetPosition(far:Get())

        local stage, q, first, wander_start, task = "work"
        local timeout = world:DoTaskInTime(65, function()
            assert(false, string.format("roaming stalled at %s: %s; phase=%s, state=%s, chopped=%s, owner distance=%.1f",
                stage, p.sidekick_job, world.state.phase, p.sg.currentstate.name, p.sidekick_work.chopped,
                math.sqrt(p:GetDistanceSqToInst(owner))))
        end)
        task = world:DoPeriodicTask(0.15, function()
            if stage == "work" then
                assert(p.sidekick_directive == nil and not p:IsAsleep() and p:GetDistanceSqToInst(owner) > 64*64,
                    "independent partner slept or returned to distant player")
                if p.components.inventory:Has("cutgrass", 1) and p.sidekick_work.chopped > 0 then
                    owner.Transform:SetPosition(nearby:Get())
                    assert(p:GetDistanceSqToInst(owner) > 10*10, "follow fixture started too close")
                    cmd(owner, "一起行动")
                    assert(p.sidekick_directive == "follow")
                    stage = "follow"
                end
            elseif stage == "follow" and p:GetDistanceSqToInst(owner) < 8*8 then
                cmd(owner, "各自行动")
                assert(p.sidekick_directive == nil)
                owner.Transform:SetPosition(far:Get())
                -- With resource work turned off, only the unrestricted Wander node has a job.
                p.sidekick_perms.gather, p.sidekick_perms.chop, p.sidekick_perms.mine = false, false, false
                wander_start = p:GetPosition()
                stage = "wander"
            elseif stage == "wander" and p:GetDistanceSqToPoint(wander_start) > 4*4 then
                assert(p.sidekick_directive == nil and p:GetDistanceSqToInst(owner) > 64*64, "did not stay independent")
                p.Transform:SetPosition(home:Get())
                q = place("sidekick_partner", home)
                q.sidekick_name = "阿渔"
                mgr:RegisterPartner(q)
                q.components.inventory:GiveItem(GLOBAL.SpawnPrefab("axe"))
                q.sidekick_perms.gather, q.sidekick_perms.mine = false, false
                first = place("evergreen_tall", home + (nearby - home) * .18)
                place("evergreen_tall", plot)
                p.sidekick_perms.chop = true
                stage = "claim"
            elseif stage == "claim" then
                local a, b = target(p), target(q)
                assert(not (a and a == b), "two partners chose the same tree")
                if a and b and (a == first or b == first) then
                    local now = GLOBAL.GetTime()
                    assert(mgr.claims:IsClaimedByOther(q.sidekick_id, a.GUID, now)
                        and mgr.claims:IsClaimedByOther(p.sidekick_id, b.GUID, now), "work targets were not soft-locked")
                    task:Cancel()
                    timeout:Cancel()
                    print("[SIDEKICK_SCENARIO_PASS] worked and roamed away from player, caught up when invited, then split real work targets")
                end
            end
        end)
    end)
end)
