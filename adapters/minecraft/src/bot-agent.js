import { setTimeout as delay } from 'node:timers/promises'
import { chooseOfflineAction, defaultPermissions, parseChatCommand, parseOrder, pickAutonomousCraft, requiredPermission } from './domain.js'

const BUILD_ITEMS = new Set(['torch', 'crafting_table', 'chest'])
const UNSAFE_FOOD = new Set(['rotten_flesh', 'spider_eye', 'poisonous_potato', 'pufferfish', 'chorus_fruit', 'golden_apple', 'enchanted_golden_apple'])
const EQUIPMENT = /(?:sword|axe|pickaxe|shovel|hoe|helmet|chestplate|leggings|boots|shield|bow|fishing_rod|shears|flint_and_steel|elytra|trident|mace)$/
const WEAPON_RANK = ['wooden', 'golden', 'stone', 'iron', 'diamond', 'netherite']
const mineName = name => /(?:^(?:stone|cobblestone|deepslate|cobbled_deepslate)$|_ore$)/.test(name)
const woodBlock = block => block.name.endsWith('_log')
const stoneBlock = block => block.name === 'stone' || block.name === 'cobblestone'
const tableBlock = block => block.name === 'crafting_table'
const chestBlock = block => block.name === 'chest'
const jobCount = order => order.count ?? 1

class JobBlocked extends Error {}

async function gameCall(promise, code) {
  try { return await promise } catch (error) { throw new JobBlocked(code, { cause: error }) }
}

export class BotAgent {
  constructor({ name, config, claims, memory, llm, emit, acceptsChat, siblingJobs = () => [] }) {
    this.name = name
    this.actorId = name.toLowerCase()
    this.config = config
    this.claims = claims
    this.memory = memory
    this.llm = llm
    this.emit = emit
    this.acceptsChat = acceptsChat
    this.siblingJobs = siblingJobs
    this.permissions = { ...defaultPermissions(), ...config.permissions }
    this.persona = config.persona
    this.mode = config.owner ? 'follow' : (config.autonomous ?? config.bots.length >= 2) ? 'free' : 'idle'
    this.phase = 'starting'
    this.goal = ''
    this.lastAck = ''
    this.blockedReason = ''
    this.ledger = {}
    this.budget = 0
    this.retryAt = 0
    this.closed = false
  }

  get connected() { return this.phase === 'running' }

  async connect() {
    const [{ default: mineflayer }, { default: pathfinder }, { default: minecraftData }, { default: vec3 }] = await Promise.all([
      import('mineflayer'), import('mineflayer-pathfinder'), import('minecraft-data'), import('vec3'),
    ])
    if (this.closed) return
    const { host, port, auth, version, profilesFolder } = this.config
    const bot = this.bot = mineflayer.createBot({ host, port, auth, version, username: this.name, profilesFolder })
    const { Movements } = pathfinder
    this.goals = pathfinder.goals
    this.Vec3 = vec3.Vec3
    bot.loadPlugin(pathfinder.pathfinder)
    bot.on('spawn', () => {
      if (this.closed) return
      this.data = minecraftData(bot.version)
      const movements = new Movements(bot)
      movements.canDig = false
      movements.allow1by1towers = false
      movements.scafoldingBlocks = []
      bot.pathfinder.setMovements(movements)
      this.phase = 'running'
      this.blockedReason = ''
      this.timer ??= setInterval(() => this.tick(), 1000)
      this.emit('peer_online', '已进入 Minecraft 世界')
    })
    bot.on('death', () => {
      this.cancelJob('respawning')
      this.phase = 'recovering'
    })
    bot.on('kicked', reason => this.emit('alert', `Minecraft 断开：${String(reason).slice(0, 300)}`))
    bot.on('error', error => this.emit('alert', `Minecraft 连接错误：${error.message}`))
    bot.on('end', reason => {
      clearInterval(this.timer)
      this.phase = this.closed ? 'idle' : 'fault'
      this.cancelJob('disconnected')
      this.emit('highlight', `Minecraft 连接已结束：${reason}`)
    })
    bot.on('chat', (sender, text) => {
      const directive = this.acceptsChat(sender, text)
      if (!this.connected || !directive) return
      this.chat(directive.item ?? directive.raw, 'chat', directive).catch(error => this.emit('alert', error.message))
    })
  }

