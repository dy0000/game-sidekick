name = "Game Sidekick · 饥荒 AI 好伙伴"
description = [[召唤 AI 好伙伴，一起在永恒领域求生。伙伴会自主采集、建营地、做饭、钓鱼、照料农田，还能救助队友鬼魂。
按 F8 管理伙伴、查看背包和快捷派活；在公开聊天（Y）里叫伙伴的名字，或输入 /ai 查背包、/ai 给我 5 个木头、/ai 把物资给我。
伙伴可随队往返地表和洞穴。搭配 Game Sidekick 本地控制台，两地均可使用模型对话、跨日记忆和免提语音。]]
author = "Game Sidekick"
version = "0.5.1"
forumthread = ""
api_version = 10
icon_atlas = "modicon.xml"
icon = "modicon.tex"

dst_compatible = true
dont_starve_compatible = false
reign_of_giants_compatible = false
all_clients_require_mod = true
client_only_mod = false

server_filter_tags = { "sidekick", "ai", "companion", "coop" }

configuration_options = {
    {
        name = "auto_summon",
        label = "进房自动召唤 AI 伙伴",
        hover = "开启后进入房主世界会自动召唤 AI 伙伴到你身边；也可随时用 /ai 召唤 或网页按钮手动召唤。",
        options = {
            { description = "开启（推荐）", data = true },
            { description = "关闭（手动召唤）", data = false },
        },
        default = true,
    },
    {
        name = "partner_count",
        label = "默认自动召唤人数",
        hover = "首次进入新世界时自动召唤几位 AI 伙伴（后续仍可手动继续召唤）。",
        options = {
            { description = "1 位伙伴", data = 1 },
            { description = "2 位伙伴", data = 2 },
            { description = "3 位伙伴", data = 3 },
        },
        default = 1,
    },
    {
        name = "partner_appearance",
        label = "默认伙伴外观",
        hover = "AI 伙伴在游戏里使用的幸存者外观模型。",
        options = {
            { description = "威尔逊 (Wilson)", data = "wilson" },
            { description = "薇洛 (Willow)", data = "willow" },
            { description = "温蒂 (Wendy)", data = "wendy" },
            { description = "沃尔夫冈 (Wolfgang)", data = "wolfgang" },
            { description = "WX-78", data = "wx78" },
        },
        default = "wilson",
    },
    {
        name = "default_persona",
        label = "默认伙伴性格",
        hover = "决定离线与联网时的默认干活倾向与说话风格。",
        options = {
            { description = "生存伙伴（均衡稳健）", data = "生存伙伴" },
            { description = "采集伙伴（爱囤草木浆果）", data = "采集伙伴" },
            { description = "战斗伙伴（主动防猎狗）", data = "战斗伙伴" },
            { description = "慢热朋友（喜欢跟着你）", data = "慢热朋友" },
        },
        default = "生存伙伴",
    },
    {
        name = "allow_combat_default",
        label = "默认开启协助战斗",
        hover = "开启后伙伴会主动帮忙打猎狗与附近敌对生物；关闭时仅自卫与跟随。",
        options = {
            { description = "关闭（安全优先）", data = false },
            { description = "开启（主动护航）", data = true },
        },
        default = false,
    },
    {
        name = "hub_port",
        label = "本地控制台端口",
        hover = "连接 Game Sidekick 本地网页与语音连麦的回环端口（默认 6199，不开控制台也可离线玩）。",
        options = {
              { description = "使用安装器设置（默认 6199）", data = 0 },
              { description = "6199", data = 6199 },
            { description = "6200", data = 6200 },
        },
          default = 0,
    },
}
