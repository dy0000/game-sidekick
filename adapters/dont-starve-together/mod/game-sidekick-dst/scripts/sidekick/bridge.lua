-- Local HTTP sync bridge between DST server (TheSim:QueryServer) and Game Sidekick Hub.
-- 100% optional: if the local Hub is not running, the mod silently backs off and partners
-- continue working autonomously with their built-in Lua survival brain.

local Policy = require("sidekick/policy")

local ok_cfg, loaded_cfg = pcall(require, "sidekick/bridge_config")
local BridgeConfig = ok_cfg and type(loaded_cfg) == "table" and loaded_cfg or {
    enabled = true,
    host = "127.0.0.1",
    port = 6199,
    token = "",
}

local SidekickBridge = {}
SidekickBridge.__index = SidekickBridge

function SidekickBridge.New(manager, port_override)
    local self = setmetatable({}, SidekickBridge)
    self.manager = manager
    self.host = BridgeConfig.host or "127.0.0.1"
    self.port = (port_override and port_override > 0 and port_override) or tonumber(BridgeConfig.port) or 6199
    self.token = tostring(BridgeConfig.token or "")
    self.enabled = BridgeConfig.enabled ~= false
    self.session_id = "dst-" .. tostring(os.time()) .. "-" .. tostring(math.random(1000, 9999))
    self.in_flight = false
    self.fail_count = 0
    self.connected = false
    self.next_sync_at = 0
    self.pending_events = {}
    self.pending_acks = {}
    self.event_counter = 0
    return self
end

function SidekickBridge:Url()
    return string.format("http://%s:%d/api/adapter/dont-starve-together/sync", self.host, self.port)
end

function SidekickBridge:QueueEvent(kind, actor_id, actor_name, text, extra)
    self.event_counter = self.event_counter + 1
    local ev = {
        id = self.session_id .. ":" .. tostring(self.event_counter),
        kind = tostring(kind or "milestone"),
        actor_id = tostring(actor_id or "host"),
        actor_name = tostring(actor_name or "AI 伙伴"),
        text = tostring(text or ""),
    }
    if type(extra) == "table" then
        for k, v in pairs(extra) do
            ev[k] = v
        end
    end
    table.insert(self.pending_events, ev)
    if #self.pending_events > 40 then
        table.remove(self.pending_events, 1)
    end
end

function SidekickBridge:QueueAck(order_id, accepted, detail, actor_id, actor_name)
    table.insert(self.pending_acks, {
        order_id = tostring(order_id or ""),
        accepted = accepted == true,
        detail = tostring(detail or ""),
        actor_id = tostring(actor_id or "host"),
        actor_name = tostring(actor_name or "房主"),
    })
    if #self.pending_acks > 40 then
        table.remove(self.pending_acks, 1)
    end
end

function SidekickBridge:Start(world)
    if not self.enabled or not world or not world.ismastersim then
        return
    end
    self.task = world:DoStaticPeriodicTask(1.0, function()
        self:Tick()
    end)
end

function SidekickBridge:Tick()
    if not self.enabled or self.in_flight then
        return
    end
    local now = GetStaticTime()
    if now < self.next_sync_at then
        return
    end
    if not TheSim or not TheSim.QueryServer or not json then
        return
    end

    local payload = self.manager:BuildSyncPayload(self.session_id, self.pending_events, self.pending_acks)
    if #self.token > 0 then
        payload.token = self.token
    end
    local sent_events = #self.pending_events
    local sent_acks = #self.pending_acks

    local ok_enc, body = pcall(json.encode, payload)
    if not ok_enc or type(body) ~= "string" then
        return
    end

    self.in_flight = true
    TheSim:QueryServer(
        self:Url(),
        function(result, isSuccessful, resultCode)
            self.in_flight = false
            local was_connected = self.connected
            local was_model_enabled = self.manager.hub_model_enabled
            local response
            if isSuccessful and resultCode == 200 and type(result) == "string" and #result > 0 then
                self.fail_count = 0
                self.next_sync_at = GetStaticTime() + 1.5
                -- Clear delivered batches
                for _ = 1, sent_events do table.remove(self.pending_events, 1) end
                for _ = 1, sent_acks do table.remove(self.pending_acks, 1) end

                local ok_dec, resp = pcall(json.decode, result)
                if ok_dec and type(resp) == "table" then
                    response = resp
                end
            else
                -- Silent backoff when Hub is closed; partners keep running offline.
                self.fail_count = self.fail_count + 1
                local wait = self.fail_count <= 2 and 3.0 or 10.0
                self.next_sync_at = GetStaticTime() + wait
            end
            self.connected = response ~= nil
            self.manager.hub_model_enabled = self.connected and type(response.config) == "table"
                and response.config.model_enabled == true
            if self.connected ~= was_connected or self.manager.hub_model_enabled ~= was_model_enabled then
                self.manager:PublishHubStatus()
            end
            if response then self:HandleResponse(response) end
        end,
        "POST",
        body
    )
end

function SidekickBridge:HandleResponse(resp)
    if type(resp.config) == "table" then
        if type(resp.config.auto_summon) == "boolean" then
            self.manager:SetAutoSummon(resp.config.auto_summon, true)
        end
        if type(resp.config.persona) == "table" and type(resp.config.persona.name) == "string" then
            self.manager:UpdateDefaultPersona(resp.config.persona.name)
        end
    end

    if type(resp.orders) == "table" then
        for _, order in ipairs(resp.orders) do
            if type(order) == "table" then
                local ok, detail, actor_id, actor_name = self.manager:ApplyOrder(order)
                if order.order_id and ok ~= nil then
                    self:QueueAck(order.order_id, ok, detail, actor_id, actor_name)
                end
            end
        end
    end
end

return SidekickBridge
