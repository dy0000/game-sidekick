import { setTimeout as delay } from 'node:timers/promises'

export const BUILD_ITEMS = new Set(['torch', 'crafting_table', 'chest'])
const UNSAFE_FOOD = new Set(['rotten_flesh', 'spider_eye', 'poisonous_potato', 'pufferfish', 'chorus_fruit', 'golden_apple', 'enchanted_golden_apple'])
const EQUIPMENT = /(?:sword|axe|pickaxe|shovel|hoe|helmet|chestplate|leggings|boots|shield|bow|fishing_rod|shears|flint_and_steel|elytra|trident|mace)$/
const WEAPON_RANK = ['wooden', 'golden', 'stone', 'iron', 'diamond', 'netherite']
const mineName = name => /(?:^(?:stone|cobblestone|deepslate|cobbled_deepslate)$|_ore$)/.test(name)
export const woodBlock = block => block.name.endsWith('_log')
export const stoneBlock = block => block.name === 'stone' || block.name === 'cobblestone'
export const tableBlock = block => block.name === 'crafting_table'
export const chestBlock = block => block.name === 'chest'
const jobCount = order => order.count ?? 1

export class JobBlocked extends Error {}

async function gameCall(promise, code) {
  try { return await promise } catch (error) { throw new JobBlocked(code, { cause: error }) }
}

export class Actions {
  constructor(agent) { this.agent = agent }

  edible() {
    return this.agent.bot.inventory.items().find(item => Object.hasOwn(this.agent.data.foodsByName, item.name) && !UNSAFE_FOOD.has(item.name))
  }

  hostile() {
    return this.agent.bot.nearestEntity(entity => entity.isValid !== false && entity.category === 'Hostile mobs' &&
      entity.position.distanceTo(this.agent.bot.entity.position) <= 10)
  }

  bed() { return this.agent.bot.findBlock({ matching: block => block.name.endsWith('_bed'), maxDistance: 16 }) }

  nearbyDrop() {
    return this.agent.bot.nearestEntity(entity => entity.position.distanceTo(this.agent.bot.entity.position) <= 8 && entity.getDroppedItem?.())
  }

  async goto(goal, job) {
    job.signal.throwIfAborted()
    const timer = setTimeout(() => this.agent.bot.pathfinder.setGoal(null), 15_000)
    try {
      await gameCall(this.agent.bot.pathfinder.goto(goal), 'path_unavailable')
      job.signal.throwIfAborted()
    } finally { clearTimeout(timer) }
  }

  async near(position, range, job) {
    const { x, y, z } = position
    await this.goto(new this.agent.goals.GoalNear(x, y, z, range), job)
  }

  blockKey({ x, y, z }) { return `${this.agent.bot.game.dimension}:${x},${y},${z}` }

  findTarget(matching) {
    return this.agent.bot.findBlock({ matching: b => b && matching(b), maxDistance: 24,
      useExtraInfo: b => !this.agent.claims.isClaimedByOther(this.blockKey(b.position), this.agent.actorId) })
  }

  target(job, matching) {
    const block = job.targetBlock ?? this.findTarget(matching)
    if (!block) throw new JobBlocked('target_not_found')
    job.claim = this.blockKey(block.position)
    this.agent.claims.claim(job.claim, this.agent.actorId)
    return block
  }

  credit(key, count) {
    this.agent.ledger[key] = (this.agent.ledger[key] ?? 0) + count
    this.agent.emit('milestone', `${key} +${count}`, { item: key, count })
  }

  creditGains(before, allowed) {
    let gained = 0
    for (const [name, after] of this.agent.inventory()) {
      const delta = after - (before.get(name) ?? 0)
      if (delta > 0 && allowed.has(name)) {
        this.credit(name, delta)
        gained += delta
      }
    }
    return gained
  }

  async pickUp(entity, job) {
    await this.near(entity.position, 0, job)
    for (let i = 0; i < 8 && entity.isValid !== false; i++) await delay(100, undefined, { signal: job.signal })
  }

