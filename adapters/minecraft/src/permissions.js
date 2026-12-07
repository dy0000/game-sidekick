export const MC_PERMISSION_SPECS = [
  ['gather', '采集木头与掉落物', 1], ['follow', '跟随与护送房主', 1], ['sleep', '天黑找床睡觉', 1],
  ['mine', '挖矿采石', 2], ['craft', '合成工具与物资', 2], ['store', '箱子存取整理', 2],
  ['combat', '协助战斗防怪', 3], ['build', '放置火把与设施', 3],
].map(([key, label, tier]) => ({ key, label, tier, default: tier < 3 }))

export function defaultPermissions() {
  return Object.fromEntries(MC_PERMISSION_SPECS.map(spec => [spec.key, spec.default]))
}

export class ClaimTable {
  #claims = new Map()

  constructor(ttlMs = 30_000) { this.ttlMs = ttlMs }

  claim(key, actorId, now = Date.now()) {
    if (this.isClaimedByOther(key, actorId, now)) return false
    this.#claims.set(key, { actorId, expiresAt: now + this.ttlMs })
    return true
  }

  isClaimedByOther(key, actorId, now = Date.now()) {
    const claim = this.#claims.get(key)
    return Boolean(claim && claim.expiresAt > now && claim.actorId !== actorId)
  }

  releaseByActor(actorId) {
    for (const [key, claim] of this.#claims) if (claim.actorId === actorId) this.#claims.delete(key)
  }

  prune(now = Date.now()) {
    for (const [key, claim] of this.#claims) if (claim.expiresAt <= now) this.#claims.delete(key)
  }
}

export function requiredPermission(action) {
  return action === 'chop' ? 'gather' : MC_PERMISSION_SPECS.find(spec => spec.key === action)?.key
}

export function buildToolCatalog(permissions) {
  return MC_PERMISSION_SPECS.filter(spec => permissions[spec.key]).map(({ key, label, tier }) => ({
    name: key, description: label, permission: key, tier,
    parameters: {
      type: 'object',
      properties: {
        ...(['mine', 'craft', 'build'].includes(key) && { item: { type: 'string' } }),
        ...(['gather', 'mine', 'craft'].includes(key) && { count: { type: 'integer', minimum: 1, maximum: 64 } }),
      },
    },
  }))
}
