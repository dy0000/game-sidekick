local adapter = (arg[0]:gsub("\\", "/")):match("^(.*)/tests/run%.lua$") or "."
package.path = adapter .. "/mod/game-sidekick-dst/scripts/?.lua;" .. package.path

local Policy = require("sidekick/policy")
local Supplies = require("sidekick/supplies")
local Outings = require("sidekick/outings")
local Commands = require("sidekick/commands")
local Orders = require("sidekick/orders")
local Manager = require("sidekick/manager")

local perms = Policy.NormalizePermissions({ gather = false, fuel_fire = true }, false)
assert(not perms.gather and not perms.combat)
assert(Policy.ChooseWorkIntent({ perms = perms, hp_pct = 0.30, phase = "night", has_fuel = true }) == "retreat")
assert(Policy.ChooseWorkIntent({ perms = perms, hp_pct = 0.90, phase = "night", has_fuel = true }) == "fuel_fire")
local claims = Policy.NewClaimTable()
assert(claims:Acquire("first", "tree", 0, 2))
assert(not claims:Acquire("second", "tree", 1, 2))
assert(claims:Acquire("second", "tree", 2, 2))

local op, prefab, count = Supplies.Parse("给我 120 个多汁浆果！")
assert(op == "give" and prefab == "berries_juicy" and count == 99)
assert(Supplies.Parse("给我未知物资") == nil)
assert(Supplies.Parse("查背包。") == "bag")
assert(Outings.Parse("  附近有什么？") == "propose")
assert(Outings.Parse("换个地方!") == "change")
assert(Outings.Parse("不去。") == "cancel")
assert(Outings.Parse("这是一句普通聊天") == nil)

local function check(text, action, argument, value)
    local op, arg, v = Commands.Parse(text)
    assert(op == action and arg == argument and v == value, text)
end
check("一起行动", "activity", "follow", "好嘞，咱们一起行动，我跟紧你并沿路照应！")
check("建冷火坑", "build", "coldfirepit")
check("今天去哪儿？", "outing", "propose")
check("给我 5 个木头", "give", "log", 5)
check("背包里还有几根木头？", "inventory", "log")
check("关闭挖矿", "activity", "mine", "好嘞，我去敲点石头和燧石！")
check("开启战斗", "combat_on")
check("开启做饭", "activity", "cook", "好嘞，我去锅边做顿肉丸！")
check("打开跟随", "activity", "follow", "好嘞，咱们一起行动，我跟紧你并沿路照应！")
check("打开砍树", "activity", "chop", "明白，我去砍点木头囤起来！")
check("开启烹饪", "cook_permission", true, "已开启烹饪。")
check("不要建箱子", nil)
check("你想去哪儿？", nil)
local task, product, quantity = Commands.Parse("帮我收集 150 个树枝")
assert(task == "order" and product[2] == "twigs" and quantity == 99)

local function noop() end
local partner = {
    sidekick_id = "partner", sidekick_name = "小麦",
    sidekick_directive = "outing", sidekick_outing = {}, sidekick_paused = true,
    sidekick_perms = { combat = false, cook = false, follow = true },
    components = { combat = { DropTarget = noop }, locomotor = { Clear = noop, Stop = noop } },
    sg = { HasStateTag = function() return false end },
    FinishDirective = function(p) p.sidekick_directive = nil end,
    ClearBufferedAction = function(p) p.stopped = true end,
    SetSidekickJob = function(p, job) p.job = job end,
    SayLine = function(p, reply) p.reply = reply end,
}
Manager:PlayerMessage(partner, "开启战斗")
assert(partner.reply == "放心，协助战斗已开启，附近有怪我会帮你一起清！")
assert(partner.sidekick_perms.combat and not partner.sidekick_paused and not partner.sidekick_outing and partner.stopped)
Manager:PlayerMessage(partner, "开启做饭")
assert(partner.sidekick_perms.cook and partner.sidekick_directive == "cook" and partner.job == "烹饪")
Manager:PlayerMessage(partner, "打开跟随")
assert(partner.sidekick_directive == "follow" and partner.job == "跟随")

Manager.hub_connected, Manager.hub_model_enabled = true, true
local sent
function Manager:SendHubEvent(kind, _, _, text)
    assert(kind == "host_chat")
    sent = text
end
Manager:PlayerMessage(partner, "关闭烹饪")
assert(sent == "关闭烹饪" and partner.sidekick_perms.cook)
Manager:PlayerMessage(partner, "关闭烹饪", true)
assert(not partner.sidekick_perms.cook and partner.reply == "已关闭烹饪。")

local cache, calls = Orders.NewOrderCache(), 0
local function apply(order)
    calls = calls + 1
    if order.order_id == "forwarded" then return nil end
    return false, "refused", "peer1", "Partner"
end
local pending = { order_id = "forwarded" }
assert(Orders.RunOrder(cache, pending, apply) == nil)
assert(Orders.RunOrder(cache, pending, apply) == nil and calls == 1)
assert(Orders.FinishOrder(cache, "forwarded", true, "done", "peer1", "Partner") == true)
local ok, detail, peer = Orders.RunOrder(cache, pending, apply)
assert(ok and detail == "done" and peer == "peer1" and calls == 1)
for id = 1, 256 do
    assert(Orders.RunOrder(cache, { order_id = tostring(id) }, apply) == false)
end
assert(Orders.RunOrder(cache, { order_id = "256" }, apply) == false and calls == 257)
assert(Orders.RunOrder(cache, pending, apply) == nil and calls == 258)

local ledger = {waiting={}, outgoing={}, remote_rosters={}}
TheWorld = {components={sidekick_transfers=ledger}}
Manager.bridge = {}
local function companion(id, owner, name)
    return {sidekick_id=id, sidekick_owner=owner, sidekick_name=name, IsValid=function() return true end}
end
local a, b = companion("a", "first", "小麦"), companion("b", "second", "小麦")
Manager.partners = {a, b}
assert(Manager:FindPartner("小麦", {userid="second"}) == b)
assert(not Manager:FindPartner("a", {userid="second"}))
assert(not Manager:FindPartner(nil, {userid="third"}))
Manager.partners = {a}
ledger.outgoing.b = {payload=companion("b", "second", "阿渔")}
ledger.waiting.c = companion("c", "third", "小石")
assert(Manager:SummonName() == "小禾")
ledger.remote_rosters["2"] = {b="阿渔"}
assert(Manager:SummonName() == "小禾", "the same travelling partner occupied two slots")
ledger.remote_rosters["2"].d = "小禾"
assert(not Manager:SummonName(), "offline and travelling companions must count")
ledger.outgoing.b.delivered = true
ledger.remote_rosters["2"].b = nil
assert(Manager:SummonName() == "阿渔", "the durable outbox blocked a freed slot")

print("PASS DST Lua policy, commands, order deduplication, owner routing and cross-shard slots")