  async gather(job) {
    const bot = this.agent.bot
    if (job.action === 'gather') {
      const drop = job.autonomous ? job.drop : this.nearbyDrop()
      const item = drop?.getDroppedItem?.()
      if (item) {
        const before = this.agent.inventory()
        await this.pickUp(drop, job)
        if (!this.creditGains(before, new Set([item.name]))) throw new JobBlocked('pickup_not_verified')
        if (jobCount(job) === 1) return
      }
    }
    let gathered = 0
    const ore = job.item ?? 'stone'
    const matching = job.action === 'mine' ? block => mineName(block.name) && (
      block.name === ore || block.name === `${ore}_ore` || block.name === `deepslate_${ore}_ore` ||
      (ore === 'stone' && stoneBlock(block))) : woodBlock
    for (let i = 0; i < jobCount(job) && gathered < jobCount(job); i++) {
      job.signal.throwIfAborted()
      const block = this.target(job, matching)
      try {
        await this.near(block.position, 2, job)
        const current = bot.blockAt(block.position)
        if (current?.type !== block.type || !bot.canDigBlock(current)) throw new JobBlocked('block_no_longer_reachable')
        const tool = bot.pathfinder.bestHarvestTool(current)
        if (!current.canHarvest(tool?.type ?? null)) throw new JobBlocked('harvest_tool_required')
        if (tool) await gameCall(bot.equip(tool, 'hand'), 'equip_failed')
        job.signal.throwIfAborted()
        const before = this.agent.inventory()
        const allowed = new Set(current.drops.map(id => this.agent.data.items[id]?.name).filter(Boolean))
        await gameCall(bot.dig(current), 'dig_failed')
        job.signal.throwIfAborted()
        let gained = this.creditGains(before, allowed)
        if (!gained) {
          for (let j = 0; j < 8; j++) {
            const drop = bot.nearestEntity(entity => entity.position.distanceTo(block.position) <= 3 &&
              allowed.has(entity.getDroppedItem?.()?.name))
            if (drop) { await this.pickUp(drop, job); break }
            await delay(100, undefined, { signal: job.signal })
          }
          gained = this.creditGains(before, allowed)
        }
        if (!gained) throw new JobBlocked('harvest_not_verified')
        gathered += gained
      } finally {
        this.agent.claims.releaseByActor(this.agent.actorId)
        job.claim = null
      }
    }
  }

  async craft(job) {
    const bot = this.agent.bot
    const item = this.agent.data.itemsByName[job.item]
    if (!item) throw new JobBlocked('unknown_item')
    let table
    let recipes = bot.recipesFor(item.id, null, 1, null)
    if (!recipes.length) {
      // Basic tools need a placed table. Only a free crafting job may place its own station.
      table = job.autonomous && !job.targetBlock
        ? await this.build(job, 'crafting_table') : this.target(job, tableBlock)
      await this.near(table.position, 2, job)
      recipes = bot.recipesFor(item.id, null, 1, table)
    }
    const recipe = recipes[0]
    if (!recipe) throw new JobBlocked('recipe_or_ingredients_missing')
    for (let made = 0; made < jobCount(job);) {
      job.signal.throwIfAborted()
      const before = this.agent.inventory()
      await gameCall(bot.craft(recipe, 1, table), 'craft_failed')
      const gained = this.creditGains(before, new Set([item.name]))
      if (!gained) throw new JobBlocked('craft_not_verified')
      made += gained
    }
  }

