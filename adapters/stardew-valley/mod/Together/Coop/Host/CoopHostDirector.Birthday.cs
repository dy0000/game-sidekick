using System.Text.Encodings.Web;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.GameData.Buildings;
using StardewValley.GameData.Crops;
using StardewValley.GameData.Machines;
using StardewValley.Internal;
using StardewValley.Inventories;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject=StardewValley.Object;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal sealed partial class CoopHostDirector {
    internal static Farmer? BirthdayHonoree(Farm farm)=>Game1.year!=1?null:(Season,Game1.dayOfMonth) switch {
        ("summer",7)=>Game1.MasterPlayer,("fall",12)=>CabinOwner(farm,0),("winter",18)=>CabinOwner(farm,1),_=>null
    };

    private static string? BirthdayToday(Farm farm)=>BirthdayHonoree(farm) is {} honoree?$"今天是{honoree.Name}的生日！":null;

    internal static IEnumerable<long> BirthdaySisters(Farm farm) {
        for(int slot=0;slot<2;slot++)
            if(CabinOwner(farm,slot) is {} owner&&Game1.GetPlayer(owner.UniqueMultiplayerID,onlyOnline:true)!=null)
                yield return owner.UniqueMultiplayerID;
    }

    internal static bool IsBirthdayDish(Item? item)=>item is SObject {Category:-7,Edibility:>0,questItem.Value:false};
    internal static bool BirthdayMealsReserved()=>Time<BirthdayHardEnd&&BirthdayHonoree(Game1.getFarm())!=null;
    internal static bool BirthdayInteriorTile(GameLocation location,Point tile)=>
        location.warps.All(w=>Distance(tile,new(w.X,w.Y))>=3);
    internal static bool AtBirthdayTable(Farmer guest,Farmer anchor)=>guest.currentLocation is {NameOrUniqueName:"FarmHouse"} room&&
        BirthdayInteriorTile(room,guest.TilePoint)&&Distance(guest.TilePoint,anchor.TilePoint) is >=1 and <=3;

    private bool PrepareBirthdayMeal(Farm farm,Farmer honoree) {
        int guests=BirthdaySisters(farm).Count();
        int needed=guests+1-birthdayDishesPrepared;
        if(needed<=0)return Time>=1200&&ShareBirthdayMeal(farm,honoree,guests);
        bool lunch=Time>=1200;
        if(!lunch&&Map!="FarmHouse")return false;
        int spendable=Player.Money-SeasonSeedReserve;
        if(Game1.currentLocation is MineShaft&&(Player.HouseUpgradeLevel>=1||spendable>=220*needed))
            return Start("birthday:mine_leave","player.mine_access",new{mode="leave"});
        if(Player.HouseUpgradeLevel>=1&&CookBirthdayMeal(farm,needed,lunch))return true;
        if(!lunch)return false;
        var (id,price)=spendable>=600*needed?("(O)206",600):("(O)196",220);
        if(spendable<price*needed||!Ready("birthday:buy"))return false;
        if(ReceiveRoom(ItemRegistry.Create(id),0)<needed)return StashClutter(farm,minFree:1);
        return Procure("Saloon","Saloon",id,needed,price,keepGold:SeasonSeedReserve,key:"birthday:buy");
    }

    private bool CookBirthdayMeal(Farm farm,int needed,bool useShared) {
        var stock=useShared?OutputChests(farm,includeFallback:true).ToArray():Array.Empty<(Point Tile,Chest Chest)>();
        var stored=stock.SelectMany(c=>c.Chest.GetItemsForPlayer().OfType<SObject>()).ToArray();
        var ingredients=Player.Items.OfType<SObject>().Reverse().Concat(stored)
            .Where(i=>!i.questItem.Value&&!IsBirthdayDish(i)).ToArray();
        foreach(string name in Player.cookingRecipes.Keys.Where(name=>Ready("birthday:cook:"+name))) {
            var recipe=new CraftingRecipe(name,true);
            var dish=recipe.createItem();
            if(!IsBirthdayDish(dish))continue;
            int batches=(needed+dish.Stack-1)/dish.Stack;
            var used=new Dictionary<Item,int>();
            foreach(var (ingredient,units) in recipe.recipeList) {
                int left=units*batches;
                foreach(var item in ingredients.Where(i=>CraftingRecipe.ItemMatchesForCrafting(i,ingredient))) {
                    int take=Math.Min(left,item.Stack-used.GetValueOrDefault(item));
                    if(take>0){used[item]=used.GetValueOrDefault(item)+take;left-=take;}
                    if(left==0)break;
                }
                if(left>0)break;
            }
            if(used.Values.Sum()!=recipe.recipeList.Values.Sum()*batches)continue;
            var pulls=stored.Where(used.ContainsKey).ToArray();
            var capacity=new CapacityAdapter(Player,pulls.Append(dish));
            var ops=pulls.Select(i=>capacity.Put(i,used[i])).Concat(used.Select(p=>capacity.Take(p.Key,p.Value)))
                .Append(capacity.Put(dish,dish.Stack*batches)).ToArray();
            if(!CapacityPlan.Simulate(capacity.Snapshot,ops).Feasible)continue;
            if(pulls.Length==0)return Start("birthday:cook:"+name,"player.cook",new{recipe=name,count=batches});
            foreach(var shared in stock)
                if(PullSharedChest(farm,shared,items=>items.OfType<SObject>().Where(used.ContainsKey).Select(i=>(i,used[i]))))return true;
        }
        return false;
    }

    private bool ShareBirthdayMeal(Farm farm,Farmer honoree,int guests) {
        int dishes=guests-birthdayDishesShared;
        var carried=Player.Items.Where(IsBirthdayDish).ToArray();
        int mealCount=carried.Sum(i=>i.Stack),required=Math.Max(0,dishes)+1;
        if(mealCount<required)return false;
        bool wantsGift=honoree.UniqueMultiplayerID!=Player.UniqueMultiplayerID&&birthdayGiftName==null;
        int giftSlot=wantsGift?CoopToolStorage.BirthdayGiftSlot(Player):-1;
        bool extraDish=wantsGift&&giftSlot<0&&mealCount>required;
        var gift=extraDish?carried[0]:giftSlot>=0?Player.Items[giftSlot]:null;
        if(dishes<=0&&gift==null)return false;
        var chests=OutputChests(farm).Where(e=>birthdayChest==null||e.Tile==birthdayChest)
            .OrderByDescending(e=>CoopToolStorage.FreeSlots(e.Chest)>=Math.Max(0,dishes)+guests+(gift!=null?1:0));
        foreach(var (tile,chest) in chests) {
            if(dishes>0&&!carried.Any(i=>CoopToolStorage.FitsBirthdayItem(chest,i))||
                dishes<=0&&(gift==null||!CoopToolStorage.FitsBirthdayItem(chest,gift)))continue;
            if(TransferFarmChest(farm,tile,chest,"birthday_share",(box,farmer)=>{
                if(Time>=BirthdayArrivalCutoff)return;
                int remaining=dishes;
                for(int slot=0;slot<farmer.Items.Count&&remaining>0;slot++) {
                    if(!IsBirthdayDish(farmer.Items[slot]))continue;
                    int moved=CoopToolStorage.PutBirthdayItems(box,farmer,slot,remaining);
                    remaining-=moved;birthdayDishesShared+=moved;
                    if(moved>0)birthdayChest=tile;
                }
                int giftIndex=extraDish?Slot(IsBirthdayDish):giftSlot;
                if(remaining<=0&&giftIndex>=0&&farmer.Items[giftIndex] is {} present&&
                    (extraDish||ReferenceEquals(present,gift))) {
                    string name=present.DisplayName;
                    if(CoopToolStorage.PutBirthdayItems(box,farmer,giftIndex,1)==1) {
                        birthdayChest=tile;birthdayGiftName=name;
                    }
                }
            }))return true;
        }
        return false;
    }

    private bool TickBirthdayDinner(Farm farm,Farmer honoree) {
        var now=DateTime.UtcNow;
        if(Time>=BirthdayDinnerEnd||birthdayEndsAt!=default&&now>=birthdayEndsAt) {
            birthdayPartyDoneDay=Day;return false;
        }
        if(birthdayGuests==null) {
            if(Time>=BirthdayArrivalCutoff) {
                birthdayPartyDoneDay=Day;
                monitor.Log($"Birthday dinner for {honoree.Name} missed the invitation window.",LogLevel.Info);
                return false;
            }
            if(Game1.currentLocation is MineShaft) {Start("birthday:mine_leave","player.mine_access",new{mode="leave"});return true;}
            if(Game1.currentLocation is VolcanoDungeon) {Start("birthday:volcano_leave","player.volcano_step",new{mode="retreat"});return true;}
            var guests=BirthdaySisters(farm).ToArray();
            if(birthdayDishesPrepared<guests.Length+1||BirthdayDishCount()<Math.Max(0,guests.Length-birthdayDishesShared)+1) {
                birthdayPartyDoneDay=Day;
                monitor.Log($"Birthday dinner for {honoree.Name} skipped: not enough prepared dishes.",LogLevel.Info);
                return false;
            }
            if(ShareBirthdayMeal(farm,honoree,guests.Length))return true;
            if(birthdayDishesShared<guests.Length) {SharedChest(farm);return true;}
            birthdayGuests=guests;
            var chest=birthdayChest is {} tile?new[]{new CoopChestRef("Farm",tile.X,tile.Y)}:null;
            foreach(long guest in guests)host.SendOrder(guest,"birthday_party",honoree.Name,chests:chest);
            string invite=honoree.UniqueMultiplayerID==Player.UniqueMultiplayerID
                ?"我把生日晚饭准备好了，叫大家来农舍一起吃晚饭庆祝我的生日。"
                :$"我把给{honoree.Name}过生日的晚饭准备好了，叫大家来农舍一起吃饭。";
            if(config.CoopUseModel){nextBanter=default;ShareHighlight(invite);}
            else PublishHostSpeech($"大家，来农舍吃晚饭啦！今天给{honoree.Name}过生日。");
        }
        if(birthdayEndsAt!=default)return true;
        if(Map!="FarmHouse") {
            if(Time<BirthdayArrivalCutoff)Start("birthday:enter","player.travel",new{location="FarmHouse"});
            return true;
        }
        var room=Game1.currentLocation;
        if(birthdayWaitUntil==default) {
            var here=Player.TilePoint;
            if(!BirthdayInteriorTile(room,here)) {
                if(Time<BirthdayArrivalCutoff) {
                    var stand=Enumerable.Range(-5,11).SelectMany(dx=>Enumerable.Range(-5,11).Select(dy=>new Point(here.X+dx,here.Y+dy)))
                        .Where(p=>BirthdayInteriorTile(room,p)).OrderBy(p=>Distance(p,here))
                        .FirstOrDefault(p=>PlayerExecutor.Passable(room,p)&&PlayerExecutor.PreviewPath(room,p)?.Count>0);
                    if(stand!=default)Start("birthday:seat","player.move",new{x=stand.X,y=stand.Y});
                }
                return true;
            }
            birthdayWaitUntil=now.AddSeconds(75);
        }
        if(Time<2000&&now<birthdayWaitUntil&&birthdayGuests.Any(id=>Game1.GetPlayer(id,onlyOnline:true) is {} guest&&!AtBirthdayTable(guest,Player)))return true;
        int slot=Slot(IsBirthdayDish);
        if(slot>=0) {
            birthdayDishName=Player.Items[slot].DisplayName;
            Start("birthday:eat","player.eat",new{slot});
        }
        foreach(long guest in birthdayGuests)host.SendOrder(guest,"birthday_serve");
        if(!executor.Busy&&birthdayEndsAt==default)FinishBirthdayMeal(honoree.Name,null);
        return true;
    }

    // Host meals record a milestone and publish a toast or queue banter.
    private void FinishBirthdayMeal(string honoree,string? eaten) {
        birthdayEndsAt=DateTime.UtcNow.AddSeconds(14);
        string fact=CoopToolStorage.BirthdayFact(honoree,Player.Name,eaten,birthdayGiftName);
        Milestone($"birthday-dinner:{Day}",fact,share:false);
        if(config.CoopUseModel){nextBanter=default;ShareHighlight(fact);}
        else PublishHostSpeech(CoopToolStorage.BirthdayToast(honoree,Player.Name,eaten,birthdayGiftName));
    }

    private static int BirthdayDishCount()=>Player.Items.Where(IsBirthdayDish).Sum(i=>i.Stack);
}
