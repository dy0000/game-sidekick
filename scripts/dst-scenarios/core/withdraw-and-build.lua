-- @scenario hub=false fixture=none : Withdraw building supplies and place camp structures.
-- Run with --hub to also exercise the WebUI chat round trip for the crock pot.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local G, mgr = GLOBAL, GLOBAL.SidekickManager
        local home = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local function place(prefab, angle, radius)
            local offset = assert(G.FindWalkableOffset(home, angle, radius, 16, true, false, function(pt)
                local recipe = G.AllRecipes[prefab]
                return not recipe or world.Map:CanDeployRecipeAtPoint(pt, recipe, 0)
            end), "no fixture site for " .. prefab)
            local inst = G.SpawnPrefab(prefab)
            inst.Transform:SetPosition((home + offset):Get())
            inst.entity:SetCanSleep(false)
            return inst
        end
        local function give(dest, prefab, count)
            local item = G.SpawnPrefab(prefab)
            if count then item.components.stackable:SetStackSize(count) end
            assert(dest:GiveItem(item), "fixture could not place " .. prefab)
            return item
        end
        local owner = place("wilson", 0, 2)
        owner.userid = "withdraw-build-owner"
        assert(mgr:SummonPartner(owner))
        local p = assert(mgr:FindPartner(nil, owner))
        local inv, perms = p.components.inventory, p.sidekick_perms
        local hunger, health = p.components.hunger, p.components.health
        perms.gather, perms.chop, perms.mine, perms.fuel_fire = false, false, false, false
        local icebox = place("icebox", 0, 10).components.container
        local chest = place("treasurechest", 2, 9).components.container
        assert(p:GetDistanceSqToInst(icebox.inst) > 9 and next(inv.itemslots) == nil)
        local berries = give(icebox, "berries", 2)
        hunger:SetPercent(.40)

        local stage, task = "food"
        local fire, pot, wood, monster, checked_raw
        local timeout = world:DoTaskInTime(85, function()
            error("withdraw/build stalled at " .. stage .. ": " .. p.sidekick_job)
        end)
        local function find(prefab, except)
            return G.FindEntity(owner, 22, function(e) return e.prefab == prefab and e ~= except end)
        end
        local function built(prefab, except)
            local structure = p.sidekick_directive == nil and find(prefab, except)
            if structure then
                assert(not p.sidekick_build_target)
                local last = p.sidekick_conversation[#p.sidekick_conversation]
                assert(last.text == "建好啦！" and p:GetDistanceSqToInst(structure) < 16)
            end
            return structure
        end
        task = world:DoPeriodicTask(.1, function()
            if stage == "food" and hunger:GetPercent() > .45 then
                assert(berries.components.stackable:StackSize() == 1 and not inv:Has("berries", 1))
                assert(p:GetDistanceSqToInst(icebox.inst) <= 9, "withdrew food without walking to the icebox")
                hunger:SetPercent(1)
                give(chest, "healingsalve")
                health:SetPercent(.58)
                stage = "heal"
            elseif stage == "heal" and health:GetPercent() > .65 then
                assert(not chest:Has("healingsalve", 1) and not inv:Has("healingsalve", 1))
                fire = place("campfire", 4, 5)
                fire.components.fueled:SetPercent(.34)
                wood = give(chest, "log", 4)
                perms.fuel_fire, stage = true, "fuel"
            elseif stage == "fuel" and fire.components.fueled:GetPercent() > .4 then
                assert(wood.components.stackable:StackSize() == 2 and inv:Has("log", 1) and not inv:Has("log", 2))
                fire:Remove()
                perms.fuel_fire = false
                give(chest, "rocks", 12)
                local command = G.GetModRPCHandler(modname, "ai_command")
                command(owner, "建火坑")
                stage = "firepit"
            elseif stage == "firepit" and built("firepit") then
                assert(not chest:Has("rocks", 1) and not inv:Has("rocks", 1) and chest:Has("log", 1))
                assert(mgr:IsHubConnected() == mgr.bridge.enabled and not mgr:IsModelActive(), "expected a zero-key fixture")
                chest:RemoveItem(wood, true):Remove()
                give(chest, "log", 8)
                give(inv, "boards")
                G.Networking_Say(owner.GUID, owner.userid, "Build fixture", owner.prefab, "小麦，建箱子",
                    { 1, 1, 1, 1 }, false, false)
                assert(p.sidekick_build_target == "treasurechest")
                stage = "chest"
            elseif stage == "chest" and built("treasurechest", chest.inst) then
                assert(not chest:Has("log", 1) and not inv:Has("log", 1) and not inv:Has("boards", 1))
                give(inv, "cutstone")
                give(chest, "rocks", 6)
                give(chest, "charcoal", 6)
                give(chest, "twigs", 6)
                local online = mgr.bridge and mgr.bridge.connected
                assert(mgr:ApplyOrder({ op = online and "player_chat" or "advise", text = "建烹饪锅" }, p))
                stage = "cookpot"
            elseif stage == "cookpot" then
                pot = built("cookpot")
                if not pot then return end
                assert(chest:IsEmpty() and not inv:Has("rocks", 1) and not inv:Has("cutstone", 1))
                give(inv, "cutgrass", 6)
                give(inv, "flint")
                give(inv, "twigs", 2)
                assert(p:CraftItem("rope") and p:CraftItem("spear") and inv:Has("cutgrass", 3))
                give(inv, "flint")
                give(inv, "twigs", 2)
                assert(p:CraftItem("spear") and not inv:Has("cutgrass", 1) and not inv:Has("rope", 1))
                give(icebox, "smallmeat")
                give(icebox, "bird_egg")
                give(icebox, "carrot")
                give(chest, "ice")
                -- Remove the spare berry so the recipe needs supplies from both containers.
                icebox:RemoveItem(berries, true):Remove()
                assert(mgr:ApplyOfflineDirective(p, "做饭"))
                stage = "cook"
            elseif stage == "cook" and pot.components.stewer:IsCooking() then
                assert(pot.components.stewer.product == "perogies" and icebox:IsEmpty() and chest:IsEmpty())
                pot.components.stewer:LongUpdate(G.TUNING.BASE_COOK_TIME)
                stage = "meal"
            elseif stage == "meal" and inv:Has("perogies", 1) then
                inv:RemoveItem(inv:FindItem(function(item) return item.prefab == "perogies" end), true):Remove()
                -- Keep the raw-loot check independent of the campfire roasting tested in v6.
                perms.cook = false
                local origin = p:GetPosition()
                for i, prefab in ipairs({ "pigskin", "gears", "pinecone", "monstermeat" }) do
                    local offset = assert(G.FindWalkableOffset(origin, i * 1.4, 3, 12, true), "no loot site for " .. prefab)
                    local item = G.SpawnPrefab(prefab)
                    item.Transform:SetPosition((origin + offset):Get())
                    item.entity:SetCanSleep(false)
                    if prefab == "monstermeat" then monster = item end
                end
                perms.gather, stage = true, "loot"
            elseif stage == "loot" and inv:Has("pigskin", 1) and inv:Has("gears", 1)
                and inv:Has("pinecone", 1) and inv:Has("monstermeat", 1) then
                perms.gather = false
                hunger:SetPercent(.2)
                checked_raw = G.GetTime() + 2
                stage = "raw"
            elseif stage == "raw" and G.GetTime() >= checked_raw then
                assert(monster:IsValid() and inv:Has("monstermeat", 1) and hunger:GetPercent() <= .2,
                    "raw monster meat was consumed before storage")
                assert(mgr:ApplyOfflineDirective(p, "存箱"))
                stage = "store"
            elseif stage == "store" and icebox:Has("monstermeat", 1) and p.sidekick_directive == nil then
                assert(monster:IsValid() and hunger:GetPercent() <= .2)
                task:Cancel()
                timeout:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] withdrew food, medicine, fuel, materials and ingredients; built fire pit, chest and pot; refined boards, cut stone and rope; picked up and stored raw loot")
            end
        end)
    end)
end)