  async store(job) {
    const bot = this.agent.bot
    const items = bot.inventory.items().filter(item => !EQUIPMENT.test(item.name) && !Object.hasOwn(this.agent.data.foodsByName, item.name))
    if (!items.length) throw new JobBlocked('nothing_to_store')
    const block = this.target(job, chestBlock)
    await this.near(block.position, 2, job)
    const chest = await gameCall(bot.openContainer(block), 'container_unavailable')
    try {
      for (const item of items) {
        job.signal.throwIfAborted()
        const before = this.agent.inventory().get(item.name) ?? 0
        await gameCall(chest.deposit(item.type, item.metadata, item.count, item.nbt), 'deposit_failed')
        const count = before - (this.agent.inventory().get(item.name) ?? 0)
        if (count <= 0) throw new JobBlocked('deposit_not_verified')
        this.credit(`stored:${item.name}`, count)
      }
    } finally { chest.close() }
  }

  async build(job, name = job.item) {
    const bot = this.agent.bot
    const def = this.agent.data.itemsByName[name]
    if (!def) throw new JobBlocked('unknown_item')
    const item = bot.inventory.findInventoryItem(def.id)
    if (!item) throw new JobBlocked('item_missing')
    const origin = bot.entity.position.floored()
    const face = new this.agent.Vec3(0, 1, 0)
    for (const [x, z] of [[1, 0], [0, 1], [-1, 0], [0, -1]]) {
      const pos = origin.offset(x, 0, z)
      const support = bot.blockAt(pos.minus(face))
      if (bot.blockAt(pos)?.name !== 'air' || support?.boundingBox !== 'block' ||
          Object.values(bot.entities).some(entity => entity.position.floored().equals(pos))) continue
      await gameCall(bot.equip(item, 'hand'), 'equip_failed')
      job.signal.throwIfAborted()
      await gameCall(bot.placeBlock(support, face), 'place_failed')
      const block = bot.blockAt(pos)
      if (block?.name !== name) throw new JobBlocked('place_not_verified')
      this.credit(`placed:${name}`, 1)
      return block
    }
    throw new JobBlocked('no_placement_face')
  }

  async perform(job) {
    const bot = this.agent.bot
    const { GoalFollow, GoalInvert, GoalNear } = this.agent.goals
    switch (job.action) {
      case 'eat': {
        await gameCall(bot.equip(this.edible(), 'hand'), 'equip_failed')
        job.signal.throwIfAborted()
        await gameCall(bot.consume(), 'eat_failed')
        break
      }
      case 'flee': {
        const hostile = this.hostile()
        if (!hostile) break
        const { x, y, z } = hostile.position
        this.agent.emit('alert', '正在远离附近的敌对生物', { minecraft_kind: 'safety' })
        await this.goto(new GoalInvert(new GoalNear(x, y, z, 11)), job)
        break
      }
      case 'follow': {
        const owner = bot.players[this.agent.config.owner]?.entity
        if (!owner) throw new JobBlocked('owner_not_visible')
        await this.goto(new GoalFollow(owner, 3), job)
        break
      }
      case 'gather': case 'chop': case 'mine': await this.gather(job); break
      case 'craft': await this.craft(job); break
      case 'store': await this.store(job); break
      case 'build': await this.build(job); break
      case 'sleep': {
        const bed = this.target(job, block => block.name.endsWith('_bed'))
        await this.near(bed.position, 2, job)
        await gameCall(bot.sleep(bed), 'sleep_unavailable')
        break
      }
      case 'combat': {
        const hostile = this.hostile()
        if (!hostile || bot.health <= 8) throw new JobBlocked('no_safe_combat_target')
        const damage = item => WEAPON_RANK.indexOf(item.name.split('_')[0]) * 2 + (item.name.endsWith('_axe') ? 1 : 0)
        const weapon = bot.inventory.items().filter(item => /_(sword|axe)$/.test(item.name)).sort((a, b) => damage(b) - damage(a))[0]
        if (weapon) await gameCall(bot.equip(weapon, 'hand'), 'equip_failed')
        await this.goto(new GoalFollow(hostile, 2), job)
        if (bot.health <= 8 || hostile.isValid === false || hostile.position.distanceTo(bot.entity.position) > 3) {
          throw new JobBlocked('no_safe_combat_target')
        }
        bot.attack(hostile)
        break
      }
    }
  }
}
