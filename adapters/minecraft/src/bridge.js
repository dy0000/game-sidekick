import { randomBytes, timingSafeEqual } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { mkdir, rename, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { dirname } from 'node:path'

export const PROTOCOL = 'coop-bridge/v1'
export const GAME_ID = 'minecraft'
export const VERSION = JSON.parse(readFileSync(new URL('../package.json', import.meta.url), 'utf8')).version
const BASE = '/coop/v1'
const MAX_BODY = 64 * 1024
const readonlyEndpoints = ['/capabilities', '/observe', '/tools', '/receipts/{id}', '/events'].map(path => BASE + path)
const controlOps = ['pause', 'resume', 'set_goal', 'advise', 'set_perms', 'set_budget', 'summon', 'dismiss', 'stop_all']
const chatModes = ['chat', 'advice', 'remember', 'forget']

class RequestError extends Error {
  constructor(status, message) { super(message); this.status = status }
}

class CommandIdRequiredError extends RequestError {
  constructor() { super(400, 'command_id_required') }
}

async function readBody(req) {
  if (Number(req.headers['content-length']) > MAX_BODY) {
    req.resume()
    throw new RequestError(413, 'body_too_large')
  }
  let size = 0
  const chunks = []
  for await (const chunk of req.iterator({ destroyOnReturn: false })) {
    size += chunk.length
    if (size > MAX_BODY) {
      req.resume()
      throw new RequestError(413, 'body_too_large')
    }
    chunks.push(chunk)
  }
  let body
  try { body = JSON.parse(Buffer.concat(chunks).toString('utf8')) } catch { throw new RequestError(400, 'invalid_json') }
  if (!body || typeof body !== 'object' || Array.isArray(body)) throw new RequestError(400, 'invalid_body')
  return body
}

function validateCommand(body, chat) {
  const string = (key, max) => typeof body[key] === 'string' && body[key].trim() && body[key].length <= max
  if (!string('command_id', 120)) throw new CommandIdRequiredError()
  if (((!chat || body.session_id !== undefined) && !string('session_id', Infinity)) ||
      ['peer_id', 'peer_name'].some(key => body[key] !== undefined && typeof body[key] !== 'string')) {
    throw new RequestError(400, 'invalid_command')
  }
  if (chat) {
    if (!string('text', 400) || (body.mode !== undefined && !chatModes.includes(body.mode))) {
      throw new RequestError(400, 'invalid_chat')
    }
  } else if (!string('op', 120) || (body.text !== undefined && (typeof body.text !== 'string' || body.text.length > 400)) ||
      (body.key !== undefined && typeof body.key !== 'string') || (body.enabled !== undefined && typeof body.enabled !== 'boolean') ||
      (body.gold_limit !== undefined && (!Number.isInteger(body.gold_limit) || body.gold_limit < 0 || body.gold_limit > 50_000))) {
    throw new RequestError(400, 'invalid_control')
  }
}

export class CoopBridgeServer {
  #receipts = new Map()
  #inFlight = new Map() // Prevent concurrent replay even if a pending receipt ages out.
  #chatReplies = new Map()
  #events = []
  #seq = 0

  constructor(runtime, { port = 17925, token = randomBytes(24).toString('hex'), connectionFile, configDir } = {}) {
    this.runtime = runtime
    this.port = port
    this.token = token
    this.connectionFile = connectionFile
    this.configDir = configDir
    this.authorization = Buffer.from(`Bearer ${token}`)
    this.server = createServer({ requestTimeout: 15_000, headersTimeout: 5000 }, (req, res) => {
      this.#handle(req, res).catch(error => {
        if (req.aborted || res.destroyed) return
        if (!(error instanceof RequestError)) console.error(error)
        const body = error instanceof CommandIdRequiredError ? { error: error.message }
          : { ok: false, error: error instanceof RequestError ? error.message : 'internal_error' }
        this.#send(res, error.status ?? 500, body)
      })
    })
  }

  async start() {
    await new Promise((resolve, reject) => {
      this.server.once('error', reject)
      this.server.listen(this.port, '127.0.0.1', () => {
        this.server.removeListener('error', reject)
        resolve()
      })
    })
    this.url = `http://127.0.0.1:${this.server.address().port}`
    if (this.connectionFile) {
      const tmp = `${this.connectionFile}.${randomBytes(8).toString('hex')}.tmp`
      try {
        await mkdir(dirname(this.connectionFile), { recursive: true })
        await writeFile(tmp, JSON.stringify({
          protocol: PROTOCOL, game_id: GAME_ID, version: VERSION, url: this.url, token: this.token, config_dir: this.configDir,
        }, null, 2) + '\n', { mode: 0o600, flag: 'wx' })
        await rename(tmp, this.connectionFile)
      } catch (error) {
        await this.close()
        await rm(tmp, { force: true })
        throw error
      }
    }
    return this
  }

  async close() {
    if (!this.server.listening) return
    await new Promise((resolve, reject) => {
      this.server.close(error => error ? reject(error) : resolve())
      this.server.closeAllConnections()
    })
  }

  emit(kind, actor, text, data) {
    this.#events.push({ seq: ++this.#seq, at: Date.now(), kind, actor_id: actor?.actorId ?? '',
      actor_name: actor?.name ?? '', text, ...(data && { data }) })
    if (this.#events.length > 1000) this.#events.shift()
  }

  #send(res, status, body) {
    res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' })
    res.end(JSON.stringify(body))
  }

  async #handle(req, res) {
    const auth = Buffer.from(req.headers.authorization ?? '')
    if (auth.length !== this.authorization.length || !timingSafeEqual(auth, this.authorization)) {
      req.resume()
      return this.#send(res, 401, { ok: false, error: 'unauthorized' })
    }
    const runtime = this.runtime
    const url = new URL(req.url, 'http://127.0.0.1')
    const { pathname } = url
    if (req.method === 'GET') {
      let reply
      if (pathname === `${BASE}/capabilities`) reply = {
        protocol: PROTOCOL, game_id: GAME_ID, version: VERSION, role: runtime.role, ready: runtime.ready,
        readonly_endpoints: readonlyEndpoints, control_ops: controlOps,
      }
      else if (pathname === `${BASE}/observe`) reply = runtime.observe()
      else if (pathname === `${BASE}/tools`) reply = { protocol: PROTOCOL, game_id: GAME_ID, ...runtime.tools() }
      else if (pathname === `${BASE}/events`) {
        const after = Number(url.searchParams.get('after') ?? 0)
        const limit = Number(url.searchParams.get('limit') ?? 50)
        if (!Number.isSafeInteger(after) || after < 0 || !Number.isSafeInteger(limit) || limit < 1 || limit > 200) {
          throw new RequestError(400, 'invalid_event_cursor')
        }
        const events = this.#events.filter(event => event.seq > after).slice(0, limit)
        reply = { protocol: PROTOCOL, after, next_cursor: events.at(-1)?.seq ?? after, events }
      } else if (pathname.startsWith(`${BASE}/receipts/`)) {
        let id
        try { id = decodeURIComponent(pathname.slice(`${BASE}/receipts/`.length)) } catch { throw new RequestError(400, 'invalid_receipt_id') }
        reply = this.#receipts.get(id) ?? { protocol: PROTOCOL, command_id: id, unknown: true }
      }
      if (reply) return this.#send(res, 200, reply)
    }
    if (req.method === 'POST' && [`${BASE}/chat`, `${BASE}/control`].includes(pathname)) {
      const chat = pathname.endsWith('/chat')
      const body = await readBody(req)
      validateCommand(body, chat)
      const reply = chat ? await this.#chat(body) : await this.#control(body)
      return this.#send(res, 200, reply)
    }
    this.#send(res, 404, { ok: false, error: 'not_found' })
  }

  #accept(body, op) {
    const receipt = { protocol: PROTOCOL, command_id: body.command_id, session_id: this.runtime.sessionId,
      command_status: 'accepted', op, at: Date.now() }
    this.#receipts.set(body.command_id, receipt)
    this.#inFlight.set(body.command_id, receipt)
    if (this.#receipts.size > 200) {
      const oldest = this.#receipts.keys().next().value
      this.#receipts.delete(oldest)
      this.#chatReplies.delete(oldest)
    }
    return receipt
  }

  #finish(receipt, { error, actorId, detail } = {}) {
    this.#inFlight.delete(receipt.command_id)
    Object.assign(receipt, {
      command_status: error ? 'rejected' : 'committed', at: Date.now(),
      ...(error && { rejection_code: error }), ...(actorId && { peer_id: actorId }), ...(detail && { detail }),
    })
    return receipt
  }

  #control(body) {
    const id = body.command_id
    const existing = this.#receipts.get(id) ?? this.#inFlight.get(id)
    if (existing) return existing
    const receipt = this.#accept(body, body.op)
    return this.#applyControl(body, receipt)
  }

  async #applyControl(body, receipt) {
    if (body.session_id !== this.runtime.sessionId) return this.#finish(receipt, { error: 'stale_session' })
    if (!controlOps.includes(body.op)) return this.#finish(receipt, { error: 'unsupported_op' })
    try { return this.#finish(receipt, await this.runtime.control(body)) } catch (error) {
      this.#finish(receipt, { error: 'internal_error' })
      throw error
    }
  }

  #chat(body) {
    const existing = this.#chatReplies.get(body.command_id) ?? this.#receipts.get(body.command_id) ?? this.#inFlight.get(body.command_id)
    if (existing) return existing
    const receipt = this.#accept(body, 'chat')
    const response = this.#replyToChat(body, receipt)
    this.#chatReplies.set(body.command_id, response)
    return response
  }

  async #replyToChat(body, receipt) {
    const receipt_id = receipt.command_id
    const reject = error => {
      this.#finish(receipt, { error })
      return { ok: false, receipt_id, error, rejection_code: error }
    }
    if (body.session_id !== undefined && body.session_id !== this.runtime.sessionId) return reject('stale_session')
    try {
      const target = this.runtime.findPeer(body, { onlineOnly: true })
      if (typeof target === 'string') return reject(target)
      const result = await target.chat(body.text.trim(), body.mode)
      this.#finish(receipt, { actorId: target.actorId })
      return { ok: true, receipt_id, actor_id: target.actorId, actor_name: target.name, ...result }
    } catch (error) {
      reject('internal_error')
      throw error
    }
  }
}