  async disconnect() {
    this.closed = true
    clearInterval(this.timer)
    this.cancelJob('disconnected')
    this.phase = 'stopping'
    const pending = this.job?.done
    if (this.bot && this.bot._client && !this.bot._client.ended) this.bot.end('sidekick_disconnect')
    await pending
    this.phase = 'idle'
  }

  cancelJob(reason) {
    this.blockedReason = reason
    const job = this.job
    if (!job || job.signal.aborted) return
    job.controller.abort()
    this.bot.pathfinder.setGoal(null)
    if (this.bot.targetDigBlock) this.bot.stopDigging()
    if (job.action === 'eat') this.bot.deactivateItem()
    this.claims.releaseByActor(this.actorId)
  }

  setPermission(key, enabled) {
    this.permissions[key] = enabled
    if (enabled) this.retryAt = 0
    else if (requiredPermission(this.job?.action) === key || requiredPermission(this.order?.action) === key) {
      if (requiredPermission(this.job?.action) === key) this.cancelJob(`permission_denied:${key}`)
      this.blockedReason = `permission_denied:${key}`
      this.emit('order_ack', this.blockedReason)
    }
  }

  setPaused(paused) {
    this.paused = paused
    if (paused) this.cancelJob('paused')
    else {
      this.blockedReason = ''
      this.retryAt = 0
    }
  }

  applyOrder(directive, { advice = false } = {}) {
    const { action, item, count, raw } = directive
    if (count !== null && (!Number.isSafeInteger(count) || count < 1 || count > 64)) return 'invalid_count'
    const perm = requiredPermission(action)
    if (perm && !this.permissions[perm]) return `permission_denied:${perm}`
    if (['build', 'craft'].includes(action) && !item) return 'item_required'
    if (action === 'build' && !BUILD_ITEMS.has(item)) return 'unsupported_build_item'
    if (['bag', 'status'].includes(action) || (action === 'chat' && advice)) return 'unsupported_order'
    if (action === 'pause' || action === 'resume') this.setPaused(action === 'pause')
    else {
      this.cancelJob('')
      this.retryAt = 0
      this.order = null
      this.goal = raw
      if (action === 'follow') this.mode = 'follow'
      else if (action === 'free') this.mode = 'free'
      else if (action === 'stop' || action === 'chat') this.mode = 'idle'
      else this.order = directive
    }
    this.lastAck = `收到：${raw}`
    this.emit('order_ack', this.lastAck)
  }

  async chat(text, mode = 'chat', directive = parseOrder(text)) {
    let result
    const { action } = directive
    const day = this.bot?.time?.day ?? 0
    if (mode === 'remember') {
      await this.memory.note(text, { day })
      result = { reply: '已记下。', source: 'memory' }
    } else if (mode === 'forget') {
      const removed = await this.memory.forget(text)
      result = { reply: removed ? '已忘记匹配的笔记。' : '没有找到匹配的笔记。', source: 'memory' }
    } else if (['bag', 'status'].includes(action)) {
      result = await this.llm.reply(text, this.getSnapshot(), { intent: action })
    } else if (action !== 'chat' || mode === 'advice') {
      const rejection = this.applyOrder(directive, { advice: mode === 'advice' })
      result = { reply: rejection ? `当前无法执行：${rejection}` : this.lastAck, source: 'command' }
    } else {
      const notes = this.llm.apiKey ? await this.memory.recall(text, { day }) : []
      result = await this.llm.reply(text, this.getSnapshot(), { persona: this.persona, notes })
    }
    if (this.connected) this.bot.chat(`[AI] ${result.reply.replace(/\s+/gu, ' ').slice(0, 235)}`)
    this.emit('peer_chat', result.reply, { source: result.source })
    return result
  }

