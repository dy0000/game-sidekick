using HarmonyLib;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Network;
using StardewValley.Objects;
using StardewValley.SpecialOrders;
using StardewValley.SpecialOrders.Objectives;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;

namespace Together;

public sealed partial class ModEntry {
    internal string RunCoopLab(string json) {
        if(!Settings.EnableLab)throw new InvalidOperationException("coop_lab_requires_enable_lab");
        bool challenge=Settings.CoopHostAutoplay||!string.IsNullOrWhiteSpace(Settings.CoopChallengeDir);
        if(Context.IsWorldReady?!IsCoopLabSave():Game1.activeClickableMenu is not TitleMenu)
            throw new InvalidOperationException("coop_lab_isolated_farmer_required");

        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        string action=root.GetProperty("action").GetString()??"";
        string Str(string k,string d="")=>root.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??d:d;
        int Num(string k,int d=0)=>root.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out int n)?n:d;
        bool Bool(string k,bool d=false)=>root.TryGetProperty(k,out var v)&&v.ValueKind is JsonValueKind.True or JsonValueKind.False?v.GetBoolean():d;

        switch(action) {
            case "host_new_year1_coop": {
                if(Context.IsWorldReady||Game1.activeClickableMenu is not TitleMenu title)
                    throw new InvalidOperationException("host_new_requires_title_screen");
                if(!challenge)throw new InvalidOperationException("coop_lab_challenge_config_required");
                string farmer=Str("farmer","CoopLab").Trim(),farm=Str("farm_name","CoopLab_Year1").Trim();
                if(farmer.Length==0||!farm.StartsWith("CoopLab_",StringComparison.Ordinal))throw new InvalidOperationException("coop_lab_farm_name_prefix_required");
                int cabins=Math.Clamp(Num("cabins",1),0,3);
                bool separate=Bool("separate_wallets"),guarantee=Bool("guarantee_year1",true);
                Game1.resetPlayer();
                Game1.multiplayerMode=2;Game1.whichFarm=0;
                Game1.startingCabins=cabins;Game1.cabinsSeparate=false;
                Game1.game1.newGameSetupOptions.Clear();
                Game1.game1.SetNewGameOption("YearOneCompletable",guarantee);
                Game1.player.Name=farmer;Game1.player.farmName.Value=farm;Game1.player.favoriteThing.Value="大海";
                Game1.player.team.useSeparateWallets.Value=separate;
                CoopAutoSummon.ApplyPartnerAppearance(Game1.player,Num("appearance_index",-1),Str("appearance",farmer));
                title.createdNewCharacter(true);
                Game1.options.pauseWhenOutOfFocus=false;Game1.options.enableServer=true;
                return AgentJson.Encode(new{ok=true,action,farmer,farm_name=farm,cabins,separate_wallets=separate,guarantee_year1=guarantee});
            }
            case "status":
                return AgentJson.Encode(CoopLabStatus());
            case "quit":
                StopLabVideo();
                Game1.game1.Exit();
                return AgentJson.Encode(new{ok=true,action="quit"});
            case "host_new": {
                if(Context.IsWorldReady||Game1.activeClickableMenu is not TitleMenu title)
                    throw new InvalidOperationException("host_new_requires_title_screen");
                Game1.options.pauseWhenOutOfFocus=false;
                Game1.resetPlayer();
                Game1.multiplayerMode=2;
                Game1.startingCabins=Math.Clamp(Num("cabins",1),1,3);
                Game1.cabinsSeparate=false;
                Game1.whichFarm=0;
                Game1.player.Name="CoopLab";
                Game1.player.farmName.Value="CoopLab";
                Game1.player.favoriteThing.Value="Coop";
                title.createdNewCharacter(true);
                return AgentJson.Encode(new{ok=true,action="host_new",multiplayerMode=Game1.multiplayerMode,startingCabins=Game1.startingCabins});
            }
            case "host_load": {
                if(Context.IsWorldReady||Game1.activeClickableMenu is not TitleMenu)
                    throw new InvalidOperationException("host_load_requires_title_screen");
                string folder=Str("save_folder");
                if(!folder.StartsWith("CoopLab_",StringComparison.Ordinal)||folder.IndexOfAny(new[]{'/','\\'})>=0||folder.Contains(".."))
                    throw new InvalidOperationException("host_load_cooplab_folder_required");
                if(!Directory.Exists(Path.Combine(Constants.SavesPath,folder)))
                    throw new InvalidOperationException("host_load_save_not_found:"+folder);
                Game1.options.pauseWhenOutOfFocus=false;
                Game1.multiplayerMode=2;
                SaveGame.Load(folder);
                Game1.exitActiveMenu();
                return AgentJson.Encode(new{ok=true,action="host_load",save_folder=folder,multiplayerMode=Game1.multiplayerMode});
            }
            case "guest_join": {
                if(Context.IsWorldReady||Game1.activeClickableMenu is not TitleMenu)
                    throw new InvalidOperationException("guest_join_requires_title_screen");
                Game1.options.pauseWhenOutOfFocus=false;
                string addr=Str("address","127.0.0.1");
                var mp=Helper.Reflection.GetField<Multiplayer>(typeof(Game1),"multiplayer").GetValue();
                var client=mp.InitClient(new LidgrenClient(addr));
                TitleMenu.subMenu=new FarmhandMenu(client);
                return AgentJson.Encode(new{ok=true,action="guest_join",address=addr});
            }
            case "guest_pick_cabin": {
                string guestName=Str("name","CoopHelper");
                if((TitleMenu.subMenu ?? Game1.activeClickableMenu) is CharacterCustomization cc) {
                    Helper.Reflection.GetField<TextBox>(cc,"nameBox").GetValue().Text=guestName;
                    Helper.Reflection.GetField<TextBox>(cc,"favThingBox").GetValue().Text="Farm";
                    Game1.player.Name=guestName;
                    Game1.player.favoriteThing.Value="Farm";
                    CoopAutoSummon.ApplyPartnerAppearance(Game1.player,Num("appearance_index",-1),guestName);
                    var ok=cc.okButton.bounds.Center;
                    cc.receiveLeftClick(ok.X,ok.Y);
                    return AgentJson.Encode(new{ok=true,stage="character_confirmed",name=guestName});
                }
                if(Context.IsWorldReady&&Game1.activeClickableMenu==null&&Game1.player.Name==guestName)
                    return AgentJson.Encode(new{ok=true,stage="world_ready",name=guestName});
                if(TitleMenu.subMenu is FarmhandMenu fm) {
                    if(fm.gettingFarmhands||fm.approvingFarmhand||fm.MenuSlots.Count==0)
                        return AgentJson.Encode(new{ok=false,stage="waiting_slots",slots=fm.MenuSlots.Count,getting=fm.gettingFarmhands,approving=fm.approvingFarmhand});
                    int namedIdx=fm.MenuSlots.FindIndex(s=>s is FarmhandMenu.FarmhandSlot fs&&string.Equals(fs.Farmer?.Name,guestName,StringComparison.Ordinal));
                    int slotIndex=namedIdx>=0?namedIdx:Math.Clamp(Num("slot",0),0,Math.Min(fm.MenuSlots.Count,fm.slotButtons.Count)-1);
                    if(slotIndex<fm.MenuSlots.Count&&fm.MenuSlots[slotIndex] is FarmhandMenu.FarmhandSlot targetSlot) {
                        targetSlot.Activate();
                        return AgentJson.Encode(new{ok=true,stage="slot_activated",slot=slotIndex,slots=fm.MenuSlots.Count,matched_name=namedIdx>=0});
                    }
                    var slotBtn=fm.slotButtons[slotIndex].bounds.Center;
                    fm.receiveLeftClick(slotBtn.X,slotBtn.Y);
                    return AgentJson.Encode(new{ok=true,stage="slot_clicked",slot=slotIndex,slots=fm.MenuSlots.Count});
                }
                return AgentJson.Encode(new{ok=false,stage="menu_"+(Game1.activeClickableMenu?.GetType().Name??TitleMenu.subMenu?.GetType().Name??"none")});
            }
            case "close_menu":
                if(Game1.activeClickableMenu!=null)Game1.exitActiveMenu();
                return AgentJson.Encode(new{ok=true,menu=Game1.activeClickableMenu?.GetType().Name});
            case "ui_snapshot": {
                // Lab-only offscreen render of the current co-op menu or HUD, used for visual QA.
                string path=Str("path");
                if(path.Length==0||!Path.IsPathRooted(path)||!path.EndsWith(".png",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("absolute_png_path_required");
                var gd=Game1.graphics.GraphicsDevice;
                int w=Game1.uiViewport.Width,h=Game1.uiViewport.Height;
                var previous=gd.GetRenderTargets();
                using var target=new RenderTarget2D(gd,w,h);
                using var batch=new SpriteBatch(gd);
                gd.SetRenderTarget(target);
                gd.Clear(new Color(92,134,70));
                Game1.PushUIMode();
                try {
                    batch.Begin(SpriteSortMode.Deferred,BlendState.AlphaBlend,SamplerState.PointClamp);
                    if(Game1.activeClickableMenu!=null)Game1.activeClickableMenu.draw(batch);
                    else {coopHost?.DrawHudSnapshot(batch);coopFarmhand?.DrawOverlaySnapshot(batch);}
                    batch.End();
                } finally {
                    Game1.PopUIMode();
                    gd.SetRenderTargets(previous);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using(var fs=File.Create(path))target.SaveAsPng(fs,w,h);
                return AgentJson.Encode(new{ok=true,path,width=w,height=h,menu=Game1.activeClickableMenu?.GetType().Name});
            }
            case "host_open_menu": {
                if(!FarmhandHost.IsHost()||coopHost==null)throw new InvalidOperationException("host_required");
                var hostMenu=new CoopHostMenu(coopHost,Font);
                hostMenu.ShowPage(Str("tab","overview"));
                Game1.activeClickableMenu=hostMenu;
                return AgentJson.Encode(new{ok=true,menu=Game1.activeClickableMenu.GetType().Name});
            }
            case "guest_open_menu":
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                coopFarmhand.HandleOpenKey();
                return AgentJson.Encode(new{ok=true,menu=Game1.activeClickableMenu?.GetType().Name,running=coopFarmhand.IsRunning});
            case "guest_start":
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                if(Game1.activeClickableMenu!=null)Game1.exitActiveMenu();
                coopFarmhand.StartFromUi(Num("defer_ms",0));
                return AgentJson.Encode(new{ok=true,running=coopFarmhand.IsRunning});
            case "guest_pause":
                if(coopFarmhand==null)throw new InvalidOperationException("guest_required");
                coopFarmhand.PauseFromUi();
                return AgentJson.Encode(new{ok=true,running=coopFarmhand.IsRunning});
            case "host_setup_farm": {
                if(!FarmhandHost.IsHost()||coopHost==null)throw new InvalidOperationException("host_required");
                var farm=Game1.getFarm();
                // Place a clean test patch in front of cabin/farmhouse around (52..57, 17..20)
                var origin=new Point(52,17);
                var dryTiles=new List<int[]>();
                var ripeTiles=new List<int[]>();
                for(int dy=0;dy<4;dy++)for(int dx=0;dx<6;dx++) {
                    var v=new Vector2(origin.X+dx,origin.Y+dy);
                    farm.objects.Remove(v);farm.terrainFeatures.Remove(v);
                }
                // 6 dry growing parsnips (52..54, 17..18)
                for(int dy=0;dy<2;dy++)for(int dx=0;dx<3;dx++) {
                    var v=new Vector2(origin.X+dx,origin.Y+dy);
                    var soil=new HoeDirt(0,new Crop("472",(int)v.X,(int)v.Y,farm));
                    farm.terrainFeatures[v]=soil;
                    dryTiles.Add(new[]{(int)v.X,(int)v.Y});
                }
                // 2 ripe hand-harvest parsnips (55, 17..18) + 2 ripe scythe-harvest kale (56, 17..18)
                for(int dy=0;dy<2;dy++) {
                    var vp=new Vector2(origin.X+3,origin.Y+dy);
                    var cp=new Crop("472",(int)vp.X,(int)vp.Y,farm);cp.growCompletely();
                    farm.terrainFeatures[vp]=new HoeDirt(1,cp);ripeTiles.Add(new[]{(int)vp.X,(int)vp.Y});
                    var vk=new Vector2(origin.X+4,origin.Y+dy);
                    var ck=new Crop("477",(int)vk.X,(int)vk.Y,farm);ck.growCompletely();
                    farm.terrainFeatures[vk]=new HoeDirt(1,ck);ripeTiles.Add(new[]{(int)vk.X,(int)vk.Y});
                }
                // Place 1 shared chest at (51, 17) and mark it shared via Host
                var chestTile=new Vector2(origin.X-1,origin.Y);
                farm.objects.Remove(chestTile);farm.terrainFeatures.Remove(chestTile);
                var chest=new Chest(true,chestTile);
                chest.modData["stardewagent.together/chest-role"]="output";
                farm.objects[chestTile]=chest;
                coopHost.SavedData.SharedChests.RemoveAll(c=>c.Location=="Farm"&&c.X==(int)chestTile.X&&c.Y==(int)chestTile.Y);
                coopHost.SavedData.SharedChests.Add(new CoopChestRef("Farm",(int)chestTile.X,(int)chestTile.Y,"shared"));
                foreach(long pid in coopHost.Peers.Keys)coopHost.SendOrder(pid,"set_chests",chests:coopHost.SavedData.SharedChests.ToArray());
                // Place 1 weed, 1 twig, 1 stone at row y=20
                var weedTile=new Vector2(origin.X,origin.Y+3);
                var twigTile=new Vector2(origin.X+1,origin.Y+3);
                var stoneTile=new Vector2(origin.X+2,origin.Y+3);
                farm.objects[weedTile]=ItemRegistry.Create<StardewValley.Object>("(O)674");
                farm.objects[twigTile]=ItemRegistry.Create<StardewValley.Object>("(O)294");
                farm.objects[stoneTile]=ItemRegistry.Create<StardewValley.Object>("(O)343");
                // Warp host away to farmhouse interior so host doesn't crowd the test patch
                return AgentJson.Encode(new{ok=true,dry=dryTiles,ripe=ripeTiles,chest=new[]{(int)chestTile.X,(int)chestTile.Y},debris=new[]{new[]{(int)weedTile.X,(int)weedTile.Y},new[]{(int)twigTile.X,(int)twigTile.Y},new[]{(int)stoneTile.X,(int)stoneTile.Y}}});
            }
            case "host_water_tile": {
                if(!FarmhandHost.IsHost())throw new InvalidOperationException("host_required");
                var v=new Vector2(Num("x"),Num("y"));
                if(Game1.getFarm().terrainFeatures.TryGetValue(v,out var tf)&&tf is HoeDirt dirt)dirt.state.Value=HoeDirt.watered;
                return AgentJson.Encode(new{ok=true,x=(int)v.X,y=(int)v.Y});
            }
            case "host_set_perm": {
                if(!FarmhandHost.IsHost()||coopHost==null)throw new InvalidOperationException("host_required");
                string targetName=Str("peer_name");
                long pid=string.IsNullOrEmpty(targetName)
                    ?coopHost.Peers.Keys.FirstOrDefault()
                    :coopHost.Peers.Values.FirstOrDefault(p=>p.Name.Equals(targetName,StringComparison.OrdinalIgnoreCase))?.PlayerId??0;
                if(pid==0)throw new InvalidOperationException("no_coop_peer_online");
                var next=coopHost.Peers[pid].Permissions.Clone();
                string key=Str("key");bool on=Bool("on");
                if(!next.ApplyKey(key,on))throw new InvalidOperationException("unknown_perm_key:"+key);
                if(root.TryGetProperty("gold_limit",out var gl)&&gl.TryGetInt32(out int g))next.DailyGoldLimit=g;
                coopHost.UpdatePeerPermissions(pid,next);
                return AgentJson.Encode(new{ok=true,peer=pid,key,on,summary=next.Summary()});
            }
            case "host_setup_multi_ai_farm": {
                if(!FarmhandHost.IsHost()||coopHost==null)throw new InvalidOperationException("host_required");
                var farm=Game1.getFarm();
                var dryTiles=new List<int[]>();
                // 16 dry parsnips arranged in a 8x2 strip (50..57, 17..18) so 2 AI guests split via soft-lock claims.
                for(int dy=0;dy<2;dy++)for(int dx=0;dx<8;dx++) {
                    var v=new Vector2(50+dx,17+dy);
                    farm.objects.Remove(v);farm.terrainFeatures.Remove(v);
                    farm.terrainFeatures[v]=new HoeDirt(0,new Crop("472",(int)v.X,(int)v.Y,farm));
                    dryTiles.Add(new[]{(int)v.X,(int)v.Y});
                }
                return AgentJson.Encode(new{ok=true,dry=dryTiles});
            }
            case "host_set_world": {
                if(!FarmhandHost.IsHost())throw new InvalidOperationException("host_required");
                if(root.TryGetProperty("season",out var s)&&s.ValueKind==JsonValueKind.String)Game1.currentSeason=s.GetString()!;
                if(root.TryGetProperty("day",out var d)&&d.TryGetInt32(out int dv))Game1.dayOfMonth=dv;
                if(root.TryGetProperty("time",out var t)&&t.TryGetInt32(out int tv))Game1.timeOfDay=tv;
                if(root.TryGetProperty("money",out var m)&&m.TryGetInt32(out int mv))Game1.player.Money=mv;
                if(Bool("unlock_island")){foreach(string ml in new[]{"willyBackRoomInvitation","willyBoatHull","willyBoatAnchor","willyBoatTicketMachine","willyBoatFixed","Island_Turtle"})Game1.MasterPlayer.mailReceived.Add(ml);}
                if(root.TryGetProperty("passive_festival",out var pf)&&pf.ValueKind==JsonValueKind.String) {
                    string fid=pf.GetString()!;
                    Game1.netWorldState.Value.ActivePassiveFestivals.Clear();
                    if(fid.Length>0)Game1.netWorldState.Value.ActivePassiveFestivals.Add(fid);
                }
                if(Bool("place_pierre")&&Game1.getCharacterFromName("Pierre") is {} pierre) {
                    pierre.IsInvisible=false;pierre.isSleeping.Value=false;
                    Game1.warpCharacter(pierre,"SeedShop",new Vector2(4,17));
                }
                if(Bool("place_pam")&&Game1.getCharacterFromName("Pam") is {} pam) {
                    pam.IsInvisible=false;pam.isSleeping.Value=false;
                    pam.controller=null;pam.Halt();
                    Game1.warpCharacter(pam,"BusStop",new Vector2(21,10));
                }
                return AgentJson.Encode(new{ok=true,season=Game1.currentSeason,day=Game1.dayOfMonth,time=Game1.timeOfDay,money=Game1.player.Money,passive=Game1.netWorldState.Value.ActivePassiveFestivals.ToArray()});
            }
            case "host_setup_bundle_and_order": {
                if(!FarmhandHost.IsHost())throw new InvalidOperationException("host_required");
                var cc=Game1.RequireLocation<CommunityCenter>("CommunityCenter");
                Game1.MasterPlayer.mailReceived.Add("ccDoorUnlock");
                Game1.MasterPlayer.mailReceived.Add("canReadJunimoText");
                cc.areasComplete[CommunityCenter.AREA_CraftsRoom]=false;
                const string key="Robin";
                var orders=Game1.player.team.specialOrders;
                var order=orders.FirstOrDefault(o=>o.questKey.Value==key);
                if(order==null) {
                    order=SpecialOrder.GetSpecialOrder(key,null)??throw new InvalidOperationException("native_robin_order_missing");
                    orders.Add(order);
                }
                var donation=order.objectives.OfType<DonateObjective>().First();
                return AgentJson.Encode(new{ok=true,order_key=key,dropbox=donation.dropBox.Value,dropbox_location=donation.GetDropboxLocationName(),accepted_hint="(O)709 x80"});
            }
            case "guest_setup_bundle_order": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                var p=Game1.player;
                p.mailReceived.Add("ccDoorUnlock");
                p.mailReceived.Add("canReadJunimoText");
                foreach(string locName in new[]{"Town","CommunityCenter","Mountain","ScienceHouse"})
                    if(Game1.getLocationFromName(locName) is {} loc&&loc.TryGetLocationEvents(out _,out var evs))
                        foreach(string k in evs.Keys)p.eventsSeen.Add(k.Split('/')[0]);
                for(int i=5;i<p.Items.Count;i++)p.Items[i]=null;
                foreach(var (id,count) in new[]{("(O)16",1),("(O)18",1),("(O)20",1),("(O)22",1),("(O)709",80),("(O)388",80)})
                    if(!p.addItemToInventoryBool(ItemRegistry.Create(id,count)))throw new InvalidOperationException("fixture_inventory_full");
                Game1.warpFarmer("Town",50,22,false);
                return AgentJson.Encode(new{ok=true,target="Town"});
            }
            case "guest_setup_volcano": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                var p=Game1.player;
                foreach(string locName in new[]{"IslandNorth","VolcanoDungeon0","IslandSouth"})
                    if(Game1.getLocationFromName(locName) is {} loc&&loc.TryGetLocationEvents(out _,out var evs))
                        foreach(string k in evs.Keys)p.eventsSeen.Add(k.Split('/')[0]);
                for(int i=5;i<p.Items.Count;i++)p.Items[i]=null;
                if(!p.addItemToInventoryBool(ItemRegistry.Create("(W)4")))throw new InvalidOperationException("fixture_inventory_full");
                if(!p.Items.Any(i=>i is Pickaxe)&&!p.addItemToInventoryBool(ItemRegistry.Create("(T)Pickaxe")))throw new InvalidOperationException("fixture_inventory_full");
                var can=p.Items.OfType<WateringCan>().FirstOrDefault();
                if(can==null) {
                    can=ItemRegistry.Create<WateringCan>("(T)WateringCan");
                    if(!p.addItemToInventoryBool(can))throw new InvalidOperationException("fixture_inventory_full");
                }
                can.WaterLeft=can.waterCanMax;
                p.Stamina=p.MaxStamina;p.maxHealth=p.health=120;
                Game1.warpFarmer("IslandNorth",40,28,false);
                return AgentJson.Encode(new{ok=true,target="IslandNorth",health=p.health,water=can.WaterLeft});
            }
            case "guest_setup_fishing": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                var p=Game1.player;
                p.Stamina=p.MaxStamina;p.fishingLevel.Value=8;
                if(Bool("grant_willy_invite"))p.mailReceived.Add("willyBackRoomInvitation");
                var rod=ItemRegistry.Create<FishingRod>("(T)IridiumRod");
                rod.attachments[0]=ItemRegistry.Create<StardewValley.Object>("(O)DeluxeBait",50);
                // Ensure room in bag and place rod cleanly.
                for(int i=5;i<p.Items.Count;i++)p.Items[i]=null;
                p.Items[5]=rod;
                string dest=Str("location","Forest");
                if(dest.Length>0&&Game1.currentLocation.NameOrUniqueName!=dest)Game1.warpFarmer(dest,Num("x",70),Num("y",50),false);
                return AgentJson.Encode(new{ok=true,map=Game1.currentLocation.NameOrUniqueName,has_rod=p.Items.Any(i=>i is FishingRod),fish_caught=p.fishCaught.Pairs.Sum(x=>x.Value.Length>0?x.Value[0]:0)});
            }
            case "guest_setup_mining": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                var p=Game1.player;
                if(Game1.getLocationFromName("Mine") is {} mineLoc&&mineLoc.TryGetLocationEvents(out _,out var mineEvents))
                    foreach(string key in mineEvents.Keys)p.eventsSeen.Add(key.Split('/')[0]);
                p.Stamina=p.MaxStamina;p.maxHealth=120;p.health=120;p.combatLevel.Value=5;p.miningLevel.Value=5;
                if(Bool("grant_skull_key"))p.hasSkullKey=true;
                for(int i=5;i<p.Items.Count;i++)p.Items[i]=null;
                p.Items[5]=ItemRegistry.Create("(W)4"); // Cutlass
                string dest=Str("location","Mine");
                if(Game1.currentLocation.NameOrUniqueName!=dest||root.TryGetProperty("x",out _)||root.TryGetProperty("y",out _)) {
                    var entrance=dest=="SkullCave"?PlayerExecutor.Exits(Game1.getLocationFromName("Desert")).First(e=>e.TargetName==dest):null;
                    Game1.warpFarmer(dest,Num("x",entrance?.TargetX??18),Num("y",entrance?.TargetY??(dest=="Desert"?28:12)),false);
                }
                return AgentJson.Encode(new{ok=true,map=Game1.currentLocation.NameOrUniqueName,health=p.health,max_health=p.maxHealth});
            }
            case "guest_set_health": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                Game1.player.health=Num("health",25);
                return AgentJson.Encode(new{ok=true,health=Game1.player.health,max_health=Game1.player.maxHealth,map=Game1.currentLocation.NameOrUniqueName});
            }
            case "guest_trigger_procure": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                var res=coopFarmhand.TryLabProcure(Str("shop","SeedShop"),Str("item","(O)472"),Num("count",2),Num("max_unit_price",25));
                return AgentJson.Encode(new{ok=res.Ok,reason=res.Reason,money=Game1.player.Money,day_gold_spent=coopFarmhand.DayGoldSpentCount});
            }
            case "host_warp": {
                if(!FarmhandHost.IsHost())throw new InvalidOperationException("host_required");
                string loc=Str("location","Farm");
                Game1.warpFarmer(loc,Num("x",54),Num("y",19),false);
                return AgentJson.Encode(new{ok=true,map=Game1.currentLocation.NameOrUniqueName,target=loc});
            }
            case "guest_warp": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                string loc=Str("location","Farm");
                if(Bool("suppress_events",true)&&Game1.getLocationFromName(loc) is {} targetLoc&&targetLoc.TryGetLocationEvents(out _,out var locEvents))
                    foreach(string key in locEvents.Keys)Game1.player.eventsSeen.Add(key.Split('/')[0]);
                Game1.warpFarmer(loc,Num("x",53),Num("y",16),false);
                return AgentJson.Encode(new{ok=true,map=Game1.currentLocation.NameOrUniqueName,target=loc});
            }
            case "host_chat": {
                if(!FarmhandHost.IsHost()||coopHost==null)throw new InvalidOperationException("host_required");
                string targetName=Str("peer_name");
                long pid=string.IsNullOrEmpty(targetName)
                    ?coopHost.Peers.Keys.FirstOrDefault()
                    :coopHost.Peers.Values.FirstOrDefault(p=>p.Name.Equals(targetName,StringComparison.OrdinalIgnoreCase))?.PlayerId??0;
                if(pid==0)throw new InvalidOperationException("no_coop_peer_online");
                string mode=Str("mode","chat"),text=Str("text");
                coopHost.SendChatOrAdvice(pid,mode,text);
                return AgentJson.Encode(new{ok=true,peer=pid,mode,text});
            }
            case "host_sleep": {
                if(!FarmhandHost.IsHost())throw new InvalidOperationException("host_required");
                var house=Utility.getHomeOfFarmer(Game1.player);
                if(Game1.currentLocation!=house) {
                    Game1.warpFarmer(house.NameOrUniqueName,house.GetPlayerBedSpot().X,house.GetPlayerBedSpot().Y,false);
                    return AgentJson.Encode(new{ok=true,stage="warping_home",in_bed=false,time_went=0});
                }
                Game1.player.setTileLocation(house.GetPlayerBedSpot().ToVector2());
                Game1.player.isInBed.Value=true;
                Game1.player.timeWentToBed.Value=Game1.timeOfDay;
                house.answerDialogueAction("Sleep_Yes",Array.Empty<string>());
                return AgentJson.Encode(new{ok=true,stage="sleeping",in_bed=Game1.player.isInBed.Value,time_went=Game1.player.timeWentToBed.Value,menu=Game1.activeClickableMenu?.GetType().Name});
            }
            case "host_wake": {
                if(!FarmhandHost.IsHost())throw new InvalidOperationException("host_required");
                if(Game1.activeClickableMenu is ReadyCheckDialog rcd&&rcd.isCancelable())rcd.cancel();
                Game1.player.isInBed.Value=false;
                Game1.player.timeWentToBed.Value=0;
                return AgentJson.Encode(new{ok=true,in_bed=Game1.player.isInBed.Value,time_went=Game1.player.timeWentToBed.Value});
            }
            case "guest_prepare_bag": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                // Fill bag so only 1 free slot remains, include 1 parsnip food item, and optionally lower stamina.
                var p=Game1.player;
                p.addItemToInventory(ItemRegistry.Create("(O)24",2)); // Parsnip edible food
                while(p.Items.Count(i=>i==null)>1)p.addItemToInventory(ItemRegistry.Create("(O)16",1)); // Wild Horseradish (forageable/depositable)
                if(Bool("low_stamina"))p.Stamina=20;
                if(Bool("empty_can")&&p.Items.OfType<WateringCan>().FirstOrDefault() is {} can)can.WaterLeft=0;
                if(Bool("grant_levelup"))p.gainExperience(Farmer.farmingSkill,120); // Triggers farming level 1 LevelUpMenu overnight!
                if(Bool("warp_to_farm")&&Game1.currentLocation.NameOrUniqueName!="Farm")Game1.warpFarmer("Farm",53,16,false);
                return AgentJson.Encode(new{ok=true,free_slots=p.Items.Count(i=>i==null),stamina=(int)p.Stamina,farming_level=p.FarmingLevel,xp=p.experiencePoints[0]});
            }
            case "guest_warp_farm": {
                if(coopFarmhand==null||!coopFarmhand.IsActiveGuest)throw new InvalidOperationException("guest_required");
                Game1.warpFarmer("Farm",Num("x",53),Num("y",16),false);
                return AgentJson.Encode(new{ok=true,map=Game1.currentLocation.NameOrUniqueName});
            }
            case "apply_appearance": {
                string preset=Str("name",Game1.player.Name);
                if(Bool("set_name",true)&&!string.IsNullOrWhiteSpace(preset))Game1.player.Name=preset;
                CoopAutoSummon.ApplyPartnerAppearance(Game1.player,-1,preset);
                if(root.TryGetProperty("x",out _)&&root.TryGetProperty("y",out _)) {
                    string loc=Str("location","Farm");
                    if(Game1.currentLocation.NameOrUniqueName!=loc)Game1.warpFarmer(loc,Num("x",64),Num("y",16),false);
                    else Game1.player.setTileLocation(new Vector2(Num("x",64),Num("y",16)));
                }
                if(root.TryGetProperty("face",out _))Game1.player.faceDirection(Num("face",2));
                return AgentJson.Encode(new{ok=true,name=Game1.player.Name,is_male=Game1.player.IsMale,hair=Game1.player.hair.Value,hat=Game1.player.hat.Value?.QualifiedItemId});
            }
            case "take_map_screenshot": {
                string appData=Environment.GetEnvironmentVariable("APPDATA")??Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string ssDir=Path.Combine(appData,"StardewValley","Screenshots");
                Directory.CreateDirectory(ssDir);
                string name=Str("name",$"farm-day-{Game1.Date.TotalDays}");
                float scale=root.TryGetProperty("scale",out var sc)&&sc.TryGetDouble(out double sv)?(float)sv:0.5f;
                string? saved=Game1.game1.takeMapScreenshot(scale,name,null);
                string full=string.IsNullOrEmpty(saved)?"":(Path.IsPathRooted(saved)?saved:Path.Combine(ssDir,saved));
                return AgentJson.Encode(new{ok=!string.IsNullOrEmpty(saved),path=full});
            }
            case "start_video":
                if(!Context.IsWorldReady)throw new InvalidOperationException("coop_lab_world_required");
                if(root.TryGetProperty("ffmpeg",out _))throw new InvalidOperationException("ffmpeg_path_must_be_configured");
                return StartLabVideo(Str("path"),Num("fps",30),Str("label",Game1.player.Name));
            case "stop_video":
                return StopLabVideo();
            case "preview_blueprint":
                return PreviewBlueprint(Str("challenge_dir",Settings.CoopChallengeDir),Str("blueprint_path"),Str("out_path"));
            default:
                throw new InvalidOperationException("unknown_coop_lab_action:"+action);
        }
    }

    private static bool IsCoopLabSave() {
        if(Context.IsMainPlayer&&Path.GetFileName(Constants.CurrentSavePath)?.StartsWith("CoopLab_",StringComparison.Ordinal)==true)return true;
        var host=Game1.MasterPlayer;
        return host?.farmName.Value is string farm&&(farm.StartsWith("CoopLab_",StringComparison.Ordinal)||farm=="CoopLab"&&host.Name=="CoopLab");
    }

    private object CoopLabStatus() {
        var role=CoopRoleRouter.Resolve(Context.IsWorldReady,Context.IsMultiplayer,Context.IsSplitScreen,Context.IsMainPlayer,Settings.CoopMode,Settings.CoopFarmhand);
        if(!Context.IsWorldReady) {
            return new {
                world_ready=false,role=role.ToString(),
                menu=Game1.activeClickableMenu?.GetType().Name,
                submenu=TitleMenu.subMenu?.GetType().Name,
                farmhand_slots=(TitleMenu.subMenu as FarmhandMenu)?.MenuSlots.Count??0,
                total_earnings=0,bundles_completed=0,rooms_completed=0,blueprint_pct=0,
                host_job=(string?)null,host_phase="disabled"
            };
        }
        var farm=Game1.getFarm();
        var (bundles,rooms)=CoopHostDirector.CommunityCenterProgress();
        int dryCrops=farm.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.crop is {dead.Value:false}&&!d.readyForHarvest()&&d.state.Value!=HoeDirt.watered);
        int wateredCrops=farm.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.crop is {dead.Value:false}&&d.state.Value==HoeDirt.watered);
        int ripeCrops=farm.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.readyForHarvest());
        int sharedChestItems=farm.objects.Values.OfType<Chest>().Where(c=>c.modData.TryGetValue("stardewagent.together/chest-role",out var r)&&r=="output").Sum(c=>c.GetItemsForPlayer().Where(i=>i!=null).Sum(i=>i!.Stack));
        var animals=farm.getAllFarmAnimals();
        int animalsTotal=animals.Count,animalsPetted=animals.Count(a=>a.wasPet.Value||a.wasAutoPet.Value);
        var machines=farm.objects.Values.Where(o=>o.GetMachineData()!=null).ToArray();
        int machinesTotal=machines.Length,machinesReady=machines.Count(m=>m.readyForHarvest.Value&&m.heldObject.Value!=null),machinesWorking=machines.Count(m=>!m.readyForHarvest.Value&&m.heldObject.Value!=null);
        var gh=Game1.getLocationFromName("Greenhouse");
        int ghDry=gh?.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.crop is {dead.Value:false}&&!d.readyForHarvest()&&d.state.Value!=HoeDirt.watered)??0;
        int ghWatered=gh?.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.crop is {dead.Value:false}&&d.state.Value==HoeDirt.watered)??0;
        int ghRipe=gh?.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.readyForHarvest())??0;
        return new {
            world_ready=true,
            role=role.ToString(),
            farmer=Game1.player.Name,
            day=Game1.Date.TotalDays,
            challenge_day=Game1.Date.TotalDays+1,
            season=Game1.currentSeason,
            day_of_month=Game1.dayOfMonth,
            cabins=coopHost?.CabinCount??0,
            date=Game1.Date.ToString(),
            time=Game1.timeOfDay,
            map=Game1.currentLocation.NameOrUniqueName,
            event_up=Game1.eventUp,
            event_id=Game1.CurrentEvent?.id,
            event_is_festival=Game1.CurrentEvent?.isFestival??false,
            tile=new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y},
            stamina=(int)Game1.player.Stamina,
            health=Game1.player.health,
            max_health=Game1.player.maxHealth,
            money=Game1.player.Money,
            total_earnings=Game1.player.totalMoneyEarned,
            bundles_completed=bundles,rooms_completed=rooms,
            blueprint_pct=coopHostDirector?.BlueprintProgress(farm)??0,
            host_job=coopHostDirector?.Job,host_phase=coopHostDirector?.Phase,
            mine_level=Game1.currentLocation is MineShaft ms?ms.mineLevel:0,
            skull_level=Game1.currentLocation is MineShaft sm&&sm.mineLevel>120?sm.mineLevel-120:0,
            volcano_level=Game1.currentLocation is VolcanoDungeon vd?vd.level.Value:-1,
            fish_caught=Game1.player.fishCaught.Pairs.Sum(p=>p.Value.Length>0?p.Value[0]:0),
            parsnip_seeds=Game1.player.Items.Where(i=>i?.QualifiedItemId=="(O)472").Sum(i=>i!.Stack),
            coffee_count=Game1.player.Items.Where(i=>i?.QualifiedItemId=="(O)395").Sum(i=>i!.Stack),
            stone_and_ore=Game1.player.Items.Where(i=>i?.QualifiedItemId is "(O)390" or "(O)378" or "(O)382").Sum(i=>i!.Stack),
            night_market_open=Utility.IsPassiveFestivalOpen("NightMarket"),
            desert_fest_open=Utility.IsPassiveFestivalOpen("DesertFestival"),
            desert_willy_quest=Game1.player.questLog.Any(q=>q.id.Value==DesertFestival.FISHING_QUEST_ID),
            free_slots=Game1.player.Items.Count(i=>i==null),
            is_in_bed=Game1.player.isInBed.Value,
            time_went_to_bed=Game1.player.timeWentToBed.Value,
            menu=Game1.activeClickableMenu?.GetType().Name,
            online_count=Game1.getOnlineFarmers().Count,
            farm_stats=new{dry=dryCrops,watered=wateredCrops,ripe=ripeCrops,shared_chest_items=sharedChestItems,animals_total=animalsTotal,animals_petted=animalsPetted,machines_total=machinesTotal,machines_ready=machinesReady,machines_working=machinesWorking,gh_dry=ghDry,gh_watered=ghWatered,gh_ripe=ghRipe},
            host_peers=coopHost?.Peers.Values.Select(p=>new{p.PlayerId,p.Name,p.Running,p.Phase,p.Map,p.CurrentJob,p.Stamina,p.FreeSlots,p.BlockedReason,p.LastAckText,perms=p.Permissions.Summary(),chat_count=p.RecentChat.Count,last_chat=p.RecentChat.LastOrDefault(),recent_chat=p.RecentChat.TakeLast(5).ToArray()}).ToArray(),
            guest=coopFarmhand==null?null:new{
                running=coopFarmhand.IsRunning,goal=coopFarmhand.CurrentGoal,perms=coopFarmhand.PermissionSummary(),zones=coopFarmhand.ZoneSummary(),
                progress=coopFarmhand.TodayProgressSummary(),last_error=coopFarmhand.LastActionError,net_sleep_ready=Game1.netReady.GetNumberReady("sleep"),
                active_job=coopFarmhand.ActiveJobKind,
                day_watered=coopFarmhand.DayWateredCount,day_fished=coopFarmhand.DayFishedCount,day_cleared=coopFarmhand.DayClearedCount,
                day_foraged=coopFarmhand.DayForagedCount,
                day_gold_spent=coopFarmhand.DayGoldSpentCount,day_festivals=coopFarmhand.DayFestivalsCount,
                day_bundles=coopFarmhand.DayBundlesCount,day_order_donations=coopFarmhand.DayOrderDonationsCount,
                peer_claims_received=coopFarmhand.PeerClaimPacketsReceived
            }
        };
    }

    private static ModEntry? labVideoOwner;
    private static bool labVideoPatched;
    private static string labVideoHook="none";
    private Process? labVideoProc;

    private void SetupLabVideo() {
        if(!Settings.EnableLab||labVideoPatched)return;
        labVideoOwner=this;
        var h=new Harmony(ModManifest.UniqueID+".lab-video");
        var m=AccessTools.DeclaredMethod(typeof(Game),"EndDraw");
        if(m!=null) {
            h.Patch(m,prefix:new HarmonyMethod(typeof(ModEntry),nameof(OnGameRunnerDrawn)));
            labVideoHook=$"{m.DeclaringType?.Name}.{m.Name}";
        }
        labVideoPatched=true;
    }
    private BlockingCollection<byte[]>? labVideoQueue;
    private ConcurrentQueue<byte[]>? labVideoPool;
    private Task? labVideoWriter;
    private Stopwatch? labVideoWatch;
    private string? labVideoPath,labVideoLabel;
    private int labVideoW,labVideoH,labVideoFps,labVideoFrames;
    private long labVideoStartMs;
    private double labVideoNextTickMs;

    private string StartLabVideo(string path,int fps,string label) {
        if(string.IsNullOrWhiteSpace(path))throw new InvalidOperationException("video_path_required");
        string? ffmpegExe=(Settings.LabFfmpegPath??"").Trim();
        if(ffmpegExe.Length==0) {
            string executable=OperatingSystem.IsWindows()?"ffmpeg.exe":"ffmpeg";
            ffmpegExe=(Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator)
                .Select(dir=>dir.Trim('"')).Where(Path.IsPathFullyQualified)
                .Select(dir=>Path.Combine(dir,executable)).FirstOrDefault(File.Exists);
        }
        if(!File.Exists(ffmpegExe))throw new InvalidOperationException("ffmpeg_not_found: configure LabFfmpegPath or install ffmpeg on PATH");
        ffmpegExe=Path.GetFullPath(ffmpegExe!);
        StopLabVideo();
        var pp=Game1.game1.GraphicsDevice.PresentationParameters;
        int w=pp.BackBufferWidth,h=pp.BackBufferHeight;
        if(w<=0||h<=0)throw new InvalidOperationException("invalid_backbuffer_size");
        fps=Math.Clamp(fps,10,60);
        string? dir=Path.GetDirectoryName(path);
        if(!string.IsNullOrEmpty(dir))Directory.CreateDirectory(dir);
        var psi=new ProcessStartInfo {
            FileName=ffmpegExe,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=false,RedirectStandardError=false
        };
        foreach(var a in new[]{"-y","-hide_banner","-loglevel","error","-f","rawvideo","-pix_fmt","rgba","-s",$"{w}x{h}","-r",fps.ToString(),"-i","pipe:0","-c:v","libx264","-preset","veryfast","-crf","22","-pix_fmt","yuv420p","-movflags","+faststart",Path.GetFullPath(path)})
            psi.ArgumentList.Add(a);
        var proc=Process.Start(psi)??throw new InvalidOperationException("ffmpeg_start_failed");
        var pool=new ConcurrentQueue<byte[]>();
        for(int i=0;i<4;i++)pool.Enqueue(new byte[w*h*4]);
        var queue=new BlockingCollection<byte[]>(4);
        var stdin=proc.StandardInput.BaseStream;
        var writer=Task.Run(()=>{
            try {
                foreach(var buf in queue.GetConsumingEnumerable()) {
                    stdin.Write(buf,0,buf.Length);
                    pool.Enqueue(buf);
                }
            } catch(Exception boundaryError) when(boundaryError is IOException or ObjectDisposedException){BoundaryLog.Failure("Write lab video stream",boundaryError);
            } finally {
                try{stdin.Flush();}catch(Exception boundaryError) when(boundaryError is IOException or ObjectDisposedException){BoundaryLog.Failure("Flush lab video stream",boundaryError);}
                try{stdin.Close();}catch(Exception boundaryError) when(boundaryError is IOException){BoundaryLog.Failure("Close lab video stream",boundaryError);}
            }
        });
        labVideoProc=proc;labVideoQueue=queue;labVideoPool=pool;labVideoWriter=writer;
        labVideoWatch=Stopwatch.StartNew();
        labVideoPath=path;labVideoLabel=label;
        labVideoW=w;labVideoH=h;labVideoFps=fps;labVideoFrames=0;
        labVideoStartMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        labVideoNextTickMs=0;
        return AgentJson.Encode(new{ok=true,path,label,width=w,height=h,fps,hook=labVideoHook,start_unix_ms=labVideoStartMs});
    }

    private static void OnGameRunnerDrawn()=>labVideoOwner?.TickLabVideo();

    private void TickLabVideo() {
        var queue=labVideoQueue;
        var pool=labVideoPool;
        var watch=labVideoWatch;
        if(queue==null||pool==null||watch==null||queue.IsAddingCompleted)return;
        double elapsedMs=watch.Elapsed.TotalMilliseconds;
        if(elapsedMs<labVideoNextTickMs)return;
        double stepMs=1000.0/labVideoFps;
        labVideoNextTickMs=elapsedMs-labVideoNextTickMs>250?elapsedMs+stepMs:labVideoNextTickMs+stepMs;
        var gd=Game1.game1.GraphicsDevice;
        var pp=gd.PresentationParameters;
        if(pp.BackBufferWidth!=labVideoW||pp.BackBufferHeight!=labVideoH)return;
        if(!pool.TryDequeue(out var buf))return;
        try {
            gd.GetBackBufferData(buf);
            if(queue.TryAdd(buf))labVideoFrames++;
            else pool.Enqueue(buf);
        } catch(Exception boundaryError) when(boundaryError is InvalidOperationException or ArgumentException){BoundaryLog.Failure("Capture lab video frame",boundaryError);
            pool.Enqueue(buf);
        }
    }

    private string StopLabVideo() {
        var proc=labVideoProc;
        var queue=labVideoQueue;
        var writer=labVideoWriter;
        string? path=labVideoPath,label=labVideoLabel;
        int w=labVideoW,h=labVideoH,fps=labVideoFps,frames=labVideoFrames;
        long startMs=labVideoStartMs;
        labVideoProc=null;labVideoQueue=null;labVideoPool=null;labVideoWriter=null;labVideoWatch=null;
        labVideoPath=null;labVideoLabel=null;
        if(proc==null)return AgentJson.Encode(new{ok=true,active=false});
        try{queue?.CompleteAdding();}catch(Exception boundaryError) when(boundaryError is InvalidOperationException){BoundaryLog.Failure("Complete lab video queue",boundaryError);}
        try{writer?.Wait(8000);}catch(Exception boundaryError) when(boundaryError is AggregateException){BoundaryLog.Failure("Wait for lab video writer",boundaryError);}
        try{if(!proc.WaitForExit(10000))proc.Kill(true);}catch(Exception boundaryError) when(boundaryError is InvalidOperationException or System.ComponentModel.Win32Exception){BoundaryLog.Failure("Stop lab video encoder",boundaryError);}
        int exitCode=-1;
        try{exitCode=proc.ExitCode;}catch(Exception boundaryError) when(boundaryError is InvalidOperationException or System.ComponentModel.Win32Exception){BoundaryLog.Failure("Read lab video encoder exit code",boundaryError);}
        proc.Dispose();
        queue?.Dispose();
        long stopMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long bytes=!string.IsNullOrEmpty(path)&&File.Exists(path)?new FileInfo(path).Length:0;
        if(!string.IsNullOrEmpty(path)) {
            string metaPath=Path.ChangeExtension(path,".meta.json");
            File.WriteAllText(metaPath,AgentJson.Encode(new{path,label,width=w,height=h,fps,frames,start_unix_ms=startMs,stop_unix_ms=stopMs,bytes,exit_code=exitCode}));
        }
        return AgentJson.Encode(new{ok=exitCode==0&&bytes>0,path,label,width=w,height=h,fps,frames,bytes,exit_code=exitCode});
    }

    private string PreviewBlueprint(string challengeDir,string blueprintPath,string outPath) {
        CoopFarmBlueprint plan;
        if(!string.IsNullOrWhiteSpace(blueprintPath)&&File.Exists(blueprintPath)) {
            using var s=File.OpenRead(blueprintPath);
            plan=JsonSerializer.Deserialize<CoopFarmBlueprint>(s,new JsonSerializerOptions{PropertyNameCaseInsensitive=true,ReadCommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true})??throw new InvalidOperationException("invalid_blueprint");
        } else {
            if(string.IsNullOrWhiteSpace(challengeDir))throw new InvalidOperationException("challenge_dir_required");
            plan=CoopFarmBlueprint.Load(challengeDir);
        }
        var farm=Game1.getFarm();
        Game1.currentSeason="summer";Game1.dayOfMonth=15;Game1.setGraphicsForSeason();
        farm.greenhouseUnlocked.Value=true;Game1.player.mailReceived.Add("ccPantry");
        // Clean full-farm reset (keep Farmhouse, Greenhouse, Shipping Bin, Pet Bowl, starter Cabin #1)
        var keepIds=new HashSet<string>{"Farmhouse","Greenhouse","Shipping Bin","Pet Bowl"};
        farm.buildings.RemoveWhere(b=>!keepIds.Contains(b.buildingType.Value)&&!(b.buildingType.Value=="Cabin"&&b.tileX.Value==50&&b.tileY.Value==11));
        farm.objects.Clear();
        farm.terrainFeatures.Clear();
        farm.resourceClumps.Clear();
        farm.animals.Clear();

        void ClearRect(int x0,int y0,int w,int h) {
            for(int y=y0;y<y0+h;y++)for(int x=x0;x<x0+w;x++) {
                var v=new Vector2(x,y);
                farm.objects.Remove(v);farm.terrainFeatures.Remove(v);
            }
        }
        var types=DataLoader.Buildings(Game1.content);
        var finalBuildings=new Dictionary<(int,int),CoopBuildingPlan>();
        foreach(var b in plan.Buildings)finalBuildings[(b.X,b.Y)]=b;
        foreach(var b in finalBuildings.Values) {
            if(!types.TryGetValue(b.Id,out var data))continue;
            ClearRect(b.X,b.Y,data.Size.X,data.Size.Y);
            farm.buildings.RemoveWhere(ex=>ex.tileX.Value==b.X&&ex.tileY.Value==b.Y);
            var built=Building.CreateInstanceFromId(b.Id,new Vector2(b.X,b.Y));
            if(built==null)continue;
            built.daysOfConstructionLeft.Value=0;
            farm.buildings.Add(built);built.load();
        }
        string[] summerSeeds={"479","481","593","480","453","431"};
        foreach(var z in plan.CropZones.Select((zone,i)=>(zone,i))) {
            string seed=summerSeeds[z.i%summerSeeds.Length];
            foreach(var t in z.zone.Tiles()) {
                var v=new Vector2(t.X,t.Y);
                var crop=new Crop(seed,t.X,t.Y,farm);
                crop.growCompletely();
                farm.terrainFeatures[v]=new HoeDirt(1,farm){crop=crop};
            }
        }
        if(plan.SharedChest is {} sc) {
            var v=new Vector2(sc.X,sc.Y);farm.objects.Remove(v);farm.terrainFeatures.Remove(v);
            farm.objects[v]=new Chest(true){TileLocation=v};
        }
        var floorIds=new HashSet<string>{"(O)328","(O)329","(O)331","(O)333","(O)401","(O)405","(O)407","(O)409","(O)411","(O)415","(O)840","(O)841"};
        foreach(var f in plan.Facilities) {
            var v=new Vector2(f.X,f.Y);
            if(f.Item!="(O)621"&&f.Item!="(O)645"){farm.objects.Remove(v);farm.terrainFeatures.Remove(v);}
            else {farm.objects.Remove(v);if(farm.terrainFeatures.TryGetValue(v,out var tf)&&tf is HoeDirt hd)hd.crop=null;}
            if(f.Item is "(O)309" or "(O)310" or "(O)311") {
                string tid=f.Item=="(O)309"?"1":f.Item=="(O)310"?"2":"3";
                farm.terrainFeatures[v]=new Tree(tid,5);
            } else if(f.Item is "(O)453" or "(O)593" or "(O)431") {
                var crop=new Crop(f.Item.Replace("(O)",""),f.X,f.Y,farm);crop.growCompletely();
                farm.terrainFeatures[v]=new HoeDirt(1,farm){crop=crop};
            } else if(f.Item=="(O)297") {
                farm.terrainFeatures[v]=new Grass(Grass.springGrass,4);
            } else if(f.Item is "(O)322" or "(O)323" or "(O)324" or "(O)298") {
                farm.objects[v]=new Fence(v,f.Item.Replace("(O)",""),false);
            } else if(f.Item=="(BC)130") {
                farm.objects[v]=new Chest(true){TileLocation=v};
            } else if(ItemRegistry.Create(f.Item) is StardewValley.Object obj) {
                if(floorIds.Contains(f.Item))obj.placementAction(farm,f.X*64+32,f.Y*64+32,Game1.player);
                else {obj.TileLocation=v;farm.objects[v]=obj;}
            }
        }
        foreach(var ft in plan.FruitTrees) {
            var v=new Vector2(ft.X,ft.Y);
            farm.objects.Remove(v);farm.terrainFeatures.Remove(v);
            string tid=ft.Item.Replace("(O)","");
            farm.terrainFeatures[v]=new FruitTree(tid,4);
        }
        // Scatter animals inside the pasture near Barn/Coop
        var barn=farm.buildings.FirstOrDefault(b=>b.buildingType.Value.Contains("Barn")||b.buildingType.Value.Contains("Coop"));
        int px=barn!=null?Math.Max(8,barn.tileX.Value-4):10;
        int py=barn!=null?barn.tileY.Value+5:29;
        long aid=-777001;
        int aidx=0;
        foreach(var a in plan.Animals) {
            for(int k=0;k<a.Count;k++) {
                int ax=px+(aidx%5)*3,ay=py+(aidx/5)*3;aidx++;
                var animal=new FarmAnimal(a.Type,aid--,Game1.player.UniqueMultiplayerID){Position=new Vector2(ax,ay)*64};
                animal.age.Value=20;animal.currentLocation=farm;
                farm.animals[animal.myID.Value]=animal;
            }
        }
        string target=string.IsNullOrWhiteSpace(outPath)?Path.Combine(challengeDir,"preview-finished-farm-real"):outPath;
        if(target.EndsWith(".png",StringComparison.OrdinalIgnoreCase))target=target[..^4];
        string? d=Path.GetDirectoryName(target);if(!string.IsNullOrEmpty(d))Directory.CreateDirectory(d);
        var game=Game1.game1;var prev=game.instanceGameLocation;
        string? saved;
        try{game.instanceGameLocation=farm;saved=game.takeMapScreenshot(0.5f,target,null);}
        finally{game.instanceGameLocation=prev;}
        return AgentJson.Encode(new{ok=!string.IsNullOrEmpty(saved),path=saved??(target+".png"),buildings=farm.buildings.Count,animals=farm.animals.Count()});
    }
}

