import { Actions, BUILD_ITEMS, JobBlocked, woodBlock, stoneBlock, tableBlock, chestBlock } from './actions.js'
import { chooseOfflineAction, pickAutonomousCraft } from './planning.js'
import { defaultPermissions, requiredPermission } from './permissions.js'
import { parseChatCommand, parseOrder } from './commands.js'

export class BotAgent {
  constructor({ name, config, claims, memory, llm, emit, acceptsChat, siblingJobs = () => [] }) {
    this.actions = new Actions(this)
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
      const saved = await this.memory.note(text, { day })
      result = { reply: saved ? '已记下。' : '这次没能保存到记忆里。', source: 'memory' }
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

  tick() {
    const bot = this.bot
    if (!this.connected || this.paused || !Number.isFinite(bot.health) || bot.isSleeping) return
    const now = Date.now()
    this.claims.prune(now)
    if (this.job?.claim && !this.job.signal.aborted && !this.claims.claim(this.job.claim, this.actorId, now)) {
      this.cancelJob('target_claim_lost')
    }
    const hostile = this.actions.hostile()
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
      if (this.permissions.store && freeSlots <= 4) targets.store = this.actions.findTarget(chestBlock)
      if (this.permissions.craft) {
        const counts = Object.fromEntries(inventory)
        targets.craft = this.actions.findTarget(tableBlock)
        if (targets.craft) counts.crafting_table = 1
        craftTarget = pickAutonomousCraft(counts)
      }
      if (this.permissions.mine && hasPickaxe) targets.mine = this.actions.findTarget(stoneBlock)
      if (this.permissions.gather) {
        drop = this.actions.nearbyDrop()
        if (!drop) targets.gather = this.actions.findTarget(woodBlock)
      }
    }
    const plan = chooseOfflineAction({
      hp: bot.health, food: bot.food, edible: bot.food < 20 && (bot.food <= 14 || bot.health <= 12) && this.actions.edible(),
      hostileDistance: distance(hostile), order: this.order, night, thunder,
      bedNearby: !this.job && this.permissions.sleep && (night || thunder) && Boolean(this.actions.bed()),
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
    job.done = this.actions.perform(job).then(() => {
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
}
