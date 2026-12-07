local Supplies = {}

local NAMES = {
    log = "木头", rocks = "石头", flint = "燧石", cutgrass = "干草", twigs = "树枝",
    berries = "浆果", berries_juicy = "多汁浆果", meat = "大肉", smallmeat = "小肉",
    monstermeat = "怪物肉", gears = "齿轮", pigskin = "猪皮", spidergland = "蜘蛛腺体",
    poop = "便便", pondfish = "淡水鱼", fish = "鱼", honey = "蜂蜜", goldnugget = "金块",
    nitre = "硝石", charcoal = "木炭", silk = "蜘蛛丝", rope = "绳子", boards = "木板",
    cutstone = "石砖", beefalowool = "牛毛", lightbulb = "荧光果", seeds = "种子",
    carrot = "胡萝卜", ice = "冰", pinecone = "松果", acorn = "桦栗果", spoiled_food = "腐烂食物",
    butter = "黄油",
}

local ALIASES = {
    ["原木"] = "log", ["木材"] = "log", ["石块"] = "rocks", ["草"] = "cutgrass",
    ["肉"] = "meat", ["粪便"] = "poop",
    ["蜘蛛网"] = "silk", ["绳索"] = "rope", ["金子"] = "goldnugget",
}
for prefab, name in pairs(NAMES) do ALIASES[name] = prefab end
local MENTIONS = {}
for alias in pairs(ALIASES) do MENTIONS[#MENTIONS + 1] = alias end
table.sort(MENTIONS, function(a, b) return #a > #b or (#a == #b and a < b) end)

function Supplies.FindMentioned(text)
    for _, alias in ipairs(MENTIONS) do
        if text:find(alias, 1, true) then return ALIASES[alias] end
    end
    for name in text:lower():gmatch("[%w_]+") do
        if NAMES[name] then return name end
    end
end

local BAG = { ["查背包"] = true, ["背包"] = true, ["看看你包里"] = true,
    ["你有什么"] = true, ["包里有什么"] = true }
local ALL = { ["东西"] = true, ["物资"] = true, ["全部"] = true, ["所有物资"] = true, all = true }

function Supplies.Parse(text)
    local t = text:gsub("[%s!?.,]+$", "")
    for _, mark in ipairs({ "。", "！", "？", "，" }) do t = t:gsub(mark .. "$", "") end
    if BAG[t] then return "bag" end
    if t == "钓鱼" or t == "去钓鱼" then return "fish" end
    if t == "挖树桩" or t == "铲树桩" then return "dig" end
    if t == "交出物资" then return "give" end
    local item = t:match("^把%s*(.-)%s*给我$") or t:match("^给我%s*(.+)$")
    if not item then return nil end
    local count, rest = item:match("^(%d+)%s*(.*)$")
    if count then
        item = rest:gsub("^个%s*", "")
        count = math.max(1, math.min(99, tonumber(count)))
    end
    if ALL[item] then return "give", nil, count end
    local prefab = ALIASES[item] or (NAMES[item] and item)
    if prefab then return "give", prefab, count end
end

function Supplies.IsNamed(prefab)
    return NAMES[prefab] ~= nil
end

function Supplies.Name(prefab)
    return NAMES[prefab] or STRINGS.NAMES[prefab:upper()] or prefab
end

return Supplies