internal sealed partial class FarmhandCompanion {
    internal void DrawOverlaySnapshot(SpriteBatch b)=>DrawCoopOverlay(b);
    internal int DayForagedCount=>dayForaged;
    internal int DayBundlesCount=>dayBundles;
    internal int DayOrderDonationsCount=>dayOrderDonations;
    internal int PeerClaimPacketsReceived=>peerClaimPacketsReceived;
    private int peerClaimPacketsReceived;
    internal (bool Ok,string Reason) TryLabProcure(string shop,string item,int count,int maxUnitPrice) {
        var args=JsonSerializer.SerializeToElement(new{shop,item,count,max_unit_price=maxUnitPrice});
        var check=CoopToolCatalog.ValidateCall("coop.procure",args,perms);
        if(!check.Ok)return (false,check.Error);
        int estCost=Math.Clamp(count,1,20)*Math.Clamp(maxUnitPrice,1,2000);
        var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,estCost,Game1.player.Money,Game1.player.useSeparateWallets);
        if(!eval.Ok)return (false,eval.Reason);
        if(!running||!OwnsGuest()||executor.Busy)return (false,"guest_not_ready_or_busy");
        Dispatch(ProcurementJob(Map(),args));
        return executor.Busy?(true,"dispatched"):(false,lastActionError.Length>0?lastActionError:"dispatch_failed");
    }
}

public sealed partial class Config {
    public string LabFfmpegPath {get;set;}="";
}

internal sealed partial class CoopHostMenu {
    internal void ShowPage(string name) {
        page=name switch {"permissions"=>Page.Permissions,"chat"=>Page.Chat,_=>Page.Overview};
        Rebuild();
    }
}

internal sealed partial class FarmhandHost {
    internal void DrawHudSnapshot(SpriteBatch b)=>DrawHostHud(b);
}
