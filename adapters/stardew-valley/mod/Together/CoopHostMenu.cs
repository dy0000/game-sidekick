using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Menus;

namespace Together;

internal sealed class CoopHostMenu:IClickableMenu {
    private enum Page { Overview, Permissions, Chat }

    private const int Pad=40,HeaderH=104,FooterH=58,SideW=256,TabH=42;
    private static readonly (int Tier,string Title,string Hint,Color Tone)[] Tiers={
        (1,"基础照料","日常农活，推荐保持开启",CoopUi.Leaf),
        (2,"进阶协作","会动用共享箱、出货箱和机器",CoopUi.Gold),
        (3,"高级授权","会花钱或进入危险区域，请谨慎",CoopUi.Berry),
    };

    private readonly FarmhandHost host;
    private readonly SpriteFont font;
    private readonly SpriteFont titleFont;
    private readonly List<UiButton> buttons=new();
    private readonly List<TextBox> fields=new();
    private readonly Dictionary<long,string> chatDrafts=new();
    private TextBox? goalBox,chatBox;
    private long selectedId,builtFor=long.MinValue;
    private Page page=Page.Overview,builtPage=Page.Overview;
    private string notice="",signature="";
    private DateTime noticeUntil,nextSync;
    private Rectangle closeRect;
    private UiButton? hovered;
    private bool closeHover;

    internal CoopHostMenu(FarmhandHost host,SpriteFont font):base(0,0,Math.Min(1140,Game1.uiViewport.Width-48),Math.Min(760,Game1.uiViewport.Height-40),false) {
        this.host=host;this.font=font;titleFont=CoopUi.TitleFont(font);
        xPositionOnScreen=(Game1.uiViewport.Width-width)/2;
        yPositionOnScreen=(Game1.uiViewport.Height-height)/2;
        selectedId=host.Peers.Keys.FirstOrDefault();
        Rebuild();
    }

    private int MainX=>Pad+SideW+24;
    private int MainW=>width-MainX-Pad;
    private int PanelTop=>HeaderH+TabH+14;
    private int PanelBottom=>height-FooterH-6;
    private Rectangle Abs(int x,int y,int w,int h)=>new(xPositionOnScreen+x,yPositionOnScreen+y,w,h);

    private UiButton Add(int x,int y,int w,int h,string label,UiTone tone,Action click,UiKind kind=UiKind.Button,bool on=false,long tag=0,string? tip=null) {
        var b=new UiButton{Rect=Abs(x,y,w,h),Label=label,Tone=tone,Click=click,Kind=kind,On=on,Tag=tag,Tooltip=tip};
        buttons.Add(b);
        return b;
    }

    private TextBox Input(int x,int y,int w,string value,int limit) {
        var box=new TextBox(Game1.content.Load<Texture2D>("LooseSprites/textBox"),null,font,Game1.textColor){X=xPositionOnScreen+x,Y=yPositionOnScreen+y,Width=w,Height=48,Text=value,textLimit=limit};
        fields.Add(box);
        return box;
    }

    private void Notify(string text){notice=text;noticeUntil=DateTime.UtcNow.AddSeconds(6);}

    internal void ShowPage(string name) {
        page=name switch {"permissions"=>Page.Permissions,"chat"=>Page.Chat,_=>Page.Overview};
        Rebuild();
    }

    private string Signature()=>string.Join("|",host.Peers.Values.Select(p=>$"{p.PlayerId}:{p.Running}:{p.PlayAlong}:{p.Permissions.Summary()}:{p.Permissions.DailyGoldLimit}"));

