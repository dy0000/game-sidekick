import { randomUUID } from 'node:crypto'
import { existsSync, readFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { parseEnv } from 'node:util'
import { BotAgent } from './bot-agent.js'
import { CoopBridgeServer, GAME_ID, PROTOCOL } from './bridge.js'
import { buildOfflineBanter } from './planning.js'
import { buildToolCatalog, ClaimTable, MC_PERMISSION_SPECS } from './permissions.js'
import { CHAT_NAMES, parseChatCommand, parseOrder } from './commands.js'
import { MemoryStore, validateMemoryConfig } from './memory.js'
import { LlmClient } from './llm.js'

const HOME_DIR = join(homedir(), '.game-sidekick')
// Not minecraft.json: that name is used by Mindcraft/MindServer integrations on the same machine.
export const CONNECTION_FILE = 'minecraft-sidekick.json'
const DEFAULT_NAMES = ['XiaoMai', 'XiaoShi', 'AYu']
const validName = name => typeof name === 'string' && /^[A-Za-z0-9_]{3,16}$/.test(name)
const object = value => value && typeof value === 'object' && !Array.isArray(value)
const portInRange = (port, min) => Number.isInteger(port) && port >= min && port <= 65535

export function loadConfig(options = {}) {
  const configDir = resolve(options.configDir ?? join(HOME_DIR, GAME_ID))
  const file = join(configDir, 'config.json')
  const saved = existsSync(file) ? JSON.parse(readFileSync(file, 'utf8').replace(/^\uFEFF/u, '')) : {}
  if (!object(saved)) throw new TypeError('config.json must be an object')
  const envPath = resolve(configDir, saved.ApiKeyFile || '.env')
  const env = { ...(existsSync(envPath) && parseEnv(readFileSync(envPath, 'utf8').replace(/^\uFEFF/u, ''))), ...process.env }
  const config = {
    host: '127.0.0.1', port: 25565, auth: 'offline', bots: [DEFAULT_NAMES[0]], owner: '',
    bridgePort: 17925, persona: saved.CoopPersona || '冒险伙伴',
    connectionFile: join(HOME_DIR, CONNECTION_FILE), permissions: {},
    ...saved, ...options, configDir, profilesFolder: join(configDir, 'profiles'),
  }
  if (config.writeConnection === false) config.connectionFile = undefined
  if (options.configDir && !options.connectionFile && !saved.connectionFile && config.connectionFile) {
    config.connectionFile = join(dirname(configDir), CONNECTION_FILE)
  }
  if (config.connectionFile) config.connectionFile = resolve(config.connectionFile)
  if (typeof config.host !== 'string' || !config.host || /[\s/\\]/u.test(config.host) ||
      !portInRange(config.port, 1) || !portInRange(config.bridgePort, 0) || !['offline', 'microsoft'].includes(config.auth) ||
      (config.version !== undefined && typeof config.version !== 'string') || (config.owner !== '' && !validName(config.owner))) {
    throw new TypeError('Invalid Minecraft host, port, auth, version, or owner')
  }
  if (!Array.isArray(config.bots) || config.bots.length < 1 || config.bots.length > 3 || !config.bots.every(validName) ||
      new Set(config.bots.map(name => name.toLowerCase())).size !== config.bots.length ||
      config.bots.some(name => name.toLowerCase() === config.owner.toLowerCase())) {
    throw new TypeError('Configure 1–3 distinct Java bot names, different from the owner')
  }
  config.autonomous ??= config.bots.length >= 2 && !config.owner
  config.banter ??= config.bots.length >= 2
  config.banterIntervalMs ??= 45_000
  if (typeof config.autonomous !== 'boolean' || typeof config.banter !== 'boolean' ||
      !Number.isInteger(config.banterIntervalMs) || config.banterIntervalMs < 100 || config.banterIntervalMs > 2 ** 31 - 1) {
    throw new TypeError('Invalid autonomous, banter, or banterIntervalMs (100–2147483647 ms)')
  }
  if (!object(config.permissions) || Object.entries(config.permissions).some(([key, value]) =>
    !MC_PERMISSION_SPECS.some(spec => spec.key === key) || typeof value !== 'boolean')) throw new TypeError('Invalid permissions')
  if (typeof config.persona !== 'string' || (config.token !== undefined &&
    (typeof config.token !== 'string' || !/^[\x21-\x7e]+$/.test(config.token)))) throw new TypeError('Invalid persona or bridge token')
  config.llm = {
    baseUrl: env.DEEPSEEK_BASE_URL || env.OPENAI_BASE_URL, apiKey: env.DEEPSEEK_API_KEY || env.OPENAI_API_KEY,
    model: saved.Model || env.OPENAI_MODEL, apiMode: saved.ModelApiMode || env.OPENAI_API_MODE,
    ...config.llm,
  }
  const memoryProvider = saved.CoopMemoryProvider ?? 'local_json'
  config.memory = {
    file: join(configDir, 'memory.json'),
    provider: memoryProvider,
    endpoint: saved.CoopMemoryEndpoint,
    token: env.GAME_SIDEKICK_MEMORY_TOKEN || env.MEMORY_PROVIDER_TOKEN,
    tokenPath: saved.CoopMemoryTokenFile?.startsWith('~/') ? resolve(homedir(), saved.CoopMemoryTokenFile.slice(2))
      : saved.CoopMemoryTokenFile ? resolve(configDir, saved.CoopMemoryTokenFile) : undefined,
    namespace: `minecraft:${config.host}:${config.port}:${config.owner || 'local'}`.slice(0, 160),
    companion: saved.CoopSharedMemory === true ? saved.CoopPersona || '' : '',
    ...config.memory,
  }
  validateMemoryConfig(config.memory)
  return config
}

const availableForBanter = agent => agent.connected && !agent.paused && !['eat', 'flee'].includes(agent.job?.action)

export class MinecraftSidekickRuntime {
  constructor({ botFactory = options => new BotAgent(options), ...config } = {}) {
    this.config = loadConfig(config)
    this.botFactory = botFactory
    this.agents = new Map()
    this.claims = new ClaimTable()
    this.memory = new MemoryStore(this.config.memory)
    this.llm = new LlmClient(this.config.llm)
    this.sessionId = randomUUID()
    this.revision = 0
    this.banterInFlight = false
    this.banterCount = 0
    this.lastBanterAt = -Infinity
    this.bridge = new CoopBridgeServer(this, { ...this.config, port: this.config.bridgePort })
  }

  get ready() { return [...this.agents.values()].some(agent => agent.connected) }
  get role() { return this.ready ? 'coop_host' : 'title' }

  async start() {
    await this.bridge.start()
    const results = await Promise.allSettled(this.config.bots.map(name => this.summon(name)))
    const failed = results.find(result => result.status === 'rejected')
    if (failed) {
      await this.close()
      throw failed.reason
    }
    if (this.config.banter) this.scheduleBanter()
    return this
  }

  scheduleBanter() {
    if (this.closing) return
    this.banterTimer = setTimeout(async () => {
      try { await this.runBanter() } catch (error) {
        this.bridge.emit('alert', null, `伙伴对话出错：${error.message}`)
      } finally { this.scheduleBanter() }
    }, this.config.banterIntervalMs)
  }

  async runBanter() {
    if (!this.config.banter || this.closing || this.banterInFlight ||
        performance.now() - this.lastBanterAt < this.config.banterIntervalMs) return
    const peers = [...this.agents.values()].filter(availableForBanter)
    if (peers.length < 2) return
    const i = this.banterCount % peers.length
    const initiator = peers[i], responder = peers[(i + 1) % peers.length]
    const canContinue = () => !this.closing && availableForBanter(initiator) && availableForBanter(responder)
    this.banterInFlight = true
    try {
      const speaker = initiator.getSnapshot(), partner = responder.getSnapshot()
      const first = await this.llm.banter(speaker, partner, { persona: initiator.persona })
      if (!canContinue()) return
      initiator.speakBanter(first.reply, { source: first.source, meta: { to: responder.name },
        suggestedAction: buildOfflineBanter(speaker, partner).suggestedAction })
      const replySpeaker = responder.getSnapshot(), replyPartner = initiator.getSnapshot()
      const second = await this.llm.banter(replySpeaker, replyPartner, {
        persona: responder.persona, incomingLine: first.reply, incomingSpeaker: initiator.name,
      })
      if (canContinue()) {
        responder.speakBanter(second.reply, { source: second.source, meta: { reply_to: initiator.name },
          suggestedAction: buildOfflineBanter(replySpeaker, replyPartner, first.reply).suggestedAction })
        this.banterCount++
      }
    } finally {
      this.lastBanterAt = performance.now()
      this.banterInFlight = false
    }
  }

  async summon(name) {
    if (this.closing) return { error: 'runtime_stopping' }
    const names = [...new Set([...this.config.bots, ...DEFAULT_NAMES])]
    name = name?.trim() || names.find(candidate => !this.agents.has(candidate.toLowerCase()) &&
      candidate.toLowerCase() !== this.config.owner.toLowerCase())
    if (!validName(name) || name.toLowerCase() === this.config.owner.toLowerCase()) return { error: 'invalid_bot_name' }
    const actorId = name.toLowerCase()
    if (this.agents.has(actorId)) return { error: 'peer_already_summoned', actorId }
    if (this.agents.size >= 3) return { error: 'peer_limit' }
    const agent = this.botFactory({ name, config: this.config, claims: this.claims, memory: this.memory, llm: this.llm,
      emit: (kind, text, data) => this.bridge.emit(kind, agent, text, data),
      acceptsChat: (sender, text) => this.gameDirective(agent, sender, text),
      siblingJobs: () => [...this.agents.values()].filter(peer => peer !== agent && peer.connected &&
        !peer.paused && peer.job && !peer.job.signal.aborted).map(peer => peer.job.action),
    })
    this.agents.set(actorId, agent)
    try { await agent.connect() } catch (error) {
      this.agents.delete(actorId)
      await agent.disconnect()
      throw error
    }
    this.bridge.emit('highlight', agent, `已启动 ${name}`, { minecraft_kind: 'system' })
    return { actorId, detail: `已启动 ${name}` }
  }

  async dismiss(name) {
    const actorId = name.toLowerCase()
    const agent = this.agents.get(actorId)
    if (!agent) return { error: 'peer_not_found' }
    if (agent.closed) return { error: 'peer_stopping', actorId }
    await agent.disconnect()
    this.agents.delete(actorId)
    this.bridge.emit('highlight', agent, `已退出 ${agent.name}`, { minecraft_kind: 'system' })
    return { actorId }
  }

  async close() {
    this.closing ??= this.shutdown()
    await this.closing
  }

  async shutdown() {
    clearTimeout(this.banterTimer)
    await this.bridge.close()
    await Promise.all([...this.agents.keys()].map(name => this.dismiss(name)))
  }

  gameDirective(agent, sender, text) {
    const actors = [...this.agents.values()]
    const lower = sender.toLowerCase()
    if (actors.some(peer => peer.actorId === lower || peer.bot?.username?.toLowerCase() === lower)) return null
    if (this.config.owner && this.config.owner.toLowerCase() !== lower) return null
    const command = parseChatCommand(text, actors.map(peer => peer.name))
    if (!command) return null
    const target = command.targetName ? this.agents.get(command.targetName.toLowerCase()) : actors.find(peer => peer.connected)
    return target === agent ? { ...command, sender } : null
  }

  findPeer({ peer_id, peer_name }, { onlineOnly = false } = {}) {
    const peers = [...this.agents.values()].filter(agent => onlineOnly ? agent.connected : !agent.closed)
    const name = peer_name?.trim().toLowerCase()
    if (peer_id || name) {
      const peer = peers.find(agent => (!peer_id || agent.actorId === peer_id) &&
        (!name || agent.actorId === name || CHAT_NAMES[agent.name] === name))
      return peer ?? 'peer_not_found'
    }
    return peers.length === 1 ? peers[0] : peers.length ? 'ambiguous_peer' : 'no_coop_peer_online'
  }

  async control(body) {
    const { op, text, key, enabled, gold_limit: budget } = body
    if (op === 'summon') return this.summon(body.peer_name)
    if (op === 'stop_all') {
      for (const agent of this.agents.values()) agent.setPaused(true)
      this.bridge.emit('highlight', null, '所有伙伴已暂停', { minecraft_kind: 'system' })
      return { detail: '所有伙伴已暂停' }
    }
    const agent = this.findPeer(body)
    if (typeof agent === 'string') return { error: agent }
    const actorId = agent.actorId
    let error
    switch (op) {
      case 'dismiss': return this.dismiss(agent.name)
      case 'pause': case 'resume': agent.setPaused(op === 'pause'); break
      case 'set_goal': case 'advise':
        error = text?.trim() ? agent.applyOrder(parseOrder(text), { advice: op === 'advise' }) : 'empty_text'
        break
      case 'set_perms':
        if (!MC_PERMISSION_SPECS.some(spec => spec.key === key) || typeof enabled !== 'boolean') error = 'invalid_perm_args'
        else agent.setPermission(key, enabled)
        break
      case 'set_budget':
        if (budget === undefined) error = 'invalid_budget'
        else agent.budget = budget
        break
    }
    return { actorId, error }
  }

  tools() {
    const peers = [...this.agents.values()].map(agent => ({
      actor_id: agent.actorId, name: agent.name, tools: buildToolCatalog(agent.permissions),
    }))
    return { tools: [...new Map(peers.flatMap(peer => peer.tools.map(tool => [tool.name, tool]))).values()], peers }
  }

  observe() {
    const snapshots = [...this.agents.values()].map(agent => [agent, agent.getSnapshot()])
    const peers = snapshots.map(([agent, state]) => ({
      actor_id: agent.actorId, name: agent.name, persona: agent.persona, running: state.connected && !state.paused,
      phase: state.paused ? 'paused' : state.phase, location: state.dimension ?? '',
      ...(state.position && { tile: [Math.floor(state.position.x), Math.floor(state.position.z)] }),
      ...(Number.isFinite(state.hp) && Number.isFinite(state.food) && {
        vitals: { hp: Math.ceil(state.hp), max_hp: 20, energy: Math.ceil(state.food), max_energy: 20 },
      }),
      ...(state.freeSlots !== undefined && { free_slots: state.freeSlots }),
      active_job: state.activeJob, goal: state.goal, blocked_reason: state.blockedReason, last_ack: state.lastAck,
      permissions: Object.keys(state.permissions).filter(key => state.permissions[key]), verified_ledger: state.verifiedLedger,
    }))
    const game_data = { online_count: snapshots.filter(([, state]) => state.connected).length,
      permission_specs: MC_PERMISSION_SPECS,
      multi_ai: { autonomous: this.config.autonomous && !this.config.owner,
        banter_enabled: this.config.banter, banter_count: this.banterCount },
      companions: Object.fromEntries(snapshots.map(([agent, state]) => [agent.actorId, {
        position: state.position, inventory: state.inventory, time_of_day: state.timeOfDay, budget: state.budget, mode: state.mode,
      }])),
    }
    const live_state = { peers }
    const ready = this.ready
    const phase = ready ? (peers.some(peer => peer.running) ? 'running' : 'idle')
      : ['starting', 'recovering', 'stopping', 'fault'].find(phase => peers.some(peer => peer.phase === phase)) ?? 'idle'
    const maintenance = { release: ready ? 'owned' : 'never-acquired',
      pendingActions: peers.filter(peer => peer.active_job).length, pendingTransactions: 0, blockers: [],
    }
    const stamp = JSON.stringify({ phase, live_state, game_data })
    if (stamp !== this.lastObservation) {
      this.lastObservation = stamp
      this.revision++
    }
    return { protocol: PROTOCOL, observed_at: Date.now(), revision: this.revision, session_id: this.sessionId,
      game_id: GAME_ID, role: this.role, ready, phase, maintenance, live_state, game_data }
  }
}
