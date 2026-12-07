using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;
using StardewValley.Menus;

namespace Together;

internal enum UiTone { Neutral, Primary, Accent, Danger, Info }
internal enum UiKind { Button, Switch, Tab, Card, Segment }

internal sealed class UiButton {
    public Rectangle Rect;
    public string Label="";
    public UiTone Tone=UiTone.Neutral;
    public UiKind Kind=UiKind.Button;
    public Action? Click;
    public bool Enabled=true;
    public bool On;
    public long Tag;
    public string? Tooltip;
}

/// <summary>
/// Shared pixel-art UI kit for the co-op panels and HUD overlays.
/// Native Stardew frames + hand-drawn "rounded" pixel shapes so every panel
/// shares one cozy, consistent visual language.
/// </summary>
internal static class CoopUi {
    public static readonly Color Ink=new(74,40,18);
    public static readonly Color InkSoft=new(112,76,46);
    public static readonly Color Muted=new(150,118,86);
    public static readonly Color Line=new(176,132,86);
    public static readonly Color Paper=new(255,248,230);
    public static readonly Color PaperDeep=new(242,220,176);
    public static readonly Color Sand=new(226,198,150);
    public static readonly Color Leaf=new(72,146,70);
    public static readonly Color Gold=new(212,148,40);
    public static readonly Color Berry=new(194,70,56);
    public static readonly Color Sky=new(60,126,184);
    public static readonly Color Plum=new(128,86,164);

    public static readonly Rectangle BoxSrc=new(432,439,9,9);
    public static readonly Rectangle CoinSrc=new(193,373,9,10);
    public static readonly Rectangle CloseSrc=new(337,494,12,12);

    private static SpriteFont? titleFont;
    private static bool titleTried;
    private static readonly Dictionary<SpriteFont,float> emWidth=new();

    public static SpriteFont TitleFont(SpriteFont fallback) {
        if(!titleTried) {
            titleTried=true;
            try{titleFont=Game1.content.Load<SpriteFont>("Fonts/SpriteFont1.zh-CN");}catch(Microsoft.Xna.Framework.Content.ContentLoadException e){BoundaryLog.Failure("Load localized co-op title font",e);titleFont=null;}
        }
        return titleFont??fallback;
    }

    // Size text by pixel height using the width of a CJK glyph, which stays stable even
    // when other code mutates the shared font's LineSpacing.
    public static float Scale(SpriteFont f,float px) {
        if(!emWidth.TryGetValue(f,out float em)) {
            em=Math.Max(8f,f.MeasureString("国").X);
            emWidth[f]=em;
        }
        return px/em;
    }

    private static string SafeText(string? t)=>string.IsNullOrEmpty(t)?"":CoopProtocol.ChatGlyphs(t);

    public static float Width(SpriteFont f,string? t,float px)=>string.IsNullOrEmpty(t)?0:f.MeasureString(SafeText(t)).X*Scale(f,px);

    public static void Text(SpriteBatch b,SpriteFont f,string? t,float x,float y,Color c,float px=20f) {
        if(string.IsNullOrEmpty(t))return;
        b.DrawString(f,SafeText(t),new Vector2((int)x,(int)y),c,0,Vector2.Zero,Scale(f,px),SpriteEffects.None,1f);
    }

    public static void TextShadow(SpriteBatch b,SpriteFont f,string? t,float x,float y,Color c,float px=20f) {
        Text(b,f,t,x+2,y+2,Ink*0.22f,px);
        Text(b,f,t,x,y,c,px);
    }

    public static void TextRight(SpriteBatch b,SpriteFont f,string? t,float right,float y,Color c,float px=20f)=>Text(b,f,t,right-Width(f,t,px),y,c,px);

    public static void TextCenter(SpriteBatch b,SpriteFont f,string? t,Rectangle r,Color c,float px=20f) {
        if(string.IsNullOrEmpty(t))return;
        Text(b,f,t,r.X+(r.Width-Width(f,t,px))/2f,r.Y+(r.Height-px)/2f-px*0.08f,c,px);
    }

    public static string Fit(SpriteFont f,string? t,float maxW,float px) {
        if(string.IsNullOrEmpty(t)||maxW<=0)return "";
        if(Width(f,t,px)<=maxW)return t;
        while(t.Length>1&&Width(f,t+"…",px)>maxW)t=t[..^1];
        return t+"…";
    }

    public static List<string> Wrap(SpriteFont f,string? t,float maxW,float px,int maxLines=99) {
        var lines=new List<string>();
        if(string.IsNullOrWhiteSpace(t)||maxW<=0)return lines;
        string row="";
        foreach(char c in t) {
            if(c=='\n'){lines.Add(row);row="";continue;}
            if(row.Length>0&&Width(f,row+c,px)>maxW){lines.Add(row);row="";}
            row+=c;
        }
        if(row.Length>0)lines.Add(row);
        if(lines.Count>maxLines) {
            var cut=lines.Take(maxLines).ToList();
            cut[^1]=Fit(f,cut[^1]+"……",maxW,px);
            return cut;
        }
        return lines;
    }

