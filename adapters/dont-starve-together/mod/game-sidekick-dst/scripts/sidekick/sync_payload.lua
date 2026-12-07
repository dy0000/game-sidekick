-- Snapshot the authoritative local and relayed shard state for the Hub and HUD.
local GLOBAL = _G
local SidekickManager = require("sidekick/manager")
local Policy = require("sidekick/policy")
local Outings = require("sidekick/outings")

local SyncPayload = {}

function SyncPayload.InitPartnerSummary(net)
    local summary = GLOBAL.net_string(net.GUID, "sidekick.summary", "sidekick_summary_dirty")
    net.sidekick_summary = summary
    if not GLOBAL.TheWorld.ismastersim then return end
    net:DoPeriodicTask(1.5, function()
        SidekickManager:PrunePartners()
        local partners = {}
        for i, p in ipairs(SidekickManager.partners) do
            local health, hunger = p.components.health, p.components.hunger
            partners[i] = {
                id = p.sidekick_id, name = p.sidekick_name, owner = p.sidekick_owner,
                hp = math.floor(health.currenthealth + 0.5), max_hp = health.maxhealth,
                hunger = math.floor(hunger.current + 0.5), max_hunger = hunger.max,
                job = p.sidekick_job, paused = p.sidekick_paused,
                directive = p.sidekick_directive or "free", perms = p.sidekick_perms,
                bag = p:BagSummary(4), build = p.sidekick_build,
            }
        end
        local encoded = GLOBAL.json.encode(partners)
        if encoded ~= summary:value() then summary:set(encoded) end
    end, 0)
end

function SidekickManager:BuildSyncPayload(session_id, events, acks)
    self:PrunePartners()
    local world = GLOBAL.TheWorld
    local state = world.state
    local host = self:FindHostPlayer()
    local hx, hz = 0, 0
    local host_name = "房主"
    if host and host:IsValid() then
        local x, _, z = host.Transform:GetWorldPosition()
        hx, hz = math.floor(x + 0.5), math.floor(z + 0.5)
        host_name = host:GetDisplayName() or "房主"
    end

    local peers, seen = {}, {}
    for _, p in ipairs(self.partners) do
        local px, _, pz = p.Transform:GetWorldPosition()
        local scene = Outings.Scene(p)
        seen[p.sidekick_id] = true
        table.insert(peers, {
            actor_id = p.sidekick_id,
            name = p.sidekick_name,
            persona = p.sidekick_persona,
            running = not p.sidekick_paused,
            turn = p.sidekick_turn or 0,
            phase = p.sidekick_paused and "paused" or "running",
            shard_id = GLOBAL.TheShard:GetShardId(),
            location = world:HasTag("cave") and "洞穴" or "地表",
            tile = { math.floor(px + 0.5), math.floor(pz + 0.5) },
            vitals = {
                hp = math.floor(p.components.health.currenthealth + 0.5),
                max_hp = math.floor(p.components.health.maxhealth + 0.5),
                energy = math.floor(p.components.hunger.current + 0.5),
                max_energy = math.floor(p.components.hunger.max + 0.5),
            },
            free_slots = p:FreeBagSlots(),
            supplies = scene.supplies,
            bag_summary = scene.bag_summary,
            holding = scene.holding,
            gear = scene.gear,
            wetness = scene.wetness,
            temperature = scene.temperature,
            nearby_teammate = scene.nearby_teammate,
            landmark = scene.landmark,
            nearby_landmarks = scene.nearby_landmarks,
            camp_structures = scene.camp_structures,
            pending_proposal = scene.pending_proposal,
            active_outing = scene.active_outing,
            storage = scene.storage,
            threat = scene.threat,
            activity = scene.activity,
            conversation = p.sidekick_conversation,
            active_job = p.sidekick_job or "自主求生",
            goal = p.sidekick_goal or "",
            permissions = Policy.EnabledPermissionList(p.sidekick_perms),
            verified_ledger = p.sidekick_work,
        })
    end

    local day = (state.cycles or 0) + 1
    local season = state.season or "autumn"
    local phase = state.phase or "day"
    local season_cn = ({ autumn = "秋", winter = "冬", spring = "春", summer = "夏" })[season] or season
    local phase_cn = ({ day = "白天", dusk = "黄昏", night = "黑夜" })[phase] or phase

    local payload = {
        session_id = session_id,
        world_id = tostring(world.meta and world.meta.session_identifier or "dst_world"),
        clock = {
            day = day,
            season = season,
            phase = phase,
            raining = state.israining,
            date = string.format("第 %d 天 · %s · %s", day, season_cn, phase_cn),
        },
        host = {
            name = host_name,
            location = world:HasTag("cave") and "洞穴" or "永恒领域",
            tile = { hx, hz },
        },
        peers = peers,
        game_data = {
            online_count = #(GLOBAL.AllPlayers or {}),
            partner_count = #peers,
            auto_summon = self.auto_summon,
            season = season_cn,
            phase = phase_cn,
        },
        events = events,
        acks = acks,
    }
    if self.bridge then
        local snapshots = self:RemoteSnapshots()
        local host_shard = self:RemoteHostShard(host)
        if host_shard then payload.host = snapshots[host_shard].host end
        for _, snapshot in pairs(snapshots) do
            payload.game_data.online_count = payload.game_data.online_count + snapshot.online_count
            for _, peer in ipairs(snapshot.peers) do
                if not seen[peer.actor_id] then
                    peers[#peers + 1] = peer
                    seen[peer.actor_id] = true
                end
            end
        end
        payload.game_data.partner_count = #peers
    end
    return payload, host
end

return SyncPayload
