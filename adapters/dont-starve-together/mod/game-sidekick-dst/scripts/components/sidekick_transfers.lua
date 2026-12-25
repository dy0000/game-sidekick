-- Travel records live in the same shard snapshot as the partner entities.
-- Each crossing increments the partner's generation, including a return trip.
local Transfers = Class(function(self, inst)
    self.inst = inst
    self.latest, self.outgoing, self.waiting = {}, {}, {}
    self.durable = {}
    self.remote_rosters = {}
    self.auto_summoned_once = false
end)

function Transfers:Send(payload, to)
    local id = payload.sidekick_id
    local n = (self.latest[id] or 0) + 1
    self.latest[id], self.waiting[id] = n, nil
    local entry = {generation=n, to=tostring(to), payload=payload}
    self.outgoing[id] = entry
    return entry
end

function Transfers:Receive(payload, n)
    local id = payload.sidekick_id
    if n <= (self.latest[id] or 0) then return false end
    self.latest[id], self.waiting[id], self.outgoing[id] = n, payload, nil
    return true
end

function Transfers:OnSave()
    -- The engine increments this snapshot number after writing the world.
    self:CheckSaved()
    self.saving = {snapshot=TheNet:GetCurrentSnapshot(), revisions=shallowcopy(self.latest)}
    return {latest=self.latest, outgoing=self.outgoing, waiting=self.waiting,
            remote_rosters=self.remote_rosters, auto_summoned_once=self.auto_summoned_once}
end

function Transfers:CheckSaved()
    if self.saving and TheNet:GetCurrentSnapshot() > self.saving.snapshot then
        self.durable, self.saving = self.saving.revisions, nil
    end
end

function Transfers:OnLoad(data)
    if not data then return end
    self.latest, self.outgoing, self.waiting = data.latest or {}, data.outgoing or {}, data.waiting or {}
    self.remote_rosters = data.remote_rosters or {}
    self.auto_summoned_once = data.auto_summoned_once == true
    self.durable = shallowcopy(self.latest)
end

return Transfers
