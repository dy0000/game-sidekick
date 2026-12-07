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
    private bool UnlockCommunityCenter() {
        var mail=Player.mailReceived;
        if(mail.Contains("JojaMember")||mail.Contains("canReadJunimoText"))return false;
        if((Game1.mailbox.Contains("wizardJunimoNote")||Game1.mailbox.Contains("wizardInvitation"))&&Start("wizard_mail","player.read_mail",new{}))return true;
        if((mail.Contains("wizardJunimoNote")||mail.Contains("wizardInvitation"))&&Time is >=600 and <2200&&Travel("WizardHouse"))return true;
        if(mail.Contains("ccDoorUnlock")&&!Player.hasOrWillReceiveMail("wizardJunimoNote")&&!Player.hasOrWillReceiveMail("wizardInvitation"))
            return Game1.currentLocation is CommunityCenter cc?Approach(NoteTile(cc,CommunityCenter.AREA_CraftsRoom),"junimo_note","player.interact",-1):Travel("CommunityCenter");
        if(!mail.Contains("ccDoorUnlock")&&Season=="spring"&&Game1.dayOfMonth>=5&&!Game1.isRaining&&Time is >=800 and <1300&&!Utility.isFestivalDay())
            return Travel(Map=="BusStop"?"Town":"BusStop");
        return false;
    }

    internal readonly record struct BundleNeed(int Area,int Bundle,string Item,int Count,int Quality,int SlotsLeft) {
        internal bool Matches(SObject item)=>!item.questItem.Value&&item.Quality>=Quality&&
            CoopFarmBlueprint.MatchesBundle(Item,item.QualifiedItemId,item.Category);
    }

    internal static IEnumerable<BundleNeed> MissingBundleRequirements() {
        if(Player.mailReceived.Contains("JojaMember")||Game1.getLocationFromName("CommunityCenter") is not CommunityCenter cc)yield break;
        foreach(var row in Game1.netWorldState.Value.BundleData) {
            var key=row.Key.Split('/');int area=CommunityCenter.getAreaNumberFromName(key[0]);
            if(area is <0 or >5||!int.TryParse(key[^1],out int bundle)||!cc.bundles.TryGetValue(bundle,out var donated))continue;
            var fields=row.Value.Split('/');if(fields.Length<3)continue;
            var tokens=fields[2].Split(' ',StringSplitOptions.RemoveEmptyEntries);
            int slots=fields.Length>4&&int.TryParse(fields[4],out int required)?required:tokens.Length/3;
            int slotsLeft=slots-donated.Count(done=>done);
            if(slotsLeft<=0)continue;
            for(int i=0;i<tokens.Length/3;i++) {
                if(i>=donated.Length||donated[i]||!int.TryParse(tokens[3*i+1],out int count)||!int.TryParse(tokens[3*i+2],out int quality))continue;
                yield return new(area,bundle,tokens[3*i],count,quality,slotsLeft);
            }
        }
    }

    internal static bool CanSpare(SObject item,int count,BundleNeed[] missing)=>!item.questItem.Value&&
        !(IsBirthdayDish(item)&&BirthdayMealsReserved())&&
        missing.Where(need=>need.Area!=CommunityCenter.AREA_Vault&&need.Matches(item))
            .All(need=>Player.Items.OfType<SObject>().Where(need.Matches).Sum(o=>o.Stack)-count>=need.Count);

    private bool Donate(Farm farm,BundleNeed[] missing,out int goldCost,bool execute=true,bool allowSpending=true) {
        goldCost=0;
        if(!Player.mailReceived.Contains("canReadJunimoText")||GameLocation.AreStoresClosedForFestival()||
            Game1.getLocationFromName("CommunityCenter") is not CommunityCenter cc)return false;
        var bag=Player.Items.OfType<SObject>().ToArray();
        var open=missing.Where(n=>Ready("bundle:"+n.Bundle)&&cc.shouldNoteAppearInArea(n.Area))
            .Select(n=>(Need:n,Shortage:n.Area==CommunityCenter.AREA_Vault?0:n.Count-bag.Where(n.Matches).Sum(o=>o.Stack))).ToArray();
        bool atCenter=Game1.currentLocation==cc;
        if(!atCenter&&PullBundleBatch())return true;
        foreach(var (need,shortage) in open) {
            int bundle=need.Bundle;
            if(need.Area==CommunityCenter.AREA_Vault) {
                int keepGold=Math.Max(config.CoopUseModel?0:5000,SeasonSeedReserve);
                if(allowSpending&&!StrictStrawberryLock&&Player.Money>=need.Count+keepGold&&
                    Start("bundle:"+bundle,"player.bundle",new{bundle,budget=need.Count,keep_gold=keepGold},execute)) {
                    goldCost=need.Count;return true;
                }
                continue;
            }
            if(shortage<=0&&Start("bundle:"+bundle,"player.bundle",new{bundle,budget=0},execute))return true;
        }
        return atCenter&&PullBundleBatch();

        bool PullBundleBatch() {
            var slotsByBundle=open.GroupBy(n=>n.Need.Bundle).ToDictionary(g=>g.Key,g=>g.First().Need.SlotsLeft-g.Count(n=>n.Shortage<=0));
            var needed=open.Where(n=>n.Shortage>0&&slotsByBundle[n.Need.Bundle]>0).OrderByDescending(n=>n.Need.Quality).ToArray();
            if(needed.Length==0)return false;
            IEnumerable<(SObject Item,int Count)> Select(IInventory items) {
                var batch=new Dictionary<SObject,int>();
                var slotsLeft=new Dictionary<int,int>(slotsByBundle);
                foreach(var (need,shortage) in needed) {
                    if(slotsLeft[need.Bundle]<=0)continue;
                    int left=shortage;
                    foreach(var item in items.OfType<SObject>().Where(need.Matches).OrderByDescending(o=>o.Stack).ThenBy(o=>o.Quality)) {
                        int picked=batch.GetValueOrDefault(item);
                        int count=Math.Min(left,Math.Min(item.Stack,ReceiveRoom(item,0))-picked);
                        if(count<=0)continue;
                        batch[item]=picked+count;
                        left-=count;
                        if(left==0)break;
                    }
                    if(left==0)slotsLeft[need.Bundle]--;
                }
                return batch.Select(pair=>(pair.Key,pair.Value));
            }
            return OutputChests(farm,includeFallback:true).OrderByDescending(shared=>Select(shared.Chest.GetItemsForPlayer()).Count())
                .Any(shared=>PullSharedChest(farm,shared,Select,execute));
        }
    }
}