    private void Rebuild() {
        bool samePeer=builtFor==selectedId&&builtPage==page;
        string? goalText=samePeer?goalBox?.Text:null;
        if(chatBox!=null)chatDrafts[builtFor]=chatBox.Text;
        bool goalSel=samePeer&&goalBox?.Selected==true,chatSel=samePeer&&chatBox?.Selected==true;
        foreach(var f in fields)f.Selected=false;
        fields.Clear();buttons.Clear();goalBox=null;chatBox=null;
        signature=Signature();

        closeRect=Abs(width-72,24,48,48);
        Add(width-72-12-160,30,160,44,"划定脚下片区",UiTone.Neutral,()=>{Notify(host.ToggleZoneAroundHost());Rebuild();},tip:"站在农场上点击，以脚下为中心划 13×13 伙伴负责区");
        Add(width-72-12-160-10-150,30,150,44,"标记共享箱",UiTone.Neutral,()=>{Notify(host.ToggleNearestChestAsShared());Rebuild();},tip:"把身边 3 格内的箱子设为伙伴可存取的共享箱");
        Add(width-72-12-160-10-150-10-164,30,164,44,"+ 召唤 AI 伙伴",UiTone.Primary,()=>{var r=host.SummonPartner();Notify(r.Message);Rebuild();},tip:"自动后台双开一位 AI 伙伴进房（需农场有空余小屋）");

        var list=host.Peers.Values.ToList();
        if(list.Count>0&&!host.Peers.ContainsKey(selectedId))selectedId=list[0].PlayerId;
        int cardY=HeaderH+46,cardH=84,maxCards=Math.Max(1,(PanelBottom-110-cardY)/(cardH+10));
        foreach(var peer in list.Take(maxCards)) {
            long pid=peer.PlayerId;
            Add(Pad,cardY,SideW,cardH,peer.Name,UiTone.Neutral,()=>{selectedId=pid;Rebuild();},UiKind.Card,pid==selectedId,pid);
            cardY+=cardH+10;
        }
        builtFor=selectedId;builtPage=page;
        if(!host.Peers.TryGetValue(selectedId,out var active)) {
            int ex=MainX+40,ey=HeaderH+14+320;
            Add(ex,ey,240,52,"一键召唤 AI 伙伴进房",UiTone.Primary,()=>{var r=host.SummonPartner();Notify(r.Message);Rebuild();},tip:"自动在后台打开一位静音 AI 伙伴并加入当前房间");
            Add(ex+256,ey,220,52,$"进房自动召唤：{(host.AutoSummonEnabled?"开":"关")}",UiTone.Neutral,()=>{bool on=host.ToggleAutoSummon();Notify(on?"已开启：下次进联机档会自动召唤 AI 伙伴":"已关闭自动召唤，可随时手动点击召唤");Rebuild();},UiKind.Switch,host.AutoSummonEnabled);
            return;
        }

        int tabW=132;
        Add(MainX,HeaderH+14,tabW,TabH,"概览",UiTone.Neutral,()=>{page=Page.Overview;Rebuild();},UiKind.Tab,page==Page.Overview);
        Add(MainX+tabW+6,HeaderH+14,tabW,TabH,"权限",UiTone.Neutral,()=>{page=Page.Permissions;Rebuild();},UiKind.Tab,page==Page.Permissions);
        Add(MainX+(tabW+6)*2,HeaderH+14,tabW,TabH,"对话",UiTone.Neutral,()=>{page=Page.Chat;Rebuild();},UiKind.Tab,page==Page.Chat);

        int x0=MainX+26,y0=PanelTop+22,iw=MainW-52;
        switch(page) {
            case Page.Overview: {
                Add(x0+iw-84,y0,84,46,"刷新",UiTone.Neutral,()=>{host.SendOrder(active.PlayerId,"status");Notify("已请求帮手上报最新状态");});
                Add(x0+iw-84-10-126,y0,126,46,active.Running?"暂停帮手":"恢复帮手",active.Running?UiTone.Danger:UiTone.Primary,()=>{
                    host.SendOrder(active.PlayerId,active.Running?"pause":"resume");
                    Notify(active.Running?"已发送暂停指令，等待帮手回执":"已发送恢复指令，等待帮手回执");
                });
                Add(x0+iw-84-10-126-10-156,y0+3,156,40,"跟随陪玩",UiTone.Neutral,()=>{
                    bool next=!active.PlayAlong;
                    host.SendOrder(active.PlayerId,"play_along",next?"on":"off");
                    Notify(next?"已开启跟随陪玩：伙伴会跟在你身边搭把手":"已关闭跟随陪玩：伙伴将自主照料农场与活动");
                },UiKind.Switch,active.PlayAlong,tip:"开启后伙伴会跟在你身边顺手搭把手；默认关闭，伙伴自主照料农场与活动");
                int by=y0+64+96+20;
                int bx=x0+iw-16;
                Add(bx-100,by+16,100,42,"清零",UiTone.Neutral,()=>SetBudget(active,0,false));
                Add(bx-100-10-112,by+16,112,42,"+2000",UiTone.Accent,()=>SetBudget(active,active.Permissions.DailyGoldLimit+2000,true));
                Add(bx-100-10-112-10-104,by+16,104,42,"+500",UiTone.Accent,()=>SetBudget(active,active.Permissions.DailyGoldLimit+500,true));
                int gy=by+74+26;
                goalBox=Input(x0,gy+28,iw-150,goalText??active.Goal,300);
                var g=goalBox;
                Add(x0+iw-138,gy+28,138,48,"下发目标",UiTone.Primary,()=>{
                    if(string.IsNullOrWhiteSpace(g.Text))return;
                    host.UpdatePeerGoal(active.PlayerId,g.Text.Trim());Notify("新目标已下发，等待帮手回执");
                });
                break;
            }
            case Page.Permissions: {
                int colW=(iw-24)/3,y=y0+40;
                foreach(var tier in Tiers) {
                    y+=34;
                    var specs=CoopPermissions.Spec.Where(s=>s.Tier==tier.Tier).ToArray();
                    for(int i=0;i<specs.Length;i++) {
                        var spec=specs[i];
                        bool on=active.Permissions.Get(spec.Key);
                        string key=spec.Key,label=spec.Label;
                        Add(x0+(i%3)*(colW+12),y+(i/3)*44,colW,40,label,UiTone.Neutral,()=>{
                            var next=active.Permissions.Clone();
                            next.ApplyKey(key,!on);
                            host.UpdatePeerPermissions(active.PlayerId,next);
                            Notify($"{label}：已{(on?"关闭":"开启")}，等待帮手回执");
                            Rebuild();
                        },UiKind.Switch,on);
                    }
                    y+=((specs.Length+2)/3)*44+8;
                }
                break;
            }
            case Page.Chat: {
                int cy=PanelBottom-22-48;
                string[] labels={"陪我走走","一起钓鱼","自由活动"};
                int quickWidth=(iw-8*(labels.Length-1))/labels.Length;
                for(int i=0;i<labels.Length;i++) {
                    string label=labels[i];
                    var quick=Add(x0+i*(quickWidth+8),cy-48,quickWidth,38,label,UiTone.Neutral,()=>{
                        host.SendChatOrAdvice(active.PlayerId,"chat",label);Notify($"已对{active.Name}说：{label}");
                    });
                    quick.Enabled=active.Running;
                }
                int sendW=Math.Clamp(iw/5,56,124);
                chatBox=Input(x0,cy,iw-2*sendW-16,chatDrafts.GetValueOrDefault(active.PlayerId,""),220);
                var c=chatBox;
                Add(x0+iw-2*sendW-8,cy,sendW,48,"聊天",UiTone.Primary,()=>SendChat(active.PlayerId,"chat",c));
                Add(x0+iw-sendW,cy,sendW,48,"给建议",UiTone.Accent,()=>SendChat(active.PlayerId,"advice",c));
                break;
            }
        }
        if(goalSel&&goalBox!=null)goalBox.SelectMe();
        if(chatSel&&chatBox!=null)chatBox.SelectMe();
    }

