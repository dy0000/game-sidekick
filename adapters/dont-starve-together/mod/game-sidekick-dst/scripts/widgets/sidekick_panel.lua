local Widget = require("widgets/widget")
local Image = require("widgets/image")
local ImageButton = require("widgets/imagebutton")
local Text = require("widgets/text")
local Policy = require("sidekick/policy")

local PERM_LABELS = {
    gather = "采集", chop = "砍树", mine = "挖矿", fuel_fire = "添柴",
    store = "存箱", follow = "跟随", cook = "烹饪", combat = "战斗",
}
local ACTION_ROWS = {
    { { "pause", "暂停" }, { "follow", "一起行动" }, { "free", "各自行动" },
        { "camp", "回营地" }, { "dismiss", "解散" } },
    { { "cook", "做饭" }, { "store", "存箱" }, { "fish", "去钓鱼" },
        { "give_all", "交出物资" }, { "cycle_build", "换外观" } },
    { { "build:firepit", "建火坑" }, { "build:treasurechest", "建箱子" },
        { "build:cookpot", "建锅" }, { "build:icebox", "建冰箱" } },
}
local INK = { 0.10, 0.085, 0.07, 0.96 }
local GOLD = { 0.89, 0.71, 0.40, 1 }
local CREAM = { 0.95, 0.89, 0.76, 1 }
local MUTED = { 0.72, 0.67, 0.57, 1 }
local GREEN = { 0.32, 0.45, 0.26, 1 }
local RUST = { 0.47, 0.22, 0.17, 1 }
local BROWN = { 0.34, 0.26, 0.17, 1 }

local function Rect(parent, w, h, x, y, color)
    local image = parent:AddChild(Image("images/global.xml", "square.tex"))
    image:SetSize(w, h)
    image:SetPosition(x, y)
    image:SetTint(unpack(color))
    image:SetClickable(false)
    return image
end

local function Label(parent, size, x, y, w, color, str)
    local label = parent:AddChild(Text(DEFAULTFONT, size, str or "", color))
    label:SetPosition(x, y)
    label:SetRegionSize(w, size + 8)
    label:SetHAlign(ANCHOR_LEFT)
    label:SetClickable(false)
    return label
end

local function Button(parent, w, h, x, y, label, click)
    local button = parent:AddChild(ImageButton("images/global.xml", "square.tex"))
    button.scale_on_focus = false
    button.move_on_click = false
    button:ForceImageSize(w, h)
    button:SetPosition(x, y)
    button:SetFont(DEFAULTFONT)
    button:SetDisabledFont(DEFAULTFONT)
    button:SetTextSize(19)
    button:SetTextColour(CREAM)
    button:SetTextFocusColour(CREAM)
    button:SetTextDisabledColour(MUTED)
    button:SetImageNormalColour(BROWN)
    button:SetImageFocusColour(0.53, 0.40, 0.23, 1)
    button:SetImageDisabledColour(0.21, 0.18, 0.14, 1)
    button:SetText(label)
    button:SetOnClick(click)
    return button
end

local function SetShown(widget, shown)
    if shown then widget:Show() else widget:Hide() end
end

