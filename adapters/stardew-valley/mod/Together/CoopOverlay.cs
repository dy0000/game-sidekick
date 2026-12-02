using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewValley;

namespace Together;

internal sealed partial class FarmhandCompanion {
    private const int OverlayHeader=38;
    private SpriteFont? overlayFont;
    private Rectangle overlayBounds;
    private bool overlayCollapsed;

    private SpriteFont OverlayFont {
        get {overlayFont??=Game1.content.Load<SpriteFont>("Fonts/SmallFont.zh-CN");overlayFont.LineSpacing=26;return overlayFont;}
    }

    internal void DrawOverlaySnapshot(SpriteBatch b)=>DrawCoopOverlay(b);
    internal string UiLocation()=>LocationLabel(Map());
    internal int UiFreeSlots()=>FreeSlots();
    internal bool UiSpendingOn=>perms.AllowSpending&&perms.DailyGoldLimit>0;
    internal int UiGoldLimit=>perms.DailyGoldLimit;
    internal string UiStateLabel()=>session==null?"待命 · 按 F8 启动":!running?"已暂停":sleepSubmitted?"等待联机过夜":storageTransferring?"共享箱存取中":executor.Busy?JobLabel(job?.Kind):"正在挑选下一件事";

    private bool HandleOverlayClick(SButton button) {
        if(button!=SButton.MouseLeft||!IsActiveGuest||!config.AgentOverlay||Game1.activeClickableMenu!=null||overlayBounds.Width<=0)return false;
        var at=new Point(Game1.getMouseX(true),Game1.getMouseY(true));
        if(!overlayBounds.Contains(at))return false;
        helper.Input.Suppress(button);
        if(at.Y<overlayBounds.Y+OverlayHeader)overlayCollapsed=!overlayCollapsed;
        return true;
    }

