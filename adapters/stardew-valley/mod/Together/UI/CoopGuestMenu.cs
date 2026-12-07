using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Menus;

namespace Together;

internal sealed class CoopGuestMenu:IClickableMenu {
    private const int Pad=40,HeaderH=104,FooterH=58,LeftW=320;
    private static readonly (string Name,string Hint)[] Personas={
        ("农场伙伴","农务优先"),("钓鱼伙伴","爱去钓鱼"),("冒险伙伴","敢下矿洞"),("慢热朋友","话少稳重"),("贴心恋人","温柔陪伴")
    };
    private static readonly int[] Curfews={2100,2200,2300};

    private readonly FarmhandCompanion guest;
    private readonly Config config;
    private readonly SpriteFont font;
    private readonly SpriteFont titleFont;
    private readonly List<UiButton> buttons=new();
    private readonly List<TextBox> fields=new();
    private TextBox? goalBox;
    private string notice="",signature="";
    private DateTime noticeUntil,nextSync;
    private Rectangle closeRect;
    private UiButton? hovered;
    private bool closeHover;

    internal CoopGuestMenu(FarmhandCompanion guest,Config config,SpriteFont font):base(0,0,Math.Min(1000,Game1.uiViewport.Width-48),Math.Min(700,Game1.uiViewport.Height-40),false) {
        this.guest=guest;this.config=config;this.font=font;titleFont=CoopUi.TitleFont(font);
        xPositionOnScreen=(Game1.uiViewport.Width-width)/2;
        yPositionOnScreen=(Game1.uiViewport.Height-height)/2;
        Rebuild();
    }

    private int RightX=>Pad+LeftW+24;
    private int RightW=>width-RightX-Pad;
    private int BodyTop=>HeaderH+16;
    private int BodyBottom=>height-FooterH-6;
    private Rectangle Abs(int x,int y,int w,int h)=>new(xPositionOnScreen+x,yPositionOnScreen+y,w,h);

    private UiButton Add(int x,int y,int w,int h,string label,UiTone tone,Action click,UiKind kind=UiKind.Button,bool on=false) {
        var b=new UiButton{Rect=Abs(x,y,w,h),Label=label,Tone=tone,Click=click,Kind=kind,On=on};
        buttons.Add(b);
        return b;
    }

    private void Notify(string text){notice=text;noticeUntil=DateTime.UtcNow.AddSeconds(6);}

    private string Signature()=>$"{guest.IsRunning}|{guest.IsPlayAlong}|{config.CoopPlayAlong}|{config.CoopUseModel}|{config.CoopChat}|{config.CoopRemember}|{config.CoopTrace}|{config.CoopPersona}|{config.CoopPersonaRole}|{config.CoopPersonaStyle}|{config.CoopPersonaPrompt}|{config.CoopPersonaBias}|{config.CoopCurfewTime}";

