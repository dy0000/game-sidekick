import { randomUUID } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs'
import { dirname } from 'node:path'

export const MC_PERMISSION_SPECS = [
  ['gather', '采集木头与掉落物', 1], ['follow', '跟随与护送房主', 1], ['sleep', '天黑找床睡觉', 1],
  ['mine', '挖矿采石', 2], ['craft', '合成工具与物资', 2], ['store', '箱子存取整理', 2],
  ['combat', '协助战斗防怪', 3], ['build', '放置火把与设施', 3],
].map(([key, label, tier]) => ({ key, label, tier, default: tier < 3 }))

export function defaultPermissions() {
  return Object.fromEntries(MC_PERMISSION_SPECS.map(spec => [spec.key, spec.default]))
}

export class ClaimTable {
  #claims = new Map()

  constructor(ttlMs = 30_000) { this.ttlMs = ttlMs }

  claim(key, actorId, now = Date.now()) {
    if (this.isClaimedByOther(key, actorId, now)) return false
    this.#claims.set(key, { actorId, expiresAt: now + this.ttlMs })
    return true
  }

  isClaimedByOther(key, actorId, now = Date.now()) {
    const claim = this.#claims.get(key)
    return Boolean(claim && claim.expiresAt > now && claim.actorId !== actorId)
  }

  releaseByActor(actorId) {
    for (const [key, claim] of this.#claims) if (claim.actorId === actorId) this.#claims.delete(key)
  }

  prune(now = Date.now()) {
    for (const [key, claim] of this.#claims) if (claim.expiresAt <= now) this.#claims.delete(key)
  }
}

export function requiredPermission(action) {
  return action === 'chop' ? 'gather' : MC_PERMISSION_SPECS.find(spec => spec.key === action)?.key
}

export function buildToolCatalog(permissions) {
  return MC_PERMISSION_SPECS.filter(spec => permissions[spec.key]).map(({ key, label, tier }) => ({
    name: key, description: label, permission: key, tier,
    parameters: {
      type: 'object',
      properties: {
        ...(['mine', 'craft', 'build'].includes(key) && { item: { type: 'string' } }),
        ...(['gather', 'mine', 'craft'].includes(key) && { count: { type: 'integer', minimum: 1, maximum: 64 } }),
      },
    },
  }))
}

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

export function chooseOfflineAction(state, permissions) {
  const { food, hp, edible, hostileDistance = Infinity, order, night, thunder, bedNearby,
    ownerDistance, mode, gatherAvailable, freeSlots } = state
  if ((food <= 14 || hp <= 12) && edible) return { action: 'eat' }
  if (hostileDistance <= 10 && (hp <= 6 || !permissions.combat)) return { action: 'flee' }
  if (order) {
    const perm = requiredPermission(order.action)
    return perm && !permissions[perm] ? { action: 'idle', blocked_reason: `permission_denied:${perm}` } : order
  }
  if ((night || thunder) && permissions.sleep && bedNearby) return { action: 'sleep' }
  if (hostileDistance <= 8 && permissions.combat && hp > 8) return { action: 'combat' }
  if (ownerDistance > 10 && permissions.follow && mode === 'follow') return { action: 'follow' }
  if (mode === 'free') {
    if (permissions.store && freeSlots <= 4 && state.chestNearby) return { action: 'store' }
    if (permissions.craft && state.craftTarget) return { action: 'craft', item: state.craftTarget, count: 1 }
    const canMine = permissions.mine && state.hasPickaxe && state.mineAvailable
    if (canMine && (!gatherAvailable || state.peerChopping || state.logsCount >= 6)) return { action: 'mine' }
    if (permissions.gather && gatherAvailable) return { action: 'gather' }
    if (canMine) return { action: 'mine' }
  }
  return { action: 'idle' }
}

export function pickAutonomousCraft(inventoryCounts) {
  const items = Object.entries(inventoryCounts).filter(([, count]) => count > 0)
  const tool = !items.some(([name]) => name.endsWith('_pickaxe')) ? 'wooden_pickaxe'
    : !items.some(([name]) => name.endsWith('_axe')) ? 'wooden_axe' : null
  if (!tool) return null
  const planks = items.filter(([name]) => name.endsWith('_planks')).reduce((sum, [, count]) => sum + count, 0)
  const log = items.find(([name]) => name.endsWith('_log'))?.[0]
  if (!inventoryCounts.crafting_table && planks >= 4) return 'crafting_table'
  if ((inventoryCounts.stick ?? 0) < 2 && planks >= 2) return 'stick'
  if (inventoryCounts.crafting_table && planks >= 3 && inventoryCounts.stick >= 2) return tool
  return log ? log.replace(/^stripped_/, '').replace(/_log$/, '_planks') : null
}

export function buildOfflineBanter(speaker, partner, incomingLine) {
  const bag = speaker.inventory ?? {}
  const can = action => speaker.mode === 'free' && speaker.permissions?.[action]
  const gathering = ['gather', 'chop'].includes(partner.activeJob)
  const mining = Object.entries(bag).some(([name, count]) => count > 0 && name.endsWith('_pickaxe'))
  const logs = Object.entries(bag).reduce((n, [name, count]) => n + (name.endsWith('_log') ? count : 0), 0)
  const opener = incomingLine ? '收到，' : ''
  if (can('store') && speaker.freeSlots <= 4) return { reply: `${opener}我背包快满了，先找箱子。`, suggestedAction: 'store' }
  if (can('craft') && pickAutonomousCraft(bag)) {
    return { reply: `${opener}包里的木料能用上，我先做工具。`, suggestedAction: 'craft' }
  }
  if (can('mine') && mining && (gathering || !can('gather') || logs >= 6)) {
    const lead = gathering && !incomingLine ? '你在采集，' : opener
    return { reply: `${lead}我有镐，去找找能挖的石头。`, suggestedAction: 'mine' }
  }
  if (can('gather')) {
    const lead = partner.activeJob === 'mine' && !incomingLine ? '你在挖石头，' : opener
    return { reply: `${lead}我看看附近有没有木头。`, suggestedAction: 'gather' }
  }
  return { reply: `${opener}${speaker.food <= 14 ? '我有点饿，先顾好体力。' : '我先顾好手上的事，有情况再说。'}`,
    suggestedAction: null }
}

export class MemoryStore {
  #retryAt = 0

  constructor({ file, endpoint, token, namespace = 'minecraft', cooldownMs = 15_000 } = {}) {
    this.file = file
    if (endpoint) {
      const url = new URL(endpoint)
      if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash ||
          (url.protocol === 'http:' && !['localhost', '127.0.0.1', '[::1]'].includes(url.hostname))) {
        throw new TypeError('Invalid memory provider URL')
      }
      this.endpoint = url.href.replace(/\/+$/, '')
    }
    this.token = token
    this.namespace = namespace
    this.cooldownMs = cooldownMs
    this.notes = file && existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')).notes : []
    if (!Array.isArray(this.notes) || this.notes.some(note => !note || typeof note.id !== 'string' ||
      typeof note.kind !== 'string' || typeof note.content !== 'string' || !Number.isFinite(note.created_at) ||
      typeof note.resolved !== 'boolean')) throw new TypeError('Invalid Minecraft memory file')
  }

  #save() {
    if (!this.file) return
    mkdirSync(dirname(this.file), { recursive: true })
    const tmp = `${this.file}.tmp`
    writeFileSync(tmp, JSON.stringify({ notes: this.notes }, null, 2) + '\n', { mode: 0o600 })
    renameSync(tmp, this.file)
  }

