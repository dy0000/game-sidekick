"""Build five playable DST surface clusters using the real dedicated server."""

import argparse
from pathlib import Path
import subprocess
import sys
import tempfile

DEFAULT_GAME = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Don't Starve Together")
DEFAULT_OUT = Path(__file__).resolve().parent.parent / "release-out" / "dst-saved-worlds"

STAGES = (
    ("01-day1-fresh-camp", "Autumn Day 1, daytime",
     "An empty chest by the portal, trees, grass, saplings, berries, flint and rocks. "
     "Summon a partner and watch it bootstrap without tools."),
    ("02-day3-camp-kitchen", "Autumn Day 3, just before dusk",
     "A low firepit, two cookpots, a science machine, stocked chests and 小麦 with meat, berries and a log. "
     "Try cooking, counted orders, dusk fueling and Hub chat."),
    ("03-day5-multi-ai-coop", "Autumn Day 5, daytime",
     "小麦, 阿渔 and 小石 have distinct appearances, nearby resources and storage. "
     "Watch how they split work, then try named together/free commands."),
    ("04-day8-hound-combat", "Autumn Day 8, early dusk",
     "A camp with food and spears, a spider den and hounds farther out, and a partner with combat off. "
     "Try permission toggles, party defense, retreat and revival."),
    ("05-winter-survival", "Winter Day 22, dusk",
     "A lit firepit, thermal stones, winter gear, food, fuel, trees and ice. "
     "Watch the partner tend the fire and eat as the session progresses."),
)

# This fragment exists only in the generator's disposable shard.
SEED_WORLD = r"""
AddPrefabPostInit("world", function(world)
    if not world.ismastersim then return end
    world:DoTaskInTime(2, function()
        local home = GLOBAL.TheSim:FindFirstEntityWithTag("multiplayer_portal"):GetPosition()
        local mgr = GLOBAL.SidekickManager
        local points, next_point = {}, 1

        -- Lay out camp props on walkable ground. Use the outer ring for threats.
        for d = 3, 24, 3 do
            for i = 0, 11 do
                local angle = i*math.pi/6 + (d/3 % 2)*math.pi/12
                local x, z = home.x + math.cos(angle)*d, home.z + math.sin(angle)*d
                if world.Map:IsPassableAtPoint(x, 0, z) then
                    table.insert(points, {x=x, z=z, distance=d})
                end
            end
        end
        local function place(prefab, distance)
            while points[next_point] and points[next_point].distance < (distance or 0) do
                next_point = next_point + 1
            end
            local spot = assert(points[next_point], "not enough walkable land around the portal")
            next_point = next_point + 1
            local e = GLOBAL.SpawnPrefab(prefab)
            e.Transform:SetPosition(spot.x, 0, spot.z)
            return e
        end
        local function fill(inventory, supplies)
            for _, stack in ipairs(supplies) do
                local item = assert(GLOBAL.SpawnPrefab(stack[1]), "unknown supply prefab: " .. stack[1])
                if stack[2] then item.components.stackable:SetStackSize(stack[2]) end
                inventory:GiveItem(item)
            end
        end
        local function chest(supplies)
            local e = place("treasurechest")
            if supplies then fill(e.components.container, supplies) end
        end
        local function fire(percent)
            place("firepit").components.fueled:SetPercent(percent)
        end
        local function resources()
            for _, prefab in ipairs({"grass", "sapling", "berrybush", "evergreen_normal", "rock1"}) do
                for i = 1, 4 do place(prefab) end
            end
            for i = 1, 4 do
                place("flint")
                place("rocks")
            end
        end
        local function partners(names, supplies)
            -- Leave the template companions unassigned to any Steam account.
            local owner = GLOBAL.SpawnPrefab("wilson")
            owner.Transform:SetPosition(home.x, 0, home.z+2)
            for _, name in ipairs(names) do
                assert(mgr:SummonPartner(owner, name))
                local p = mgr:FindPartner(name)
                p:StopBrain() -- Let the loaded world start with the seeded inventory intact.
                if supplies then fill(p.components.inventory, supplies) end
            end
            owner:Remove()
        end

        local cycles = ({0, 2, 4, 7, 21})[stage]
        for i = 1, cycles do world:PushEvent("ms_nextcycle") end
        local season = stage == 5 and "winter" or "autumn"
        local phase = stage >= 4 and "dusk" or "day"
        if stage == 5 then world:PushEvent("ms_setseason", season) end
        world:PushEvent("ms_setphase", phase)
        if stage == 2 then
            local clock = world.net.components.clock
            local data = clock:OnSave()
            data.remainingtimeinphase = 30
            clock:OnLoad(data)
        end

        if stage == 1 then
            chest()
            resources()
        elseif stage == 2 then
            fire(.16)
            place("cookpot")
            place("cookpot")
            place("researchlab")
            chest({{"log", 16}, {"rocks", 12}})
            chest({{"berries", 12}, {"cutgrass", 16}})
            resources()
            partners({"小麦"}, {{"smallmeat"}, {"berries", 3}, {"log"}})
        elseif stage == 3 then
            fire(.65)
            chest()
            chest()
            resources()
            partners({"小麦", "阿渔", "小石"})
        elseif stage == 4 then
            fire(.65)
            place("cookpot")
            chest({{"spear"}, {"spear"}, {"healingsalve", 6}, {"berries", 12}, {"perogies", 4}})
            partners({"小麦"}, {{"spear"}})
            place("spiderden", 15)
            for i = 1, 3 do place("hound", 21):StopBrain() end
        elseif stage == 5 then
            fire(.90)
            chest({{"heatrock"}, {"heatrock"}, {"winterhat"}, {"log", 20}})
            chest({{"berries", 12}, {"cutgrass", 16}, {"rocks", 12}})
            for i = 1, 4 do
                place("evergreen_normal", 6)
                place("rock_ice", 6)
            end
            partners({"小麦"}, {{"log", 4}, {"berries", 3}, {"heatrock"}})
        end
        world:DoTaskInTime(.3, function()
            local clock = world.net.components.clock:OnSave()
            assert(clock.cycles == cycles and world.state.season == season and clock.phase == phase,
                string.format("wrong world clock: %s/%s/%s", clock.cycles, world.state.season, clock.phase))
            print(string.format("[SIDEKICK_SCENARIO_PASS] setup ready: day %d, %s, %s", cycles+1, season, phase))
        end)
    end)
end)
"""