    private void SetBudget(CoopPeerState peer,int gold,bool spending) {
        var next=peer.Permissions.Clone();
        next.DailyGoldLimit=Math.Clamp(gold,0,1000000);
        next.AllowSpending=spending&&next.DailyGoldLimit>0;
        host.UpdatePeerPermissions(peer.PlayerId,next);
        Notify(next.AllowSpending?$"每日采购上限已设为 {next.DailyGoldLimit} 金":"已清零并关闭预算采购");
        Rebuild();
    }

    private void SendChat(long pid,string mode,TextBox box) {
        if(string.IsNullOrWhiteSpace(box.Text))return;
        host.SendChatOrAdvice(pid,mode,box.Text.Trim());
        box.Text="";
        Notify(mode=="advice"?"建议已发送":"消息已发送");
    }

    public override void receiveLeftClick(int x,int y,bool playSound=true) {
        if(closeRect.Contains(x,y)){Game1.playSound("bigDeSelect");exitThisMenu();return;}
        foreach(var b in buttons.ToArray()) {
            if(!b.Rect.Contains(x,y)||!b.Enabled)continue;
            if(playSound)Game1.playSound(b.Kind==UiKind.Switch?"drumkit6":"smallSelect");
            b.Click?.Invoke();
            return;
        }
        foreach(var box in fields) {
            box.Selected=new Rectangle(box.X,box.Y,box.Width,box.Height).Contains(x,y);
            if(box.Selected)box.SelectMe();
        }
    }