  async #post(op, payload) {
    if (!this.endpoint || Date.now() < this.#retryAt) return
    try {
      const res = await fetch(`${this.endpoint}/memory/v1/${op}`, {
        method: 'POST', headers: { 'Content-Type': 'application/json',
          ...(this.token && { Authorization: `Bearer ${this.token}` }) },
        body: JSON.stringify({ ns: this.namespace, ...payload }),
        signal: AbortSignal.timeout(1500), redirect: 'error',
      })
      if (!res.ok) {
        await res.body?.cancel()
        throw new Error(`Memory provider HTTP ${res.status}`)
      }
      const result = await res.json()
      if (op === 'recall' ? !Array.isArray(result?.entries) : result?.ok !== true) throw new Error('Invalid memory provider reply')
      return result
    } catch {
      this.#retryAt = Date.now() + this.cooldownMs
    }
  }

  async note(content, { kind = 'preference', day = 0 } = {}) {
    const entry = { id: randomUUID(), kind, content: content.trim().slice(0, 400), created_at: Date.now(), resolved: false }
    if (!entry.content) throw new TypeError('Empty note')
    this.notes.push(entry)
    this.#save()
    await this.#post('note', { kind, day, text: entry.content })
    return entry
  }

  async recall(query = '', { day = 0, planning = false, limit = 5 } = {}) {
    const terms = query.toLowerCase().split(/\s+/u).filter(Boolean)
    const local = this.notes.filter(note => (!planning || !note.resolved) &&
      (!terms.length || terms.some(term => note.content.toLowerCase().includes(term)))).reverse()
    const remote = await this.#post('recall', { query: query.slice(0, 400), day, planning, limit })
    const entries = new Map(local.map(note => [note.content, note]))
    for (const entry of remote?.entries ?? []) {
      if (typeof entry?.text !== 'string' || entries.has(entry.text) || (planning && entry.status === 'done')) continue
      entries.set(entry.text, { id: entry.id, kind: entry.kind, content: entry.text, resolved: entry.status === 'done' })
    }
    return [...entries.values()].slice(0, limit)
  }

  async resolve(match, { day = 0 } = {}) {
    for (const note of this.notes) if (note.id === match || note.content.includes(match)) note.resolved = true
    const text = this.notes.find(note => note.id === match)?.content ?? match
    this.#save()
    await this.#post('resolve', { day, match: text })
  }

  async forget(keyword) {
    const text = this.notes.find(note => note.id === keyword)?.content ?? keyword
    const match = text.toLowerCase()
    const before = this.notes.length
    this.notes = this.notes.filter(note => !note.content.toLowerCase().includes(match))
    this.#save()
    const remote = await this.#post('forget', { keyword: text.slice(0, 120) })
    return Math.max(before - this.notes.length, Number(remote?.removed) || 0)
  }
}
