-- Pure text to command parsing: no DST entities or world state.
local Supplies = require("sidekick/supplies")
local Outings = require("sidekick/outings")
local Commands = {}

local ACTIVITY_LABELS = {
    free = "自主求生",
    follow = "跟随",
    cook = "烹饪",
    chop = "砍树",
    mine = "采矿",
    gather = "采集",
    store = "存箱",
    fuel_fire = "添柴",
    camp = "回营",
    combat = "协助战斗",
    fish = "池塘钓鱼",
    dig = "挖树桩",
}

local BUILD_LABELS = {
    firepit = "石头火坑", coldfirepit = "冷火坑", treasurechest = "木箱", researchlab = "科学机器",
    cookpot = "烹饪锅", icebox = "冰箱", lightning_rod = "避雷针",
}

local BUILD_PATTERNS = {
    { "冷火坑", "coldfirepit" },
    { "火坑", "firepit" },
    { "箱子", "treasurechest" },
    { "科学机器", "researchlab" },
    { "一本", "researchlab" },
    { "烹饪锅", "cookpot" },
    { "锅", "cookpot" },
    { "冰箱", "icebox" },
    { "避雷针", "lightning_rod" },
}

local function ParseBuildCommand(text)
    if not (text:find("建") or text:find("造")) or text:find("别建") or text:find("不要建") or text:find("别造") or text:find("不要造") then
        return nil
    end
    for _, entry in ipairs(BUILD_PATTERNS) do
        if text:find(entry[1], 1, true) then return entry[2] end
    end
end

local PRODUCTS = {
    { "木头", "log", "chop" }, { "原木", "log", "chop" }, { "木材", "log", "chop" },
    { "石头", "rocks", "mine" }, { "石块", "rocks", "mine" }, { "燧石", "flint", "mine" },
    { "干草", "cutgrass", "gather" }, { "草", "cutgrass", "gather" }, { "树枝", "twigs", "gather" },
    { "浆果", "berries", "gather" },
}

local function IsQuestion(text)
    return text:find("吗") or text:find("多少") or text:find("够不够") or text:find("有没有")
        or text:find("几根") or text:find("几个") or text:find("？") or text:find("?", 1, true)
end


local function ContainsAny(text, words)
    for _, word in ipairs(words) do
        if text:find(word, 1, true) then return true end
    end
end

function Commands.Parse(text)
    local t = tostring(text or "")
    local directive, item, count = Supplies.Parse(t)
    if directive then return directive, item, count end
    local outing = Outings.Parse(t)
    if outing then return "outing", outing end
    if IsQuestion(t) then
        if ContainsAny(t, { "有", "包里", "还剩", "够", "多少", "几根", "几个" }) then
            local prefab = Supplies.FindMentioned(t)
            if prefab then return "inventory", prefab end
        end
        if not (t:find("帮我") or t:find("请你")) then return end
    end
    local build = ParseBuildCommand(t)
    if build then
        return "build", build
    elseif t == "开启烹饪" or t == "关闭烹饪" then
        return "cook_permission", t == "开启烹饪", "已" .. t .. "。"
    elseif t:find("别打") or t:find("不要打") or t:find("别战斗") or t:find("不要战斗")
        or t:find("关闭战斗") or t:find("停止战斗") then
        return "combat_off"
    elseif t:find("暂停") or t:find("停下") or t:find("别动") then
        return "pause"
    elseif t == "恢复" or t == "继续" or t == "继续干活" then
        return "resume"
    elseif t:find("自由活动") or t:find("各自行动") or t:find("分开行动") or t:find("自己玩") or t:find("自由发挥") then
        return "activity", "free", "收到，咱们分开行动，我自由探索干活去了！"
    end

    local digits = t:match("(%d+)")
    if digits and (t:find("帮我") or t:find("砍") or t:find("挖") or t:find("采") or t:find("收集") or t:find("捡"))
        and not t:find("不要") and not t:find("别") then
        for _, product in ipairs(PRODUCTS) do
            if t:find(product[1], 1, true) then
                return "order", product, math.max(1, math.min(99, tonumber(digits)))
            end
        end
    end

    if t:find("做饭") or t:find("肉丸") or t:find("烹饪") then
        return "activity", "cook", "好嘞，我去锅边做顿肉丸！"
    elseif t:find("一起行动") or t:find("一起走") or t:find("结伴") or t:find("跟我走") or t:find("跟着我") or t:find("跟随") then
        return "activity", "follow", "好嘞，咱们一起行动，我跟紧你并沿路照应！"
    elseif t:find("回营地") or t:find("回家") or t:find("回火堆") then
        return "activity", "camp", "收到，我回营地火堆边守着！"
    elseif t:find("砍树") or t:find("木头") then
        return "activity", "chop", "明白，我去砍点木头囤起来！"
    elseif t:find("挖矿") or t:find("石头") or t:find("燧石") then
        return "activity", "mine", "好嘞，我去敲点石头和燧石！"
    elseif t:find("采草") or t:find("树枝") or t:find("浆果") or t:find("采集") then
        return "activity", "gather", "交给我，我去采草、树枝和浆果！"
    elseif t:find("存箱") or t:find("放箱") or t:find("整理") then
        return "activity", "store", "好哒，我把包里物资存回箱子！"
    elseif t:find("添柴") then
        return "activity", "fuel_fire", "收到，我去给营地火堆添柴！"
    elseif t:find("打怪") or t:find("猎狗") or t:find("蜘蛛") or t:find("战斗") then
        return "combat_on"
    end
    return nil
end

Commands.BUILD_LABELS = BUILD_LABELS
Commands.ACTIVITY_LABELS = ACTIVITY_LABELS
Commands.PRODUCTS = PRODUCTS

return Commands
