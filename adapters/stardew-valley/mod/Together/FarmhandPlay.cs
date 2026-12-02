using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Tools;

namespace Together;

internal sealed partial class FarmhandCompanion {
    private const string PlayKey="StardewAgent.Together/PlayAlong";
    private string playScene="",playChoice="";
    // Off by default: AI playmates act independently unless explicitly toggled on.
    private bool PlayTogether=>session is {} s&&
        (s.Guest.modData.TryGetValue(PlayKey,out string setting)?setting=="on":config.CoopPlayAlong);
    internal bool IsPlayAlong=>PlayTogether;
    private bool EveningFishActive=>companyFishFrom.HasValue&&Game1.timeOfDay>=companyFishFrom.Value;
    private bool WantsCompany=>walkingTogether||EveningFishActive||PlayTogether;

    internal void SetPlayAlong(bool enabled,bool saveDefault=false) {
        if(saveDefault) {
            config.CoopPlayAlong=enabled;
            SaveConfig(nameof(Config.CoopPlayAlong));
        }
        if(session is {} s) {
            s.Guest.modData[PlayKey]=enabled?"on":"off";
            SwitchWalk(false,cancelUnrelated:enabled);
            playScene="";playChoice="";nextModel=default;
            SendHeartbeat(force:true);
        }
    }

    private void SwitchWalk(bool once,bool cancelUnrelated=false) {
        companyFishFrom=null;bringRodRequested=false;
        if(storageTransferring&&storageKind=="withdraw_rod"){CancelStorageTransfer();CancelWork();}
        walkingTogether=once;announcedArrival=false;waitingOutside=null;
        ForgetThought();waitUntil=nextDecision=default;
        if((once||cancelUnrelated)&&job?.Kind is "water" or "harvest" or "forage" or "fish")executor.Cancel();
        else if(job?.Mode=="company"||(once||cancelUnrelated)&&job?.Kind is "travel" or "explore")CancelWork();
    }

    private static string HostActivity(Farmer h)=>h.CurrentTool switch {
        FishingRod rod when FishingRules.FishingAtBank(h,rod)=>"fishing",WateringCan=>"watering",Hoe=>"tilling",Axe=>"axe",Pickaxe=>"pickaxe",_=>h.isMoving()?"walking":"looking_around"};

    private bool HostAccessibleForCompany(Farmer host) {
        string? destination=host.currentLocation?.NameOrUniqueName;
        if(destination==null)return false;
        string map=Map();
        if(IsDesertMap(destination))return LocationAllowed(destination)&&(IsDesertMap(map)||map=="SkullCave"||CheckDesertBus(out _,out _,out _));
        if(IsIslandMap(destination))return LocationAllowed(destination)&&(IsIslandMap(map)||CheckIslandBoat(out _,out _,out _));
        return BaseOutdoorMaps.Contains(destination)&&LocationAllowed(destination)||VisitingWithHost(destination);
    }

    private bool TryPlayAlong(Farmer host,string map) {
        if(!RoomForProduce()&&perms.AllowStorage&&CountDepositableItems()>0&&Available(new("deposit",map))&&FindReachableSharedChest() is {} chest) {
            ForgetThought();BeginStorageDeposit(chest);return true;
        }
        // If host is indoors where the partner can't enter, fall back to autonomous farm work instead of standing idle.
        if(!HostAccessibleForCompany(host)){ForgetThought();return false;}
        string activity=HostActivity(host),scene=$"{host.currentLocation?.NameOrUniqueName}:{host.CurrentTool?.QualifiedItemId}";
        if(scene!=playScene){ForgetThought();nextModel=default;playScene=scene;playChoice="";}
        bool fishAlong=activity=="fishing"&&host.currentLocation?.NameOrUniqueName==map&&Game1.currentLocation.canFishHere()&&CompanyFishingBlock()==null;
        if(host.currentLocation?.NameOrUniqueName!=map||!fishAlong&&Vector2.DistanceSquared(host.Tile,Game1.player.Tile)>256) {
            ForgetThought();WalkWithHost(host,map,silentOutside:true);return true;
        }
        var (jobs,ctx)=ObserveJobs(map);
        var choices=new List<Job>();
        foreach(var j in jobs.Where(Available)) {
            if(j.Kind is "water" or "harvest" or "clear_light" or "forage" or "plant" or "clear_dead" or "clear_twig" or "clear_stone" or "till" or "fertilize") {
                var batch=(j.Batch??new[]{j.Tile}).Where(p=>Vector2.DistanceSquared(host.Tile,p.ToVector2())<=256).Take(6).ToArray();
                if(batch.Length!=0)choices.Add(j with{Tile=batch[0],Batch=batch,WithHost=true});
            } else if(j.Kind is "refill" or "refill_walk" or "withdraw_can") {
                choices.Add(j with{WithHost=true});
            } else if(j.Kind is "animal_care" or "machine_collect" or "machine_load"&&map=="Farm") {
                choices.Add(j with{WithHost=true});
            }
        }
        if(fishAlong) {
            var fish=new Job("fish",map,host.TilePoint,Destination:map,Mode:"company",Count:1,WithHost:true);
            if(Available(fish))choices.Insert(0,fish);
        }
        var stay=new Job("hang_out",map,WithHost:true);
        bool preferHangOut=(activity=="fishing"&&(choices.Count==0||choices[0].Kind!="fish"))||(activity=="walking"&&map!="Farm");
        if(preferHangOut)choices.Insert(0,stay);else choices.Add(stay);
        if(choices.Count==1){ForgetThought();WalkWithHost(host,map,silentOutside:true);return true;}
        if(choices.FirstOrDefault(j=>j.Kind==playChoice) is {} preferred){choices.Remove(preferred);choices.Insert(0,preferred);}
        var selected=Choose(choices,ctx,host,map,activity);
        if(selected==null)return true;
        if(selected.Kind=="hang_out")WalkWithHost(host,map,silentOutside:true);else Dispatch(selected);
        return true;
    }
}
