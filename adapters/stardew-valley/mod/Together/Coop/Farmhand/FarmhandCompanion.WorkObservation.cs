using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Enchantments;
using StardewValley.GameData.Crops;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.SpecialOrders;
using StardewValley.SpecialOrders.Objectives;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal sealed partial class FarmhandCompanion {
    private bool OtherPlayerNear(string map,Point tile)=>Game1.getOnlineFarmers().Any(f=>!ReferenceEquals(f,Game1.player)&&f.currentLocation?.NameOrUniqueName==map&&
        Vector2.DistanceSquared(f.Tile,tile.ToVector2())<=(f.UsingTool?9:4));

    private bool TileClaimedByTeammate(string map,Point tile)=>tileClaims.IsClaimedByOther(Game1.player.UniqueMultiplayerID,map,tile.X,tile.Y,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private bool TileClaimedOrCrowded(string map,Point tile)=>OtherPlayerNear(map,tile)||TileClaimedByTeammate(map,tile);

    private bool TileUnreachable(string map,Point tile)=>unreachableTiles.TryGetValue((map,tile),out var until)&&DateTime.UtcNow<until;

    private static bool RoomForProduce()=>CoopBackpackPolicy.RoomForProduce(Game1.player.MaxItems,FreeSlots());
    private static float Distance(Point tile)=>Vector2.DistanceSquared(Game1.player.Tile,tile.ToVector2());
    private static bool Dry(HoeDirt soil)=>soil.crop is {dead.Value:false}&&!soil.readyForHarvest()&&soil.state.Value!=HoeDirt.watered;
    private static bool Ripe(HoeDirt soil,bool hasScythe)=>soil.readyForHarvest()&&(soil.crop?.GetHarvestMethod()!=HarvestMethod.Scythe||hasScythe);
    private static bool Forage(StardewValley.Object item)=>item.isForage()&&!item.bigCraftable.Value&&!item.questItem.Value;
    private static bool ClearableWildTree(GameLocation location,Vector2 tile,TerrainFeature? feature)=>
        feature is Tree {growthStage.Value:>=1,tapped.Value:false}&&!location.objects.ContainsKey(tile);
    // Guests rank affordable food and preserve valuable fish instead of taking the first spare slot.
    private static int? FindFoodSlot() {
        int best=-1;int bestScore=int.MaxValue;
        var farmer=Game1.player;
        CoopHostDirector.BundleNeed[]? missing=null;
        for(int i=0;i<Game1.player.Items.Count;i++) {
            if(farmer.Items[i] is not StardewValley.Object {bigCraftable.Value:false,Category:not -74} o||NativeFoodRules.Block(o)!=null)continue;
            int price=o.sellToStorePrice();
            if(CoopBackpackPolicy.HighValueFish(o.Category==StardewValley.Object.FishCategory,o.Quality,price))continue;
            missing??=CoopHostDirector.MissingBundleRequirements().ToArray();
            if(!CoopHostDirector.CanSpare(o,1,missing))continue;
            // Prefer affordable ordinary food with decent stamina recovery.
            int score=price-(int)(o.staminaRecoveredOnConsumption()*2);
            if(score<bestScore){bestScore=score;best=i;}
        }
        return best>=0?best:null;
    }

    private static int? FindDonatableBundleId() {
        var mail=Game1.MasterPlayer.mailReceived;
        if(mail.Contains("JojaMember")||!mail.Contains("ccDoorUnlock")||!mail.Contains("canReadJunimoText")||!Game1.player.hasOrWillReceiveMail("canReadJunimoText"))return null;
        if(Game1.getLocationFromName("CommunityCenter") is not CommunityCenter cc||cc.areAllAreasComplete())return null;
        var items=Game1.player.Items.Where(i=>i!=null&&i is not Tool and not StardewValley.Object {bigCraftable.Value:true} and not StardewValley.Object {questItem.Value:true}).ToArray();
        foreach(var pair in Game1.netWorldState.Value.BundleData) {
            var parts=pair.Key.Split('/');
            if(parts.Length<2||!int.TryParse(parts[^1],out int bundleId))continue;
            int area=CommunityCenter.getAreaNumberFromName(parts[0]);
            if(area is <0 or >5 or 4||!cc.shouldNoteAppearInArea(area)||cc.isBundleComplete(bundleId))continue;
            var fields=pair.Value.Split('/');
            if(fields.Length<3)continue;
            var tokens=fields[2].Split(' ',StringSplitOptions.RemoveEmptyEntries);
            cc.bundles.TryGetValue(bundleId,out var donated);
            for(int i=0;i<tokens.Length/3;i++) {
                if(donated!=null&&i<donated.Length&&donated[i])continue;
                string rawId=tokens[i*3];
                if(rawId=="-1"||!int.TryParse(tokens[i*3+1],out int count)||!int.TryParse(tokens[i*3+2],out int quality))continue;
                string qualified=rawId.StartsWith('(')?rawId:"(O)"+rawId;
                bool isCategory=int.TryParse(rawId,out int category)&&category<0;
                if(items.Where(i=>i.Quality>=quality&&(i.ItemId==rawId||i.QualifiedItemId==qualified||isCategory&&i.Category==category)).Sum(i=>i.Stack)>=count)return bundleId;
            }
        }
        return null;
    }

    private static (string OrderKey,string DropBox,string Location)? FindDonatableSpecialOrder() {
        string map=Map();
        bool offValley=IsDesertMap(map)||IsIslandMap(map)||map=="SkullCave"||IsVolcanoMap(map);
        foreach(var order in Game1.player.team.specialOrders) {
            if(order.questState.Value!=SpecialOrderStatus.InProgress)continue;
            foreach(var d in order.objectives.OfType<DonateObjective>()) {
                if(d.IsComplete()||d.confirmed.Value)continue;
                string loc=d.GetDropboxLocationName();
                if(string.IsNullOrEmpty(loc)||loc!=map&&(offValley||IsDesertMap(loc)||IsIslandMap(loc)))continue;
                if(Game1.player.Items.Any(i=>i!=null&&i is not Tool and not StardewValley.Object {bigCraftable.Value:true}&&d.GetAcceptCount(i,i.Stack)>0))return (order.questKey.Value,d.dropBox.Value,loc);
            }
        }
        return null;
    }

    private (List<Job> Options,CoopToolContext Context) ObserveJobs(string map) {
        var list=new List<Job>();
        bool canForage=false,canMine=false,canVolcano=false;
        var player=Game1.player;
        bool needsRecovery=player.Stamina<=25||player.health<player.maxHealth*70/100;
        int? snackSlot=perms.AllowAutoEat&&(needsRecovery||player.Stamina<player.MaxStamina*.85f)?FindFoodSlot():null;
        if(snackSlot is int food)
            list.Add(new("eat",map,Slot:food));
        var exploreMaps=new List<string>();
        bool inValley=!IsDesertMap(map)&&!IsIslandMap(map)&&map!="SkullCave"&&!IsVolcanoMap(map)&&Game1.currentLocation is not MineShaft;
        var gear=inValley&&GearShopWindow()?FindGearUpgrade(map):null;
        if(gear!=null)list.Add(gear);
        if(map is "Farm"||map==Home()||inValley&&perms.AllowAutoEat&&needsRecovery&&snackSlot==null) {
            if(perms.AllowStorage&&FindChestWithSnacks() is {} snacks)
                list.Insert(0,new("withdraw_snack",map,snacks.Tile,Destination:snacks.Location.NameOrUniqueName));
        }
        if(map==Home()){list.Add(new("travel",map,Destination:"Farm"));return (list,new(Array.Empty<string>()));}

        if(Game1.currentLocation is VolcanoDungeon) {
            bool leave=MustLeaveVolcano();
            list.Add(new(leave?"volcano_leave":"volcano",map,Destination:"IslandNorth"));
            return (list,new(Array.Empty<string>(),CanVolcano:!leave));
        }
        if(map=="Caldera") {
            list.Add(new("travel",map,Destination:"IslandNorth"));
            return (list,new(Array.Empty<string>()));
        }

        // Inside a generated MineShaft: always prioritize safe exit on danger/curfew/full-bag, otherwise continue floor loop.
        if(Game1.currentLocation is MineShaft) {
            if(MustLeaveMine()) {
                list.Add(new("mine_leave",map,Destination:MineLeaveTarget()));
                return (list,new(Array.Empty<string>()));
            }
            if(HasPickaxe()) {
                list.Add(new("mine",map,Destination:MineLeaveTarget(),Param:Math.Max(1,MineShaft.lowestLevelReached)));
                return (list,new(Array.Empty<string>()));
            }
        }

        var location=Game1.currentLocation;var farmer=Game1.player;
        int canSlot=ToolSlot(ToolKind.WateringCan);
        bool hasCan=HasOwnedTool<WateringCan>();
        bool room=RoomForProduce();
        bool hasScythe=HasScythe();
        if(perms.AllowStorage) {
            if(inValley&&FindDonatableBundleId() is int bundleId) {
                list.Add(new("bundle_donate",map,Destination:"CommunityCenter",Param:bundleId));
            }
            if(FindDonatableSpecialOrder() is {} ord) {
                list.Add(new("order_donate",map,Destination:ord.Location,Mode:ord.DropBox,Item:ord.OrderKey));
            }
        }

        // Storage deposit & shipping candidates when carrying storable cargo.
        int storableCount=CountDepositableItems();
        if(perms.AllowStorage&&storableCount>0&&(!room||storableCount>=8||farmer.MaxItems<=12&&FreeSlots()==2)&&FindReachableSharedChest()!=null) {
            list.Add(new("deposit",map));
        }
        if(perms.AllowShipping&&CountShippableItems()>0&&(!room||CountShippableItems()>=8)) {
            list.Add(new("ship",map));
        }

        // Crop work on the Valley farm, in the Greenhouse, or on the island farm.
        if(map is "Farm" or "IslandWest"||(map=="Greenhouse"&&perms.AllowGreenhouse)) {
            var soil=location.terrainFeatures.Pairs.Where(pair=>pair.Value is HoeDirt {crop:not null})
                .Select(pair=>(Tile:pair.Key.ToPoint(),Soil:(HoeDirt)pair.Value))
                .Where(row=>!TileClaimedOrCrowded(map,row.Tile)&&CoopZonePolicy.AllowedInZones(hostWorkZones,map,row.Tile.X,row.Tile.Y)).ToArray();

            if(perms.AllowWater&&hasCan&&farmer.Stamina>15) {
                var dryTiles=soil.Where(row=>!TileUnreachable(map,row.Tile)&&Dry(row.Soil)).Select(r=>(r.Tile.X,r.Tile.Y)).ToList();
                if(dryTiles.Count>0) {
                    var can=canSlot>=0?(WateringCan)farmer.Items[canSlot]:null;
                    if(can==null||can.WaterLeft>0) {
                        int maxBatch=Math.Min(can?.WaterLeft??10,10);
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),dryTiles,maxBatch).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){list.Add(new("water",map,batch[0],canSlot,Batch:batch));}
                    } else if(FindRefill(location,canSlot) is {} refill){list.Add(refill);}
                }
            } else if(perms.AllowWater&&!hasCan&&perms.AllowStorage&&FindChestWithWateringCan()!=null) {
                list.Add(new("withdraw_can",map));
            }

            if(perms.AllowHarvest&&room) {
                var ripeTiles=soil.Where(row=>!TileUnreachable(map,row.Tile)&&Ripe(row.Soil,hasScythe)).Select(r=>(r.Tile.X,r.Tile.Y)).ToList();
                if(ripeTiles.Count>0) {
                    var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),ripeTiles,10).Select(p=>new Point(p.X,p.Y)).ToArray();
                    if(batch.Length>0){list.Add(new("harvest",map,batch[0],Batch:batch));}
                }
            }

            if(perms.AllowLightClearance) {
                var deadTiles=soil.Where(row=>row.Soil.crop?.dead.Value==true&&!TileUnreachable(map,row.Tile)).Select(r=>(r.Tile.X,r.Tile.Y)).ToList();
                int scytheSlot=ToolSlot(ToolKind.Scythe),axeSlot=ToolSlot(ToolKind.Axe),pickSlot=ToolSlot(ToolKind.Pickaxe);
                bool hasAxe=HasOwnedTool<Axe>(),hasPickaxe=HasPickaxe();
                if(deadTiles.Count>0&&hasScythe) {
                    var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),deadTiles,10).Select(p=>new Point(p.X,p.Y)).ToArray();
                    if(batch.Length>0){list.Add(new("clear_dead",map,batch[0],scytheSlot,Batch:batch));}
                } else if(map is "Farm" or "IslandWest") {
                    bool ClearanceCandidate(Point tile)=>!TileUnreachable(map,tile)&&!TileClaimedOrCrowded(map,tile)&&
                        CoopZonePolicy.AllowedInZones(hostWorkZones,map,tile.X,tile.Y);
                    var weeds=location.objects.Pairs.Where(p=>p.Value.IsWeeds()&&ClearanceCandidate(p.Key.ToPoint())).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList();
                    var twigs=farmer.Stamina>25&&hasAxe?location.objects.Pairs.Where(p=>p.Value.IsTwig()&&ClearanceCandidate(p.Key.ToPoint())).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList():new();
                    var stones=farmer.Stamina>25&&hasPickaxe?location.objects.Pairs.Where(p=>p.Value.BaseName=="Stone"&&ClearanceCandidate(p.Key.ToPoint())).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList():new();
                    if(hasScythe&&weeds.Count>0) {
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),weeds,8).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){list.Add(new("clear_light",map,batch[0],scytheSlot,Batch:batch));}
                    } else if(twigs.Count>0) {
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),twigs,8).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){list.Add(new("clear_twig",map,batch[0],axeSlot,Batch:batch));}
                    } else if(stones.Count>0) {
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),stones,8).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){list.Add(new("clear_stone",map,batch[0],pickSlot,Batch:batch));}
                    } else if(hasAxe&&farmer.Stamina>45) {
                        var trees=location.terrainFeatures.Pairs.Where(p=>ClearableWildTree(location,p.Key,p.Value)&&
                            ClearanceCandidate(p.Key.ToPoint()))
                            .Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToArray();
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),trees,4).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){list.Add(new("clear_tree",map,batch[0],axeSlot,Batch:batch));}
                    }
                }
            }

            if(perms.AllowPlanting) {
                int seedSlot=FindPlantableSeedSlot(location);
                int fertSlot=Enumerable.Range(0,farmer.Items.Count).FirstOrDefault(i=>farmer.Items[i] is StardewValley.Object {Category:-19},-1);
                var emptyTilled=location.terrainFeatures.Pairs.Where(p=>p.Value is HoeDirt {crop:null}&&!location.objects.ContainsKey(p.Key)&&!TileClaimedOrCrowded(map,p.Key.ToPoint())&&CoopZonePolicy.AllowedInZones(hostWorkZones,map,(int)p.Key.X,(int)p.Key.Y)).ToList();
                if(fertSlot>=0) {
                    string fertId=farmer.Items[fertSlot].QualifiedItemId;
                    var needFert=emptyTilled.Where(p=>((HoeDirt)p.Value).CanApplyFertilizer(fertId)&&ItemRegistry.QualifyItemId(((HoeDirt)p.Value).fertilizer.Value)!=fertId).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList();
                    if(needFert.Count>0) {
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),needFert,Math.Min(farmer.Items[fertSlot].Stack,8)).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){list.Add(new("fertilize",map,batch[0],fertSlot,Batch:batch));}
                    }
                }
                if(seedSlot>=0) {
                    var emptyPts=emptyTilled.Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList();
                    if(emptyPts.Count>0) {
                        int maxSeeds=Math.Min(farmer.Items[seedSlot].Stack,8);
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),emptyPts,maxSeeds).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){list.Add(new("plant",map,batch[0],seedSlot,Batch:batch));}
                    } else if(map is "Farm" or "IslandWest"&&farmer.Stamina>35) {
                        int hoeSlot=ToolSlot(ToolKind.Hoe);
                        if(HasOwnedTool<Hoe>()) {
                            var tillable=FindTillableFarmTiles(location,soil.Select(s=>s.Tile).ToArray(),Math.Min(farmer.Items[seedSlot].Stack,6));
                            if(tillable.Length>0){list.Add(new("till",map,tillable[0],hoeSlot,Batch:tillable));}
                        }
                    }
                }
            }
        }

        // Cross-map Greenhouse check when on Farm.
        if(map=="Farm"&&perms.AllowGreenhouse&&Game1.MasterPlayer.mailReceived.Contains("ccPantry")&&Game1.getLocationFromName("Greenhouse") is {} gh) {
            bool ghNeedsWork=gh.terrainFeatures.Pairs.Any(p=>p.Value is HoeDirt d&&!TileUnreachable("Greenhouse",p.Key.ToPoint())&&
                (perms.AllowWater&&hasCan&&Dry(d)||perms.AllowHarvest&&room&&Ripe(d,hasScythe)));
            if(ghNeedsWork)list.Add(new("travel",map,Destination:"Greenhouse"));
        }
        if(map=="IslandSouth"&&Game1.MasterPlayer.mailReceived.Contains("Island_Turtle")&&Game1.getLocationFromName("IslandWest") is {} iw) {
            if(iw.terrainFeatures.Pairs.Any(p=>p.Value is HoeDirt d&&!TileUnreachable("IslandWest",p.Key.ToPoint())&&
                (perms.AllowWater&&hasCan&&Dry(d)||perms.AllowHarvest&&room&&Ripe(d,hasScythe))))
                list.Add(new("travel",map,Destination:"IslandWest"));
        }

        // Animal care (pet / collect / milk / shear) before 19:00.
        if(inValley&&perms.AllowAnimalCare&&Game1.timeOfDay<1840) {
            var animals=Game1.getFarm().getAllFarmAnimals();
            if(animals.Any(a=>a.currentLocation!=null&&!a.wasPet.Value)) {
                list.Add(new("animal_care",map,Mode:"pet"));
            } else if(room) {
                var ready=animals.Where(a=>a.currentLocation!=null&&!string.IsNullOrEmpty(a.currentProduce.Value)&&!a.isBaby()).ToArray();
                if(farmer.Items.FirstOrDefault(i=>i is MilkPail) is MilkPail pail&&ready.Any(a=>a.CanGetProduceWithTool(pail))) {
                    list.Add(new("animal_care",map,Mode:"milk"));
                } else if(farmer.Items.FirstOrDefault(i=>i is Shears) is Shears shears&&ready.Any(a=>a.CanGetProduceWithTool(shears))) {
                    list.Add(new("animal_care",map,Mode:"shear"));
                }
            }
        }

        // Machine collection & loading on Farm.
        bool HasReadyMachine(GameLocation farm)=>perms.AllowMachineCollect&&room&&farm.objects.Pairs.Any(p=>p.Value.GetMachineData()!=null&&p.Value.readyForHarvest.Value&&p.Value.heldObject.Value!=null&&!TileClaimedOrCrowded("Farm",p.Key.ToPoint()));
        if(map=="Farm"&&HasReadyMachine(location)) {
            list.Add(new("machine_collect",map,Mode:"collect"));
        }
        if(map=="Farm"&&perms.AllowMachineLoad&&FindLoadableMachine(location) is {} loadSpec) {
            list.Add(new("machine_load",map,Mode:"load",Destination:loadSpec.MachineId,Item:loadSpec.ItemId,Count:6));
        }
        bool farmNeedsWork=false,heavyFarmWork=false;
        if(inValley&&map!="Farm") {
            var farm=Game1.getFarm();
            var (dry,ripe)=CoopHostDirector.FarmCropWorkload(farm);
            heavyFarmWork=dry>=CoopToolCatalog.HeavyWaterCount&&perms.AllowWater&&hasCan&&farmer.Stamina>25||
                ripe>=CoopToolCatalog.HeavyHarvestCount&&perms.AllowHarvest&&room;
            farmNeedsWork=heavyFarmWork||HasReadyMachine(farm)||(perms.AllowMachineLoad&&FindLoadableMachine(farm)!=null)||farm.terrainFeatures.Pairs.Any(p=>p.Value is HoeDirt soil&&
                ((perms.AllowWater&&hasCan&&farmer.Stamina>15&&Dry(soil))||(perms.AllowHarvest&&room&&Ripe(soil,hasScythe)))&&
                !TileUnreachable("Farm",p.Key.ToPoint())&&!TileClaimedOrCrowded("Farm",p.Key.ToPoint())&&
                CoopZonePolicy.AllowedInZones(hostWorkZones,"Farm",(int)p.Key.X,(int)p.Key.Y));
        }

        // Forage on current map (batched!).
        if(perms.AllowForage&&FreeSlots()>0) {
            var forageTiles=location.objects.Pairs.Where(p=>Forage(p.Value)&&!TileUnreachable(map,p.Key.ToPoint())&&!TileClaimedOrCrowded(map,p.Key.ToPoint())).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList();
            if(forageTiles.Count>0) {
                var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),forageTiles,8).Select(p=>new Point(p.X,p.Y)).ToArray();
                if(batch.Length>0){canForage=true;list.Add(new("forage",map,batch[0],Batch:batch));}
            }
        }

        // Fishing option (respecting fishing stop time 21:00 and persona preference).
        if(CanFishNow(map)) {
            string bias=FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias);
            string fishMap=map is "Beach" or "Mountain" or "Forest" or "Town"||IsDesertMap(map)||IsIslandMap(map)?map:(bias=="fish"?"Mountain":"Forest");
            list.Add(new("fish",map,Destination:fishMap,Count:4));
        }

        // Mining option (conservative thresholds).
        if(inValley&&perms.AllowMining&&RoomForToolTrip("mine",map)&&HasPickaxe()&&HasWeapon()&&farmer.Stamina>50&&farmer.health>=farmer.maxHealth*70/100&&Game1.timeOfDay<CoopOvernightPolicy.MiningStopTime-60) {
            canMine=true;list.Add(new("mine",map,Destination:"Mine",Param:Math.Max(1,MineShaft.lowestLevelReached)));
        }
        if((IsDesertMap(map)||map=="SkullCave")&&perms.AllowMining&&room&&HasPickaxe()&&HasWeapon()&&farmer.Stamina>55&&farmer.health>=farmer.maxHealth*75/100
            &&Game1.timeOfDay<CoopOvernightPolicy.MiningStopTime-60&&(farmer.hasSkullKey||Utility.IsPassiveFestivalDay("DesertFestival"))) {
            canMine=true;list.Add(new("mine",map,Destination:"SkullCave",Mode:"skull"));
        }
        if(map=="SkullCave"&&!canMine)list.Add(new("travel",map,Destination:DesertTargetMap()));
        if(IsIslandMap(map)&&perms.AllowMining&&room&&HasPickaxe()&&HasWeapon()&&HasOwnedTool(i=>i is WateringCan {WaterLeft:>0})
            &&farmer.Stamina>55&&farmer.health>=farmer.maxHealth*75/100&&Game1.timeOfDay<CoopOvernightPolicy.MiningStopTime-60) {
            canVolcano=true;list.Add(new("volcano",map,Destination:"IslandNorth"));
        }

        // M4.2: Multiplayer festival coordination (follow host into open traditional festival, or join free passive festival).
        bool canFestival=false;
        if(perms.AllowFestival&&TodayFestivalLocation() is {} festLoc&&Host()?.currentLocation?.NameOrUniqueName==festLoc&&map!=festLoc) {
            canFestival=true;list.Add(new("travel",map,Destination:festLoc,Mode:"festival_entry"));
        } else if(perms.AllowFestival&&Game1.timeOfDay<2100) {
            if(map=="DesertFestival"&&Utility.IsPassiveFestivalOpen("DesertFestival")) {
                if(HasFishingRod()&&room&&Game1.Date!=farmer.lastDesertFestivalFishingQuest.Value) {
                    canFestival=true;list.Add(new("festival_visit",map,Destination:"DesertFestival",Mode:"desert_willy"));
                } else if(!farmer.buffs.AppliedBuffs.ContainsKey("DesertFestival")) {
                    canFestival=true;list.Add(new("festival_visit",map,Destination:"DesertFestival",Mode:"desert"));
                }
            } else if(Utility.IsPassiveFestivalOpen("NightMarket")) {
                canFestival=true;list.Add(new("festival_visit",map,Destination:"BeachNightMarket",Mode:"night_market"));
            } else if(Utility.IsPassiveFestivalOpen("TroutDerby")&&HasFishingRod()&&room) {
                canFestival=true;list.Add(new("festival_visit",map,Destination:"Forest",Mode:"trout"));
            } else if(Utility.IsPassiveFestivalOpen("SquidFest")&&HasFishingRod()&&room) {
                canFestival=true;list.Add(new("festival_visit",map,Destination:"Beach",Mode:"squid"));
            }
        }

        // M4.3: Budget-capped spending availability for the current turn.
        int remainingGold=Math.Max(0,perms.DailyGoldLimit-dayGoldSpent);
        bool canSpend=perms.AllowSpending&&remainingGold>0&&farmer.Money>0&&Game1.timeOfDay is >=900 and <1630&&room;

        string priority=AdvicePriority();
        bool hostInCurrentDesert=IsDesertMap(map)&&Host()?.currentLocation?.NameOrUniqueName==map;
        bool stayInDesert=IsDesertMap(map)&&(hostInCurrentDesert||priority is "desert" or "skull_mine"||list.Any(j=>j.Kind is "forage" or "fish" or "mine" or "festival_visit"));
        bool hostOnCurrentIsland=IsIslandMap(map)&&IsIslandMap(Host()?.currentLocation?.NameOrUniqueName);
        bool stayOnIsland=IsIslandMap(map)&&(hostOnCurrentIsland||priority is "island" or "volcano"||list.Any(j=>j.Kind is "water" or "harvest" or "forage" or "fish" or "volcano"||(j.Kind=="travel"&&IsIslandMap(j.Destination))));

        // Rotate explore maps instead of always picking the first exit!
        if(inValley&&perms.AllowForage&&!canForage&&farmer.Stamina<=25&&Game1.timeOfDay<2115&&!Utility.isFestivalDay()&&RoomForToolTrip("explore",map)) {
            foreach(string candidate in new[]{"FarmCave","Farm","Forest","Backwoods","BusStop","Beach","Mountain"}) {
                if(candidate==map||Game1.getLocationFromName(candidate) is not {} source||
                    !source.objects.Pairs.Any(p=>Forage(p.Value)&&!TileUnreachable(candidate,p.Key.ToPoint())&&!TileClaimedOrCrowded(candidate,p.Key.ToPoint())))continue;
                var travel=new Job("travel",map,Destination:candidate,Mode:"forage");
                if(Available(travel)){list.Add(travel);break;}
            }
        }
        if(inValley&&perms.AllowForage&&DateTime.UtcNow>=exploreAfter&&Game1.timeOfDay<1900&&RoomForToolTrip("explore",map)) {
            string[] pool={"Forest","Backwoods","BusStop","Beach","Mountain"};
            foreach(string candidate in pool)if(candidate!=map&&LocationAllowed(candidate)&&Game1.getLocationFromName(candidate) is {} src&&
                src.objects.Pairs.Any(p=>Forage(p.Value)&&!TileUnreachable(candidate,p.Key.ToPoint())&&!TileClaimedOrCrowded(candidate,p.Key.ToPoint())))exploreMaps.Add(candidate);
            if(exploreMaps.Count>0) {
                string nextDest=exploreMaps[exploreCursor%exploreMaps.Count];
                list.Add(new("explore",map,Destination:nextDest));
            }
        }
        if(map!="Farm"&&!stayInDesert&&!stayOnIsland&&map!="SkullCave"&&
            (farmNeedsWork||list.Where(Available).All(j=>j.Kind is "eat" or "fish" or "mine" or "deposit" or "ship"))) {
            var back=new Job("travel",map,Destination:"Farm",Mode:farmNeedsWork?"farm_work":"");
            list.Add(back);
            if(heavyFarmWork&&Available(back))exploreMaps.Add("Farm");
        }

        // Order fallback options by urgency + directive + persona bias.
        if(!IsDesertMap(map)&&map!="SkullCave") {
            string desertMap=DesertTargetMap();
            bool hostInDesert=Host()?.currentLocation?.NameOrUniqueName==desertMap;
            bool adviceDesert=priority is "desert" or "skull_mine";
            bool desertFestOpen=desertMap=="DesertFestival"&&perms.AllowFestival;
            if(LocationAllowed(desertMap)&&(hostInDesert||adviceDesert||desertFestOpen)) {
                if(CheckDesertBus(out int fare,out string code,out string msg))list.Add(new("transport",map,Destination:desertMap,Mode:"desert",Param:fare));
                else if(hostInDesert||adviceDesert)SendAlert(code,msg);
            }
        }
        if(!IsIslandMap(map)) {
            bool hostOnIsland=IsIslandMap(Host()?.currentLocation?.NameOrUniqueName);
            bool adviceIsland=priority=="island"||priority=="volcano"&&perms.AllowMining;
            if(LocationAllowed("IslandSouth")&&(hostOnIsland||adviceIsland)) {
                if(CheckIslandBoat(out int fare,out string code,out string msg)) {
                    canVolcano=priority=="volcano"&&perms.AllowMining;
                    list.Add(new("transport",map,Destination:"IslandSouth",Mode:"island",Param:fare,Item:canVolcano?"volcano":""));
                }
                else SendAlert(code,msg);
            }
        }
        list=list.OrderByDescending(j=>PriorityScore(j,priority,room)).ToList();
        return (list,new(exploreMaps.ToArray(),canFestival,canSpend,remainingGold,canVolcano));
    }

    private bool GearShopWindow()=>perms.AllowSpending&&Game1.timeOfDay is >=900 and <1600&&!GameLocation.AreStoresClosedForFestival();
    private static int GearReserve()=>CoopGearUpgrades.CashReserve(Game1.currentSeason,Game1.dayOfMonth);
    private int GearBudget()=>Math.Min(Game1.player.Money-GearReserve(),perms.DailyGoldLimit-dayGoldSpent);

    private Job? FindGearUpgrade(string map) {
        var player=Game1.player;
        bool clintOpen=CoopHostDirector.AtShop("Clint","Blacksmith");
        if(clintOpen&&player.toolBeingUpgraded.Value is {} finished&&player.daysLeftForToolUpgrade.Value<=0&&FreeSlots()>0) {
            var claim=new Job("upgrade_gear",map,Destination:"Blacksmith",Mode:"claim_tool",Item:finished.QualifiedItemId);
            if(Available(claim))return claim;
        }
        int budget=GearBudget();
        if(budget<1800)return null;
        if(player.MaxItems<24&&budget>=2000&&CoopHostDirector.PierreShopOpen()&&CoopHostDirector.AtShop("Pierre","SeedShop")) {
            var backpack=new Job("upgrade_gear",map,Destination:"SeedShop",Mode:"backpack",Param:2000);
            if(Available(backpack))return backpack;
        }
        var owned=player.Items.OfType<Tool>().Concat(CandidateToolChests().SelectMany(e=>CoopToolStorage.OwnedTools(e.Chest,player))).ToArray();
        if(FreeSlots()>0&&CoopHostDirector.AtShop("Willy","FishShop")&&
            CoopGearUpgrades.Rod(player.FishingLevel,owned.OfType<FishingRod>().Select(r=>r.UpgradeLevel).DefaultIfEmpty().Max(),budget) is {} rod) {
            var fishing=new Job("upgrade_gear",map,Destination:"FishShop",Mode:"rod",Param:rod.Price,Item:rod.Item);
            if(Available(fishing))return fishing;
        }
        if(!clintOpen||player.toolBeingUpgraded.Value!=null)return null;
        foreach(var upgrade in CoopGearUpgrades.ClintTools(guest:true,CoopHostDirector.SafeWateringUpgrade(Game1.getFarm()))) {
            if(budget<upgrade.Price||owned.Where(t=>CoopHostDirector.ToolKindOf(t)==upgrade.Kind).Select(t=>t.UpgradeLevel).DefaultIfEmpty(-1).Max()!=upgrade.FromLevel)continue;
            var target=new Job("upgrade_gear",map,Destination:"Blacksmith",Mode:upgrade.Item,Param:upgrade.Price,Item:upgrade.Item);
            if(Available(target)&&PlanGearWithdrawal(upgrade) is {} preparation)return target with{Target=preparation};
        }
        return null;
    }

    private static int FindPlantableSeedSlot(GameLocation location) {
        for(int i=0;i<Game1.player.Items.Count;i++) {
            if(Game1.player.Items[i] is not StardewValley.Object {Category:-74} seed)continue;
            if(location.SeedsIgnoreSeasonsHere()||Crop.TryGetData(seed.ItemId,out var data)&&data.Seasons.Contains(Game1.season))return i;
        }
        return -1;
    }

    private Job? FindRefill(GameLocation location,int slot) {
        if(!Available(new("refill",Map()))||!Available(new("refill_walk",Map())))return null;
        string map=location.NameOrUniqueName;
        int bCount=location.buildings.Count;
        if(!waterSourceCache.TryGetValue(map,out var cached)||cached.Day!=day||cached.Buildings!=bCount) {
            var layer=location.Map.Layers[0];var sources=new List<Point>();
            for(int y=0;y<layer.LayerHeight;y++)for(int x=0;x<layer.LayerWidth;x++)if(location.CanRefillWateringCanOnTile(x,y))sources.Add(new(x,y));
            cached=(day,bCount,sources.ToArray());waterSourceCache[map]=cached;
        }
        foreach(var p in cached.Sources.OrderBy(Distance).Take(16)) {
            if(Math.Abs(Game1.player.TilePoint.X-p.X)+Math.Abs(Game1.player.TilePoint.Y-p.Y)<=1)return new("refill",map,p,slot);
            foreach(var side in Sides) {
                var stand=p+side;
                if(PlayerExecutor.Passable(location,stand)&&PlayerExecutor.PreviewPath(location,stand)?.Count>0)return new("refill_walk",map,stand);
            }
        }
        retryAfter[("refill",map,default,"","","")]=DateTime.UtcNow.AddSeconds(25);return null;
    }

    private Point[] FindTillableFarmTiles(GameLocation location,Point[] existingCrops,int maxCount) {
        var candidates=new List<(int X,int Y)>();
        var seeds=new HashSet<Point>();
        string map=location.NameOrUniqueName;
        if(hostWorkZones.Any(z=>z.Map==map)) {
            foreach(var z in hostWorkZones.Where(z=>z.Map==map))
                for(int y=z.Y;y<z.Y+z.Height;y++)for(int x=z.X;x<z.X+z.Width;x++)seeds.Add(new(x,y));
        } else {
            foreach(var c in existingCrops)foreach(var s in Sides)seeds.Add(c+s);
        }
        foreach(var pt in seeds) {
            if(!location.isTileOnMap(pt)||location.objects.ContainsKey(pt.ToVector2())||location.terrainFeatures.ContainsKey(pt.ToVector2()))continue;
            if(!PlayerExecutor.Passable(location,pt)||TileClaimedOrCrowded(map,pt))continue;
            if(location.doesTileHaveProperty(pt.X,pt.Y,"Diggable","Back")==null)continue;
            candidates.Add((pt.X,pt.Y));
            if(candidates.Count>=36)break;
        }
        return CoopCluster.SelectBatch((Game1.player.TilePoint.X,Game1.player.TilePoint.Y),candidates,maxCount).Select(p=>new Point(p.X,p.Y)).ToArray();
    }

    private (string MachineId,string ItemId)? FindLoadableMachine(GameLocation location) {
        var farmer=Game1.player;
        var food=FoodToKeep();
        int freeSlots=FreeSlots();
        var bagItems=farmer.Items.OfType<StardewValley.Object>().Where(o=>!KeepInBag(o,food,freeSlots)).ToArray();
        if(bagItems.Length==0)return null;
        foreach(var pair in location.objects.Pairs.OrderBy(p=>Distance(p.Key.ToPoint()))) {
            var machine=pair.Value;
            if(machine.GetMachineData()==null||machine.heldObject.Value!=null||TileClaimedOrCrowded(location.NameOrUniqueName,pair.Key.ToPoint()))continue;
            foreach(var item in bagItems) {
                if(PlayerExecutor.TryMachineConsumption(farmer,machine,item,out _)!=null)return (machine.QualifiedItemId,item.QualifiedItemId);
            }
        }
        return null;
    }

    private bool WorkStillAllowed(Point tile) {
        if(!running||!OwnsGuest()||job is not {} target||target.Map!=Map())return false;
        if(target.Kind=="mine_nodes")return perms.AllowMining&&!TileClaimedByTeammate(target.Map,tile)&&
            Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var ore)&&(ore.IsBreakableStone()||ResourceRules.Nodes.ContainsKey(ore.ItemId));
        if(TileClaimedOrCrowded(target.Map,tile))return false;
        if(target.Kind=="forage")return FreeSlots()>0&&Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var item)&&Forage(item);
        if(target.Kind=="clear_light")return perms.AllowLightClearance&&Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var w)&&w.IsWeeds();
        if(target.Kind=="clear_twig")return perms.AllowLightClearance&&Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var tw)&&tw.IsTwig();
        if(target.Kind=="clear_stone")return perms.AllowLightClearance&&Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var st)&&st.BaseName=="Stone";
        if(target.Kind=="clear_tree")return CoopPermissionGuard.AllowsJob(perms,target.Kind,target.Map,hostWorkZones,tile.X,tile.Y)&&
            ClearableWildTree(Game1.currentLocation,tile.ToVector2(),Game1.currentLocation.terrainFeatures.GetValueOrDefault(tile.ToVector2()));
        if(target.Kind=="clear_dead")return perms.AllowLightClearance&&Game1.currentLocation.terrainFeatures.TryGetValue(tile.ToVector2(),out var df)&&df is HoeDirt {crop.dead.Value:true};
        if(target.Kind=="till")return perms.AllowPlanting&&!Game1.currentLocation.terrainFeatures.ContainsKey(tile.ToVector2())&&!Game1.currentLocation.objects.ContainsKey(tile.ToVector2());
        if(target.Kind=="fertilize")return perms.AllowPlanting&&Game1.currentLocation.terrainFeatures.TryGetValue(tile.ToVector2(),out var ff)&&ff is HoeDirt {crop:null};
        if(target.Kind=="plant")return perms.AllowPlanting&&Game1.currentLocation.terrainFeatures.TryGetValue(tile.ToVector2(),out var pf)&&pf is HoeDirt {crop:null}&&!Game1.currentLocation.objects.ContainsKey(tile.ToVector2());
        return Game1.currentLocation.terrainFeatures.TryGetValue(tile.ToVector2(),out var feature)&&feature is HoeDirt soil&&
            (target.Kind=="water"?perms.AllowWater&&CanUseWateringCan(target.Slot)&&Dry(soil):target.Kind=="harvest"&&perms.AllowHarvest&&RoomForProduce()&&Ripe(soil,ToolSlot(ToolKind.Scythe)>=0));
    }

    private static bool CanUseWateringCan(int slot)=>slot>=0&&slot<Game1.player.Items.Count&&Game1.player.Items[slot] is WateringCan { WaterLeft:>0 };
}
