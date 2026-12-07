import assert from 'node:assert/strict'
import { once } from 'node:events'
import { mkdtemp, readFile, rm } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { buildOfflineBanter, chooseOfflineAction, pickAutonomousCraft } from '../src/planning.js'
import { buildToolCatalog, ClaimTable, defaultPermissions, MC_PERMISSION_SPECS } from '../src/permissions.js'
import { MemoryStore } from '../src/memory.js'
import { parseChatCommand } from '../src/commands.js'
import { LlmClient, validateModelBaseUrl } from '../src/llm.js'

async function mockApi(t, respond) {
  const requests = []
  const server = createServer(async (req, res) => {
    const chunks = []
    for await (const chunk of req) chunks.push(chunk)
    const request = {
      path: req.url, method: req.method, auth: req.headers.authorization, body: JSON.parse(Buffer.concat(chunks)),
    }
    requests.push(request)
    const [status, body] = respond(request)
    res.writeHead(status, { 'Content-Type': 'application/json' }).end(JSON.stringify(body))
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => new Promise(resolve => server.close(resolve)))
  return { url: `http://127.0.0.1:${server.address().port}`, requests }
}

test('permissions expose tools only for allowed actions', () => {
  assert.deepEqual(MC_PERMISSION_SPECS.filter(spec => spec.tier === 3).map(spec => [spec.key, spec.default]), [
    ['combat', false], ['build', false],
  ])
  const perms = defaultPermissions()
  assert.deepEqual(buildToolCatalog(perms).map(tool => tool.name), ['gather', 'follow', 'sleep', 'mine', 'craft', 'store'])
  const tools = buildToolCatalog({ ...perms, mine: false, combat: true })
  assert.equal(tools.some(tool => tool.name === 'mine'), false)
  assert.equal(tools.some(tool => tool.name === 'combat'), true)
})

test('soft claims can be renewed, expire, and are released per actor', () => {
  const claims = new ClaimTable(30)
  assert.equal(claims.claim('tree', 'mai', 0), true)
  assert.equal(claims.claim('tree', 'shi', 10), false)
  assert.equal(claims.claim('tree', 'mai', 20), true)
  assert.equal(claims.claim('tree', 'shi', 49), false)
  assert.equal(claims.claim('tree', 'shi', 50), true)
  claims.claim('chest', 'mai', 50)
  claims.releaseByActor('shi')
  assert.equal(claims.isClaimedByOther('tree', 'mai', 51), false)
  assert.equal(claims.isClaimedByOther('chest', 'shi', 51), true)
})

test('game chat accepts English and Chinese commands and explicit names', () => {
  const names = ['XiaoMai', 'XiaoShi']
  const cases = [
    ['!ai chop 4', '/ai 砍树 4', 'chop', null, 4],
    ['/ai mine iron 3', '!ai 挖矿 铁矿3', 'mine', 'iron', 3],
    ['!ai craft torch 8', '/ai 合成 火把 8', 'craft', 'torch', 8],
    ['!ai store', '/ai 存箱', 'store'],
    ['/ai bag', '!ai 背包', 'bag'],
    ['!ai status', '/ai 状态', 'status'],
    ['/ai pause', '!ai 暂停', 'pause'],
    ['!ai resume', '/ai 继续', 'resume'],
    ['/ai follow', '!ai 跟我走', 'follow'],
    ['!ai free', '/ai 自由行动', 'free'],
    ['/ai sleep', '!ai 睡觉', 'sleep'],
    ['!ai stop', '/ai 停下', 'stop'],
  ]
  for (const [english, chinese, action, item = null, count = null] of cases) {
    for (const text of [english, chinese]) {
      assert.deepEqual(parseChatCommand(text, names), { targetName: null, action, item, count, raw: text })
    }
  }
  assert.equal(parseChatCommand('小麦，砍树 2', names).targetName, 'XiaoMai')
  assert.equal(parseChatCommand('/ai xiaoshi: bag', names).targetName, 'XiaoShi')
  assert.equal(parseChatCommand('小麦的箱子在哪', names), null)
})

test('offline planning prioritizes survival, permissions, sleep, then following', () => {
  const defaults = defaultPermissions()
  const state = {
    hp: 20, food: 20, hostileDistance: 5, order: { action: 'mine' },
    night: true, bedNearby: true, mode: 'follow', ownerDistance: 20,
  }
  assert.deepEqual(chooseOfflineAction({ ...state, hp: 6, food: 12, edible: true }, defaults), { action: 'eat' })
  assert.deepEqual(chooseOfflineAction({ ...state, hp: 6 }, { ...defaults, combat: true }), { action: 'flee' })
  assert.deepEqual(chooseOfflineAction(state, defaults), { action: 'flee' })
  const safe = { ...state, hostileDistance: 40 }
  assert.deepEqual(chooseOfflineAction(safe, { ...defaults, mine: false }), {
    action: 'idle', blocked_reason: 'permission_denied:mine',
  })
  assert.equal(chooseOfflineAction(safe, defaults), state.order)
  assert.deepEqual(chooseOfflineAction({ ...safe, order: null }, defaults), { action: 'sleep' })
  assert.deepEqual(chooseOfflineAction({ ...safe, order: null, night: false }, defaults), { action: 'follow' })
})

test('free bots make tools, store when a chest is nearby and split gathering from mining', () => {
  for (const [inventory, item] of [
    [{ oak_log: 1 }, 'oak_planks'], [{ spruce_log: 1 }, 'spruce_planks'],
    [{ oak_planks: 4 }, 'crafting_table'], [{ crafting_table: 1, oak_planks: 4 }, 'stick'],
    [{ crafting_table: 1, oak_planks: 3, stick: 2 }, 'wooden_pickaxe'],
    [{ crafting_table: 1, oak_planks: 3, stick: 2, stone_pickaxe: 1 }, 'wooden_axe'],
    [{ oak_log: 1, wooden_pickaxe: 1, stone_axe: 1 }, null], [{ oak_planks: 1 }, null],
  ]) assert.equal(pickAutonomousCraft(inventory), item)

  const state = { mode: 'free', hp: 20, food: 20, gatherAvailable: true, mineAvailable: true, hasPickaxe: true, freeSlots: 4 }
  const plan = (changes, perms = {}) => chooseOfflineAction({ ...state, ...changes }, { ...defaultPermissions(), ...perms })
  assert.deepEqual(plan({ chestNearby: true, craftTarget: 'stick' }), { action: 'store' })
  assert.deepEqual(plan({ craftTarget: 'stick' }), { action: 'craft', item: 'stick', count: 1 })
  assert.equal(plan({}).action, 'gather')
  assert.equal(plan({ peerChopping: true }).action, 'mine')
  assert.equal(plan({ logsCount: 6 }).action, 'mine')
  assert.equal(plan({}, { gather: false }).action, 'mine')
  assert.equal(plan({ hasPickaxe: false, gatherAvailable: false }).action, 'idle')
})

test('offline banter refers to actual inventory and offers permitted complementary work', () => {
  const speaker = { inventory: { wooden_pickaxe: 1 }, mode: 'free', permissions: defaultPermissions(), food: 20 }
  const partner = { activeJob: 'chop', inventory: { diamond: 3 } }
  const first = buildOfflineBanter(speaker, partner)
  assert.equal(first.suggestedAction, 'mine')
  assert.match(first.reply, /我有镐/u)
  const second = buildOfflineBanter({ ...speaker, inventory: {} }, partner, first.reply)
  assert.equal(second.suggestedAction, 'gather')
  assert.match(second.reply, /^收到/u)
  assert.doesNotMatch(second.reply, /镐|钻石|我有/u)
  assert.equal(buildOfflineBanter({ ...speaker, mode: 'idle' }, partner).suggestedAction, null)
})

test('local memory persists, resolves, and forgets notes across instances', async t => {
  const dir = await mkdtemp(join(tmpdir(), 'sidekick-memory-'))
  t.after(() => rm(dir, { recursive: true }))
  const file = join(dir, 'memory.json')
  const entry = await new MemoryStore({ file }).note(' use the oak chest ', { kind: 'goal' })
  const reopened = new MemoryStore({ file })
  assert.deepEqual(await reopened.recall('oak'), [{ ...entry, content: 'use the oak chest' }])
  await reopened.resolve(entry.id)
  assert.deepEqual(await new MemoryStore({ file }).recall('oak', { planning: true }), [])
  assert.equal(await reopened.forget('oak'), 1)
  assert.deepEqual(await new MemoryStore({ file }).recall(), [])
})

test('memory-provider/v1 roundtrip preserves namespace and cools down after failure', async t => {
  let fail = false
  const entries = [{ id: 'remote-1', kind: 'preference', text: 'oak in the left chest', status: 'open' }]
  const api = await mockApi(t, ({ path, body }) => {
    if (fail) return [503, { error: 'unavailable' }]
    switch (path) {
      case '/memory/v1/note':
        entries.push({ id: 'remote-2', kind: body.kind, text: body.text, status: 'open' })
        return [200, { ok: true }]
      case '/memory/v1/recall': return [200, { entries }]
      case '/memory/v1/resolve':
        entries.find(entry => entry.text === body.match).status = 'done'
        return [200, { ok: true }]
      case '/memory/v1/forget':
        entries.splice(entries.findIndex(entry => entry.text.includes(body.keyword)), 1)
        return [200, { ok: true, removed: 1 }]
      default: return [404, {}]
    }
  })
  const memory = new MemoryStore({ endpoint: api.url, token: 'memory-test', namespace: 'mc-test', cooldownMs: 60_000 })
  const local = await memory.note('oak by the door', { day: 7 })
  assert.deepEqual((await memory.recall('oak', { day: 7 })).map(note => note.content), [
    'oak by the door', 'oak in the left chest',
  ])
  await memory.resolve(local.id, { day: 7 })
  assert.deepEqual((await memory.recall('oak', { planning: true })).map(note => note.id), ['remote-1'])
  assert.equal(await memory.forget('left chest'), 1)
  assert.ok(api.requests.every(req => req.method === 'POST' && req.auth === 'Bearer memory-test' && req.body.ns === 'mc-test'))
  assert.equal(api.requests[0].body.day, 7)
  fail = true
  assert.deepEqual(await memory.recall('oak'), [{ ...local, resolved: true }])
  const calls = api.requests.length
  fail = false
  await memory.note('saved locally during cooldown')
  assert.equal((await memory.recall('cooldown'))[0].content, 'saved locally during cooldown')
  assert.equal(api.requests.length, calls)
})

const readFixture = async name => JSON.parse(await readFile(new URL(
  '../../../protocol/fixtures/' + name + '.json', import.meta.url), 'utf8'))

test('HTTP memory provider sends and reads the shared examples', async t => {
  const cases = await readFixture('memory-provider-cases')
  const api = await mockApi(t, () => [200, cases[api.requests.length - 1].response])
  const { ns: namespace, companion } = cases[0].request
  const memory = new MemoryStore({ provider: 'http', endpoint: api.url, namespace, companion })
  for (const { op, request, response } of cases) {
    if (op === 'note') await memory.note(request.text, request)
    if (op === 'recall') {
      const notes = await memory.recall(request.query, request)
      assert.deepEqual(notes.map(note => note.content), response.entries.map(entry => entry.text))
    }
    if (op === 'resolve') await memory.resolve(request.match, request)
    if (op === 'forget') assert.equal(await memory.forget(request.keyword), response.removed)
    assert.deepEqual(api.requests.at(-1).body, request)
    assert.equal(api.requests.at(-1).path, '/memory/v1/' + op)
  }
})

test('model URL validation agrees with the shared examples', async () => {
  for (const { name, base_url, api_mode, expected } of await readFixture('model-url-cases')) {
    if (expected === null) assert.throws(() => validateModelBaseUrl(base_url, api_mode), TypeError, name)
    else assert.deepEqual(validateModelBaseUrl(base_url, api_mode), {
      url: expected.url, isLoopback: expected.is_loopback,
    }, name)
  }
})

const snapshot = { connected: true, hp: 9, food: 13, inventory: { oak_log: 4 }, activeJob: 'chop' }

test('model URLs reject remote plain HTTP and a blank key uses the current snapshot', async () => {
  assert.throws(() => new LlmClient({ baseUrl: 'http://models.example/v1' }), /non_loopback_http_rejected/)
  const model = new LlmClient({ baseUrl: 'http://127.0.0.1:1/v1', apiKey: '' })
  const result = await model.reply('What are you doing?', snapshot)
  assert.equal(result.source, 'offline')
  for (const value of ['9/20', '13/20', 'oak_log ×4', 'chop']) assert.ok(result.reply.includes(value))
})

test('model client sends snapshot context to Chat Completions and Responses APIs', async t => {
  const api = await mockApi(t, ({ path }) => path.endsWith('/responses')
    ? [200, { output: [{ content: [{ type: 'output_text', text: 'Responses reply' }] }] }]
    : [200, { choices: [{ message: { content: 'Chat reply' } }] }])
  const text = 'What do you have?'
  for (const [mode, suffix, reply] of [
    ['chat_completions', '/chat/completions', 'Chat reply'], ['responses', '/responses', 'Responses reply'],
  ]) {
    const model = new LlmClient({ baseUrl: api.url + '/v1' + suffix, apiMode: mode, model: 'test-model', apiKey: 'model-test' })
    assert.deepEqual(await model.reply(text, snapshot), { reply, source: 'llm' })
    const request = api.requests.at(-1)
    assert.equal(request.path, '/v1' + suffix)
    assert.equal(request.method, 'POST')
    assert.equal(request.auth, 'Bearer model-test')
    assert.equal(request.body.model, 'test-model')
    assert.equal(request.body.input ?? request.body.messages[1].content, text)
    assert.ok((request.body.instructions ?? request.body.messages[0].content).includes(JSON.stringify(snapshot)))
  }
})
