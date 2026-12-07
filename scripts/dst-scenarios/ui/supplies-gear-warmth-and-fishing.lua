-- @scenario hub=false fixture=none : Exercise supplies, equipment, warmth, fishing and HUD controls.
-- Drive vanilla entities with the registered slash, public chat and F8 handlers.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local G, mgr = GLOBAL, GLOBAL.SidekickManager
        local portal = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local function site(origin, angle, radius)
            local off = assert(G.FindWalkableOffset(origin, angle, radius, 16, true, false, function(pt)
                return world.Map:IsDeployPointClear(pt, nil, 1.7)
            end), "no clear fixture site")
            return origin + off
        end
        local function place(prefab, pos)
            local entity = G.SpawnPrefab(prefab)
            entity.Transform:SetPosition(pos:Get())
            entity.entity:SetCanSleep(false)
            return entity
        end
        local function give(dest, prefab, count, slot)
            local item = G.SpawnPrefab(prefab)
            if count then item.components.stackable:SetStackSize(count) end
            assert(dest:GiveItem(item, slot), "could not give " .. prefab)
            return item
        end
        local owner = place("wilson", site(portal, 0, 6))
        owner.userid = "round3-owner"
        assert(mgr:SummonPartner(owner))
        local p = assert(mgr:FindPartner(nil, owner))
        local inv, dest, perms = p.components.inventory, owner.components.inventory, p.sidekick_perms
        local temp = p.components.temperature
        perms.gather, perms.chop, perms.mine, perms.fuel_fire, perms.store = false, false, false, false, false
        local id = p.sidekick_id
        local cmd = G.GetModRPCHandler(modname, "ai_command")
        local ui = G.GetModRPCHandler(modname, "ui_action")
        local function last_line()
            return p.sidekick_conversation[#p.sidekick_conversation].text
        end
        local function equipped(slot)
            return inv:GetEquippedItem(G.EQUIPSLOTS[slot])
        end
        local function wears(slot, prefab)
            local item = equipped(slot)
            return item and item.prefab == prefab
        end
        local function relocate(pt)
            p.components.locomotor:Stop()
            p.Transform:SetPosition(pt:Get())
        end
        cmd(owner, "查背包")
        assert(last_line() == "我包里现在空空的（还剩 15 个空位）")
        local pack = G.SpawnPrefab("backpack")
        assert(inv:Equip(pack) and inv:Equip(G.SpawnPrefab("spear")))
        give(pack.components.container, "log", 3, 3)
        give(inv, "log", 5, 1)
        give(pack.components.container, "axe")
        local berries = give(inv, "berries", 2)
        cmd(owner, "查背包")
        assert(last_line():find("木头×8", 1, true) and last_line():find("浆果×2", 1, true)
            and not last_line():find(G.STRINGS.NAMES.SPEAR, 1, true))
        relocate(site(owner:GetPosition(), 0, 7))
        assert(p:GetDistanceSqToInst(owner) > 9)
        G.Networking_Say(owner.GUID, owner.userid, "Round 3 fixture", owner.prefab, "小麦，给我 5 个木头",
            { 1, 1, 1, 1 }, false, false)
        local saved = {}
        p:OnSave(saved)
        assert(saved.sidekick_give_target.item == "log" and saved.sidekick_give_target.count == 5
            and saved.sidekick_give_target.recipient == owner.userid)

        local stage, task = "bag-and-specific"
        local boss, fire, lantern, bush, pond, stump, dug, dig_tool
        p:ListenForEvent("finishedwork", function(_, data)
            if data.action == G.ACTIONS.DIG then
                dug, dig_tool = data.target, equipped("HANDS")
            end
        end)
        local timeout = world:DoTaskInTime(85, function()
            error(string.format("Round 3 stalled at %s: %s; state=%s, temperature=%.2f, gear=%s/%s, bag=%s, boss=%s",
                stage, p.sidekick_job, p.sg.currentstate.name, temp:GetCurrent(),
                equipped("HEAD") and equipped("HEAD").prefab or "-", equipped("HANDS") and equipped("HANDS").prefab or "-",
                p:BagSummary(), tostring(boss and boss:IsValid())))
        end)
        task = world:DoPeriodicTask(.1, function()
            if stage == "bag-and-specific" and p.sidekick_directive == nil then
                local _, logs = dest:Has("log", 5)
                assert(logs == 5 and inv:Has("log", 3) and not inv:Has("log", 4)
                    and p:GetDistanceSqToInst(owner) <= 9 and last_line() == "给你啦！")
                local panel = G.json.decode(world.net.sidekick_summary:value())[1]
                if not panel or not panel.bag:find("木头×3", 1, true) then return end
                assert(panel.build == p.sidekick_build)
                for i = 1, dest.maxslots do
                    if not dest:GetItemInSlot(i) then give(dest, "torch", nil, i) end
                end
                ui(owner, "give_all", id)
                assert(p.sidekick_directive == "give" and p.sidekick_give_target.recipient == owner.userid)
                stage = "give-all"
            elseif stage == "give-all" and p.sidekick_directive == nil then
                assert(dest:Has("log", 8) and not inv:Has("log", 1) and not inv:Has("berries", 1))
                assert(berries:IsValid() and not berries.components.inventoryitem:IsHeld()
                    and berries:GetDistanceSqToInst(owner) < 4 and inv:Has("axe", 1) and wears("HANDS", "spear"))
                cmd(owner, "给我齿轮")
                stage = "unavailable"
            elseif stage == "unavailable" and p.sidekick_directive == nil then
                assert(last_line() == "我包里暂时没有这个物资呀！")
                ui(owner, "cook", id)
                assert(p.sidekick_directive == "cook" and perms.cook)
                perms.store = true
                ui(owner, "store", id)
                assert(p.sidekick_directive == "store")
                local build = p.sidekick_build
                ui(owner, "cycle_build", id)
                assert(p.sidekick_build ~= build)
                ui(owner, "camp", id)
                give(inv, "pigskin", 2)
                give(inv, "twigs", 2)
                give(inv, "meat", 2)
                give(inv, "cutgrass", 3)
                world:PushEvent("ms_setseason", "winter")
                stage = "boss"
            elseif stage == "boss" and world.state.iswinter then
                boss = place("deerclops", site(p:GetPosition(), 0, 3.5))
                boss:StopBrain()
                boss.components.combat:SetRetargetFunction(nil, nil)
                boss.components.combat:SetTarget(p)
                perms.combat, stage = true, "combat-gear"
            elseif stage == "combat-gear" and wears("HEAD", "footballhat") and wears("HANDS", "hambat") then
                assert(not inv:Has("pigskin", 1) and not inv:Has("cutgrass", 1) and not inv:Has("meat", 1))
                perms.combat = false
                boss:Remove()
                give(inv, "beefalowool", 4)
                give(inv, "silk", 4)
                stage = "winter-gear"
            elseif stage == "winter-gear" and wears("HEAD", "winterhat") then
                assert(world.state.iswinter and not inv:Has("beefalowool", 1) and not inv:Has("silk", 1))
                local center = p:GetPosition()
                fire = place("firepit", site(center, 0, 7))
                fire.components.fueled:SetPercent(.85)
                temp:SetTemperature(1)
                stage = "warm"
            elseif stage == "warm" and p:GetDistanceSqToInst(fire) <= 3.5 * 3.5 and temp:GetCurrent() > 4 then
                give(inv, "twigs", 3)
                give(inv, "rope", 2)
                give(inv, "lightbulb", 3)
                world:PushEvent("ms_setphase", "night")
                stage = "lantern"
            elseif stage == "lantern" and wears("HANDS", "lantern") then
                lantern = equipped("HANDS")
                local _, bulbs = inv:Has("lightbulb", 1)
                assert(world.state.isnight and bulbs == 1 and not inv:Has("rope", 1))
                lantern.components.fueled:SetPercent(.10)
                stage = "refuel"
            elseif stage == "refuel" and lantern.components.fueled:GetPercent() > .25 then
                assert(not inv:Has("lightbulb", 1))
                fire:Remove()
                world:PushEvent("ms_setphase", "day")
                world:PushEvent("ms_setseason", "autumn")
                temp:SetTemperature(22)
                local soil = site(p:GetPosition(), 2, 4)
                bush = place("berrybush", soil)
                bush.components.pickable:MakeBarren()
                assert(bush.components.pickable:IsBarren())
                give(inv, "poop")
                perms.gather, stage = true, "fertilize"
                ui(owner, "free", id)
            elseif stage == "fertilize" and not bush.components.pickable:IsBarren() then
                assert(not inv:Has("poop", 1))
                perms.gather = false
                local x, y, z = p.Transform:GetWorldPosition()
                for _, e in ipairs(G.TheSim:FindEntities(x, y, z, 32, { "fishable" })) do
                    if e.prefab == "pond" or e.prefab == "pond_mos" then e:Remove() end
                end
                cmd(owner, "去钓鱼")
                assert(p.sidekick_directive == "fish")
                stage = "no-pond"
            elseif stage == "no-pond" and p.sidekick_directive == nil then
                assert(last_line() == "附近没有能钓到鱼的池塘，我先继续干别的啦！")
                pond = place("pond", site(p:GetPosition(), 1, 5))
                give(inv, "twigs", 2)
                cmd(owner, "去钓鱼")
                assert(p.sidekick_directive == "fish")
                stage = "no-rod-materials"
            elseif stage == "no-rod-materials" and p.sidekick_directive == nil then
                assert(last_line() == "暂时缺材料做钓竿，我先继续自主求生啦！")
                give(inv, "silk", 2)
                ui(owner, "fish", id)
                assert(p.sidekick_directive == "fish")
                stage = "catch"
            elseif stage == "catch" and inv:Has("pondfish", 1) then
                assert(p.sidekick_directive == nil and last_line() == "钓到鱼啦！"
                    and pond.components.fishable:GetFishPercent() < 1
                    and wears("HANDS", "fishingrod") and equipped("HANDS").components.finiteuses:GetPercent() < 1)
                stump = place("evergreen_stump", site(p:GetPosition(), 3, 5))
                give(inv, "shovel")
                perms.chop = true
                cmd(owner, "挖树桩")
                assert(p.sidekick_directive == "dig")
                stage = "dig"
            elseif stage == "dig" and not stump:IsValid() then
                assert(dug == stump and dig_tool.prefab == "shovel" and p.sidekick_directive == nil,
                    "directed stump was not finished by the partner with a shovel")
                stump = place("evergreen_stump", site(p:GetPosition(), 4, 4))
                stage = "auto-dig"
            elseif stage == "auto-dig" and not stump:IsValid() then
                assert(dug == stump and dig_tool.prefab == "shovel", "autonomous partner did not dig the test stump")
                local x, y, z = p.Transform:GetWorldPosition()
                for _, e in ipairs(G.TheSim:FindEntities(x, y, z, 24, { "stump" })) do e:Remove() end
                cmd(owner, "挖树桩")
                assert(p.sidekick_directive == "dig")
                stage = "no-stump"
            elseif stage == "no-stump" and p.sidekick_directive == nil then
                assert(last_line() == "附近没有树桩需要挖啦！")
                perms.chop = false
                give(inv, "log", 2)
                give(inv, "rocks", 12)
                ui(owner, "build:firepit", id)
                assert(p.sidekick_directive == "build" and p.sidekick_build_target == "firepit")
                stage = "ui-build"
            elseif stage == "ui-build" and p.sidekick_directive == nil then
                assert(last_line() == "建好啦！" and not inv:Has("log", 1) and not inv:Has("rocks", 1))
                owner.components.health:Kill()
                stage = "recipient-ghost"
            elseif stage == "recipient-ghost" and owner:HasTag("playerghost") then
                give(inv, "log", 2)
                cmd(owner, "把物资给我")
                assert(p.sidekick_directive == "give" and p.sidekick_give_target.recipient == owner.userid)
                stage = "ghost-handoff"
            elseif stage == "ghost-handoff" and p.sidekick_directive == nil then
                assert(p.sidekick_give_target == nil and inv:Has("log", 2)
                    and last_line() == "你现在不方便收货，物资我先替你收着啦！")
                task:Cancel()
                timeout:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] live bag and handoff, veteran gear and warmth, native fertilizer, fish and stump work, directive exits, and F8 RPCs")
            end
        end)
    end)
end)
