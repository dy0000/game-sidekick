-- Pure Lua domain policy for Game Sidekick DST partners.
-- Zero GLOBAL / TheWorld dependency so rules can be unit-tested offline.

local Policy = {}

Policy.DEFAULT_NAMES = { "小麦", "阿渔", "小石", "小禾" }
Policy.DEFAULT_BUILDS = { "wilson", "willow", "wendy", "wolfgang", "wx78" }

Policy.PERMISSION_KEYS = {
    "gather",
    "chop",
    "mine",
    "fuel_fire",
    "store",
    "follow",
    "cook",
    "combat",
}

function Policy.DefaultPermissions(allow_combat)
    return {
        gather = true,
        chop = true,
        mine = true,
        fuel_fire = true,
        store = true,
        follow = true,
        cook = false,
        combat = allow_combat == true,
    }
end

function Policy.NormalizePermissions(raw, allow_combat)
    local p = Policy.DefaultPermissions(allow_combat)
    if type(raw) == "table" then
        for _, k in ipairs(Policy.PERMISSION_KEYS) do
            if type(raw[k]) == "boolean" then
                p[k] = raw[k]
            end
        end
    end
    return p
end

function Policy.EnabledPermissionList(perms)
    local out = {}
    for _, k in ipairs(Policy.PERMISSION_KEYS) do
        if perms and perms[k] then
            table.insert(out, k)
        end
    end
    return out
end

function Policy.DefaultPartnerName(index)
    local n = #Policy.DEFAULT_NAMES
    local idx = ((tonumber(index) or 0) % n) + 1
    return Policy.DEFAULT_NAMES[idx]
end

function Policy.DefaultPartnerBuild(index, preferred)
    if type(preferred) == "string" and #preferred > 0 and (tonumber(index) or 0) == 0 then
        return preferred
    end
    local n = #Policy.DEFAULT_BUILDS
    local idx = ((tonumber(index) or 0) % n) + 1
    return Policy.DEFAULT_BUILDS[idx]
end

function Policy.ShouldRetreatLowHp(hp_pct)
    return (tonumber(hp_pct) or 1) < 0.35
end

function Policy.ShouldEatFood(hunger_pct, hp_pct)
    return (tonumber(hunger_pct) or 1) < 0.45 or (tonumber(hp_pct) or 1) < 0.50
end

function Policy.IsDarkPhase(phase)
    return phase == "dusk" or phase == "night"
end

function Policy.ShouldFuelFire(phase, perms, has_fuel, fire_low)
    if not (perms and perms.fuel_fire) then
        return false
    end
    if not has_fuel then
        return false
    end
    return fire_low == true or Policy.IsDarkPhase(phase)
end

function Policy.ShouldStoreInventory(perms, free_slots, directive)
    if not (perms and perms.store) then
        return false
    end
    if directive == "store" then
        return true
    end
    return (tonumber(free_slots) or 15) <= 2
end

function Policy.ChooseWorkIntent(state)
    if not state or state.paused then
        return "paused"
    end
    if Policy.ShouldRetreatLowHp(state.hp_pct) then
        return "retreat"
    end
    if state.has_edible and Policy.ShouldEatFood(state.hunger_pct, state.hp_pct) then
        return "eat"
    end
    if Policy.ShouldFuelFire(state.phase, state.perms, state.has_fuel, state.fire_low) then
        return "fuel_fire"
    end
    if state.perms and state.perms.combat and state.hostile_nearby and (tonumber(state.hp_pct) or 1) >= 0.40 then
        return "combat"
    end

    local d = state.directive
    if d == "camp" then return "camp" end
    if d == "follow" and state.perms and state.perms.follow then return "follow" end
    if d == "chop" and state.perms and state.perms.chop then return "chop" end
    if d == "mine" and state.perms and state.perms.mine then return "mine" end
    if d == "gather" and state.perms and state.perms.gather then return "gather" end
    if d == "cook" and state.perms and state.perms.cook then return "cook" end
    if Policy.ShouldStoreInventory(state.perms, state.free_slots, d) and state.has_chest then
        return "store"
    end

    if state.perms then
        if state.perms.gather then return "gather" end
        if state.perms.chop then return "chop" end
        if state.perms.mine then return "mine" end
    end
    return "free"
end

-- Multi-AI soft-lock claim table so 2+ DST partners don't fight over the same tree/bush/rock.
function Policy.NewClaimTable()
    local claims = {}
    local tbl = {}

    function tbl:Prune(now)
        for target_id, entry in pairs(claims) do
            if entry.expires <= now then
                claims[target_id] = nil
            end
        end
    end

    function tbl:Acquire(partner_id, target_id, now, ttl)
        if not target_id then return false end
        self:Prune(now)
        local cur = claims[target_id]
        if cur and cur.owner ~= partner_id and cur.expires > now then
            return false
        end
        claims[target_id] = { owner = partner_id, expires = now + (ttl or 12) }
        return true
    end

    function tbl:IsClaimedByOther(partner_id, target_id, now)
        if not target_id then return false end
        local cur = claims[target_id]
        return cur ~= nil and cur.owner ~= partner_id and cur.expires > now
    end

    function tbl:ReleasePartner(partner_id)
        for target_id, entry in pairs(claims) do
            if entry.owner == partner_id then
                claims[target_id] = nil
            end
        end
    end

    return tbl
end

return Policy