  speakBanter(reply, { source, meta, suggestedAction }) {
    if (!this.connected) return
    this.bot.chat(`[AI] ${reply}`)
    this.emit('peer_chat', reply, { source, banter: true, ...meta })
    const perm = requiredPermission(suggestedAction)
    if (perm && this.permissions[perm] && this.mode === 'free' && !this.order && !this.paused) {
      this.goal = `自主分工：${{ gather: '采集', mine: '挖矿', craft: '制作', store: '存箱' }[suggestedAction] ?? suggestedAction}`
    }
  }

  inventory() {
    const counts = new Map()
    for (const { name, count } of this.bot.inventory.items()) counts.set(name, (counts.get(name) ?? 0) + count)
    return counts
  }

  getSnapshot() {
    const base = {
      name: this.name, connected: this.connected, activeJob: this.job?.signal.aborted ? '' : this.job?.action ?? '',
      goal: this.goal, mode: this.mode, phase: this.phase, paused: Boolean(this.paused),
      blockedReason: this.blockedReason, lastAck: this.lastAck, verifiedLedger: { ...this.ledger },
      permissions: { ...this.permissions }, budget: this.budget,
    }
    const bot = this.bot
    if (!this.connected || !bot.entity?.position) return base
    const { x, y, z } = bot.entity.position
    return {
      ...base, position: { x, y, z }, dimension: bot.game.dimension, timeOfDay: bot.time.timeOfDay,
      hp: bot.health, food: bot.food, inventory: Object.fromEntries(this.inventory()),
      freeSlots: bot.inventory.emptySlotCount(),
    }
  }

  edible() {
    return this.bot.inventory.items().find(item => Object.hasOwn(this.data.foodsByName, item.name) && !UNSAFE_FOOD.has(item.name))
  }

  hostile() {
    return this.bot.nearestEntity(entity => entity.isValid !== false && entity.category === 'Hostile mobs' &&
      entity.position.distanceTo(this.bot.entity.position) <= 10)
  }

  bed() { return this.bot.findBlock({ matching: block => block.name.endsWith('_bed'), maxDistance: 16 }) }

  nearbyDrop() {
    return this.bot.nearestEntity(entity => entity.position.distanceTo(this.bot.entity.position) <= 8 && entity.getDroppedItem?.())
  }

  tick() {
    const bot = this.bot
    if (!this.connected || this.paused || !Number.isFinite(bot.health) || bot.isSleeping) return
    const now = Date.now()
    this.claims.prune(now)
    if (this.job?.claim && !this.job.signal.aborted && !this.claims.claim(this.job.claim, this.actorId, now)) {
      this.cancelJob('target_claim_lost')
    }
    const hostile = this.hostile()
    const owner = bot.players[this.config.owner]?.entity
    const distance = entity => entity?.position.distanceTo(bot.entity.position)
    const night = bot.time.timeOfDay >= 12541 && bot.time.timeOfDay <= 23458
    const thunder = bot.isRaining && bot.thunderState > 0
    const freeSlots = bot.inventory.emptySlotCount()
    const autonomous = !this.job && !this.order && this.mode === 'free' && now >= this.retryAt
    const targets = {}
    let drop, craftTarget, hasPickaxe, logsCount, peerChopping
    if (autonomous) {
      const inventory = this.inventory()
      hasPickaxe = [...inventory.keys()].some(name => name.endsWith('_pickaxe'))
      logsCount = [...inventory].reduce((count, [name, n]) => count + (name.endsWith('_log') ? n : 0), 0)
      peerChopping = this.siblingJobs().some(action => action === 'gather' || action === 'chop')
      if (this.permissions.store && freeSlots <= 4) targets.store = this.findTarget(chestBlock)
      if (this.permissions.craft) {
        const counts = Object.fromEntries(inventory)
        targets.craft = this.findTarget(tableBlock)
        if (targets.craft) counts.crafting_table = 1
        craftTarget = pickAutonomousCraft(counts)
      }
      if (this.permissions.mine && hasPickaxe) targets.mine = this.findTarget(stoneBlock)
      if (this.permissions.gather) {
        drop = this.nearbyDrop()
        if (!drop) targets.gather = this.findTarget(woodBlock)
      }
    }
    const plan = chooseOfflineAction({
      hp: bot.health, food: bot.food, edible: bot.food < 20 && (bot.food <= 14 || bot.health <= 12) && this.edible(),
      hostileDistance: distance(hostile), order: this.order, night, thunder,
      bedNearby: !this.job && this.permissions.sleep && (night || thunder) && Boolean(this.bed()),
      ownerDistance: distance(owner), mode: this.mode,
      gatherAvailable: Boolean(drop || targets.gather), freeSlots, chestNearby: Boolean(targets.store),
      mineAvailable: Boolean(targets.mine), hasPickaxe, logsCount, craftTarget, peerChopping,
    }, this.permissions)
    const safety = plan.action === 'eat' || plan.action === 'flee'
    if (this.job) {
      if (safety && this.job.action !== plan.action) this.cancelJob(plan.action)
      return
    }
    if (plan.blocked_reason) this.blockedReason = plan.blocked_reason
    if (plan.action !== 'idle' && (safety || now >= this.retryAt)) {
      this.startJob(autonomous ? { ...plan, autonomous, targetBlock: targets[plan.action], drop } : plan)
    }
  }

