-- @scenario hub=false fixture=none : Exercise public chat routing, the HUD and minimap.
-- Use the real chat dispatch, registered RPC handler, netvar and work targets.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local mgr = GLOBAL.SidekickManager
        local pos = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local function place(prefab, dx, dz)
            local inst = GLOBAL.SpawnPrefab(prefab)
            inst.Transform:SetPosition(pos.x + dx, 0, pos.z + dz)
            inst.entity:SetCanSleep(false)
            return inst
        end
        local owner = place("wilson", 0, 0)
        owner.userid = "ui-chat-owner"
        local guest = place("willow", 0, -2)
        guest.userid = "ui-chat-guest"
        local ui = GLOBAL.GetModRPCHandler(modname, "ui_action")
        ui(owner, "summon")
        ui(owner, "summon")
        ui(guest, "summon")
        local p, q, other = mgr.partners[1], mgr.partners[2], mgr.partners[3]
        assert(p.sidekick_owner == owner.userid and q.sidekick_name == "阿渔" and other.sidekick_owner == guest.userid)
        p:StopBrain()
        q:StopBrain()
        other:StopBrain()

        -- SetIcon has no getter. Record what is sent to both live components.
        local function record_icon(inst)
            local minimap = assert(inst.MiniMapEntity, "entity has no minimap component")
            local icon
            inst.MiniMapEntity = { SetIcon = function(_, name) icon = name; minimap:SetIcon(name) end }
            return function()
                inst.MiniMapEntity = minimap
                return icon
            end
        end
        local local_icon = record_icon(p)
        local global_icon = record_icon(p.sidekick_mapicon)
        p:ApplyAppearance("wendy")
        assert(local_icon() == "wendy.png" and global_icon() == "wendy.png", "appearance did not update both map portraits")

        local info = GLOBAL.KnownModIndex:GetModInfo(modname)
        assert(info.icon == "modicon.tex" and info.icon_atlas and info.iconpath, "mod icon atlas was rejected")

        local function say(player, message, whisper, emote)
            GLOBAL.Networking_Say(player.GUID, player.userid, "UI fixture", player.prefab, message,
                { 1, 1, 1, 1 }, whisper == true, emote == true)
        end
        say(owner, "小麦，暂停")
        assert(p.sidekick_paused and not q.sidekick_paused, "named chat did not pause the selected partner")
        assert(GLOBAL.ChatHistory:GetChatMessageAtIndex(1).message == "小麦，暂停", "vanilla chat history lost the command")
        say(owner, "小麦，恢复")
        assert(not p.sidekick_paused, "named chat did not resume")
        -- Legacy transfers can leave two owners with the same display name.
        local original = other.sidekick_name
        other.sidekick_name = p.sidekick_name
        say(guest, "小麦，暂停")
        assert(other.sidekick_paused and not p.sidekick_paused, "public chat selected the wrong owner")
        local command = GLOBAL.GetModRPCHandler(modname, "ai_command")
        command(guest, "@小麦 恢复")
        assert(not other.sidekick_paused and not p.sidekick_paused, "slash command missed the guest's partner")
        command(guest, "@" .. p.sidekick_id .. " 暂停")
        assert(not p.sidekick_paused, "guest controlled another player's partner by ID")
        other.sidekick_name = original
        say(owner, "小麦暂停", false, true)
        say(owner, "小麦暂停", true)
        say(owner, "/小麦暂停")
        assert(not p.sidekick_paused, "private, slash or emote chat was treated as a public command")
        say(owner, "大家一起行动")
        assert(p.sidekick_directive == "follow" and q.sidekick_directive == "follow"
            and other.sidekick_directive == nil, "broadcast did not respect partner ownership")
        say(owner, "大家各自行动")
        assert(p.sidekick_directive == nil and q.sidekick_directive == nil, "broadcast did not release following")
        say(owner, "阿渔暂停")
        assert(q.sidekick_paused, "name without separator did not route")

        local id = p.sidekick_id
        ui(owner, "pause", id)
        assert(p.sidekick_paused)
        ui(guest, "resume", id)
        assert(p.sidekick_paused, "unowned partner accepted a management RPC")
        ui(owner, "resume", id)
        assert(not p.sidekick_paused)
        ui(owner, "set_perms", id, "combat:1")
        ui(owner, "set_perms", id, "store:0")
        assert(p.sidekick_perms.combat and not p.sidekick_perms.store)
        ui(owner, "follow", id)
        assert(p.sidekick_directive == "follow")
        ui(owner, "free", id)
        assert(p.sidekick_directive == nil)
        ui(owner, "camp", id)
        assert(p.sidekick_directive == "camp")
        local dismissed_icon = q.sidekick_mapicon
        ui(owner, "dismiss", q.sidekick_id)

        world:DoTaskInTime(1.6, function()
            local summary = GLOBAL.json.decode(world.net.sidekick_summary:value())
            local s = summary[1]
            assert(not q:IsValid() and #summary == 2, "dismissed partner is still online")
            assert(not dismissed_icon:IsValid() and p:GetDistanceSqToInst(p.sidekick_mapicon) < .01,
                "global marker did not follow the partner or outlived dismissal")
            assert(s.id == id and s.name == "小麦" and s.hp == 150 and s.max_hp == 150
                and s.hunger > 0 and s.max_hunger == 150 and s.job == "回营"
                and not s.paused and s.directive == "camp" and s.perms.combat and not s.perms.store,
                "replicated JSON summary did not describe the live partner")

            local function work(target, tool, action, state, animation, next_work)
                local workable = target.components.workable
                local before = workable.workleft
                local held = GLOBAL.SpawnPrefab(tool)
                p.components.inventory:Equip(held)
                p.Transform:SetPosition(pos:Get())
                local saw_pre, saw_hit
                p:ListenForEvent("newstate", function(_, data)
                    if data.statename == state then saw_pre = p.AnimState:IsCurrentAnimation(animation .. "_pre") end
                end)
                p:ListenForEvent("performaction", function(_, data)
                    if data.action.action == action then saw_hit = p.AnimState:IsCurrentAnimation(animation .. "_loop") end
                end)
                p:PushBufferedAction(GLOBAL.BufferedAction(p, target, action, held))
                world:DoTaskInTime(1.7, function()
                    assert(saw_pre and saw_hit, state .. " did not use the vanilla wind-up and swing")
                    assert(workable.workleft < before and p.sg.currentstate.name == "idle",
                        state .. " did not hit the real target and return to idle")
                    next_work()
                end)
            end
            work(place("evergreen_tall", 1.5, 0), "axe", GLOBAL.ACTIONS.CHOP, "chop", "chop", function()
                work(place("rock1", -1.5, 0), "pickaxe", GLOBAL.ACTIONS.MINE, "mine", "pickaxe", function()
                    print("[SIDEKICK_SCENARIO_PASS] minimap portraits, vanilla public chat, owned UI actions, replicated summary, chop and mine")
                end)
            end)
        end)
    end)
end)
