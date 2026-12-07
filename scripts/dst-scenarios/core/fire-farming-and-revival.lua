-- @scenario hub=false fixture=none : Respond to fire, tend crops, replant and revive.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local G = GLOBAL
        local home = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local function site(angle, radius, origin)
            origin = origin or home
            return origin + assert(G.FindWalkableOffset(origin, angle, radius, 16, true, false, function(pt)
                return world.Map:IsDeployPointClear(pt, nil, 1.5)
            end), "no clear fixture site")
        end
        local function place(prefab, pt)
            local e = G.SpawnPrefab(prefab)
            e.Transform:SetPosition(pt:Get())
            e.entity:SetCanSleep(false)
            return e
        end
        local p = place("sidekick_partner", site(0, 4.5))
        local inv, perms = p.components.inventory, p.sidekick_perms
        local health = p.components.health
        health:StopRegen()
        perms.gather, perms.chop, perms.mine, perms.fuel_fire, perms.store = false, false, false, false, false
        local wall = place("treasurechest", site(0, 8))
        local burnable = wall.components.burnable
        local stage, task = "smother"
        local harvested, mound, seedpt, stump, ghost, ready_at, revived_by, stored_heart
        local timeout = world:DoTaskInTime(80, function()
            error("smother/farm/revive stalled at " .. stage .. ": " .. p.sidekick_job)
        end)
        local function give(dest, prefab, count)
            local item = G.SpawnPrefab(prefab)
            if count then item.components.stackable:SetStackSize(count) end
            assert(dest:GiveItem(item))
            return item
        end
        local function farm_site(angle)
            local pt = site(angle, 3, p:GetPosition())
            local x, y = world.Map:GetTileCoordsAtPoint(pt:Get())
            world.Map:SetTile(x, y, G.WORLD_TILES.FARMING_SOIL)
            return pt
        end
        local function kill_teammate(prefab, angle)
            local teammate = place(prefab, site(angle, 7))
            teammate.userid = "revive-fixture-" .. prefab
            teammate:ListenForEvent("respawnfromghost", function(_, data)
                assert(data.source.prefab == "reviver")
                revived_by = data.user
            end)
            teammate.components.health:Kill()
            return teammate
        end
        burnable:StartWildfire()
        assert(burnable:IsSmoldering())
        task = world:DoPeriodicTask(.1, function()
            if stage == "smother" and not burnable:IsSmoldering() then
                assert(wall:IsValid() and not burnable:IsBurning() and not wall:HasTag("burnt"))
                assert(health.currenthealth < health.maxhealth, "expected vanilla bare-hand smother damage")
                local crop = place("farm_plant_carrot", farm_site(1.6))
                local growth = crop.components.growable
                for i, state in ipairs(growth.stages) do
                    if state.name == "full" then growth:SetStage(i); break end
                end
                assert(crop.components.pickable:CanBePicked())
                crop:ListenForEvent("picked", function(_, data) harvested = data.picker == p end)
                perms.gather, stage = true, "harvest"
            elseif stage == "harvest" and harvested then
                assert(inv:Has("carrot", 1), "mature crop did not yield a carrot")
                seedpt = farm_site(2.8)
                mound = place("farm_soil", seedpt)
                give(inv, "seeds")
                stage = "plant"
            elseif stage == "plant" and not mound:IsValid() then
                local x, y, z = seedpt:Get()
                local plants = G.TheSim:FindEntities(x, y, z, .5, { "farm_plant" })
                assert(#plants == 1 and plants[1]:HasTag("planted_seed") and not inv:Has("seeds", 1))
                perms.gather, perms.chop, stage = false, true, "replant"
                stump = place("evergreen_stump", site(4, 8))
                give(inv, "pinecone")
            elseif stage == "replant" and not inv:Has("pinecone", 1) then
                assert(G.FindEntity(stump, 4, function(e) return e.prefab == "pinecone_sapling" end))
                perms.chop = false
                health:SetCurrentHealth(80)
                give(inv, "cutgrass", 3)
                give(inv, "spidergland")
                ghost = kill_teammate("wilson", 5)
                stage = "ghost"
            elseif stage == "ghost" and ghost:HasTag("playerghost") then
                ready_at = G.GetTime() + 2
                stage = "guard"
            elseif stage == "guard" and G.GetTime() >= ready_at then
                assert(ghost:HasTag("playerghost") and not inv:Has("reviver", 1) and inv:Has("spidergland", 1),
                    "partner crafted a heart without enough health")
                health:SetPercent(1)
                stage = "revive"
            elseif stage == "revive" and revived_by == p and not ghost:HasTag("playerghost") then
                assert(not ghost.components.health:IsDead() and ghost.components.health.penalty > 0)
                assert(health.currenthealth == health.maxhealth - 40 and not inv:Has("reviver", 1)
                    and not inv:Has("spidergland", 1) and not inv:Has("cutgrass", 1))
                stored_heart = give(wall.components.container, "reviver")
                revived_by = nil
                health:SetPercent(.5)
                ghost = kill_teammate("willow", 6)
                stage = "withdraw-heart"
            elseif stage == "withdraw-heart" and revived_by == p and not ghost:HasTag("playerghost") then
                assert(not stored_heart:IsValid() and wall.components.container:IsEmpty() and not inv:Has("reviver", 1))
                task:Cancel()
                timeout:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] smothered a structure, harvested and planted crops, replanted a pinecone and revived a real ghost with crafted and stored hearts")
            end
        end)
    end)
end)
