-- @scenario hub=false fixture=none : Handle equipment, seasonal danger and boss encounters.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local G = GLOBAL
        local start = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local function has_clear_fire_site(pt)
            for _, e in ipairs(G.TheSim:FindEntities(pt.x, 0, pt.z, 18)) do
                if e.prefab == "campfire" or e.prefab == "firepit" or e.prefab == "coldfire" or e.prefab == "coldfirepit" then
                    return false
                end
            end
            return G.FindWalkableOffset(pt, 0, 2.5, 8, true, false, function(fire_pt)
                return world.Map:CanDeployRecipeAtPoint(fire_pt, G.AllRecipes.campfire, 0)
            end)
        end
        local home
        for _, r in ipairs({ 9, 14, 20, 26 }) do
            local off = G.FindWalkableOffset(start, 0, r, 24, true, false, has_clear_fire_site)
            if off then home = start + off; break end
        end
        assert(home, "no clear fire site")
        local function place(prefab, pos)
            local e = G.SpawnPrefab(prefab)
            e.Transform:SetPosition(pos:Get())
            e.entity:SetCanSleep(false)
            return e
        end
        local p = place("sidekick_partner", home)
        p.sidekick_directive = "camp"
        p.components.knownlocations:RememberLocation("home", home)
        local inv, perms = p.components.inventory, p.sidekick_perms
        perms.gather, perms.chop, perms.mine = false, false, false
        local function give(prefab, count)
            local item = G.SpawnPrefab(prefab)
            if count then item.components.stackable:SetStackSize(count) end
            inv:GiveItem(item)
        end
        local function equipped(slot, prefab)
            local item = inv:GetEquippedItem(G.EQUIPSLOTS[slot])
            return item and item.prefab == prefab
        end
        give("cutgrass", 3)
        give("log", 2)
        world:PushEvent("ms_setphase", "night")
        local stage, warm, cold, boss, hits, task = "night"
        local timeout = world:DoTaskInTime(70, function()
            error("gear/seasons stalled at " .. stage .. ": " .. p.sidekick_job .. "; phase=" .. world.state.phase ..
                (boss and ("; hits=" .. hits .. "; boss valid=" .. tostring(boss:IsValid())) or ""))
        end)
        task = world:DoPeriodicTask(0.10, function()
            if stage == "night" then
                local fire = G.FindEntity(p, 4, function(e)
                    return e.prefab == "campfire" and not e.components.fueled:IsEmpty()
                end)
                if fire then
                    assert(not inv:Has("cutgrass", 1) and not inv:Has("log", 1) and world.Map:IsPassableAtPoint(fire.Transform:GetWorldPosition()))
                    fire:Remove()
                    give("twigs", 6)
                    give("pigskin")
                    give("silk", 2)
                    world:PushEvent("ms_setseason", "spring")
                    world:PushEvent("ms_setphase", "day")
                    world:PushEvent("ms_setprecipitationmode", "always")
                    stage = "rain"
                end
            elseif stage == "rain" and equipped("HANDS", "umbrella") then
                assert(world.state.israining and not inv:Has("pigskin", 1) and not inv:Has("silk", 1) and not inv:Has("twigs", 1))
                world:PushEvent("ms_setprecipitationmode", "never")
                world:PushEvent("ms_setseason", "summer")
                world:PushEvent("ms_setphase", "day")
                warm = place("firepit", home + assert(G.FindWalkableOffset(home, 1, 3, 12, true)))
                cold = place("coldfirepit", home + assert(G.FindWalkableOffset(home, 3, 4, 12, true)))
                warm.components.fueled:SetPercent(.10)
                cold.components.fueled:SetPercent(.10)
                give("log", 3)
                give("nitre", 2)
                stage = "cool"
            elseif stage == "cool" and cold.components.fueled:GetPercent() > .12 then
                assert(warm.components.fueled:GetPercent() <= .10, "fueled a warm fire on a summer day")
                perms.fuel_fire = false
                world:PushEvent("ms_setseason", "winter")
                stage = "winter"
            elseif stage == "winter" and world.state.iswinter then
                local _, logs = inv:Has("log", 1)
                if logs < 8 then give("log", 8 - logs) end
                give("cutgrass", 9)
                give("flint")
                give("twigs", 2)
                give("footballhat")
                give("healingsalve")
                p.components.health:SetPercent(.55)
                p.Transform:SetPosition(home:Get())
                boss = place("deerclops", home + assert(G.FindWalkableOffset(home, 0, 3, 12, true)))
                boss:StopBrain()
                boss.components.combat:SetRetargetFunction(nil, nil)
                boss.components.combat:SetTarget(p)
                hits = 0
                boss:ListenForEvent("attacked", function(_, data)
                    if data.attacker == p then
                        hits = hits + 1
                        if hits == 1 then
                            assert(not inv:Has("healingsalve", 1) and p.components.health:GetPercent() >= .65, "did not use salve before engaging")
                            assert(equipped("HANDS", "spear") and equipped("BODY", "armorwood") and equipped("HEAD", "footballhat"))
                            assert(not inv:Has("rope", 1) and not inv:Has("cutgrass", 1) and not inv:Has("log", 1))
                        end
                    end
                end)
                perms.combat, stage = true, "kite"
            elseif stage == "kite" and hits > 0 then
                local loco = p.components.locomotor
                local act = p:GetBufferedAction() or (loco.dest and loco.dest.bufferedaction)
                if act and act.action == G.ACTIONS.WALKTO and act:GetActionPoint() and
                    G.distsq(boss:GetPosition(), act:GetActionPoint()) > 4.8 * 4.8 then
                    stage = "reengage"
                end
            elseif stage == "reengage" and hits >= 2 then
                assert(boss.components.health:GetPercent() < 1)
                task:Cancel()
                timeout:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] vanilla fire, crafted rain gear and rope-backed armor/spear, fueled cold fire, healed, kited and re-engaged Deerclops")
            end
        end)
    end)
end)
