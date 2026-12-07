import { randomUUID } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs'
import { dirname } from 'node:path'

export function validateMemoryConfig({ provider, endpoint }) {
  if (!['local_json', 'http', 'hybrid', 'none'].includes(provider)) {
    throw new TypeError('CoopMemoryProvider must be local_json, http, hybrid, or none')
  }
  if (['http', 'hybrid'].includes(provider) && (typeof endpoint !== 'string' || !endpoint.trim())) {
    throw new TypeError(`CoopMemoryEndpoint is required for CoopMemoryProvider=${provider}`)
  }
}

export class MemoryStore {
  #retryAt = 0

  constructor({ file, endpoint, token, tokenPath, provider = endpoint ? 'hybrid' : 'local_json',
    namespace = 'minecraft', companion = '', cooldownMs = 15_000 } = {}) {
    validateMemoryConfig({ provider, endpoint })
    this.provider = provider
    this.file = ['local_json', 'hybrid'].includes(provider) ? file : undefined
    if (endpoint && ['http', 'hybrid'].includes(provider)) {
      const url = new URL(endpoint)
      if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash ||
          (url.protocol === 'http:' && !['localhost', '127.0.0.1', '[::1]'].includes(url.hostname))) {
        throw new TypeError('Invalid memory provider URL')
      }
      this.endpoint = url.href.replace(/\/+$/, '')
    }
    this.token = token
    this.tokenPath = tokenPath
    this.namespace = namespace
    this.companion = [...companion.trim()].slice(0, 80).join('')
    this.cooldownMs = cooldownMs
    this.notes = this.file && existsSync(this.file) ? JSON.parse(readFileSync(this.file, 'utf8')).notes : []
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
      let token = this.token
      if (this.tokenPath) {
        const raw = readFileSync(this.tokenPath, 'utf8').trim()
        token = raw.startsWith('{') ? JSON.parse(raw)?.token : raw
        if (typeof token !== 'string' || !token.trim()) throw new TypeError('Empty memory provider token')
        token = token.trim()
      }
      const res = await fetch(`${this.endpoint}/memory/v1/${op}`, {
        method: 'POST', headers: { 'Content-Type': 'application/json',
          ...(token && { Authorization: `Bearer ${token}` }) },
        body: JSON.stringify({ ns: this.namespace, ...(this.companion && { companion: this.companion }), ...payload }),
        signal: AbortSignal.timeout(1500), redirect: 'error',
      })
      if (!res.ok) {
        await res.body?.cancel()
        throw new Error(`Memory provider HTTP ${res.status}`)
      }
      const result = await res.json()
      if (op === 'recall' ? !Array.isArray(result?.entries) : result?.ok !== true) throw new Error('Invalid memory provider reply')
      return result
    } catch (error) {
      console.warn(`Memory provider ${op} failed for ${this.namespace}: ${error.message}`)
      this.#retryAt = Date.now() + this.cooldownMs
    }
  }

  async note(content, { kind = 'preference', day = 0 } = {}) {
    const entry = { id: randomUUID(), kind, content: content.trim().slice(0, 400), created_at: Date.now(), resolved: false }
    if (!entry.content) throw new TypeError('Empty note')
    if (this.provider === 'none') return null
    if (this.provider !== 'http') {
      this.notes.push(entry)
      this.#save()
    }
    const response = await this.#post('note', { kind, day, text: entry.content })
    return this.provider === 'http' && !response?.ok ? null : entry
  }

  async recall(query = '', { day = 0, planning = false, limit = 5 } = {}) {
    const terms = query.toLowerCase().split(/\s+/u).filter(Boolean)
    const local = this.notes.filter(note => (!planning || !note.resolved) &&
      (!terms.length || terms.some(term => note.content.toLowerCase().includes(term)))).reverse()
    const remote = await this.#post('recall', { query: query.slice(0, 400), day, planning, limit })
    const entries = new Map(local.map(note => [note.content, note]))
    for (const entry of remote?.entries ?? []) {
      if (typeof entry?.text !== 'string' || entries.has(entry.text) || (planning && entry.status === 'done')) continue
      entries.set(entry.text, { id: entry.id, kind: entry.kind, content: entry.text, resolved: entry.status === 'done',
        day: entry.day, ...(entry.source_game && { source_game: entry.source_game }) })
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
