const aliases = new Map(Object.entries({
  follow: ['跟随', '跟我走', '跟我来', '跟着我'], gather: ['采集', '捡东西'], chop: ['砍树', '砍木头'],
  mine: ['挖矿', '挖'], craft: ['合成', '制作'], store: ['存箱', '存东西', '整理箱子'],
  bag: ['背包', '物品栏', 'inventory'], status: ['状态'], pause: ['暂停'], resume: ['继续', '恢复'],
  free: ['自由行动', '自由'], sleep: ['睡觉', '找床'], stop: ['停止', '停下'],
  combat: ['战斗', '打怪'], build: ['建造', '放置'],
}).flatMap(([action, labels]) => [action, ...labels].map(label => [label, action])))

const items = new Map(Object.entries({
  煤: 'coal', 煤炭: 'coal', 煤矿: 'coal', 铁: 'iron', 铁矿: 'iron', 石头: 'stone', 圆石: 'cobblestone',
  火把: 'torch', 工作台: 'crafting_table', 箱子: 'chest', 木板: 'oak_planks', 木棍: 'stick',
}))

export const CHAT_NAMES = { XiaoMai: '小麦', XiaoShi: '小石', AYu: '阿渔' }
const separators = /^[\s,，:：]+/u

export function parseOrder(text, targetName = null, raw = text.trim()) {
  const match = text.trim().match(/^([^\s,，:：\d]+)(.*)$/us)
  const action = aliases.get(match?.[1].toLowerCase())
  if (!action) return { targetName, action: 'chat', item: text.trim(), count: null, raw }
  const args = match[2].replace(separators, '').trim()
  const countMatch = args.match(/(?:^|\s|(?<=[\u3400-\u9fff]))(\d+)$/u)
  const item = (countMatch ? args.slice(0, countMatch.index) : args).trim().toLowerCase().replaceAll(' ', '_')
  return { targetName, action, item: items.get(item) ?? (item || null), count: countMatch ? Number(countMatch[1]) : null, raw }
}

export function parseChatCommand(text, botNames = []) {
  const raw = text.trim()
  const prefix = /^[!/]ai(?=$|[\s,，:：])/i.exec(raw)
  const body = prefix ? raw.slice(prefix[0].length).replace(separators, '') : raw
  for (const targetName of botNames) {
    for (const name of [targetName, CHAT_NAMES[targetName]].filter(Boolean)) {
      if (body.slice(0, name.length).toLowerCase() !== name.toLowerCase()) continue
      const tail = body.slice(name.length)
      if (!tail || separators.test(tail)) return parseOrder(tail.replace(separators, ''), targetName, raw)
    }
  }
  return prefix ? parseOrder(body, null, raw) : null
}
