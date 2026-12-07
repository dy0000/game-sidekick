import assert from 'node:assert/strict'
import { mkdtemp, readFile, rm } from 'node:fs/promises'
import { Agent, request } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { parseArgs } from 'node:util'

const { values: args } = parseArgs({ options: {
  host: { type: 'string', default: '127.0.0.1' },
  port: { type: 'string', default: '55926' },
  bots: { type: 'string', default: 'XiaoMai,XiaoShi' },
  'bridge-port': { type: 'string', default: '0' },
  'banter-interval': { type: 'string', default: '1500' },
} })
const port = Number(args.port)
const bridgePort = Number(args['bridge-port'])
if (port === 55916 || bridgePort === 55916) {
  console.error('Refusing port 55916: use an isolated Minecraft test server.')
  process.exit(1)
}

const bots = args.bots.split(',').map(name => name.trim())
assert.equal(bots.length, 2, 'Provide exactly two bot usernames with --bots.')
const [{ MinecraftSidekickRuntime }, { BotAgent }] = await Promise.all([
  import('../src/runtime.js'), import('../src/bot-agent.js'),
])

class VerifiedAgent extends BotAgent {
  ticks = 0
  tick() {
    super.tick()
    this.ticks++
  }
}

const abort = new AbortController()
const interrupt = () => abort.abort(new Error('Live verification interrupted'))
process.once('SIGINT', interrupt)
process.once('SIGTERM', interrupt)
const client = new Agent({ keepAlive: true })
const dir = await mkdtemp(join(tmpdir(), 'sidekick-minecraft-live-'))
const connectionFile = join(dir, 'minecraft-sidekick.json')
let runtime

async function waitFor(check, description, timeoutMs) {
  const until = Date.now() + timeoutMs
  do {
    abort.signal.throwIfAborted()
    if (await check()) return
    await delay(100, undefined, { signal: abort.signal })
  } while (Date.now() < until)
  throw new Error(`Timed out waiting for ${description}`)
}

try {
  runtime = new MinecraftSidekickRuntime({
    host: args.host, port, bots, bridgePort, connectionFile, configDir: join(dir, 'config'),
    banterIntervalMs: Number(args['banter-interval']),
    permissions: { sleep: false }, botFactory: options => new VerifiedAgent(options),
    llm: { apiKey: '', baseUrl: 'https://api.deepseek.com' },
  })
  await runtime.start()
  const { url, token } = JSON.parse(await readFile(connectionFile, 'utf8'))
  const call = (path, body) => new Promise((resolve, reject) => {
    const req = request(url + '/coop/v1' + path, {
      agent: client, signal: abort.signal, method: body ? 'POST' : 'GET',
      headers: { Authorization: `Bearer ${token}`, ...(body && { 'Content-Type': 'application/json' }) },
    }, async res => {
      try {
        let raw = ''
        res.setEncoding('utf8')
        for await (const chunk of res) raw += chunk
        assert.equal(res.statusCode, 200, `${path}: ${raw}`)
        resolve(JSON.parse(raw))
      } catch (error) { reject(error) }
    })
    req.on('error', reject)
    req.setTimeout(5000, () => req.destroy(new Error(`Bridge request timed out: ${path}`)))
    req.end(body ? JSON.stringify(body) : undefined)
  })

  const agents = [...runtime.agents.values()]
  await waitFor(() => agents.every(agent => agent.connected && Number.isFinite(agent.bot.health) &&
    Number.isFinite(agent.bot.food)), 'both Mineflayer bots to spawn with vitals', 30_000)
  const caps = await call('/capabilities')
  assert.equal(caps.protocol, 'coop-bridge/v1')
  assert.equal(caps.game_id, 'minecraft')
  assert.equal(caps.ready, true)
  const obs = await call('/observe')
  assert.equal(obs.game_data.online_count, 2)
  assert.equal(obs.game_data.multi_ai.autonomous, true)
  for (const { actorId, bot } of agents) {
    const peer = obs.live_state.peers.find(entry => entry.actor_id === actorId)
    const state = obs.game_data.companions[actorId]
    assert.equal(state.mode, 'free')
    const { x, y, z } = state.position
    assert.ok([x, y, z].every(Number.isFinite))
    // Physics keeps moving between the HTTP observation and this read.
    assert.ok(Math.hypot(x - bot.entity.position.x, y - bot.entity.position.y, z - bot.entity.position.z) < 4)
    assert.deepEqual(peer.vitals, { hp: Math.ceil(bot.health), max_hp: 20, energy: Math.ceil(bot.food), max_energy: 20 })
    const inventory = {}
    for (const { name, count } of bot.inventory.items()) inventory[name] = (inventory[name] ?? 0) + count
    assert.deepEqual(state.inventory, inventory)
    assert.equal(peer.free_slots, bot.inventory.emptySlotCount())
  }

  await waitFor(async () => (await call('/observe')).game_data.multi_ai.banter_count >= 1,
    'one autonomous banter exchange', 30_000)
  const banter = (await call('/events?after=0')).events.filter(event => event.kind === 'peer_chat' && event.data.banter)
  assert.deepEqual(banter.slice(0, 2).map(event => event.actor_id), bots.map(name => name.toLowerCase()))
  assert.equal(banter[0].data.to, bots[1])
  assert.equal(banter[1].data.reply_to, bots[0])
  const silence = await call('/control', { session_id: obs.session_id, command_id: 'pause-second',
    peer_id: agents[1].actorId, op: 'pause' })
  assert.equal(silence.command_status, 'committed')

  const peer_id = agents[0].actorId
  const tools = await call('/tools')
  assert.equal(tools.peers.length, 2)
  assert.ok(tools.peers.find(peer => peer.actor_id === peer_id).tools.some(tool => tool.name === 'gather'))
  const command = (path, command_id, fields) => call(path, { session_id: obs.session_id, command_id, peer_id, ...fields })
  for (const [op, fields] of [
    ['set_perms', { key: 'gather', enabled: false }], ['set_goal', { text: 'stop' }], ['pause', {}], ['resume', {}],
  ]) {
    const receipt = await command('/control', op, { op, ...fields })
    assert.equal(receipt.command_status, 'committed', JSON.stringify(receipt))
    assert.deepEqual(await call(`/receipts/${op}`), receipt)
    if (op === 'pause' || op === 'resume') {
      const peer = (await call('/observe')).live_state.peers.find(entry => entry.actor_id === peer_id)
      assert.equal(peer.running, op === 'resume')
    }
  }
  const status = await command('/chat', 'status', { text: 'status' })
  assert.equal(status.actor_id, peer_id)
  assert.equal(status.source, 'offline')
  assert.match(status.reply, /生命 \d+\/20，饥饿 \d+\/20/u)
  assert.equal((await call('/receipts/status')).command_status, 'committed')
  const events = await call('/events?after=0')
  assert.ok(events.events.some(event => event.kind === 'peer_chat' && event.actor_id === peer_id))
  assert.equal(events.next_cursor, events.events.at(-1).seq)
  assert.deepEqual((await call(`/events?after=${events.next_cursor}`)).events, [])

  client.destroy()
  const ticks = agents.map(agent => agent.ticks)
  await waitFor(() => agents.every((agent, i) => agent.connected && agent.ticks > ticks[i]), 'standalone bot ticks', 5000)
  console.log(`Live verification passed: ${bots.join(', ')} entered free mode and exchanged banter on ${args.host}:${port}.`)
} finally {
  client.destroy()
  try { await runtime?.close() } finally { await rm(dir, { recursive: true }) }
}
