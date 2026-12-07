import assert from 'node:assert/strict'
import { readFile, mkdtemp, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { BotAgent } from '../src/bot-agent.js'
import { MinecraftSidekickRuntime } from '../src/runtime.js'

const schema = JSON.parse(await readFile(new URL('../../../protocol/coop-bridge-v1.schema.json', import.meta.url))).$defs

function assertRequired(name, value) {
  for (const field of schema[name].required) assert.ok(Object.hasOwn(value, field), `${name}.${field}`)
}

class MockBotAgent extends BotAgent {
  ticks = 0
  firstTick = new Promise(resolve => { this.didTick = resolve })
  messages = []

  async connect() {
    this.bot = {
      entity: { position: { x: 12.5, y: 64, z: -2.5 } }, game: { dimension: 'overworld' },
      health: 17, food: 15, time: { day: 1, timeOfDay: 1000 }, players: {},
      inventory: { items: () => [{ name: 'oak_log', count: 3 }], emptySlotCount: () => 35 },
      nearestEntity: () => null, pathfinder: { setGoal: () => {} },
      chat: text => this.messages.push(text),
    }
    this.phase = 'running'
    this.timer = setInterval(() => this.tick(), 50)
  }

  tick() {
    super.tick()
    this.didTick(++this.ticks)
  }

  perform(job) {
    return new Promise(resolve => job.signal.addEventListener('abort', resolve, { once: true }))
  }
}

async function startRuntime(t) {
  const dir = await mkdtemp(join(tmpdir(), 'sidekick-bridge-'))
  const connectionFile = join(dir, 'minecraft.json')
  const runtime = new MinecraftSidekickRuntime({
    botFactory: options => new MockBotAgent(options), bots: ['XiaoMai'], bridgePort: 0,
    configDir: join(dir, 'config'), connectionFile, llm: { apiKey: '', baseUrl: 'http://127.0.0.1:1' },
    memory: { endpoint: undefined },
  })
  t.after(async () => {
    try { await runtime.close() } finally { await rm(dir, { recursive: true }) }
  })
  await runtime.start()
  return { runtime, connectionFile }
}

test('Minecraft CoopBridge discovery, observation, commands, targeting and event cursors', async t => {
  const { runtime, connectionFile } = await startRuntime(t)
  const conn = JSON.parse(await readFile(connectionFile, 'utf8'))
  assert.equal(conn.url, runtime.bridge.url)
  assert.equal(conn.game_id, 'minecraft')
  assert.equal(conn.protocol, 'coop-bridge/v1')
  assert.equal((await fetch(conn.url + '/coop/v1/capabilities', {
    headers: { Authorization: 'Bearer wrong' },
  })).status, 401)

  async function request(path, body, expectedStatus = 200) {
    const response = await fetch(conn.url + '/coop/v1' + path, {
      method: body ? 'POST' : 'GET',
      headers: { Authorization: `Bearer ${conn.token}`, 'Content-Type': 'application/json' },
      body: body && JSON.stringify(body),
    })
    const data = await response.json()
    assert.equal(response.status, expectedStatus, JSON.stringify(data))
    return data
  }

  const caps = await request('/capabilities')
  assertRequired('CapabilitiesResponse', caps)
  assert.equal(caps.version, '0.1.0')
  assert.equal(caps.ready, true)
  assert.ok(caps.control_ops.includes('set_perms'))
  const obs = await request('/observe')
  assertRequired('ObserveResponse', obs)
  assertRequired('MaintenanceState', obs.maintenance)
  assert.equal(obs.game_id, caps.game_id)
  assert.equal(obs.role, 'coop_host')
  assert.equal(obs.phase, 'running')
  assert.equal(obs.ready, true)
  assert.ok(Number.isInteger(obs.observed_at) && Number.isInteger(obs.revision) && obs.revision >= 0)
  assert.equal(obs.session_id, runtime.sessionId)
  const [peer] = obs.live_state.peers
  assertRequired('PeerSnapshot', peer)
  assert.deepEqual(peer.tile, [12, -3])
  assert.deepEqual(peer.vitals, { hp: 17, max_hp: 20, energy: 15, max_energy: 20 })
  assert.deepEqual(obs.game_data.companions.xiaomai.inventory, { oak_log: 3 })
  assert.deepEqual((await request('/tools')).tools.map(tool => tool.name), peer.permissions)

  const session_id = obs.session_id
  const control = (command_id, op, args = {}) => request('/control', { session_id, command_id, op, ...args })
  const chat = (command_id, args = {}) => request('/chat', { session_id, command_id, text: 'bag', ...args })
  const agent = runtime.agents.get('xiaomai')
  const order = await control('mine-order', 'set_goal', { text: 'mine stone' })
  assert.equal(order.command_status, 'committed')
  agent.tick()
  const active = agent.job
  assert.equal(active.action, 'mine')
  runtime.claims.claim('ore', agent.actorId)
  const revoke = await control('revoke', 'set_perms', { key: 'mine', enabled: false })
  assert.equal(revoke.command_status, 'committed')
  assert.equal(active.signal.aborted, true)
  assert.equal(runtime.claims.isClaimedByOther('ore', 'xiaoshi'), false)
  const [blocked] = (await request('/observe')).live_state.peers
  assert.equal(blocked.active_job, '')
  assert.equal(blocked.blocked_reason, 'permission_denied:mine')
  assert.equal((await request('/tools')).tools.some(tool => tool.name === 'mine'), false)

  const paused = await control('pause-1', 'pause')
  assert.equal(paused.command_status, 'committed')
  assert.equal((await request('/observe')).live_state.peers[0].phase, 'paused')
  assert.equal((await control('resume-1', 'resume')).command_status, 'committed')
  assert.deepEqual(await control('pause-1', 'pause'), paused)
  assert.equal((await request('/observe')).live_state.peers[0].running, true)
  assert.deepEqual(await request('/receipts/pause-1'), paused)
  assert.equal((await request('/receipts/missing', undefined, 404)).error, 'not_found')

  const summon = await control('summon-1', 'summon', { peer_name: 'XiaoShi' })
  assert.equal(summon.command_status, 'committed')
  assert.equal(summon.peer_id, 'xiaoshi')
  assert.equal((await request('/observe')).game_data.online_count, 2)
  assert.equal((await chat('wrong-name', { peer_id: 'xiaomai', peer_name: 'XiaoShi' })).rejection_code, 'peer_not_found')
  assert.equal((await chat('ambiguous')).rejection_code, 'ambiguous_peer')
  const targeted = await chat('targeted', { peer_name: '小石' })
  assert.equal(targeted.actor_id, 'xiaoshi')
  assert.equal(agent.messages.length, 0)
  assert.equal((await control('dismiss-1', 'dismiss', { peer_id: 'xiaoshi' })).command_status, 'committed')
  const single = await chat('single')
  assert.equal(single.actor_id, 'xiaomai')
  assert.ok(single.reply.includes('oak_log ×3'))
  assert.equal(agent.messages.length, 1)

  const all = (await request('/events')).events.map(event => event.seq)
  const paged = []
  let cursor = 0
  while (paged.length < all.length) {
    const page = await request(`/events?after=${cursor}&limit=2`)
    assert.ok(page.events.length > 0 && page.events.length <= 2)
    for (const event of page.events) {
      assert.ok(event.seq > cursor)
      cursor = event.seq
      paged.push(cursor)
    }
    assert.equal(page.next_cursor, cursor)
  }
  assert.deepEqual(paged, all)
  const end = await request(`/events?after=${cursor}`)
  assert.deepEqual(end.events, [])
  assert.equal(end.next_cursor, cursor)
})

test('bots tick without a connected HTTP client', { timeout: 2000 }, async t => {
  const { runtime } = await startRuntime(t)
  const agent = runtime.agents.get('xiaomai')
  agent.applyOrder({ action: 'mine', item: 'stone', count: null, raw: 'mine stone' })
  await agent.firstTick
  assert.ok(agent.ticks > 0)
  assert.equal(agent.getSnapshot().activeJob, 'mine')
})