  startJob(plan) {
    const perm = requiredPermission(plan.action)
    if (perm && !this.permissions[perm]) return
    const controller = new AbortController()
    const job = this.job = { ...plan, controller, signal: controller.signal }
    this.blockedReason = ''
    const explicit = this.order === plan
    job.done = this.perform(job).then(() => {
      if (!job.signal.aborted && explicit) {
        this.order = null
        this.lastAck = `完成：${plan.raw}`
        this.emit('order_ack', this.lastAck)
      }
    }).catch(error => {
      if (job.signal.aborted) return
      this.blockedReason = error.message
      this.retryAt = Date.now() + 4000
      if (explicit) {
        this.order = null
        this.lastAck = `未完成：${plan.raw}（${error.message}）`
        this.emit('order_ack', this.lastAck)
      }
      if (!(error instanceof JobBlocked)) {
        this.paused = true
        this.emit('alert', `任务出错，已暂停：${error.stack}`)
      }
    }).finally(() => {
      this.claims.releaseByActor(this.actorId)
      this.job = null
    })
  }

  async goto(goal, job) {
    job.signal.throwIfAborted()
    const timer = setTimeout(() => this.bot.pathfinder.setGoal(null), 15_000)
    try {
      await gameCall(this.bot.pathfinder.goto(goal), 'path_unavailable')
      job.signal.throwIfAborted()
    } finally { clearTimeout(timer) }
  }

  async near(position, range, job) {
    const { x, y, z } = position
    await this.goto(new this.goals.GoalNear(x, y, z, range), job)
  }

  blockKey({ x, y, z }) { return `${this.bot.game.dimension}:${x},${y},${z}` }

  findTarget(matching) {
    return this.bot.findBlock({ matching: b => b && matching(b), maxDistance: 24,
      useExtraInfo: b => !this.claims.isClaimedByOther(this.blockKey(b.position), this.actorId) })
  }

  target(job, matching) {
    const block = job.targetBlock ?? this.findTarget(matching)
    if (!block) throw new JobBlocked('target_not_found')
    job.claim = this.blockKey(block.position)
    this.claims.claim(job.claim, this.actorId)
    return block
  }

  credit(key, count) {
    this.ledger[key] = (this.ledger[key] ?? 0) + count
    this.emit('milestone', `${key} +${count}`, { item: key, count })
  }

  creditGains(before, allowed) {
    let gained = 0
    for (const [name, after] of this.inventory()) {
      const delta = after - (before.get(name) ?? 0)
      if (delta > 0 && allowed.has(name)) {
        this.credit(name, delta)
        gained += delta
      }
    }
    return gained
  }