    private void DrawCoopOverlay(SpriteBatch b) {
        if(!IsActiveGuest||!config.AgentOverlay||Game1.activeClickableMenu!=null){overlayBounds=Rectangle.Empty;return;}
        var f=OverlayFont;
        int width=Math.Clamp(Game1.uiViewport.Width/4,300,360);
        int x=Math.Max(8,Game1.uiViewport.Width-width-16);
        int y=Math.Min(260,Math.Max(50,Game1.uiViewport.Height/3));
        int ix=x+18,iw=width-36;

        var rows=new List<(int H,Action<int> Draw)>();
        if(!overlayCollapsed) {
            var p=Game1.player;
            rows.Add((26,yy=>CoopUi.KeyValue(b,f,"位置",LocationLabel(Map()),ix,yy,iw)));
            float st=p.MaxStamina>0?p.Stamina/p.MaxStamina:0;
            rows.Add((26,yy=>{
                CoopUi.Text(b,f,"体力",ix,yy,CoopUi.Muted,16);
                CoopUi.Bar(b,new Rectangle(ix+50,yy+4,iw-130,12),st,st<.3f?CoopUi.Berry:CoopUi.Leaf);
                CoopUi.TextRight(b,f,$"{(int)p.Stamina}/{p.MaxStamina}",ix+iw,yy,CoopUi.Ink,15);
            }));
            rows.Add((26,yy=>CoopUi.KeyValue(b,f,"背包",$"空槽 {FreeSlots()} · {(p.useSeparateWallets?"独立钱包":"共享钱包")}",ix,yy,iw,FreeSlots()<=1?CoopUi.Berry:null)));
            var goalLines=CoopUi.Wrap(f,goal,iw-50,16,2);
            if(goalLines.Count>0)rows.Add((goalLines.Count*22+4,yy=>{
                CoopUi.Text(b,f,"目标",ix,yy,CoopUi.Muted,16);
                for(int i=0;i<goalLines.Count;i++)CoopUi.Text(b,f,goalLines[i],ix+50,yy+i*22,CoopUi.Ink,16);
            }));
            string hint=CurrentAdvice();
            if(hint.Length>0) {
                var hintLines=CoopUi.Wrap(f,hint,iw-50,16,2);
                rows.Add((hintLines.Count*22+4,yy=>{
                    CoopUi.Text(b,f,"建议",ix,yy,CoopUi.Gold,16);
                    for(int i=0;i<hintLines.Count;i++)CoopUi.Text(b,f,hintLines[i],ix+50,yy+i*22,CoopUi.Shade(CoopUi.Gold,.7f),16);
                }));
            }
            var snap=guestBudget?.ReadSnapshot()??(0,config.CoopMaxModelCallsPerDay<=0?int.MaxValue:config.CoopMaxModelCallsPerDay,0L,
                config.CoopModelTokenBudgetPerDay<=0?-1L:config.CoopModelTokenBudgetPerDay);
            if(config.CoopUseModel)rows.Add((26,yy=>{
                CoopUi.Text(b,f,"模型",ix,yy,CoopUi.Muted,16);
                if(snap.Limit!=int.MaxValue&&snap.Remaining>=0) {
                    float used=snap.Requests/(float)snap.Limit;
                    CoopUi.Bar(b,new Rectangle(ix+50,yy+4,iw-130,12),used,used>.85f?CoopUi.Gold:CoopUi.Sky);
                }
                string calls=snap.Limit==int.MaxValue?"不限":snap.Limit.ToString();
                string tokens=snap.Remaining<0?" · Token 不限":"";
                CoopUi.TextRight(b,f,$"{snap.Requests}/{calls}{tokens}",ix+iw,yy,CoopUi.Ink,15);
            }));
            if(perms.AllowSpending&&perms.DailyGoldLimit>0)rows.Add((26,yy=>{
                CoopUi.Text(b,f,"预算",ix,yy,CoopUi.Muted,16);
                float spent=dayGoldSpent/(float)perms.DailyGoldLimit;
                CoopUi.Bar(b,new Rectangle(ix+50,yy+4,iw-130,12),spent,CoopUi.Gold);
                CoopUi.TextRight(b,f,$"{dayGoldSpent}/{perms.DailyGoldLimit}",ix+iw,yy,CoopUi.Ink,15);
            }));
            string alert=!string.IsNullOrEmpty(blockedReason)?blockedReason:!string.IsNullOrEmpty(lastModelError)?"模型暂不可用，已切换本地规则":"";
            if(alert.Length>0) {
                var alertLines=CoopUi.Wrap(f,alert,iw-50,15,2);
                rows.Add((alertLines.Count*21+6,yy=>{
                    CoopUi.Text(b,f,"提醒",ix,yy,CoopUi.Berry,16);
                    for(int i=0;i<alertLines.Count;i++)CoopUi.Text(b,f,alertLines[i],ix+50,yy+i*21,CoopUi.Berry,15);
                }));
            }
            rows.Add((30,yy=>{
                CoopUi.Divider(b,ix,yy+4,iw);
                CoopUi.Text(b,f,session==null?"按 F8 启动联机帮手":"F8 设置 · F10 暂停并交还控制",ix,yy+11,CoopUi.Muted,14);
            }));
        }

        int height=overlayCollapsed?OverlayHeader+6:OverlayHeader+12+rows.Sum(r=>r.H)+10;
        overlayBounds=new(x,y,width,height);
        float alpha=0.72f+Math.Clamp(config.AgentOverlayOpacity,.3f,.95f)*0.28f;
        CoopUi.HudPanel(b,overlayBounds,alpha);

        Color dot=session==null?CoopUi.Muted:!running?CoopUi.Gold:!string.IsNullOrEmpty(blockedReason)?CoopUi.Berry:CoopUi.Leaf;
        CoopUi.Dot(b,ix+6,y+21,dot,12,running&&string.IsNullOrEmpty(blockedReason));
        CoopUi.Text(b,f,"同行帮手",ix+20,y+11,CoopUi.Ink,18);
        float titleW=CoopUi.Width(f,"同行帮手",18);
        CoopUi.TextRight(b,f,CoopUi.Fit(f,UiStateLabel(),iw-titleW-56,15),ix+iw-24,y+13,dot==CoopUi.Muted?CoopUi.Muted:CoopUi.Shade(dot,.8f),15);
        CoopUi.Text(b,f,overlayCollapsed?"+":"-",ix+iw-10,y+9,CoopUi.InkSoft,20);
        if(overlayCollapsed)return;
        CoopUi.Divider(b,ix,y+OverlayHeader,iw);
        int cy=y+OverlayHeader+12;
        foreach(var row in rows){row.Draw(cy);cy+=row.H;}
    }
}
