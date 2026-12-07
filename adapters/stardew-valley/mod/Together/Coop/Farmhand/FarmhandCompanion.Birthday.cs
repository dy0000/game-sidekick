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
    private void ResetBirthday() {
        birthdayPartyDoneDay=-1;birthdayHonoree=birthdayGiftName=null;birthdayChest=null;
        birthdayServed=false;birthdayEndsAt=default;
    }

    private void EndBirthday() {birthdayPartyDoneDay=Game1.Date.TotalDays;birthdayHonoree=null;}

    private static int BirthdayDishSlot()=>Enumerable.Range(0,Game1.player.Items.Count)
        .FirstOrDefault(i=>CoopHostDirector.IsBirthdayDish(Game1.player.Items[i]),-1);

    private void TickBirthday(Farmer host,string map) {
        if(birthdayEndsAt!=default) {
            if(DateTime.UtcNow>=birthdayEndsAt)EndBirthday();
            return;
        }
        if(Game1.currentLocation is MineShaft) {Dispatch(new("mine_leave",map,Destination:MineLeaveTarget(),Mode:"birthday"));return;}
        if(Game1.currentLocation is VolcanoDungeon) {Dispatch(new("volcano_leave",map,Destination:"IslandNorth",Mode:"birthday"));return;}
        if(map is not ("Farm" or "FarmHouse")) {Dispatch(new("travel",map,Destination:"Farm",Mode:"birthday"));return;}
        var farmer=Game1.player;
        int slot=BirthdayDishSlot();
        bool wantsGift=farmer.Name!=birthdayHonoree&&birthdayGiftName==null;
        if(map=="Farm"&&birthdayChest is {} chest&&BeginBirthdayStorage(chest,wantsGift,slot<0))return;
        if(host.currentLocation is not {NameOrUniqueName:"FarmHouse"} hostRoom||!CoopHostDirector.BirthdayInteriorTile(hostRoom,host.TilePoint))return;
        if(map=="Farm") {Dispatch(new("travel",map,Destination:"FarmHouse",Mode:"birthday"));return;}
        if(!CoopHostDirector.AtBirthdayTable(farmer,host)) {
            var room=Game1.currentLocation;
            var anchor=host.TilePoint;
            bool left=CoopHostDirector.BirthdaySisters(Game1.getFarm()).FirstOrDefault()==farmer.UniqueMultiplayerID;
            var seating=from dx in Enumerable.Range(-3,7) from dy in Enumerable.Range(-3,7)
                        where Math.Abs(dx)+Math.Abs(dy) is >=1 and <=3
                        let p=new Point(anchor.X+dx,anchor.Y+dy)
                        let move=new Job("birthday_seat",map,p,Mode:"birthday")
                        where Available(move)&&CoopHostDirector.BirthdayInteriorTile(room,p)&&!room.farmers.Any(f=>f.TilePoint==p)
                        orderby (left?dx<0:dx>0)?0:1,Distance(p)
                        select move;
            if(seating.FirstOrDefault(m=>PlayerExecutor.Passable(room,m.Tile)&&PlayerExecutor.PreviewPath(room,m.Tile)?.Count>0) is {} seat)
                Dispatch(seat);
            return;
        }
        if(!birthdayServed)return;
        if(slot>=0)Dispatch(new("birthday_eat",map,Slot:slot,Mode:"birthday",Item:birthdayHonoree!,Target:farmer.Items[slot].DisplayName));
        else FinishBirthdayMeal(birthdayHonoree!,null);
    }

    // Guest meals update guest memories and send a directed response to the host.
    private void FinishBirthdayMeal(string honoree,string? eaten) {
        birthdayEndsAt=DateTime.UtcNow.AddSeconds(14);
        string fact=CoopToolStorage.BirthdayFact(honoree,Game1.player.Name,eaten,birthdayGiftName);
        if(config.CoopUseModel) {
            NoteFind(fact,"生日聚餐",share:false,milestone:true);
            nextSpeech=default;
            if(chatReply==null)RespondToHost(fact);
            else NoteFind(fact,"生日聚餐",share:true,milestone:true);
        } else SayToHost(CoopToolStorage.BirthdayToast(honoree,Game1.player.Name,eaten,birthdayGiftName),terminal:true);
    }
}