    public static Rectangle Inset(Rectangle r,int d)=>new(r.X+d,r.Y+d,Math.Max(0,r.Width-2*d),Math.Max(0,r.Height-2*d));
    public static Color Shade(Color c,float k)=>new((int)(c.R*k),(int)(c.G*k),(int)(c.B*k),(int)c.A);
    public static Color Tint(Color c,float k)=>new(c.R+(int)((255-c.R)*k),c.G+(int)((255-c.G)*k),c.B+(int)((255-c.B)*k),(int)c.A);

    public static void Fill(SpriteBatch b,Rectangle r,Color c) {
        if(r.Width>0&&r.Height>0)b.Draw(Game1.staminaRect,r,c);
    }

    /// <summary>Pixel "rounded" rectangle made by stepping the corners.</summary>
    public static void Round(SpriteBatch b,Rectangle r,Color c,int u=2) {
        if(r.Width<=4*u||r.Height<=4*u){Fill(b,r,c);return;}
        // Non-overlapping strips so translucent colors stay uniform.
        Fill(b,new Rectangle(r.X+2*u,r.Y,r.Width-4*u,u),c);
        Fill(b,new Rectangle(r.X+u,r.Y+u,r.Width-2*u,u),c);
        Fill(b,new Rectangle(r.X,r.Y+2*u,r.Width,r.Height-4*u),c);
        Fill(b,new Rectangle(r.X+u,r.Bottom-2*u,r.Width-2*u,u),c);
        Fill(b,new Rectangle(r.X+2*u,r.Bottom-u,r.Width-4*u,u),c);
    }

    public static void Frame(SpriteBatch b,Rectangle r)=>IClickableMenu.drawTextureBox(b,r.X,r.Y,r.Width,r.Height,Color.White);

    public static void NativeBox(SpriteBatch b,Rectangle r,Color tint,float scale=3f,bool shadow=false)=>
        IClickableMenu.drawTextureBox(b,Game1.mouseCursors,BoxSrc,r.X,r.Y,r.Width,r.Height,tint,scale,shadow);

    /// <summary>Translucent parchment card for HUD overlays drawn over the game world.</summary>
    public static void HudPanel(SpriteBatch b,Rectangle r,float alpha) {
        Round(b,new Rectangle(r.X+2,r.Y+5,r.Width,r.Height),Color.Black*0.28f,3);
        Round(b,r,Shade(new Color(122,78,40),1f)*Math.Min(1f,alpha+0.1f),3);
        Round(b,Inset(r,3),Paper*alpha,2);
        Fill(b,new Rectangle(r.X+9,r.Y+5,r.Width-18,2),Color.White*0.5f*alpha);
    }

    public static void Card(SpriteBatch b,Rectangle r,Color? fill=null,Color? border=null,bool shadow=true) {
        if(shadow)Round(b,new Rectangle(r.X,r.Y+4,r.Width,r.Height),Ink*0.14f);
        Round(b,r,border??Shade(Line,.92f));
        Round(b,Inset(r,2),fill??Paper);
    }

    public static void Divider(SpriteBatch b,int x,int y,int w)=>Fill(b,new Rectangle(x,y,w,2),Line*0.45f);

    public static void Dot(SpriteBatch b,int cx,int cy,Color c,int size=12,bool glow=false) {
        if(glow) {
            float pulse=0.25f+0.2f*(float)Math.Sin((Game1.currentGameTime?.TotalGameTime.TotalSeconds??0)*4);
            Round(b,new Rectangle(cx-size/2-4,cy-size/2-4,size+8,size+8),c*pulse,2);
        }
        Round(b,new Rectangle(cx-size/2,cy-size/2,size,size),Shade(c,.7f),2);
        Round(b,new Rectangle(cx-size/2+2,cy-size/2+2,size-4,size-4),c,1);
        Fill(b,new Rectangle(cx-size/2+3,cy-size/2+3,2,2),Color.White*0.7f);
    }

    public static int Chip(SpriteBatch b,SpriteFont f,string text,int x,int y,Color c,float px=16f) {
        int w=(int)Width(f,text,px)+20,h=(int)(px+12);
        var r=new Rectangle(x,y,w,h);
        Round(b,r,Shade(c,.85f)*0.55f);
        Round(b,Inset(r,2),Tint(c,.78f));
        TextCenter(b,f,text,r,Shade(c,.62f),px);
        return w;
    }

    public static void Bar(SpriteBatch b,Rectangle r,float frac,Color fill) {
        frac=float.IsNaN(frac)?0:Math.Clamp(frac,0f,1f);
        Round(b,r,Shade(Line,.75f),1);
        var inner=Inset(r,2);
        Fill(b,inner,new Color(92,62,36)*0.28f);
        int w=(int)(inner.Width*frac);
        if(w>0) {
            Fill(b,new Rectangle(inner.X,inner.Y,w,inner.Height),fill);
            Fill(b,new Rectangle(inner.X,inner.Y,w,Math.Max(1,inner.Height/3)),Tint(fill,.35f));
        }
    }

    public static void Coin(SpriteBatch b,int x,int y,int size=20)=>b.Draw(Game1.mouseCursors,new Rectangle(x,y,size*9/10,size),CoinSrc,Color.White);