    private void Rebuild() {
        string? goalText=goalBox?.Text;
        bool goalSel=goalBox?.Selected==true;
        foreach(var f in fields)f.Selected=false;
        fields.Clear();buttons.Clear();goalBox=null;
        signature=Signature();
        closeRect=Abs(width-72,24,48,48);

        bool running=guest.IsRunning;
        Add(Pad+20,BodyTop+20,LeftW-40,56,running?"暂停自主行动":"开始自主行动",running?UiTone.Danger:UiTone.Primary,()=>{
            if(!running) {
                exitThisMenu();
                if(!guest.StartFromUi())Game1.addHUDMessage(new HUDMessage("帮手还不能行动，请稍后按 F8 重试。"));
                return;
            }
            guest.PauseFromUi();
            Notify("已暂停，控制权交还给你");
            Rebuild();
        });

        int x=RightX+24,iw=RightW-48,y=BodyTop+18+28;
        int sw=(iw-16)/2;
        Toggle(x,y,sw,"大模型规划与聊天",nameof(Config.CoopUseModel),config.CoopUseModel,v=>config.CoopUseModel=v);
        Toggle(x+sw+16,y,sw,"游戏内 /ai 对话",nameof(Config.CoopChat),config.CoopChat,guest.SetChatEnabled);
        Toggle(x,y+44,sw,"跨日长期记忆",nameof(Config.CoopRemember),config.CoopRemember,guest.SetRememberEnabled);
        Toggle(x+sw+16,y+44,sw,"跟随陪玩（默认关）",nameof(Config.CoopPlayAlong),guest.IsPlayAlong,v=>guest.SetPlayAlong(v,saveDefault:true));
        Toggle(x,y+88,sw,"调试日志 Trace",nameof(Config.CoopTrace),config.CoopTrace,v=>config.CoopTrace=v);

        y+=44*3+12+28;
        goalBox=new TextBox(Game1.content.Load<Texture2D>("LooseSprites/textBox"),null,font,Game1.textColor){X=xPositionOnScreen+x,Y=yPositionOnScreen+y,Width=iw-136,Height=44,Text=goalText??guest.CurrentGoal,textLimit=300};
        fields.Add(goalBox);
        var g=goalBox;
        Add(x+iw-124,y,124,44,"保存目标",UiTone.Primary,()=>SaveGoal(g));

        y+=44+12+28;
        int pw=(iw-4*10)/5;
        bool customPersona=FarmhandPrompt.HasCustomPersona(config.CoopPersona,config.CoopPersonaRole,config.CoopPersonaStyle,config.CoopPersonaPrompt,config.CoopPersonaBias);
        for(int i=0;i<Personas.Length;i++) {
            string p=Personas[i].Name;
            Add(x+i*(pw+10),y,pw,54,p,UiTone.Neutral,()=>{guest.SetPersonaFromUi(p);Notify($"人格已切换为“{p}”");Rebuild();},UiKind.Card,!customPersona&&config.CoopPersona==p);
        }

        y+=54+12+28;
        int cw=(iw-2*10)/3;
        for(int i=0;i<Curfews.Length;i++) {
            int c=Curfews[i];
            Add(x+i*(cw+10),y,cw,40,$"{c/100:00}:{c%100:00} 回屋",UiTone.Neutral,()=>{
                config.CoopCurfewTime=c;guest.SaveConfig(nameof(Config.CoopCurfewTime));Notify($"晚上 {c/100:00}:{c%100:00} 后开始收工回家");Rebuild();
            },UiKind.Segment,config.CoopCurfewTime==c);
        }
        if(goalSel)goalBox.SelectMe();
    }

    private void Toggle(int x,int y,int w,string label,string field,bool on,Action<bool> set) {
        Add(x,y,w,38,label,UiTone.Neutral,()=>{set(!on);guest.SaveConfig(field);Notify($"{label}：已{(on?"关闭":"开启")}");Rebuild();},UiKind.Switch,on);
    }

    private void SaveGoal(TextBox box) {
        if(string.IsNullOrWhiteSpace(box.Text))return;
        guest.SetGoalFromUi(box.Text.Trim());
        Notify("目标已更新");
    }

    public override void receiveLeftClick(int x,int y,bool playSound=true) {
        if(closeRect.Contains(x,y)){Game1.playSound("bigDeSelect");exitThisMenu();return;}
        foreach(var b in buttons.ToArray()) {
            if(!b.Rect.Contains(x,y)||!b.Enabled)continue;
            if(playSound)Game1.playSound(b.Kind==UiKind.Switch?"drumkit6":"smallSelect");
            b.Click?.Invoke();
            return;
        }
        foreach(var f in fields){f.Selected=new Rectangle(f.X,f.Y,f.Width,f.Height).Contains(x,y);if(f.Selected)f.SelectMe();}
    }

    public override void performHoverAction(int x,int y) {
        hovered=buttons.FirstOrDefault(b=>b.Rect.Contains(x,y));
        closeHover=closeRect.Contains(x,y);
    }

