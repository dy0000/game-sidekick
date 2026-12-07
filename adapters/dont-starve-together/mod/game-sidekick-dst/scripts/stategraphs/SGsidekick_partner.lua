require("stategraphs/commonstates")

local actionhandlers = {
    ActionHandler(ACTIONS.CHOP, "chop"),
    ActionHandler(ACTIONS.MINE, "mine"),
    ActionHandler(ACTIONS.DIG, "dig"),
    ActionHandler(ACTIONS.HAMMER, "mine"),
    ActionHandler(ACTIONS.PICK, "pickup"),
    ActionHandler(ACTIONS.PICKUP, "pickup"),
    ActionHandler(ACTIONS.HARVEST, "pickup"),
    ActionHandler(ACTIONS.COOK, "pickup"),
    ActionHandler(ACTIONS.POUR_WATER_GROUNDTILE, "pickup"),
    ActionHandler(ACTIONS.EAT, "eat"),
    ActionHandler(ACTIONS.ADDFUEL, "pickup"),
    ActionHandler(ACTIONS.SMOTHER, "pickup"),
    ActionHandler(ACTIONS.DEPLOY, "pickup"),
    ActionHandler(ACTIONS.PLANTSOIL, "pickup"),
    ActionHandler(ACTIONS.GIVE, "pickup"),
    ActionHandler(ACTIONS.DROP, "pickup"),
    ActionHandler(ACTIONS.STORE, "pickup"),
    ActionHandler(ACTIONS.DRY, "pickup"),
    ActionHandler(ACTIONS.INTERACT_WITH, "pickup"),
    ActionHandler(ACTIONS.HEAL, "pickup"),
    ActionHandler(ACTIONS.FERTILIZE, "pickup"),
    ActionHandler(ACTIONS.FISH, "fishing"),
}

local events = {
    CommonHandlers.OnLocomote(true, true),
    CommonHandlers.OnAttacked(),
    CommonHandlers.OnDeath(),
    CommonHandlers.OnAttack(),
}

local function WorkState(name, tag, animation, hit_frame, sound)
    return State{
        name = name,
        tags = { tag, "working", "busy" },
        onenter = function(inst)
            inst.components.locomotor:Stop()
            inst.AnimState:PlayAnimation(animation .. "_pre")
            inst.AnimState:PushAnimation(animation .. "_loop", false)
            inst.sg:SetTimeout(60 * FRAMES)
        end,
        timeline = {
            TimeEvent(hit_frame * FRAMES, function(inst)
                if inst:PerformBufferedAction() then
                    inst.SoundEmitter:PlaySound(sound)
                end
            end),
        },
        ontimeout = function(inst)
            inst.sg:GoToState("idle")
        end,
        events = {
            EventHandler("animqueueover", function(inst)
                inst.sg:GoToState("idle")
            end),
        },
    }
end

local function CollectFish(inst)
    local rod = inst.sg.statemem.rod
    if not rod:HasCaughtFish() then return end
    local fish = rod.caughtfish
    rod:Collect()
    inst.components.inventory:GiveItem(fish)
    if inst.sidekick_directive == "fish" then
        inst:FinishDirective("钓到鱼啦！")
    end
end