    public override void performHoverAction(int x,int y) {
        hovered=buttons.FirstOrDefault(b=>b.Rect.Contains(x,y));
        closeHover=closeRect.Contains(x,y);
    }

    public override void receiveKeyPress(Keys key) {
        if(key==Keys.Escape){exitThisMenu();return;}
        if(key==Keys.Enter&&chatBox is {Selected:true}&&host.Peers.ContainsKey(selectedId))SendChat(selectedId,"chat",chatBox);
        else if(key==Keys.Enter&&goalBox is {Selected:true}&&host.Peers.ContainsKey(selectedId)&&!string.IsNullOrWhiteSpace(goalBox.Text)) {
            host.UpdatePeerGoal(selectedId,goalBox.Text.Trim());Notify("新目标已下发，等待帮手回执");
        }
    }

    protected override void cleanupBeforeExit() {
        foreach(var f in fields)f.Selected=false;
        if(Game1.keyboardDispatcher.Subscriber is TextBox tb&&fields.Contains(tb))Game1.keyboardDispatcher.Subscriber=null;
        base.cleanupBeforeExit();
    }

    public override void update(GameTime time) {
        foreach(var f in fields)f.Update();
        if(DateTime.UtcNow>=nextSync) {
            nextSync=DateTime.UtcNow.AddMilliseconds(500);
            if(Signature()!=signature)Rebuild();
        }
        base.update(time);
    }

    public override void draw(SpriteBatch b) {
        CoopUi.Backdrop(b);
        CoopUi.Frame(b,new Rectangle(xPositionOnScreen,yPositionOnScreen,width,height));
        int ox=xPositionOnScreen,oy=yPositionOnScreen;

        // Header
        CoopUi.TextShadow(b,titleFont,"联机房主控制台",ox+Pad,oy+30,CoopUi.Ink,30);
        int cx=ox+Pad;
        cx+=CoopUi.Chip(b,font,$"在线帮手 {host.Peers.Count}",cx,oy+70,CoopUi.Leaf,15)+8;
        cx+=CoopUi.Chip(b,font,$"共享箱 {host.SavedData.SharedChests.Count}",cx,oy+70,CoopUi.Gold,15)+8;
        cx+=CoopUi.Chip(b,font,host.SavedData.WorkZones.Count==0?"全农场可用":$"负责片区 {host.SavedData.WorkZones.Count}",cx,oy+70,CoopUi.Sky,15)+8;
        CoopUi.Chip(b,font,Game1.player.useSeparateWallets?"独立钱包":"共享钱包",cx,oy+70,CoopUi.Plum,15);
        CoopUi.Divider(b,ox+Pad,oy+HeaderH,width-Pad*2);

        DrawSidebar(b);

        if(!host.Peers.TryGetValue(selectedId,out var active)) {
            DrawEmpty(b);
        } else {
            var panel=new Rectangle(ox+MainX,oy+PanelTop,MainW,PanelBottom-PanelTop);
            CoopUi.Card(b,panel);
            switch(page) {
                case Page.Overview:DrawOverview(b,active);break;
                case Page.Permissions:DrawPermissions(b);break;
                case Page.Chat:DrawChat(b,active);break;
            }
        }

        foreach(var btn in buttons) {
            if(btn.Kind==UiKind.Card)DrawPeerCard(b,btn);
            else CoopUi.Draw(b,font,btn,ReferenceEquals(btn,hovered));
        }
        foreach(var f in fields)f.Draw(b);
        CoopUi.Close(b,closeRect,closeHover);

        // Footer
        int fy=oy+height-FooterH+10;
        if(DateTime.UtcNow<noticeUntil&&notice.Length>0) {
            CoopUi.Dot(b,ox+Pad+8,fy+12,CoopUi.Gold,12);
            CoopUi.Text(b,font,CoopUi.Fit(font,notice,width-Pad*2-300,18),ox+Pad+24,fy+2,CoopUi.Ink,18);
        } else {
            CoopUi.Text(b,font,"所有修改即时下发，帮手确认后生效",ox+Pad,fy+2,CoopUi.Muted,17);
        }
        CoopUi.TextRight(b,font,"F8 / Esc 关闭",ox+width-Pad,fy+2,CoopUi.Muted,17);

        if(hovered?.Tooltip is {Length:>0} tip)drawHoverText(b,tip,font);
        drawMouse(b);
    }