    public override void receiveKeyPress(Keys key) {
        if(key==Keys.Escape){exitThisMenu();return;}
        if(key==Keys.Enter&&goalBox is {Selected:true})SaveGoal(goalBox);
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
        bool running=guest.IsRunning;
        Color state=running?CoopUi.Leaf:CoopUi.Gold;

        CoopUi.TextShadow(b,titleFont,"农场帮手",ox+Pad,oy+30,CoopUi.Ink,30);
        int tx=ox+Pad+(int)CoopUi.Width(titleFont,"农场帮手",30)+16;
        CoopUi.Chip(b,font,running?"自主运行中":"已暂停",tx,oy+36,state,15);
        CoopUi.Text(b,font,"F8 打开此面板 · F10 随时暂停并交还控制",ox+Pad,oy+72,CoopUi.Muted,16);
        CoopUi.Divider(b,ox+Pad,oy+HeaderH,width-Pad*2);

        DrawStatus(b);
        DrawSettings(b);

        foreach(var btn in buttons) {
            if(btn.Kind==UiKind.Card)DrawPersona(b,btn);
            else CoopUi.Draw(b,font,btn,ReferenceEquals(btn,hovered));
        }
        foreach(var f in fields)f.Draw(b);
        CoopUi.Close(b,closeRect,closeHover);

        int fy=oy+height-FooterH+10;
        if(DateTime.UtcNow<noticeUntil&&notice.Length>0) {
            CoopUi.Dot(b,ox+Pad+8,fy+12,CoopUi.Gold,12);
            CoopUi.Text(b,font,CoopUi.Fit(font,notice,width-Pad*2-260,18),ox+Pad+24,fy+2,CoopUi.Ink,18);
        } else {
            CoopUi.Text(b,font,"设置会自动保存，部分开关在下次规划时生效",ox+Pad,fy+2,CoopUi.Muted,17);
        }
        CoopUi.TextRight(b,font,"Esc 关闭",ox+width-Pad,fy+2,CoopUi.Muted,17);
        drawMouse(b);
    }

    private void DrawStatus(SpriteBatch b) {
        var card=Abs(Pad,BodyTop,LeftW,BodyBottom-BodyTop);
        CoopUi.Card(b,card);
        int x=card.X+20,w=card.Width-40,y=card.Y+20+56+22;
        var p=Game1.player;

        CoopUi.Text(b,font,"当前状态",x,y,CoopUi.InkSoft,17);
        CoopUi.TextRight(b,font,CoopUi.Fit(font,guest.UiStateLabel(),w-100,16),x+w,y+1,guest.IsRunning?CoopUi.Leaf:CoopUi.Gold,16);
        y+=32;
        CoopUi.KeyValue(b,font,"位置",guest.UiLocation(),x,y,w,null,18,56);
        y+=32;
        CoopUi.Text(b,font,"体力",x,y,CoopUi.Muted,17);
        float st=p.MaxStamina>0?p.Stamina/p.MaxStamina:0;
        CoopUi.Bar(b,new Rectangle(x+56,y+4,w-140,14),st,st<.3f?CoopUi.Berry:CoopUi.Leaf);
        CoopUi.TextRight(b,font,$"{(int)p.Stamina}/{p.MaxStamina}",x+w,y,CoopUi.Ink,16);
        y+=32;
        CoopUi.KeyValue(b,font,"背包",$"空槽 {guest.UiFreeSlots()}",x,y,w,guest.UiFreeSlots()<=1?CoopUi.Berry:null,18,56);
        y+=32;
        CoopUi.KeyValue(b,font,"钱包",p.useSeparateWallets?"独立钱包":"共享钱包",x,y,w,null,18,56);
        if(guest.UiSpendingOn) {
            y+=32;
            CoopUi.Text(b,font,"预算",x,y,CoopUi.Muted,17);
            float spent=guest.UiGoldLimit>0?guest.DayGoldSpentCount/(float)guest.UiGoldLimit:0;
            CoopUi.Bar(b,new Rectangle(x+56,y+4,w-140,14),spent,CoopUi.Gold);
            CoopUi.TextRight(b,font,$"{guest.DayGoldSpentCount}/{guest.UiGoldLimit}",x+w,y,CoopUi.Ink,16);
        }

        y+=44;
        CoopUi.Divider(b,x,y,w);
        y+=14;
        CoopUi.Text(b,font,"今日成果",x,y,CoopUi.InkSoft,17);
        y+=32;
        var items=guest.TodayProgressSummary().Split(" · ",StringSplitOptions.RemoveEmptyEntries);
        int colW=(w-10)/2;
        for(int i=0;i<items.Length;i++) {
            var tile=new Rectangle(x+(i%2)*(colW+10),y+(i/2)*40,colW,34);
            if(tile.Bottom>card.Bottom-12)break;
            string item=items[i];
            int split=0;while(split<item.Length&&!char.IsDigit(item[split]))split++;
            string name=item[..split],count=item[split..];
            bool any=count!="0";
            CoopUi.Round(b,tile,any?CoopUi.Tint(CoopUi.Leaf,.8f):CoopUi.Tint(CoopUi.PaperDeep,.3f));
            CoopUi.Text(b,font,name,tile.X+12,tile.Y+7,CoopUi.InkSoft,16);
            CoopUi.TextRight(b,font,count,tile.Right-12,tile.Y+6,any?CoopUi.Shade(CoopUi.Leaf,.7f):CoopUi.Muted,18);
        }
    }

