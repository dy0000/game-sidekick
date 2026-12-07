-- @scenario hub=false fixture=none : Open a private room for manual client HUD verification.
-- Only runs when loaded into the real remote client as the server's mod.
-- No player prefab or mock caller: use the actual local player and UI command
-- parsing. The companion's talker event is observed on this same client.
AddPrefabPostInit("sidekick_partner", function(inst)
    if GLOBAL.TheWorld.ismastersim then return end
    inst:ListenForEvent("ontalk", function()
        print("[SIDEKICK_CLIENT] partner speech rendered", inst.GUID)
    end)
end)
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:ListenForEvent("ms_playerjoined", function()
        print("[SIDEKICK_SERVER] network player joined")
    end)
end)