    private void DrawSidebar(SpriteBatch b) {
        int ox=xPositionOnScreen,oy=yPositionOnScreen;
        CoopUi.Text(b,font,"AI 伙伴",ox+Pad+2,oy+HeaderH+16,CoopUi.InkSoft,19);
        CoopUi.TextRight(b,font,host.Peers.Count==0?"等待中":$"{host.Peers.Count} 位在线",ox+Pad+SideW,oy+HeaderH+18,CoopUi.Muted,16);

        var tip=new Rectangle(ox+Pad,oy+PanelBottom-96,SideW,96);
        CoopUi.Card(b,tip,CoopUi.Tint(CoopUi.PaperDeep,.35f),shadow:false);
        CoopUi.Text(b,font,"小提示",tip.X+16,tip.Y+12,CoopUi.Gold,16);
        int ly=tip.Y+38;
        foreach(string line in CoopUi.Wrap(font,"进联机档会自动召唤 AI 伙伴；点顶部按钮可再摇一位！",SideW-32,15,2)) {
            CoopUi.Text(b,font,line,tip.X+16,ly,CoopUi.InkSoft,15);ly+=22;
        }
    }

    private void DrawPeerCard(SpriteBatch b,UiButton btn) {
        if(!host.Peers.TryGetValue(btn.Tag,out var p))return;
        var r=btn.Rect;
        bool hover=ReferenceEquals(btn,hovered);
        if(btn.On) {
            CoopUi.Card(b,r,CoopUi.Paper,CoopUi.Leaf);
            CoopUi.Fill(b,new Rectangle(r.X+2,r.Y+10,5,r.Height-20),CoopUi.Leaf);
        } else CoopUi.Card(b,r,hover?CoopUi.Tint(CoopUi.PaperDeep,.55f):CoopUi.Tint(CoopUi.PaperDeep,.25f),shadow:hover);

        Color state=!p.Running?CoopUi.Gold:!string.IsNullOrEmpty(p.BlockedReason)?CoopUi.Berry:CoopUi.Leaf;
        CoopUi.Dot(b,r.X+24,r.Y+22,state,12,p.Running&&string.IsNullOrEmpty(p.BlockedReason));
        CoopUi.Text(b,font,CoopUi.Fit(font,p.Name,r.Width-120,19),r.X+40,r.Y+11,CoopUi.Ink,19);
        CoopUi.TextRight(b,font,p.Running?"运行中":"已暂停",r.Right-14,r.Y+13,state==CoopUi.Berry?CoopUi.Berry:CoopUi.Muted,15);
        CoopUi.Text(b,font,CoopUi.Fit(font,p.Running?p.CurrentJob:"等待恢复",r.Width-40,16),r.X+18,r.Y+38,CoopUi.InkSoft,16);
        float st=p.MaxStamina>0?p.Stamina/(float)p.MaxStamina:0;
        CoopUi.Bar(b,new Rectangle(r.X+18,r.Bottom-20,r.Width-96,10),st,st<.3f?CoopUi.Berry:CoopUi.Leaf);
        CoopUi.TextRight(b,font,$"空槽 {p.FreeSlots}",r.Right-14,r.Bottom-27,CoopUi.Muted,14);
    }

