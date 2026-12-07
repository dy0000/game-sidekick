import { parseArgs } from 'node:util'
import { VERSION } from './bridge.js'
import { MinecraftSidekickRuntime } from './runtime.js'

const { values: args } = parseArgs({ options: {
  host: { type: 'string' }, port: { type: 'string' }, version: { type: 'string' }, auth: { type: 'string' },
  bots: { type: 'string' }, owner: { type: 'string' }, 'bridge-port': { type: 'string' },
  'config-dir': { type: 'string' }, 'connection-file': { type: 'string' },
  autonomous: { type: 'boolean' }, 'no-banter': { type: 'boolean' }, 'banter-interval': { type: 'string' },
  'no-write-connection': { type: 'boolean' }, help: { type: 'boolean', short: 'h' },
} })

if (args.help) {
  console.log(`Game Sidekick Minecraft Java v${VERSION}
  --host HOST               Minecraft server (default 127.0.0.1)
  --port PORT               Minecraft port (default 25565)
  --version VERSION         Minecraft protocol version (default auto-detect)
  --auth offline|microsoft  Login mode (default offline)
  --bots NAME[,NAME...]     Up to three bot usernames (default XiaoMai)
  --owner NAME              Only this player may command the bots in game
  --autonomous              Start ownerless bots in free mode (default for two or more)
  --no-banter               Disable coordination chat between bots
  --banter-interval MS      Minimum time between exchanges (default 45000)
  --bridge-port PORT        Local CoopBridge port (default 17925)
  --config-dir DIR          Override ~/.game-sidekick/minecraft
  --connection-file FILE   Override Minecraft bridge registration file
  --no-write-connection     Do not write bridge discovery credentials
  --help                    Show this help`)
} else {
  const { host, port, version, auth, bots, owner } = args
  const options = Object.fromEntries(Object.entries({
    host, port: port === undefined ? undefined : Number(port), version, auth, bots: bots?.split(',').map(name => name.trim()), owner,
    bridgePort: args['bridge-port'] === undefined ? undefined : Number(args['bridge-port']),
    configDir: args['config-dir'], connectionFile: args['connection-file'],
    autonomous: args.autonomous, banter: args['no-banter'] ? false : undefined,
    banterIntervalMs: args['banter-interval'] === undefined ? undefined : Number(args['banter-interval']),
    writeConnection: args['no-write-connection'] ? false : undefined,
  }).filter(([, value]) => value !== undefined))
  const runtime = new MinecraftSidekickRuntime(options)
  const stop = () => runtime.close().catch(error => { console.error(error); process.exitCode = 1 })
  process.once('SIGINT', stop)
  process.once('SIGTERM', stop)
  await runtime.start()
  console.log(`Minecraft CoopBridge: ${runtime.bridge.url}`)
}
