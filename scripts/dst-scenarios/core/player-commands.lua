-- @scenario hub=false fixture=none : Handle player commands and ordered work.
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local mgr = GLOBAL.SidekickManager
        local portal = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal")
        local caller = GLOBAL.SpawnPrefab("wilson")
        caller.userid = "qa-owner"
        caller.Transform:SetPosition(portal.Transform:GetWorldPosition())
        assert(mgr:SummonPartner(caller, "小麦"))
        assert(mgr:SummonPartner(caller, "阿渔"))
        local a, b = mgr:FindPartner("小麦", caller), mgr:FindPartner("阿渔", caller)
        local rpc = GLOBAL.MOD_RPC[modname].ai_command
        local cmd = GLOBAL.MOD_RPC_HANDLERS[modname][rpc.id]
        cmd(caller, "@小麦 开启战斗")
        assert(a.sidekick_perms.combat and not b.sidekick_perms.combat, "named combat enable")
        cmd(caller, "@小麦 关闭战斗")
        assert(not a.sidekick_perms.combat, "named combat disable")
        cmd(caller, "@无人 暂停")
        assert(not a.sidekick_paused and not b.sidekick_paused, "unknown target")
        cmd(caller, "@阿渔 暂停")
        assert(not a.sidekick_paused and b.sidekick_paused, "named pause")
        cmd(caller, "@阿渔 恢复")
        assert(not b.sidekick_paused, "named resume")
        cmd(caller, "@阿渔 一起行动")
        assert(b.sidekick_directive == "follow" and a.sidekick_directive == nil, "named together mode")
        cmd(caller, "@阿渔 各自行动")
        assert(b.sidekick_directive == nil, "did not return to independent activity")
        cmd(caller, "@小麦 帮我砍 3 个木头")
        assert(a.sidekick_order and a.sidekick_order.remaining == 3)
        local order, old = a.sidekick_order, a.sidekick_turn
        cmd(caller, "@小麦 暂停")
        assert(not mgr:ApplyOrder({op="brain_reply", turn=old, directive="mine", reply="旧回复"}, a))
        assert(a.sidekick_paused and a.sidekick_conversation[#a.sidekick_conversation].text ~= "旧回复")
        cmd(caller, "@小麦 恢复")
        cmd(caller, "@小麦 我们有 6 根木头吗？")
        assert(not a.sidekick_paused and a.sidekick_directive == "order" and a.sidekick_order == order
            and a.sidekick_conversation[#a.sidekick_conversation].text:find("我包里有"), "inventory question or resume replaced work")
        assert(mgr:ApplyOrder({op="set_perms",peer_id=a.sidekick_id,key="mine",enabled=false}))
        local advice = {op="advise",peer_id=a.sidekick_id,text="去挖矿"}
        assert(not mgr:ApplyOrder(advice) and a.sidekick_order.remaining == 3, "denied advice replaced the order")
        assert(mgr:ApplyOrder({op="set_perms",peer_id=a.sidekick_id,key="mine",enabled=true}))
        assert(mgr:ApplyOrder(advice) and a.sidekick_directive == "mine" and a.sidekick_order == nil, "permitted advice did not switch activities")
        print("[SIDEKICK_SCENARIO_PASS] targeted commands; two live partner entities")
    end)
end)
