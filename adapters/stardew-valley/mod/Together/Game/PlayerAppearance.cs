using System.Reflection;
using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;
namespace Together;
public sealed partial class PlayerExecutor {
    private JsonElement appearanceArgs;
    private CharacterCustomization? appearanceMenu;
    private DyeMenu? dyeMenu;
    private int[] dyeSlots=Array.Empty<int>();
    private Dictionary<string,int> dyeBefore=new();
    private static object AppearanceState()=>new{hair=Game1.player.hair.Value,skin=Game1.player.skin.Value,accessory=Game1.player.accessory.Value,hair_color=Game1.player.hairstyleColor.Value,eye_color=Game1.player.newEyeColor.Value,shirt_color=Game1.player.shirtItem.Value?.clothesColor.Value,pants_color=Game1.player.pantsItem.Value?.clothesColor.Value};
    internal static object ReadAppearance()=>new{state=AppearanceState(),menu=(Game1.activeClickableMenu as CharacterCustomization)?.source.ToString(),hairstyles=Farmer.GetAllHairstyleIndices(),arrows=(Game1.activeClickableMenu as CharacterCustomization)?.rightSelectionButtons.Select(b=>b.name),dye_pots=Game1.activeClickableMenu is DyeMenu m?m.dyePots.Select((p,i)=>new{index=i,item=AgentToolRegistry.ItemInfo(p.item)}):null};
    private static int[] AppearanceHsv(JsonElement args,string key) {
        if(!args.TryGetProperty(key,out var e)||e.ValueKind!=JsonValueKind.Array)throw new InvalidOperationException("appearance_hsv_array_required:"+key);
        var values=e.EnumerateArray().Select(v=>v.TryGetInt32(out int i)?i:-1).ToArray();
        if(values.Length!=3||values.Any(v=>v<0||v>100))throw new InvalidOperationException("appearance_hsv_percent_range:"+key);return values;
    }
    private static void ValidateAppearanceArgs(JsonElement args,bool dyeOnly) {
        foreach(var prop in args.EnumerateObject()) {
            if(prop.Name.EndsWith("_color",StringComparison.Ordinal)) {
                if(prop.Name is not ("hair_color" or "eye_color" or "shirt_color" or "pants_color"))throw new InvalidOperationException("unknown_appearance_color");
                if(dyeOnly&&prop.Name is not ("shirt_color" or "pants_color"))throw new InvalidOperationException("dye_only_changes_clothing");AppearanceHsv(args,prop.Name);
            }
        }
        if(args.TryGetProperty("hair",out _)&&!Farmer.GetAllHairstyleIndices().Contains(AgentToolRegistry.Number(args,"hair",-1)))throw new InvalidOperationException("observed_hairstyle_required");
        if(args.TryGetProperty("skin",out _)&&AgentToolRegistry.Number(args,"skin",-1) is <0 or >23)throw new InvalidOperationException("skin_outside_native_range");
        if(args.TryGetProperty("accessory",out _)&&AgentToolRegistry.Number(args,"accessory",-2) is < -1 or >29)throw new InvalidOperationException("accessory_outside_native_range");
        if(dyeOnly&&(args.TryGetProperty("hair",out _)||args.TryGetProperty("skin",out _)||args.TryGetProperty("accessory",out _)))throw new InvalidOperationException("dye_only_changes_clothing");
        if(dyeOnly&&!args.TryGetProperty("shirt_color",out _)&&!args.TryGetProperty("pants_color",out _))throw new InvalidOperationException("explicit_clothing_color_required");
    }
    private void StartAppearance(JsonElement args) {
        appearanceMenu=Game1.activeClickableMenu as CharacterCustomization??throw new InvalidOperationException("native_customization_menu_required");
        if(appearanceMenu.source is not (CharacterCustomization.Source.Wizard or CharacterCustomization.Source.DyePots))throw new InvalidOperationException("supported_native_customization_source_required");
        bool dye=appearanceMenu.source==CharacterCustomization.Source.DyePots;ValidateAppearanceArgs(args,dye);ValidateAppearanceControls(appearanceMenu,args);appearanceArgs=args.Clone();Current!.phase="appearance_edit";
    }
    private static void ValidateAppearanceControls(CharacterCustomization m,JsonElement args) {
        foreach(var pair in new[]{("hair","Hair"),("skin","Skin"),("accessory","Acc")})if(args.TryGetProperty(pair.Item1,out _)&&!m.rightSelectionButtons.Any(b=>b.name==pair.Item2))throw new InvalidOperationException("appearance_control_unavailable:"+pair.Item1);
        foreach(string key in new[]{"hair_color","eye_color","shirt_color","pants_color"})if(args.TryGetProperty(key,out _)) {
            bool dye=m.source==CharacterCustomization.Source.DyePots;
            if(key=="hair_color"&&(dye||m.hairColorPicker==null)||key=="eye_color"&&(dye||m.eyeColorPicker==null)||key=="shirt_color"&&(!dye||!Game1.player.CanDyeShirt())||key=="pants_color"&&(!Game1.player.CanDyePants()||m.pantsColorPicker==null))throw new InvalidOperationException("appearance_color_control_unavailable:"+key);
        }
    }
    private void TickAppearance() {
        var m=appearanceMenu!;if(Game1.activeClickableMenu!=m)throw new InvalidOperationException("appearance_menu_changed");
        foreach(var pair in new[]{("hair","Hair",Game1.player.hair.Value),("skin","Skin",Game1.player.skin.Value),("accessory","Acc",Game1.player.accessory.Value)}) {
            if(!appearanceArgs.TryGetProperty(pair.Item1,out _))continue;int desired=AgentToolRegistry.Number(appearanceArgs,pair.Item1,pair.Item3);if(desired==pair.Item3)continue;
            if(++retries>250)throw new InvalidOperationException("appearance_native_selection_not_reached");
            var arrow=m.rightSelectionButtons.First(b=>b.name==pair.Item2);NativeMenuInput.ClickMenu(m,arrow.bounds);return;
        }
        foreach(string key in new[]{"hair_color","eye_color","shirt_color","pants_color"})if(appearanceArgs.TryGetProperty(key,out _)) {
            var hsv=AppearanceHsv(appearanceArgs,key);var picker=key switch {"hair_color" or "shirt_color"=>m.hairColorPicker,"eye_color"=>m.eyeColorPicker,_=>m.pantsColorPicker};
            var bounds=(Rectangle)(typeof(ColorPicker).GetField("bounds",BindingFlags.Instance|BindingFlags.NonPublic)?.GetValue(picker)??throw new InvalidOperationException("native_color_picker_schema_changed"));
            picker.changeHue(hsv[0]-picker.hueBar.value);picker.changeSaturation(hsv[1]-picker.saturationBar.value);picker.changeValue(hsv[2]-picker.valueBar.value);
            // Invoke the menu's native color callback at the current value-slider position.
            int x=bounds.X+Math.Min(picker.valueBar.bounds.Width-1,(int)Math.Ceiling(picker.valueBar.bounds.Width*hsv[2]/100.0));
            NativeMenuInput.ClickMenu(m,new Rectangle(x,bounds.Y+picker.valueBar.bounds.Center.Y,1,1));m.releaseLeftClick(x,bounds.Y+picker.valueBar.bounds.Center.Y);
            var expected=picker.getSelectedColor();var actual=key switch{"hair_color"=>Game1.player.hairstyleColor.Value,"eye_color"=>Game1.player.newEyeColor.Value,"shirt_color"=>Game1.player.shirtItem.Value.clothesColor.Value,_=>Game1.player.pantsItem.Value.clothesColor.Value};
            if(actual!=expected)throw new InvalidOperationException("native_appearance_color_not_verified:"+key);
        }
        Current!.effects.Add(new{kind="native_appearance_changed",state=AppearanceState()});NativeMenuInput.ClickMenu(m,m.okButton.bounds);
        if(Game1.activeClickableMenu==m)throw new InvalidOperationException("native_appearance_confirmation_not_closed");Current.completed=1;Finish("succeeded");
    }
    private void StartDye(JsonElement args) {
        dyeMenu=Game1.activeClickableMenu as DyeMenu??throw new InvalidOperationException("native_dye_menu_required");var m=dyeMenu;
        if(m.heldItem!=null||m.IsBusy()||m.dyePots.Any(p=>p.item!=null))throw new InvalidOperationException("dye_pots_have_unclaimed_materials");
        ValidateAppearanceArgs(args,true);appearanceArgs=args.Clone();
        if(args.TryGetProperty("shirt_color",out _)&&!Game1.player.CanDyeShirt()||args.TryGetProperty("pants_color",out _)&&!Game1.player.CanDyePants())throw new InvalidOperationException("wear_requested_dyeable_clothing_first");
        if(!args.TryGetProperty("slots",out var slots)||slots.ValueKind!=JsonValueKind.Array)throw new InvalidOperationException("six_dye_slots_required");dyeSlots=slots.EnumerateArray().Select(v=>v.GetInt32()).ToArray();
        if(dyeSlots.Length!=6||dyeSlots.Distinct().Count()!=6)throw new InvalidOperationException("six_distinct_dye_slots_required");
        var consumed=new Dictionary<Item,int>();
        for(int i=0;i<6;i++) {
            int slot=dyeSlots[i];var item=slot>=0&&slot<Game1.player.Items.Count?Game1.player.Items[slot]:null;
            if(item==null||m.GetPotIndex(item)!=i)throw new InvalidOperationException("native_dye_pot_material_mismatch:"+i);consumed[item]=1;
        }
        ValidateConsumption?.Invoke(consumed,"","dye");dyeBefore=consumed.Keys.Select(i=>i.QualifiedItemId).Distinct().ToDictionary(id=>id,id=>Game1.player.Items.Where(i=>i?.QualifiedItemId==id).Sum(i=>i.Stack));
        for(int i=0;i<6;i++) {
            int slot=dyeSlots[i];NativeMenuInput.ClickMenu(m,m.inventory.inventory[slot].bounds);NativeMenuInput.ClickMenu(m,m.dyePots[i].bounds);
            if(m.dyePots[i].item==null)throw new InvalidOperationException("native_dye_pot_transfer_failed");if(m.heldItem!=null)NativeMenuInput.ClickMenu(m,m.inventory.inventory[slot].bounds);
            if(m.heldItem!=null)throw new InvalidOperationException("dye_remainder_not_returned");
        }
        Current!.phase="dye_pots_ready";
    }
    private void TickDye() {
        if(Current!.phase=="dye_customize"){TickAppearance();return;}
        var m=dyeMenu!;if(Game1.activeClickableMenu!=m)throw new InvalidOperationException("dye_menu_changed_do_not_replay");if(m.IsBusy())return;
        if(!m.CanDye())throw new InvalidOperationException("native_dye_pots_not_ready");NativeMenuInput.ClickMenu(m,m.dyeButton.bounds);
        appearanceMenu=Game1.activeClickableMenu as CharacterCustomization??throw new InvalidOperationException("native_dye_customization_not_opened");
        if(appearanceMenu.source!=CharacterCustomization.Source.DyePots)throw new InvalidOperationException("native_dye_customization_wrong_source");
        var spent=dyeBefore.Select(p=>new{item=p.Key,count=p.Value-Game1.player.Items.Where(i=>i?.QualifiedItemId==p.Key).Sum(i=>i.Stack)}).ToArray();
        if(spent.Sum(p=>p.count)!=6||m.dyePots.Any(p=>p.item!=null))throw new InvalidOperationException("native_dye_consumption_not_verified");
        Current.effects.Add(new{kind="native_dye_materials_consumed",spent});ValidateAppearanceControls(appearanceMenu,appearanceArgs);Current.phase="dye_customize";
    }
}