local states = {
    State{
        name = "idle",
        tags = { "idle", "canrotate" },
        onenter = function(inst)
            inst.AnimState:PlayAnimation("idle_loop", true)
            -- The brain may queue the next destination after an action's hit
            -- frame but before its animation finishes. Stop() erases that
            -- destination and leaves DoAction waiting on an orphaned action.
            if inst.components.locomotor:WantsToMoveForward() then
                inst:PushEvent("locomote")
            else
                inst.components.locomotor:StopMoving()
            end
        end,
    },

    -- Impact frames include the native wind-up (14 chop, 9 pickaxe frames).
    WorkState("chop", "chopping", "chop", 16, "dontstarve/wilson/use_axe_tree"),
    WorkState("mine", "mining", "pickaxe", 16, "dontstarve/wilson/use_pick_rock"),
    WorkState("dig", "digging", "shovel", 25, "dontstarve/wilson/dig"),

    State{
        name = "fishing",
        tags = { "fishing", "busy" },
        onenter = function(inst)
            inst.components.locomotor:Stop()
            inst.sg.statemem.rod = inst:GetBufferedAction().invobject.components.fishingrod
            inst.AnimState:PlayAnimation("fishing_pre")
            inst.AnimState:PushAnimation("fishing_cast", false)
            inst.AnimState:PushAnimation("fishing_idle", true)
            inst.sg:SetTimeout(42)
        end,
        timeline = {
            TimeEvent(15 * FRAMES, function(inst)
                if inst:PerformBufferedAction() then
                    inst.sg.statemem.rod:WaitForFish()
                else
                    inst.sg:GoToState("idle")
                end
            end),
        },
        events = {
            EventHandler("fishingnibble", function(inst)
                local rod = inst.sg.statemem.rod
                if rod.target:IsValid() and rod.target:HasTag("fishable")
                    and rod.target.components.fishable:GetFishPercent() > 0 then
                    rod:Hook()
                    rod:Reel()
                else
                    inst.sg:GoToState("idle")
                end
            end),
            EventHandler("fishingcatch", function(inst, data)
                inst.sg:GoToState("catchfish", { rod = inst.sg.statemem.rod, build = data.build })
            end),
            EventHandler("fishingcancel", function(inst) inst.sg:GoToState("idle") end),
        },
        ontimeout = function(inst) inst.sg:GoToState("idle") end,
        onexit = function(inst)
            local rod = inst.sg.statemem.rod
            if rod:IsFishing() and not rod:HasCaughtFish() then rod:StopFishing() end
            inst:ClearBufferedAction()
        end,
    },

    State{
        name = "catchfish",
        tags = { "fishing", "catchfish", "busy" },
        onenter = function(inst, data)
            inst.sg.statemem.rod = data.rod
            inst.AnimState:PlayAnimation("fish_catch")
            inst.AnimState:OverrideSymbol("fish01", data.build, "fish01")
            inst.sg:SetTimeout(32 * FRAMES)
        end,
        timeline = { TimeEvent(24 * FRAMES, CollectFish) },
        ontimeout = function(inst) inst.sg:GoToState("idle") end,
        onexit = function(inst)
            CollectFish(inst)
            inst.AnimState:ClearOverrideSymbol("fish01")
        end,
    },

    State{
        name = "pickup",
        tags = { "doing", "busy" },
        onenter = function(inst)
            inst.components.locomotor:Stop()
            inst.AnimState:PlayAnimation("pickup")
            inst.AnimState:PushAnimation("pickup_pst", false)
            inst.sg:SetTimeout(12 * FRAMES)
        end,
        timeline = {
            TimeEvent(4 * FRAMES, function(inst)
                inst:PerformBufferedAction()
            end),
        },
        ontimeout = function(inst)
            if inst.bufferedaction then
                inst:PerformBufferedAction()
            end
            inst.sg:GoToState("idle")
        end,
        events = {
            EventHandler("animqueueover", function(inst)
                inst.sg:GoToState("idle")
            end),
        },
    },

    State{
        name = "eat",
        tags = { "busy" },
        onenter = function(inst)
            inst.components.locomotor:Stop()
            inst.AnimState:PlayAnimation("eat")
            inst.sg:SetTimeout(18 * FRAMES)
        end,
        timeline = {
            TimeEvent(6 * FRAMES, function(inst)
                inst:PerformBufferedAction()
            end),
        },
        ontimeout = function(inst)
            inst.sg:GoToState("idle")
        end,
        events = {
            EventHandler("animover", function(inst)
                inst.sg:GoToState("idle")
            end),
        },
    },

    State{
        name = "attack",
        tags = { "attack", "notalking", "abouttoattack", "busy" },
        onenter = function(inst)
            inst.components.locomotor:Stop()
            inst.components.combat:StartAttack()
            inst.AnimState:PlayAnimation("atk")
        end,
        timeline = {
            TimeEvent(8 * FRAMES, function(inst)
                inst.components.combat:DoAttack()
                inst.sg:RemoveStateTag("abouttoattack")
            end),
        },
        events = {
            EventHandler("animover", function(inst)
                inst.sg:GoToState("idle")
            end),
        },
    },

    State{
        name = "hit",
        tags = { "busy" },
        onenter = function(inst)
            inst.components.locomotor:Stop()
            inst.AnimState:PlayAnimation("hit")
        end,
        events = {
            EventHandler("animover", function(inst)
                inst.sg:GoToState("idle")
            end),
        },
    },

    State{
        name = "death",
        tags = { "busy" },
        onenter = function(inst)
            inst.components.locomotor:Stop()
            inst.AnimState:PlayAnimation("death")
        end,
    },
}

CommonStates.AddRunStates(states, nil, {
    startrun = "run_pre",
    run = "run_loop",
    stoprun = "run_pst",
})

CommonStates.AddWalkStates(states, nil, {
    startwalk = "run_pre",
    walk = "run_loop",
    stopwalk = "run_pst",
})

return StateGraph("sidekick_partner", states, events, "idle", actionhandlers)