    private void DrawEmpty(SpriteBatch b) {
        int ox=xPositionOnScreen,oy=yPositionOnScreen;
        var panel=new Rectangle(ox+MainX,oy+HeaderH+14,MainW,PanelBottom-HeaderH-14);
        CoopUi.Card(b,panel);
        int x=panel.X+40,y=panel.Y+44;
        CoopUi.TextShadow(b,titleFont,"AI 伙伴马上就位",x,y,CoopUi.Ink,26);
        CoopUi.Text(b,font,$"当前农场有 {host.CabinCount} 间联机小屋，无需手动双开或输入 IP：",x,y+48,CoopUi.InkSoft,18);
        string[] steps={
            "农场只要有空余小屋（罗宾处 100 金可建），进联机档会自动在后台召唤 AI 伙伴",
            "稍等约 10～20 秒，伙伴会自动进房自主照料农场与活动，随时可聊天互动",
            "想再摇第 2 位伙伴？直接点下方或顶部的“召唤 AI 伙伴”按钮即可"
        };
        int sy=y+100;
        for(int i=0;i<steps.Length;i++) {
            var badge=new Rectangle(x,sy,36,36);
            CoopUi.Round(b,badge,CoopUi.Leaf);
            CoopUi.TextCenter(b,font,(i+1).ToString(),badge,Color.White,18);
            CoopUi.Text(b,font,CoopUi.Fit(font,steps[i],panel.Width-140,18),x+52,sy+7,CoopUi.Ink,18);
            sy+=56;
        }
        CoopUi.Text(b,font,"提示：你也可以随时用其他电脑或手动客户端连入本房。",x,sy+102,CoopUi.Muted,16);
    }