  async pickUp(entity, job) {
    await this.near(entity.position, 0, job)
    for (let i = 0; i < 8 && entity.isValid !== false; i++) await delay(100, undefined, { signal: job.signal })
  }

  async gather(job) {
    const bot = this.bot
    if (job.action === 'gather') {
      const drop = job.autonomous ? job.drop : this.nearbyDrop()
      const item = drop?.getDroppedItem?.()
      if (item) {
        const before = this.inventory()
        await this.pickUp(drop, job)
        if (!this.creditGains(before, new Set([item.name]))) throw new JobBlocked('pickup_not_verified')
        if (jobCount(job) === 1) return
      }
    }
    let gathered = 0
    const ore = job.item ?? 'stone'
    const matching = job.action === 'mine' ? block => mineName(block.name) && (
      block.name === ore || block.name === `${ore}_ore` || block.name === `deepslate_${ore}_ore` ||
      (ore === 'stone' && stoneBlock(block))) : woodBlock
    for (let i = 0; i < jobCount(job) && gathered < jobCount(job); i++) {
      job.signal.throwIfAborted()
      const block = this.target(job, matching)
      try {
        await this.near(block.position, 2, job)
        const current = bot.blockAt(block.position)
        if (current?.type !== block.type || !bot.canDigBlock(current)) throw new JobBlocked('block_no_longer_reachable')
        const tool = bot.pathfinder.bestHarvestTool(current)
        if (!current.canHarvest(tool?.type ?? null)) throw new JobBlocked('harvest_tool_required')
        if (tool) await gameCall(bot.equip(tool, 'hand'), 'equip_failed')
        job.signal.throwIfAborted()
        const before = this.inventory()
        const allowed = new Set(current.drops.map(id => this.data.items[id]?.name).filter(Boolean))
        await gameCall(bot.dig(current), 'dig_failed')
        job.signal.throwIfAborted()
        let gained = this.creditGains(before, allowed)
        if (!gained) {
          for (let j = 0; j < 8; j++) {
            const drop = bot.nearestEntity(entity => entity.position.distanceTo(block.position) <= 3 &&
              allowed.has(entity.getDroppedItem?.()?.name))
            if (drop) { await this.pickUp(drop, job); break }
            await delay(100, undefined, { signal: job.signal })
          }
          gained = this.creditGains(before, allowed)
        }
        if (!gained) throw new JobBlocked('harvest_not_verified')
        gathered += gained
      } finally {
        this.claims.releaseByActor(this.actorId)
        job.claim = null
      }
    }
  }

  async craft(job) {
    const bot = this.bot
    const item = this.data.itemsByName[job.item]
    if (!item) throw new JobBlocked('unknown_item')
    let table
    let recipes = bot.recipesFor(item.id, null, 1, null)
    if (!recipes.length) {
      // Basic tools need a placed table. Only a free crafting job may place its own station.
      table = job.autonomous && !job.targetBlock
        ? await this.build(job, 'crafting_table') : this.target(job, tableBlock)
      await this.near(table.position, 2, job)
      recipes = bot.recipesFor(item.id, null, 1, table)
    }
    const recipe = recipes[0]
    if (!recipe) throw new JobBlocked('recipe_or_ingredients_missing')
    for (let made = 0; made < jobCount(job);) {
      job.signal.throwIfAborted()
      const before = this.inventory()
      await gameCall(bot.craft(recipe, 1, table), 'craft_failed')
      const gained = this.creditGains(before, new Set([item.name]))
      if (!gained) throw new JobBlocked('craft_not_verified')
      made += gained
    }
  }