    public static (Color Body,Color Text) Palette(UiTone t)=>t switch {
        UiTone.Primary=>(Leaf,Color.White),
        UiTone.Accent=>(Gold,Color.White),
        UiTone.Danger=>(Berry,Color.White),
        UiTone.Info=>(Sky,Color.White),
        _=>(Paper,Ink)
    };

    public static void Button(SpriteBatch b,SpriteFont f,UiButton btn,bool hover,float px=19f) {
        var r=btn.Rect;
        var (body,txt)=Palette(btn.Tone);
        if(btn.Kind==UiKind.Segment&&!btn.On){body=Paper;txt=InkSoft;}
        if(btn.Kind==UiKind.Segment&&btn.On){body=Leaf;txt=Color.White;}
        if(!btn.Enabled){body=new Color(214,200,174);txt=Muted;}
        bool live=hover&&btn.Enabled;
        int lift=live?-2:0;
        var rr=new Rectangle(r.X,r.Y+lift,r.Width,r.Height);
        Round(b,new Rectangle(r.X,r.Y+4,r.Width,r.Height),Ink*0.2f);
        Round(b,rr,Shade(body,body==Paper?0.66f:0.64f));
        var inner=Inset(rr,2);
        Round(b,inner,live?Tint(body,.14f):body,1);
        Fill(b,new Rectangle(inner.X+4,inner.Y+2,inner.Width-8,2),Tint(body,.42f)*0.9f);
        Fill(b,new Rectangle(inner.X+4,inner.Bottom-3,inner.Width-8,2),Shade(body,.86f));
        TextCenter(b,f,Fit(f,btn.Label,r.Width-18,px),rr,txt,px);
    }

    public static void Switch(SpriteBatch b,SpriteFont f,UiButton btn,bool hover,float px=18f) {
        var r=btn.Rect;
        if(hover)Round(b,r,Gold*0.14f);
        var track=new Rectangle(r.X+8,r.Y+(r.Height-26)/2,50,26);
        Color on=btn.Enabled?Leaf:Muted,off=new Color(206,188,158);
        Round(b,track,Shade(btn.On?on:off,.66f));
        Round(b,Inset(track,2),btn.On?on:off,1);
        var knob=new Rectangle(btn.On?track.Right-24:track.X+2,track.Y+2,22,22);
        Round(b,knob,Shade(Paper,.8f),1);
        Round(b,new Rectangle(knob.X+1,knob.Y+1,knob.Width-2,knob.Height-3),Color.White,1);
        Text(b,f,Fit(f,btn.Label,r.Width-track.Width-28,px),track.Right+12,r.Y+(r.Height-px)/2f-1,btn.On?Ink:InkSoft,px);
    }

    public static void Tab(SpriteBatch b,SpriteFont f,UiButton btn,bool hover,float px=19f) {
        var r=btn.Rect;
        if(btn.On) {
            Round(b,new Rectangle(r.X,r.Y,r.Width,r.Height+4),Shade(Line,.92f));
            Round(b,new Rectangle(r.X+2,r.Y+2,r.Width-4,r.Height+4),Paper,1);
            Fill(b,new Rectangle(r.X+14,r.Y+6,r.Width-28,3),Leaf);
            TextCenter(b,f,btn.Label,new Rectangle(r.X,r.Y+3,r.Width,r.Height),Ink,px);
        } else {
            var t=new Rectangle(r.X+2,r.Y+6,r.Width-4,r.Height-6);
            Round(b,t,Shade(Line,.8f)*0.7f);
            Round(b,Inset(t,2),hover?Tint(Sand,.35f):Sand,1);
            TextCenter(b,f,btn.Label,new Rectangle(t.X,t.Y+1,t.Width,t.Height),InkSoft,px);
        }
    }

    public static void Close(SpriteBatch b,Rectangle r,bool hover) {
        var d=hover?new Rectangle(r.X-2,r.Y-2,r.Width+4,r.Height+4):r;
        b.Draw(Game1.mouseCursors,d,CloseSrc,Color.White);
    }

    public static void Draw(SpriteBatch b,SpriteFont f,UiButton btn,bool hover) {
        switch(btn.Kind) {
            case UiKind.Switch:Switch(b,f,btn,hover);break;
            case UiKind.Tab:Tab(b,f,btn,hover);break;
            case UiKind.Card:break; // Owner draws rich card content.
            default:Button(b,f,btn,hover);break;
        }
    }

    public static void Backdrop(SpriteBatch b)=>Fill(b,new Rectangle(0,0,Game1.uiViewport.Width,Game1.uiViewport.Height),new Color(20,12,6)*0.62f);

    /// <summary>Label/value row used by overlays and stat cards.</summary>
    public static void KeyValue(SpriteBatch b,SpriteFont f,string key,string value,int x,int y,int width,Color? valueColor=null,float px=17f,int keyW=50) {
        Text(b,f,key,x,y,Muted,px-1);
        Text(b,f,Fit(f,value,width-keyW,px),x+keyW,y,valueColor??Ink,px);
    }
}
