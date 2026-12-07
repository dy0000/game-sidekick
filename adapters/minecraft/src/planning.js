import { requiredPermission } from './permissions.js'

export function chooseOfflineAction(state, permissions) {
  const { food, hp, edible, hostileDistance = Infinity, order, night, thunder, bedNearby,
    ownerDistance, mode, gatherAvailable, freeSlots } = state
  if ((food <= 14 || hp <= 12) && edible) return { action: 'eat' }
  if (hostileDistance <= 10 && (hp <= 6 || !permissions.combat)) return { action: 'flee' }
  if (order) {
    const perm = requiredPermission(order.action)
    return perm && !permissions[perm] ? { action: 'idle', blocked_reason: `permission_denied:${perm}` } : order
  }
  if ((night || thunder) && permissions.sleep && bedNearby) return { action: 'sleep' }
  if (hostileDistance <= 8 && permissions.combat && hp > 8) return { action: 'combat' }
  if (ownerDistance > 10 && permissions.follow && mode === 'follow') return { action: 'follow' }
  if (mode === 'free') {
    if (permissions.store && freeSlots <= 4 && state.chestNearby) return { action: 'store' }
    if (permissions.craft && state.craftTarget) return { action: 'craft', item: state.craftTarget, count: 1 }
    const canMine = permissions.mine && state.hasPickaxe && state.mineAvailable
    if (canMine && (!gatherAvailable || state.peerChopping || state.logsCount >= 6)) return { action: 'mine' }
    if (permissions.gather && gatherAvailable) return { action: 'gather' }
    if (canMine) return { action: 'mine' }
  }
  return { action: 'idle' }
}

export function pickAutonomousCraft(inventoryCounts) {
  const items = Object.entries(inventoryCounts).filter(([, count]) => count > 0)
  const tool = !items.some(([name]) => name.endsWith('_pickaxe')) ? 'wooden_pickaxe'
    : !items.some(([name]) => name.endsWith('_axe')) ? 'wooden_axe' : null
  if (!tool) return null
  const planks = items.filter(([name]) => name.endsWith('_planks')).reduce((sum, [, count]) => sum + count, 0)
  const log = items.find(([name]) => name.endsWith('_log'))?.[0]
  if (!inventoryCounts.crafting_table && planks >= 4) return 'crafting_table'
  if ((inventoryCounts.stick ?? 0) < 2 && planks >= 2) return 'stick'
  if (inventoryCounts.crafting_table && planks >= 3 && inventoryCounts.stick >= 2) return tool
  return log ? log.replace(/^stripped_/, '').replace(/_log$/, '_planks') : null
}

export function buildOfflineBanter(speaker, partner, incomingLine) {
  const bag = speaker.inventory ?? {}
  const can = action => speaker.mode === 'free' && speaker.permissions?.[action]
  const gathering = ['gather', 'chop'].includes(partner.activeJob)
  const mining = Object.entries(bag).some(([name, count]) => count > 0 && name.endsWith('_pickaxe'))
  const logs = Object.entries(bag).reduce((n, [name, count]) => n + (name.endsWith('_log') ? count : 0), 0)
  const opener = incomingLine ? '收到，' : ''
  if (can('store') && speaker.freeSlots <= 4) return { reply: `${opener}我背包快满了，先找箱子。`, suggestedAction: 'store' }
  if (can('craft') && pickAutonomousCraft(bag)) {
    return { reply: `${opener}包里的木料能用上，我先做工具。`, suggestedAction: 'craft' }
  }
  if (can('mine') && mining && (gathering || !can('gather') || logs >= 6)) {
    const lead = gathering && !incomingLine ? '你在采集，' : opener
    return { reply: `${lead}我有镐，去找找能挖的石头。`, suggestedAction: 'mine' }
  }
  if (can('gather')) {
    const lead = partner.activeJob === 'mine' && !incomingLine ? '你在挖石头，' : opener
    return { reply: `${lead}我看看附近有没有木头。`, suggestedAction: 'gather' }
  }
  return { reply: `${opener}${speaker.food <= 14 ? '我有点饿，先顾好体力。' : '我先顾好手上的事，有情况再说。'}`,
    suggestedAction: null }
}