local SidekickPanel = Class(Widget, function(self, hud, send)
    Widget._ctor(self, "SidekickPanel")
    self.hud, self.send = hud, send
    self.partners = {}

    local compact = self:AddChild(Widget("SidekickStatus"))
    compact:SetScaleMode(SCALEMODE_PROPORTIONAL)
    compact:SetHAnchor(ANCHOR_RIGHT)
    compact:SetVAnchor(ANCHOR_TOP)
    compact:SetPosition(-162, -385)
    compact:SetClickable(false)
    self.strip = Rect(compact, 290, 34, 0, 0, { 0.10, 0.085, 0.07, 0.81 })
    self.count = Label(compact, 18, -59, 0, 150, GOLD)
    Label(compact, 16, 96, 0, 80, MUTED, "[F8 管理]")
    self.rows = {}
    for i = 1, 4 do
        self.rows[i] = Label(compact, 15, 0, -25 - (i - 1) * 21, 266, CREAM)
    end

    local panel = self:AddChild(Widget("SidekickManagement"))
    self.panel = panel
    panel:SetScaleMode(SCALEMODE_PROPORTIONAL)
    panel:SetHAnchor(ANCHOR_MIDDLE)
    panel:SetVAnchor(ANCHOR_MIDDLE)
    Rect(panel, 674, 466, 0, 0, { 0.51, 0.39, 0.23, 1 })
    Rect(panel, 670, 462, 0, 0, INK)
    Rect(panel, 626, 1, 0, 160, BROWN)
    Label(panel, 26, -128, 192, 370, GOLD, "Game Sidekick · AI 伙伴管理")
    self.summon = Button(panel, 142, 36, 179, 192, "+ 召唤伙伴", function() send("summon") end)
    self.next_page = Button(panel, 142, 36, 179, 192, "下一页", function()
        local first = self.offset + #self.tabs + 1
        self:Select((self.partners[first] or self.partners[1]).id)
    end)
    Button(panel, 61, 36, 282, 192, "关闭", function() panel:Hide() end)

    self.tabs = {}
    for i = 1, 4 do
        self.tabs[i] = Button(panel, 148, 32, -237 + (i - 1) * 158, 133, "", function()
            self:Select(self.partners[self.offset + i].id)
        end)
    end

    self.details = Label(panel, 23, 0, 90, 626, CREAM)
    self.job = Label(panel, 18, 0, 60, 626, MUTED)
    self.bag = Label(panel, 18, 0, 31, 626, MUTED)
    self.actions = {}
    for row, entries in ipairs(ACTION_ROWS) do
        local width, step = #entries == 5 and 115 or 148, 630 / #entries
        for i, action in ipairs(entries) do
            local op = action[1]
            local button = Button(panel, width, 34, (i - (#entries + 1) / 2) * step, -7 - (row - 1) * 41, action[2], function()
                local p = self.selected
                send(op == "pause" and p.paused and "resume" or op, p.id)
            end)
            if op == "dismiss" then button:SetImageNormalColour(RUST) end
            self.actions[#self.actions + 1] = button
        end
    end

    self.perm_title = Label(panel, 17, 0, -124, 626, GOLD, "行动权限")
    self.permissions = {}
    for i, key in ipairs(Policy.PERMISSION_KEYS) do
        local x = -237 + ((i - 1) % 4) * 158
        local y = -153 - math.floor((i - 1) / 4) * 35
        local perm = key
        self.permissions[i] = Button(panel, 148, 28, x, y, "", function()
            local p = self.selected
            send("set_perms", p.id, perm .. (p.perms[perm] and ":0" or ":1"))
        end)
    end

    panel:Hide()
    local net = TheWorld.net
    hud.inst:ListenForEvent("sidekick_summary_dirty", function() self:ReadSummary(net) end, net)
    self:ReadSummary(net)
end)

function SidekickPanel:Toggle()
    if self.panel.shown then
        self.panel:Hide()
    else
        self:Select(self.selected and self.selected.id)
        self.panel:Show()
    end
end

function SidekickPanel:ReadSummary(net)
    local raw = net.sidekick_summary:value()
    if raw ~= "" then
        local ok, partners = pcall(json.decode, raw)
        if not ok or type(partners) ~= "table" then
            print("[Game Sidekick] Invalid partner summary:", partners)
            return
        end
        self.partners = partners
    end
    local count = #self.partners
    self.count:SetString("AI 伙伴在线 " .. count)
    local height = 34 + 21 * math.min(count, #self.rows)
    self.strip:SetSize(290, height)
    self.strip:SetPosition(0, 17 - height / 2)
    self:Select(self.selected and self.selected.id)
end

function SidekickPanel:Select(id)
    local index = 1
    for i, p in ipairs(self.partners) do
        if p.id == id then index = i; break end
    end
    local selected = self.partners[index]
    self.selected = selected
    local page = math.floor((index - 1) / #self.tabs)
    self.offset = page * #self.tabs
    local pages = math.ceil(#self.partners / #self.tabs)
    SetShown(self.next_page, pages > 1)
    SetShown(self.summon, pages <= 1)
    if pages > 1 then self.next_page:SetText(string.format("下一页 %d/%d", page + 1, pages)) end
    for i, row in ipairs(self.rows) do
        local p = self.partners[self.offset + i]
        if p then
            row:SetTruncatedString(string.format("%s · %d/%d 血 · %d/%d 饱 · %s",
                p.name, p.hp, p.max_hp, p.hunger, p.max_hunger, p.job), 266, nil, true)
            row:Show()
        else
            row:Hide()
        end
    end
    local owner = self.hud.owner or ThePlayer
    local can_direct = selected and (not selected.owner or (owner and selected.owner == owner.userid))
    if #self.partners < 4 then self.summon:Enable() else self.summon:Disable() end
    for i, tab in ipairs(self.tabs) do
        local p = self.partners[self.offset + i]
        if p and #self.partners > 1 then
            tab:SetText(p.name)
            tab:SetImageNormalColour(p == selected and GREEN or BROWN)
            tab:Show()
        else
            tab:Hide()
        end
    end
    self.details:SetString(selected and string.format("%s   ·   生命 %d/%d   ·   饱食 %d/%d",
        selected.name, selected.hp, selected.max_hp, selected.hunger, selected.max_hunger) or "目前没有在线伙伴")
    self.job:SetTruncatedString(selected and ("当前任务：" .. selected.job .. (can_direct and "" or "  ·  由其他玩家管理"))
        or "点击「召唤伙伴」邀请一位伙伴加入营地。", 626, nil, true)
    SetShown(self.perm_title, selected)
    self.bag:SetTruncatedString(selected and ("背包：" .. selected.bag) or "", 626, nil, true)
    for i, button in ipairs(self.actions) do
        SetShown(button, selected)
        if i == 1 then button:SetText(selected and selected.paused and "恢复" or "暂停") end
        if can_direct then button:Enable() else button:Disable() end
    end
    for i, button in ipairs(self.permissions) do
        SetShown(button, selected)
        if selected then
            local key = Policy.PERMISSION_KEYS[i]
            local enabled = selected.perms[key]
            button:SetText(PERM_LABELS[key] .. (enabled and "  开" or "  关"))
            button:SetImageNormalColour(enabled and GREEN or BROWN)
        end
        if can_direct then button:Enable() else button:Disable() end
    end
end

return SidekickPanel