    private void DrawOverview(SpriteBatch b,CoopPeerState p) {
        int x0=xPositionOnScreen+MainX+26,y0=yPositionOnScreen+PanelTop+22,iw=MainW-52;
        Color state=!p.Running?CoopUi.Gold:!string.IsNullOrEmpty(p.BlockedReason)?CoopUi.Berry:CoopUi.Leaf;
        CoopUi.TextShadow(b,titleFont,CoopUi.Fit(titleFont,p.Name,iw-540,24),x0,y0+2,CoopUi.Ink,24);
        int nameW=(int)CoopUi.Width(titleFont,CoopUi.Fit(titleFont,p.Name,iw-540,24),24);
        int chipX=x0+nameW+14;
        chipX+=CoopUi.Chip(b,font,p.Persona,chipX,y0+4,CoopUi.Plum,15)+8;
        CoopUi.Chip(b,font,p.Running?"自主运行中":"已暂停",chipX,y0+4,state,15);
        CoopUi.Text(b,font,CoopUi.Fit(font,$"正在：{(p.Running?p.CurrentJob:"等待恢复")}",iw-400,16),x0,y0+38,CoopUi.InkSoft,16);

        // Stat tiles
        int ty=y0+64,tw=(iw-3*14)/4,th=96;
        string[] labels={"位置","体力","背包","模型调用"};
        for(int i=0;i<4;i++) {
            var tile=new Rectangle(x0+i*(tw+14),ty,tw,th);
            CoopUi.Card(b,tile,CoopUi.Tint(CoopUi.PaperDeep,.4f),shadow:false);
            CoopUi.Text(b,font,labels[i],tile.X+16,tile.Y+12,CoopUi.Muted,15);
        }
        var t0=new Rectangle(x0,ty,tw,th);
        CoopUi.Text(b,font,CoopUi.Fit(font,LocationName(p.Map),tw-32,21),t0.X+16,t0.Y+40,CoopUi.Ink,21);
        CoopUi.Text(b,font,$"({p.X}, {p.Y})",t0.X+16,t0.Y+68,CoopUi.Muted,14);
        var t1=new Rectangle(x0+tw+14,ty,tw,th);
        float st=p.MaxStamina>0?p.Stamina/(float)p.MaxStamina:0;
        CoopUi.Text(b,font,$"{p.Stamina} / {p.MaxStamina}",t1.X+16,t1.Y+40,CoopUi.Ink,21);
        CoopUi.Bar(b,new Rectangle(t1.X+16,t1.Y+72,tw-32,12),st,st<.3f?CoopUi.Berry:CoopUi.Leaf);
        var t2=new Rectangle(x0+(tw+14)*2,ty,tw,th);
        CoopUi.Text(b,font,$"空槽 {p.FreeSlots}",t2.X+16,t2.Y+40,p.FreeSlots<=1?CoopUi.Berry:CoopUi.Ink,21);
        CoopUi.Text(b,font,p.FreeSlots<=1?"快满了，会去存箱":"空间充足",t2.X+16,t2.Y+68,CoopUi.Muted,14);
        var t3=new Rectangle(x0+(tw+14)*3,ty,tw,th);
        bool unlimited=p.CallsLimit is <=0 or int.MaxValue;
        CoopUi.Text(b,font,$"{p.CallsUsed} / {(unlimited?"不限":p.CallsLimit.ToString())}",t3.X+16,t3.Y+40,CoopUi.Ink,21);
        if(!unlimited) {
            float calls=p.CallsUsed/(float)p.CallsLimit;
            CoopUi.Bar(b,new Rectangle(t3.X+16,t3.Y+72,tw-32,12),calls,calls>.85f?CoopUi.Gold:CoopUi.Sky);
        }

        // Budget strip
        int by=ty+th+20;
        var budget=new Rectangle(x0,by,iw,74);
        CoopUi.Card(b,budget,CoopUi.Tint(CoopUi.Gold,.86f),CoopUi.Shade(CoopUi.Gold,.85f),false);
        CoopUi.Coin(b,budget.X+18,budget.Y+26,22);
        CoopUi.Text(b,font,"每日采购预算",budget.X+50,budget.Y+12,CoopUi.InkSoft,15);
        string budgetText=p.Permissions.AllowSpending&&p.Permissions.DailyGoldLimit>0?$"{p.Permissions.DailyGoldLimit:N0} 金 / 天":"未开启采购";
        CoopUi.Text(b,font,budgetText,budget.X+50,budget.Y+36,CoopUi.Ink,21);

        // Goal
        int gy=by+74+26;
        CoopUi.Text(b,font,"共同目标",x0,gy,CoopUi.InkSoft,18);
        CoopUi.TextRight(b,font,"回车也可下发",x0+iw,gy+2,CoopUi.Muted,15);

        // Status strip
        int sy=gy+28+48+20;
        var strip=new Rectangle(x0,sy,iw,Math.Min(56,yPositionOnScreen+PanelBottom-20-sy));
        if(strip.Height<30)return;
        bool alert=!string.IsNullOrEmpty(p.BlockedReason);
        Color tone=alert?CoopUi.Berry:CoopUi.Leaf;
        CoopUi.Card(b,strip,CoopUi.Tint(tone,.86f),CoopUi.Shade(tone,.9f),false);
        CoopUi.Dot(b,strip.X+22,strip.Center.Y,tone,12);
        string ack=string.IsNullOrEmpty(p.LastAckText)?"等待指令":p.LastAckText;
        string msg=alert?$"需要关注：{p.BlockedReason}":$"状态正常 · {p.Phase}";
        CoopUi.Text(b,font,CoopUi.Fit(font,msg,iw-300,17),strip.X+40,strip.Center.Y-11,CoopUi.Ink,17);
        CoopUi.TextRight(b,font,CoopUi.Fit(font,$"最近回执：{ack}",250,15),strip.Right-16,strip.Center.Y-9,CoopUi.InkSoft,15);
    }

    private void DrawPermissions(SpriteBatch b) {
        int x0=xPositionOnScreen+MainX+26,y=yPositionOnScreen+PanelTop+22,iw=MainW-52;
        CoopUi.Text(b,font,"点击开关即时下发，帮手确认后生效；撤销会立刻中断进行中的相关操作。",x0,y+4,CoopUi.InkSoft,16);
        y+=40;
        foreach(var tier in Tiers) {
            int cw=CoopUi.Chip(b,font,tier.Title,x0,y,tier.Tone,15);
            CoopUi.Text(b,font,tier.Hint,x0+cw+12,y+5,CoopUi.Muted,15);
            y+=34;
            int count=CoopPermissions.Spec.Count(s=>s.Tier==tier.Tier);
            y+=((count+2)/3)*44+8;
        }
    }

