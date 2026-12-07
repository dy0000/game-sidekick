-- @scenario hub=false fixture=none : Propose outings and exercise roasting, beebox and watering actions.
local Outings = GLOBAL.require("sidekick/outings")
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local G, mgr = GLOBAL, GLOBAL.SidekickManager
        local home = G.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local function site(angle, radius, origin)
            origin = origin or home
            return origin + assert(G.FindWalkableOffset(origin, angle, radius, 24, true, false, function(pt)
                return world.Map:IsDeployPointClear(pt, nil, 1.5)
            end), "no clear fixture site")
        end
        local function place(prefab, pt)
            local e = G.SpawnPrefab(prefab)
            e.Transform:SetPosition(pt:Get())
            e.entity:SetCanSleep(false)
            return e
        end
        local owner = place("wilson", home)
        owner.userid = "v6-owner"
        assert(mgr:SummonPartner(owner, "小麦"))
        local p = mgr:FindPartner("小麦", owner)
        local inv, perms = p.components.inventory, p.sidekick_perms
        p.Transform:SetPosition(home:Get())
        perms.gather, perms.chop, perms.mine, perms.store, perms.combat, perms.fuel_fire = false, false, false, false, false, false

        local function give(prefab, count)
            local item = G.SpawnPrefab(prefab)
            if count then item.components.stackable:SetStackSize(count) end
            assert(inv:GiveItem(item))
            return item
        end
        local function last_line()
            return p.sidekick_conversation[#p.sidekick_conversation].text
        end
        local function order(op, fields)
            fields = fields or {}
            fields.op, fields.peer_id = op, p.sidekick_id
            return mgr:ApplyOrder(fields)
        end
        local cmd = G.MOD_RPC_HANDLERS[modname][G.MOD_RPC[modname].ai_command.id]
        local function say(text)
            G.Networking_Say(owner.GUID, owner.userid, "Outing fixture", owner.prefab, "小麦，" .. text,
                { 1, 1, 1, 1 }, false, false)
        end
        give("gears", 3)
        local ok, reply = order("advise", { text = "包里有什么？" })
        assert(ok and reply:find("齿轮×3", 1, true), "advise did not query the bag")
        ok, reply = order("set_goal", { text = "你有什么？" })
        assert(ok and reply:find("齿轮×3", 1, true), "set_goal did not query the bag")
        cmd(owner, "包里有齿轮吗？")
        assert(last_line() == "我包里有 3 个齿轮。", "wrong named supply count")
        say("包里有什么？")
        assert(last_line():find("齿轮×3", 1, true), "public chat did not query the bag")
        give("berries", 2)
        give("berries_juicy", 4)
        cmd(owner, "有多汁浆果吗？")
        assert(last_line() == "我包里有 4 个多汁浆果。", "short alias matched before long one")
        local turn = p.sidekick_turn
        assert(order("set_perms", { key = "cook", enabled = false }))
        assert(order("brain_reply", { turn = turn, reply = "我收到啦！" }) and last_line() == "我收到啦！",
            "permission toggle discarded an in-flight reply")
        inv:FindItem(function(e) return e.prefab == "berries_juicy" end):Remove()

        -- Isolate the landmark candidates from procedurally generated neighbors in this private world.
        local landmark = Outings.ProposeLandmark(p)
        while landmark do
            landmark:Remove()
            landmark = Outings.ProposeLandmark(p)
        end
        local first = place("pond", site(0, 6))
        local second = place("rock2", site(2, 13))
        assert(order("advise", { text = "回营地" }))
        cmd(owner, "今天去哪儿？")
        assert(p.sidekick_directive == "camp" and p.sidekick_proposal.kind == first.prefab
            and last_line():find("池塘", 1, true), "proposal did not preserve current work")
        assert(order("player_chat", { mode = "advice", text = "换个地方" }))
        local prop = p.sidekick_proposal
        local x, _, z = second.Transform:GetWorldPosition()
        assert(prop.kind == second.prefab and prop.x == x and prop.z == z and prop.skipped.pond, "wrong alternate landmark")
        assert(order("set_perms", { key = "follow", enabled = false }))
        ok, reply = order("advise", { text = "走吧" })
        assert(not ok and reply:find("跟随权限关着", 1, true) and not p.sidekick_proposal and p.sidekick_directive == "camp")
        assert(order("set_perms", { key = "follow", enabled = true }))
        cmd(owner, "今天去哪")
        cmd(owner, "换个地方")
        cmd(owner, "走吧")
        assert(p.sidekick_directive == "outing" and p.sidekick_outing.kind == "rock2" and not p.sidekick_proposal)
        local saved = p:GetSaveRecord()
        local restored = place("sidekick_partner", home)
        restored:OnLoad(saved.data)
        assert(restored.sidekick_directive == "outing" and restored.sidekick_outing.label == prop.label
            and restored.sidekick_outing.x == x and restored.sidekick_outing.z == z, "save lost active destination")
        restored:Remove()

        local stage, task, box, soil, farm, can, water_before, pickaxe = "arrival"
        local actions = {}
        p:ListenForEvent("performaction", function(_, data)
            if data and data.action then actions[data.action.action] = true end
        end)
        local timeout = world:DoTaskInTime(55, function()
            error(string.format("outing/roast/beebox/water stalled at %s: %s, state=%s, rock distance=%.1f",
                stage, p.sidekick_job, p.sg.currentstate.name, math.sqrt(p:GetDistanceSqToInst(second))))
        end)
        task = world:DoPeriodicTask(0.15, function()
            if stage == "arrival" and not p.sidekick_directive then
                assert(not p.sidekick_outing and p:GetDistanceSqToInst(second) <= 16
                    and last_line():find("到啦，就是这里", 1, true), "guide did not arrive and announce")
                p.Transform:SetPosition(home:Get())
                -- Exercise an online brain directive as well as direct RPC and player_chat.
                assert(order("brain_reply", { turn = p.sidekick_turn, directive = "outing:propose" }))
                cmd(owner, "走吧")
                assert(p.sidekick_outing.kind == "pond")
                stage = "walking"
            elseif stage == "walking" and p:GetDistanceSqToPoint(home) > 0.25 then
                assert(p.sidekick_directive == "outing" and p:GetDistanceSqToInst(first) > 16, "cancel fixture already arrived")
                cmd(owner, "算了")
                assert(not p.sidekick_directive and not p.sidekick_outing and not p.sidekick_proposal
                    and last_line():find("那就不去啦", 1, true), "cancel left the walk active")
                cmd(owner, "今天去哪")
                assert(p.sidekick_proposal)
                cmd(owner, "回营地")
                cmd(owner, "走吧")
                assert(not p.sidekick_proposal and not p.sidekick_outing and p.sidekick_directive == "camp",
                    "stale proposal overrode a newer task")
                cmd(owner, "各自行动")
                local fire = place("firepit", site(1, 4, p:GetPosition()))
                fire.components.fueled:DoDelta(fire.components.fueled.maxfuel)
                give("smallmeat", 2)
                perms.cook, stage = true, "roast"
            elseif stage == "roast" and inv:Has("berries_cooked", 2) and inv:Has("cookedsmallmeat", 2) then
                assert(actions[G.ACTIONS.COOK] and not inv:Has("berries", 1) and not inv:Has("smallmeat", 1),
                    "food was not roasted with native COOK")
                box = place("beebox", site(2, 5, p:GetPosition()))
                for _ = 1, 6 do assert(box.components.harvestable:Grow()) end
                perms.gather, stage = true, "honey"
            elseif stage == "honey" and inv:Has("honey", 6) then
                assert(actions[G.ACTIONS.HARVEST] and box.components.harvestable.produce == 0, "hive did not harvest")
                soil = site(3, 5, p:GetPosition())
                local tx, ty = world.Map:GetTileCoordsAtPoint(soil:Get())
                world.Map:SetTile(tx, ty, G.WORLD_TILES.FARMING_SOIL)
                place("farm_soil", soil)
                farm = world.components.farming_manager
                assert(not farm:IsSoilMoistAtPoint(soil:Get()), "water fixture started wet")
                can = give("wateringcan")
                can.components.finiteuses:SetPercent(1)
                water_before = can.components.finiteuses:GetUses()
                stage = "water"
            elseif stage == "water" and farm:IsSoilMoistAtPoint(soil:Get()) then
                assert(actions[G.ACTIONS.POUR_WATER_GROUNDTILE] and can.components.finiteuses:GetUses() == water_before - 1,
                    "moisture did not come from one native watering action")
                perms.gather, perms.cook = false, false
                pickaxe = give("pickaxe")
                assert(inv:Equip(pickaxe) and not inv:Has("pickaxe", 1))
                give("rocks", 10)
                give("flint", 5)
                give("twigs", 2)
                p.components.temperature:SetTemperature(35)
                world:PushEvent("ms_setseason", "winter")
                stage = "warmth"
            elseif stage == "warmth" and inv:Has("heatrock", 1) then
                assert(inv:GetEquippedItem(G.EQUIPSLOTS.HANDS) == pickaxe and not inv:Has("rocks", 1)
                    and not inv:Has("flint", 1) and not inv:Has("twigs", 1), "wrong thermal stone costs or equipped tool lost")
                task:Cancel()
                timeout:Cancel()
                print("[SIDEKICK_SCENARIO_PASS] live bag counts and turn, negotiated landmark walk, cancel and save, native roasting, honey harvest and watering, winter thermal stone")
            end
        end)
    end)
end)