    private void DrawSettings(SpriteBatch b) {
        var card=Abs(RightX,BodyTop,RightW,BodyBottom-BodyTop);
        CoopUi.Card(b,card);
        int x=card.X+24,iw=card.Width-48,y=card.Y+18;
        Section(b,"智能开关","关掉大模型也能靠本地规则干活",x,y,iw);
        y+=28+44*3+12;
        Section(b,"共同目标","会影响 AI 每天的安排",x,y,iw);
        y+=28+44+12;
        bool custom=FarmhandPrompt.HasCustomPersona(config.CoopPersona,config.CoopPersonaRole,config.CoopPersonaStyle,config.CoopPersonaPrompt,config.CoopPersonaBias);
        Section(b,"搭子人格",custom?$"当前自定义：{config.CoopPersona}（点预设可切回）":"决定聊天语气和空闲时的爱好",x,y,iw);
        y+=28+54+12;
        Section(b,"晚间回屋","房主睡觉或 01:20 时也会自动入睡",x,y,iw);
        y+=28+40+14;
        if(y+52<card.Bottom) {
            CoopUi.Divider(b,x,y,iw);
            CoopUi.KeyValue(b,font,"权限",guest.PermissionSummary(),x,y+12,iw,CoopUi.InkSoft,15,48);
            CoopUi.KeyValue(b,font,"片区",guest.ZoneSummary(),x,y+36,iw,CoopUi.InkSoft,15,48);
        }
    }

    private void Section(SpriteBatch b,string title,string hint,int x,int y,int w) {
        CoopUi.Text(b,font,title,x,y,CoopUi.Ink,19);
        CoopUi.TextRight(b,font,CoopUi.Fit(font,hint,w-140,15),x+w,y+3,CoopUi.Muted,15);
    }

    private void DrawPersona(SpriteBatch b,UiButton btn) {
        var r=btn.Rect;
        bool hover=ReferenceEquals(btn,hovered);
        int lift=hover&&!btn.On?-2:0;
        var rr=new Rectangle(r.X,r.Y+lift,r.Width,r.Height);
        if(btn.On)CoopUi.Card(b,rr,CoopUi.Tint(CoopUi.Leaf,.82f),CoopUi.Leaf);
        else CoopUi.Card(b,rr,hover?CoopUi.Tint(CoopUi.PaperDeep,.55f):CoopUi.Paper,null,hover);
        string hint=Personas.FirstOrDefault(p=>p.Name==btn.Label).Hint??"";
        CoopUi.TextCenter(b,font,CoopUi.Fit(font,btn.Label,r.Width-12,17),new Rectangle(rr.X,rr.Y+6,rr.Width,24),btn.On?CoopUi.Shade(CoopUi.Leaf,.55f):CoopUi.Ink,17);
        CoopUi.TextCenter(b,font,CoopUi.Fit(font,hint,r.Width-12,14),new Rectangle(rr.X,rr.Y+30,rr.Width,20),CoopUi.Muted,14);
    }
}
