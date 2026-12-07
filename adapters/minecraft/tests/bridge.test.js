import assert from 'node:assert/strict'
import { execFile } from 'node:child_process'
import { once } from 'node:events'
import { readFile, mkdtemp, rm } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { BotAgent } from '../src/bot-agent.js'
import { MinecraftSidekickRuntime } from '../src/runtime.js'

const schema = JSON.parse(await readFile(new URL('../../../protocol/coop-bridge-v1.schema.json', import.meta.url))).$defs
const packageVersion = JSON.parse(await readFile(new URL('../package.json', import.meta.url))).version

function assertRequired(name, value) {
  for (const field of schema[name].required) assert.ok(Object.hasOwn(value, field), `${name}.${field}`)
}

class MockBotAgent extends BotAgent {
  ticks = 0
  firstTick = new Promise(resolve => { this.didTick = resolve })
  messages = []

  async connect() {
    this.actions.perform = job => new Promise(resolve => job.signal.addEventListener('abort', resolve, { once: true }))
    this.bot = {
      entity: { position: { x: 12.5, y: 64, z: -2.5 } }, game: { dimension: 'overworld' },
      health: 17, food: 15, time: { day: 1, timeOfDay: 1000 }, players: {},
      inventory: { items: () => [{ name: 'oak_log', count: 3 }], emptySlotCount: () => 35 },
      nearestEntity: () => null, findBlock: () => null, pathfinder: { setGoal: () => {} },
      chat: text => this.messages.push(text),
    }
    this.phase = 'running'
    this.timer = setInterval(() => this.tick(), 50)
  }

  tick() {
    super.tick()
    this.didTick(++this.ticks)
  }

}

async function startRuntime(t, options = {}) {
  const dir = await mkdtemp(join(tmpdir(), 'sidekick-bridge-'))
  const connectionFile = join(dir, 'minecraft-sidekick.json')
  const runtime = new MinecraftSidekickRuntime({
    botFactory: options => new MockBotAgent(options), bots: ['XiaoMai'], bridgePort: 0,
    configDir: join(dir, 'config'), connectionFile, llm: { apiKey: '', baseUrl: 'http://127.0.0.1:1' },
    memory: { endpoint: undefined },
    ...options,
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
  assert.equal(caps.version, packageVersion)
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
  assert.deepEqual(await request('/receipts/missing'), {
    protocol: 'coop-bridge/v1', command_id: 'missing', unknown: true,
  })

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
  const single = await request('/chat', { command_id: 'single', text: 'bag' })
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

test('Minecraft CoopBridge passes protocol conformance', { timeout: 15000 }, async t => {
  const { connectionFile } = await startRuntime(t)
  const runner = fileURLToPath(new URL('../../../protocol/conformance/run.py', import.meta.url))
  await promisify(execFile)(process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3'),
    [runner, '--connection', connectionFile])
})

test('bots tick without a connected HTTP client', { timeout: 2000 }, async t => {
  const { runtime } = await startRuntime(t)
  const agent = runtime.agents.get('xiaomai')
  agent.applyOrder({ action: 'mine', item: 'stone', count: null, raw: 'mine stone' })
  await agent.firstTick
  assert.ok(agent.ticks > 0)
  assert.equal(agent.getSnapshot().activeJob, 'mine')
})

test('ownerless bots start free and banter rotates in pairs without overwriting player orders', async t => {
  const { runtime } = await startRuntime(t, { bots: ['XiaoMai', 'XiaoShi'] })
  const [mai, shi] = [...runtime.agents.values()]
  assert.deepEqual([mai.mode, shi.mode], ['free', 'free'])
  assert.deepEqual(runtime.observe().game_data.multi_ai, { autonomous: true, banter_enabled: true, banter_count: 0 })
  mai.applyOrder({ action: 'mine', item: 'stone', count: 5, raw: 'mine stone 5' })
  const order = mai.order
  shi.setPaused(true)
  await runtime.runBanter()
  assert.deepEqual([mai.messages.length, shi.messages.length], [0, 0])
  shi.setPaused(false)
  await Promise.all([runtime.runBanter(), runtime.runBanter()])
  await runtime.runBanter() // A second trigger inside the cooldown is ignored.
  const events = async () => {
    const response = await fetch(runtime.bridge.url + '/coop/v1/events', { headers: {
      Authorization: `Bearer ${runtime.bridge.token}`,
    } })
    return (await response.json()).events.filter(event => event.kind === 'peer_chat' && event.data.banter)
  }
  const [first, second, ...extra] = await events()
  assert.deepEqual(extra, [])
  assert.deepEqual([first.data, second.data], [
    { source: 'offline', banter: true, to: 'XiaoShi' }, { source: 'offline', banter: true, reply_to: 'XiaoMai' },
  ])
  assert.deepEqual([mai.messages, shi.messages], [[`[AI] ${first.text}`], [`[AI] ${second.text}`]])
  assert.equal(mai.order, order)
  assert.equal(mai.goal, order.raw)
  assert.equal(runtime.gameDirective(mai, 'XiaoShi', '!ai XiaoMai mine'), null)

  runtime.lastBanterAt -= runtime.config.banterIntervalMs
  await runtime.runBanter()
  assert.deepEqual((await events()).map(event => event.actor_id), ['xiaomai', 'xiaoshi', 'xiaoshi', 'xiaomai'])
  await runtime.dismiss(shi.name)
  runtime.lastBanterAt -= runtime.config.banterIntervalMs
  await runtime.runBanter()
  assert.equal(runtime.observe().game_data.multi_ai.banter_count, 2)
})

test('banter model receives both live inventories and hears the first line exactly once', async t => {
  const requests = []
  const server = createServer(async (req, res) => {
    const raw = []
    for await (const part of req) raw.push(part)
    const { messages } = JSON.parse(Buffer.concat(raw))
    const sent = JSON.parse(messages[1].content)
    requests.push(sent)
    const content = sent.incomingLine ? '好，我也看看附近。' : '我这儿有三块橡木，先做工具。'
    res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ choices: [{ message: { content } }] }))
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => new Promise(resolve => server.close(resolve)))
  const { runtime } = await startRuntime(t, { bots: ['XiaoMai', 'XiaoShi'],
    llm: { apiKey: 'fixture', baseUrl: `http://127.0.0.1:${server.address().port}` },
  })
  await runtime.runBanter()
  const [mai, shi] = [...runtime.agents.values()]
  assert.deepEqual([mai.messages, shi.messages], [['[AI] 我这儿有三块橡木，先做工具。'], ['[AI] 好，我也看看附近。']])
  assert.deepEqual(requests.map(({ speaker, partner, incomingLine, incomingSpeaker }) => [
    speaker.name, speaker.inventory, partner.name, partner.inventory, incomingLine, incomingSpeaker,
  ]), [
    ['XiaoMai', { oak_log: 3 }, 'XiaoShi', { oak_log: 3 }, undefined, undefined],
    ['XiaoShi', { oak_log: 3 }, 'XiaoMai', { oak_log: 3 }, '我这儿有三块橡木，先做工具。', 'XiaoMai'],
  ])
})