  async store(job) {
    const bot = this.bot
    const items = bot.inventory.items().filter(item => !EQUIPMENT.test(item.name) && !Object.hasOwn(this.data.foodsByName, item.name))
    if (!items.length) throw new JobBlocked('nothing_to_store')
    const block = this.target(job, chestBlock)
    await this.near(block.position, 2, job)
    const chest = await gameCall(bot.openContainer(block), 'container_unavailable')
    try {
      for (const item of items) {
        job.signal.throwIfAborted()
        const before = this.inventory().get(item.name) ?? 0
        await gameCall(chest.deposit(item.type, item.metadata, item.count, item.nbt), 'deposit_failed')
        const count = before - (this.inventory().get(item.name) ?? 0)
        if (count <= 0) throw new JobBlocked('deposit_not_verified')
        this.credit(`stored:${item.name}`, count)
      }
    } finally { chest.close() }
  }

  async build(job, name = job.item) {
    const bot = this.bot
    const def = this.data.itemsByName[name]
    if (!def) throw new JobBlocked('unknown_item')
    const item = bot.inventory.findInventoryItem(def.id)
    if (!item) throw new JobBlocked('item_missing')
    const origin = bot.entity.position.floored()
    const face = new this.Vec3(0, 1, 0)
    for (const [x, z] of [[1, 0], [0, 1], [-1, 0], [0, -1]]) {
      const pos = origin.offset(x, 0, z)
      const support = bot.blockAt(pos.minus(face))
      if (bot.blockAt(pos)?.name !== 'air' || support?.boundingBox !== 'block' ||
          Object.values(bot.entities).some(entity => entity.position.floored().equals(pos))) continue
      await gameCall(bot.equip(item, 'hand'), 'equip_failed')
      job.signal.throwIfAborted()
      await gameCall(bot.placeBlock(support, face), 'place_failed')
      const block = bot.blockAt(pos)
      if (block?.name !== name) throw new JobBlocked('place_not_verified')
      this.credit(`placed:${name}`, 1)
      return block
    }
    throw new JobBlocked('no_placement_face')
  }

  async perform(job) {
    const bot = this.bot
    const { GoalFollow, GoalInvert, GoalNear } = this.goals
    switch (job.action) {
      case 'eat': {
        await gameCall(bot.equip(this.edible(), 'hand'), 'equip_failed')
        job.signal.throwIfAborted()
        await gameCall(bot.consume(), 'eat_failed')
        break
      }
      case 'flee': {
        const hostile = this.hostile()
        if (!hostile) break
        const { x, y, z } = hostile.position
        this.emit('alert', '正在远离附近的敌对生物', { minecraft_kind: 'safety' })
        await this.goto(new GoalInvert(new GoalNear(x, y, z, 11)), job)
        break
      }
      case 'follow': {
        const owner = bot.players[this.config.owner]?.entity
        if (!owner) throw new JobBlocked('owner_not_visible')
        await this.goto(new GoalFollow(owner, 3), job)
        break
      }
      case 'gather': case 'chop': case 'mine': await this.gather(job); break
      case 'craft': await this.craft(job); break
      case 'store': await this.store(job); break
      case 'build': await this.build(job); break
      case 'sleep': {
        const bed = this.target(job, block => block.name.endsWith('_bed'))
        await this.near(bed.position, 2, job)
        await gameCall(bot.sleep(bed), 'sleep_unavailable')
        break
      }
      case 'combat': {
        const hostile = this.hostile()
        if (!hostile || bot.health <= 8) throw new JobBlocked('no_safe_combat_target')
        const damage = item => WEAPON_RANK.indexOf(item.name.split('_')[0]) * 2 + (item.name.endsWith('_axe') ? 1 : 0)
        const weapon = bot.inventory.items().filter(item => /_(sword|axe)$/.test(item.name)).sort((a, b) => damage(b) - damage(a))[0]
        if (weapon) await gameCall(bot.equip(weapon, 'hand'), 'equip_failed')
        await this.goto(new GoalFollow(hostile, 2), job)
        if (bot.health <= 8 || hostile.isValid === false || hostile.position.distanceTo(bot.entity.position) > 3) {
          throw new JobBlocked('no_safe_combat_target')
        }
        bot.attack(hostile)
        break
      }
    }
  }
}
