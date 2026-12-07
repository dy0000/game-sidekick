using Microsoft.Xna.Framework;
using StardewValley;
using StardewModdingAPI;
namespace Together;
public sealed partial class ModEntry {
    private NPC? labNavigationNpc;
    private Vector2 labNavigationNpcPosition;
    private GameLocation? labNavigationNpcLocation;
    private object? labNavigationNpcController;
    private string LabNavigationProbe(string mode) {
        if(!Settings.EnableLab||!Context.IsWorldReady||Game1.player.Name!="AgentLab"||Context.IsMultiplayer)throw new InvalidOperationException("isolated_lab_required");
        if(mode=="enter")Game1.warpFarmer("Town",45,73,false);
        if(mode=="setup") {
            PauseAutoplay("lab_navigation_fixture");AutoplayPauseClock.Release();Game1.exitActiveMenu();
            if(Game1.currentLocation.NameOrUniqueName!="Town"||Game1.fadeToBlack)throw new InvalidOperationException("wait_for_native_town_entry");
            var originalBody=Game1.player.GetBoundingBox();Game1.player.Position+=new Vector2(2900-originalBody.X,4699-originalBody.Y);
            labNavigationNpc=Game1.getCharacterFromName("Evelyn");labNavigationNpcPosition=labNavigationNpc.Position;labNavigationNpcLocation=labNavigationNpc.currentLocation;labNavigationNpcController=labNavigationNpc.controller;
            if(labNavigationNpc.currentLocation!=Game1.currentLocation){labNavigationNpc.currentLocation.characters.Remove(labNavigationNpc);Game1.currentLocation.characters.Add(labNavigationNpc);labNavigationNpc.currentLocation=Game1.currentLocation;}
            labNavigationNpc.controller=null;labNavigationNpc.Halt();
            var body=Game1.player.GetBoundingBox();var box=labNavigationNpc.GetBoundingBox();labNavigationNpc.Position+=new Vector2(body.Left-box.Width-1-box.X,body.Y-box.Y);
        }
        if(mode=="release_npc"||mode=="restore") {
            if(labNavigationNpc!=null&&labNavigationNpcLocation!=null){labNavigationNpc.currentLocation.characters.Remove(labNavigationNpc);labNavigationNpcLocation.characters.Add(labNavigationNpc);labNavigationNpc.currentLocation=labNavigationNpcLocation;labNavigationNpc.Position=labNavigationNpcPosition;labNavigationNpc.controller=(StardewValley.Pathfinding.PathFindController?)labNavigationNpcController;labNavigationNpc=null;}
        }
        if(mode=="fault") {
            Data.Autoplay.Status="running";PauseAutoplay("labyrinth_route_probe_fault");
        }
        if(mode=="release_clock")AutoplayPauseClock.Release();
        return AgentJson.Encode(new{position=Game1.player.Position.ToString(),body=Game1.player.GetBoundingBox().ToString(),npc=labNavigationNpc?.GetBoundingBox().ToString(),held=AutoplayPauseClock.Held,time=Game1.timeOfDay,should_pass=Game1.shouldTimePass(),action=playerExecutor.Current});
    }
}

public sealed partial class PlayerExecutor {
    internal object ClearanceProbe(int offset=0) {
        if(Busy)throw new InvalidOperationException("player_busy");
        var at=Game1.player.TilePoint;var candidates=Game1.currentLocation.objects.Pairs.Where(p=>ClearanceTarget(p.Key.ToPoint())!=null).SelectMany(p=>new[]{new Point((int)p.Key.X+1,(int)p.Key.Y),new((int)p.Key.X-1,(int)p.Key.Y),new((int)p.Key.X,(int)p.Key.Y+1),new((int)p.Key.X,(int)p.Key.Y-1)}).Distinct().Where(p=>Passable(Game1.currentLocation,p)).OrderBy(p=>Vector2.DistanceSquared(p.ToVector2(),at.ToVector2())).Skip(offset).Take(12);
        foreach(var end in candidates) {
            var ordinary=PreviewPath(Game1.currentLocation,end);var path=ClearancePath(end,ordinary);var blocked=path?.Where(p=>!Passable(Game1.currentLocation,p)).ToArray();
            if(blocked?.Length>0)return new{found=true,end=new[]{end.X,end.Y},ordinary_steps=ordinary?.Count,path=path!.Select(p=>new[]{p.X,p.Y}),clears=blocked.Select(p=>new{tile=new[]{p.X,p.Y},before=TileState(p),slot=ClearanceTarget(p)!.Slot}),body=Snapshot()};
        }
        return new{found=false,offset,next_offset=offset+12,body=Snapshot()};
    }
}