    private void DrawChat(SpriteBatch b,CoopPeerState p) {
        int x0=xPositionOnScreen+MainX+26,top=yPositionOnScreen+PanelTop+22,iw=MainW-52;
        int bottom=yPositionOnScreen+PanelBottom-22-48-48-12;
        CoopUi.Text(b,font,$"和 {p.Name} 聊聊天，或者给 TA 一个干活建议",x0,top,CoopUi.InkSoft,17);
        top+=36;
        if(p.RecentChat.Count==0) {
            CoopUi.TextCenter(b,font,"还没有对话，打个招呼吧～",new Rectangle(x0,top,iw,bottom-top),CoopUi.Muted,18);
            return;
        }
        int maxW=(int)(iw*0.68f),y=bottom;
        foreach(string raw in Enumerable.Reverse(p.RecentChat)) {
            bool mine=raw.StartsWith("我：",StringComparison.Ordinal);
            int split=raw.IndexOf('：');
            string who=split>0?raw[..split]:"";
            string body=split>0?raw[(split+1)..]:raw;
            var lines=CoopUi.Wrap(font,body,maxW-32,17,4);
            int bw=(int)Math.Min(maxW,lines.Max(l=>CoopUi.Width(font,l,17))+32),bh=lines.Count*24+18;
            int nameH=mine?0:22;
            if(y-bh-nameH<top)break;
            y-=bh;
            var bubble=new Rectangle(mine?x0+iw-bw:x0,y,bw,bh);
            if(mine)CoopUi.Card(b,bubble,CoopUi.Tint(CoopUi.Leaf,.78f),CoopUi.Shade(CoopUi.Leaf,.9f),false);
            else CoopUi.Card(b,bubble,Color.White,CoopUi.Line,false);
            for(int i=0;i<lines.Count;i++)CoopUi.Text(b,font,lines[i],bubble.X+16,bubble.Y+9+i*24,CoopUi.Ink,17);
            if(!mine){y-=nameH;CoopUi.Text(b,font,who,bubble.X+4,y,CoopUi.Muted,14);}
            y-=12;
        }
    }

    private static string LocationName(string map)=>map switch {
        "Farm"=>"农场","FarmHouse"=>"农舍","Greenhouse"=>"温室","Town"=>"鹈鹕镇","Beach"=>"海滩","Forest"=>"煤矿森林",
        "Mountain"=>"山区","BusStop"=>"巴士站","Mine"=>"矿洞入口","SeedShop"=>"皮埃尔商店","Backwoods"=>"偏僻小路",
        "Desert"=>"卡利科沙漠","DesertFestival"=>"沙漠节","SkullCave"=>"骷髅洞穴","SandyHouse"=>"绿洲商店",
        "BoatTunnel"=>"威利船屋","FishShop"=>"威利鱼店","IslandSouth"=>"姜岛南滩","IslandWest"=>"姜岛农场",
        "IslandNorth"=>"姜岛北部","IslandEast"=>"姜岛丛林","IslandSouthEast"=>"姜岛海湾",
        "CommunityCenter"=>"社区中心","Caldera"=>"火山锻造台","ScienceHouse"=>"罗宾木匠店","Blacksmith"=>"铁匠铺","WizardHouse"=>"法师塔",
        "Saloon"=>"星之果实餐吧","ArchaeologyHouse"=>"博物馆",
        _ when map.StartsWith("VolcanoDungeon",StringComparison.Ordinal)=>$"姜岛火山 {map[14..]} 层",
        _ when map.StartsWith("UndergroundMine",StringComparison.Ordinal)&&int.TryParse(map.AsSpan(15),out int lvl)&&lvl>120=>$"骷髅洞穴 {lvl-120} 层",
        ""=>"未知",_=>map.StartsWith("UndergroundMine",StringComparison.Ordinal)?$"矿洞 {map[15..]} 层":map.StartsWith("Cabin",StringComparison.Ordinal)?"小屋":map
    };
}