def readme():
    scenarios = "\n".join(f"| {name} | {time} | {description} |" for name, time, description in STAGES)
    return f"""# Game Sidekick: DST test worlds

These are real surface clusters from the DST dedicated server. Each starts near
the Florid Postern. Rebuilding can change the vanilla terrain; the camp supplies,
companions and starting times are fixed.

| Cluster | Starting time | What to try |
| --- | --- | --- |
{scenarios}

## Quick LAN inspection

From the Game Sidekick repo, run:

    python scripts/dst-engine-check.py "D:\\steam\\steamapps\\common\\Don't Starve Together" --save "D:\\codex\\game-sidekick-release\\dst-saved-worlds\\03-day5-multi-ai-coop"

Substitute another stage as needed. The runner starts a disposable copy with the
current repo mod and prints a path to join details. Open the DST client and find
the room in LAN games, or paste the `c_connect(...)` line into the client console.
Press Ctrl+C to close the copy. The original template stays untouched.

For a persistent playthrough, copy the entire cluster folder to your DST
dedicated server's configured storage, install the `game-sidekick-dst` mod in
its `mods` directory and launch the copied cluster's Master shard. For Hub and
LLM chat, use the normally installed and configured Game Sidekick mod and Hub
with that copy. The quick LAN runner uses its own offline mod copy by default.

The template partners have no assigned Steam owner. Use `/ai 状态` to list
companions; use `/ai 召唤` in the fresh camp, which has no partner. In a
multi-partner room, use `/ai @阿渔 一起行动` and `/ai @阿渔 各自行动` to
change one partner's activity.
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", nargs="?", type=Path, default=DEFAULT_GAME, help="DST installation directory")
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT, help="Directory for five new cluster folders")
    args = parser.parse_args()
    out = args.out.resolve()
    for name, _, _ in STAGES:
        if (out / name).exists():
            parser.error(f"Cluster already exists: {out / name}; use a new --out directory")

    runner = Path(__file__).with_name("dst-engine-check.py")
    out.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="dst-stage-", dir=out) as temp:
        temp = Path(temp)
        scenario = temp / "seed-stage.lua"
        for stage, (name, _, _) in enumerate(STAGES, 1):
            scenario.write_text("-- @scenario hub=false fixture=none : Seed a disposable saved world.\n"
                                f"local stage = {stage}\n" + SEED_WORLD, encoding="utf-8")
            subprocess.run(
                [sys.executable, "-X", "utf8", str(runner), str(args.game), str(scenario),
                 "--export", str(temp / name)],
                check=True,
            )
        for name, _, _ in STAGES:
            (temp / name).rename(out / name)
    (out / "README.md").write_text(readme(), encoding="utf-8")
    print("Five real DST clusters and README:", out)


if __name__ == "__main__":
    main()
