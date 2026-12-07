export function validateModelBaseUrl(baseUrl, apiMode = 'chat_completions') {
  const addr = baseUrl.trim()
  // Inspect the literal host: WHATWG URLs canonicalize forms like 127.1 to loopback.
  const authority = /^(https?):\/\/([^/?#\\]+)(?:[/?#]|$)/i.exec(addr)
  if (!authority) throw new TypeError('invalid_base_url_scheme')
  const [, scheme, hostPort] = authority
  const url = new URL(addr)
  if (hostPort.includes('@') || url.username || url.password || url.search || url.hash || /[\\\s]/u.test(addr)) {
    throw new TypeError('invalid_base_url_components')
  }
  const isLoopback = /^(127\.0\.0\.1|localhost|\[::1\])(?::\d+)?$/i.test(hostPort)
  if (scheme.toLowerCase() === 'http' && !isLoopback) throw new TypeError('non_loopback_http_rejected')
  const base = addr.replace(/\/+$/, '').replace(/\/(chat\/completions|responses)$/i, '')
  return { url: base + (apiMode === 'responses' ? '/responses' : '/chat/completions'), isLoopback }
}

export function offlineReply(snapshot, intent = 'status') {
  if (!snapshot.connected) return '我还没进入 Minecraft 世界。'
  const bag = Object.entries(snapshot.inventory).map(([name, count]) => `${name} ×${count}`).join('、') || '空'
  if (intent === 'bag') return `背包：${bag}`
  const job = snapshot.activeJob || '空闲'
  return `生命 ${snapshot.hp}/20，饥饿 ${snapshot.food}/20。当前任务：${job}。背包：${bag}`
}

export class LlmClient {
  constructor({ baseUrl = 'https://api.deepseek.com', model = 'deepseek-chat', apiMode = 'chat_completions', apiKey = '' } = {}) {
    this.apiMode = ['responses', 'response'].includes(apiMode.trim().toLowerCase()) ? 'responses' : 'chat_completions'
    this.url = validateModelBaseUrl(baseUrl, this.apiMode).url
    this.model = model
    this.apiKey = apiKey.trim()
  }

  async reply(text, snapshot, { intent, notes = [], persona = '冒险伙伴' } = {}) {
    const fallback = { reply: offlineReply(snapshot, intent), source: 'offline' }
    if (!this.apiKey || intent === 'bag' || intent === 'status') return fallback
    const instructions = `你是 Minecraft Java 联机助手，角色是${persona}。简短回复。当前游戏事实只以快照为准；记忆是旧笔记，不是游戏状态。不要编造物品或声称执行过动作。\n快照：${JSON.stringify(snapshot)}\n笔记：${JSON.stringify(notes.map(note => note.content))}`
    const payload = this.apiMode === 'responses'
      ? { model: this.model, instructions, input: text }
      : { model: this.model, messages: [{ role: 'system', content: instructions }, { role: 'user', content: text }] }
    try {
      const res = await fetch(this.url, {
        method: 'POST', headers: { Authorization: `Bearer ${this.apiKey}`, 'Content-Type': 'application/json' },
        body: JSON.stringify(payload), signal: AbortSignal.timeout(3500), redirect: 'error',
      })
      if (!res.ok) {
        await res.body?.cancel()
        return fallback
      }
      const data = await res.json()
      const reply = this.apiMode === 'responses'
        ? data?.output_text || (Array.isArray(data?.output) ? data.output.flatMap(item =>
          Array.isArray(item?.content) ? item.content.filter(part => part?.type === 'output_text').map(part => part.text) : []).join('\n') : '')
        : data?.choices?.[0]?.message?.content
      return typeof reply === 'string' && reply.trim() ? { reply: reply.trim(), source: 'llm' } : fallback
    } catch (error) {
      if (error instanceof TypeError || error instanceof SyntaxError || error instanceof DOMException) return fallback
      throw error
    }
  }
}
