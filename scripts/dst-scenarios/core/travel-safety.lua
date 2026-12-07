-- @scenario hub=false fixture=none : Check survival and travel safety under threats.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local mgr = GLOBAL.SidekickManager
        local home = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local owner = GLOBAL.SpawnPrefab("wilson")
        owner.userid = "safety-owner"
        owner.Transform:SetPosition(home:Get())
        owner.entity:SetCanSleep(false)
        assert(mgr:SummonPartner(owner))
        local p = mgr:FindPartner(nil, owner)
        local id = p.sidekick_id
        local fire = GLOBAL.SpawnPrefab("firepit")
        fire.Transform:SetPosition(home.x + 1, 0, home.z + 2)
        fire.entity:SetCanSleep(false)
        fire.components.fueled:SetPercent(.10)
        local inv = p.components.inventory
        inv:GiveItem(GLOBAL.SpawnPrefab("berries"))
        inv:GiveItem(GLOBAL.SpawnPrefab("log"))
        inv:GiveItem(GLOBAL.SpawnPrefab("spear"))
        p.components.hunger:SetPercent(.42)

        local stage, started = "eat-and-fuel", GLOBAL.GetTime()
        local hound, hits, task
        local function next_stage(name)
            stage, started = name, GLOBAL.GetTime()
        end
        local timeout = world:DoTaskInTime(45, function()
            assert(false, string.format("travel stalled at %s: %s, state=%s, target=%s, fire=%.2f",
                stage, p.sidekick_job, p.sg.currentstate.name, tostring(p.components.combat.target), fire.components.fueled:GetPercent()))
        end)
        task = world:DoPeriodicTask(0.2, function()
            local elapsed = GLOBAL.GetTime() - started
            if stage == "eat-and-fuel" and not inv:Has("berries", 1) and not inv:Has("log", 1) then
                assert(p.components.hunger:GetPercent() > .45 and fire.components.fueled:GetPercent() > .10, "food or fuel had no effect")
                p.sidekick_perms.gather, p.sidekick_perms.chop, p.sidekick_perms.mine = false, false, false
                local dx, dz
                for i = 0, 15 do
                    local x, z = math.cos(i*math.pi/8), math.sin(i*math.pi/8)
                    local clear = true
                    for d = 2, 20, 2 do
                        if not world.Map:IsPassableAtPoint(home.x+x*d, 0, home.z+z*d) then clear = false; break end
                    end
                    if clear then dx, dz = x, z; break end
                end
                assert(dx, "no walkable route from camp")
                owner.Transform:SetPosition(home.x+18*dx, 0, home.z+18*dz)
                p.Transform:SetPosition(home.x+16*dx, 0, home.z+16*dz)
                hound = GLOBAL.SpawnPrefab("hound")
                hound.Transform:SetPosition(home.x+19*dx, 0, home.z+19*dz)
                -- Keep the encounter in place; the hound still uses real combat and health.
                hound:StopBrain()
                hound.components.combat:SetRetargetFunction(nil, nil)
                hound.components.combat:DropTarget()
                hits = 0
                hound:ListenForEvent("attacked", function(_, data) if data.attacker == p then hits = hits + 1 end end)
                next_stage("neutral")
            elseif stage == "neutral" and elapsed >= 2 then
                assert(not p.sidekick_perms.combat and hits == 0 and not p.components.combat.target, "attacked a neutral hound without permission")
                local hp = owner.components.health.currenthealth
                hound.components.combat:SetTarget(owner)
                hound.components.combat:DoAttack(owner)
                assert(owner.components.health.currenthealth < hp, "hound did not attack owner")
                next_stage("attacker")
            elseif stage == "attacker" and elapsed >= 2 then
                assert(hits == 0 and not p.components.combat.target, "fought without permission")
                local x, _, z = owner.Transform:GetWorldPosition()
                p.Transform:SetPosition(x, 0, z)
                local threat = mgr:BuildSyncPayload("travel-check", {}, {}).peers[1].threat
                assert(threat and threat.kind == "hound" and threat.target == "teammate", "attacking hound was not perceived")
                mgr:PlayerMessage(p, "开启战斗")
                next_stage("defend")
            elseif stage == "defend" and hits > 0 then
                assert(hound.components.health:GetPercent() < 1, "defense caused no damage")
                mgr:PlayerMessage(p, "关闭战斗")
                assert(not p.components.combat.target and not p.sidekick_perms.combat, "combat target was not dropped immediately")
                next_stage("stop")
            elseif stage == "stop" and elapsed >= 1 then
                assert(hits == 1 and not p.components.combat.target, "continued fighting without permission")
                hound:Remove()
                p.components.health:SetPercent(.30)
                next_stage("retreat")
            elseif stage == "retreat" and p:GetDistanceSqToInst(fire) <= 16 then
                assert(p:GetDistanceSqToInst(owner) > 49 and p.sidekick_directive == nil, "did not retreat independently to camp")
                -- Die away from the revival position so revival also proves relocation.
                p.Transform:SetPosition(owner.Transform:GetWorldPosition())
                p.components.health:Kill()
                assert(p.components.health:IsDead())
                world:DoTaskInTime(4.5, function()
                    assert(p.components.health:IsDead(), "revived before five seconds")
                end)
                next_stage("revive")
            elseif stage == "revive" and elapsed >= 5.3 then
                assert(not p.components.health:IsDead() and p:GetDistanceSqToPoint(home) <= 16
                    and mgr:FindPartner(id, owner) == p and #mgr.partners == 1, "did not revive the original partner at camp")
                task:Cancel()
                timeout:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] ate, fueled, obeyed combat permission, retreated below 35% HP and revived at camp after five seconds")
            end
        end)
    end)
end)
