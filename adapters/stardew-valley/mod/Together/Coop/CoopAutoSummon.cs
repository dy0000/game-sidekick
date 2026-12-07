using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Network;

namespace Together;

internal sealed class CoopAutoSummon {
    private enum JoinStage { Idle, WaitTitle, PickFarmhand, CustomizeOrLoad, WaitWorld, Running, Stopped }

    private readonly IModHelper helper;
    private readonly IMonitor monitor;
    private readonly Config config;
    private readonly FarmhandCompanion farmhand;

    private readonly string autoJoinAddress;
    private readonly bool autoStart;
    private readonly bool autoSilent;
    private readonly string preferredPartnerName;
    private readonly int preferredPartnerIndex;
    private readonly bool isAutoChild;

    private const string PartnerMarker="StardewAgent.Together/AutoPartnerIndex";
    private const string EnvFarmerId="GAME_SIDEKICK_FARMER_ID";
    private readonly long targetFarmerId;
    private sealed record Child(Process Process,long FarmerId,int Index) { public bool Connected; }
    private readonly List<Child> spawnedChildren=new();
    private DateTime? hostAutoSummonAt;

    private JoinStage stage=JoinStage.Idle;
    private DateTime stageAt;
    private DateTime nextPollAt;
    private DateTime? titleSeenAt;
    private DateTime? exitAt;
    private int joinRetries;
    private bool windowMinimizedOnce;

    internal bool IsAutoChild=>isAutoChild;

    internal CoopAutoSummon(IModHelper helper,IMonitor monitor,Config config,FarmhandCompanion farmhand) {
        this.helper=helper;
        this.monitor=monitor;
        this.config=config;
        this.farmhand=farmhand;
        autoJoinAddress=(Environment.GetEnvironmentVariable(CoopAutoSummonPolicy.EnvAutoJoin)??"").Trim();
        isAutoChild=autoJoinAddress.Length>0;
        autoStart=!string.Equals(Environment.GetEnvironmentVariable(CoopAutoSummonPolicy.EnvAutoStart),"0",StringComparison.Ordinal);
        autoSilent=!string.Equals(Environment.GetEnvironmentVariable(CoopAutoSummonPolicy.EnvAutoSilent),"0",StringComparison.Ordinal);
        string envName=(Environment.GetEnvironmentVariable(CoopAutoSummonPolicy.EnvPartnerName)??"").Trim();
        int.TryParse((Environment.GetEnvironmentVariable(CoopAutoSummonPolicy.EnvPartnerIndex)??"").Trim(),out int parsedIdx);
        preferredPartnerIndex=Math.Max(0,parsedIdx);
        long.TryParse(Environment.GetEnvironmentVariable(EnvFarmerId),out targetFarmerId);
        preferredPartnerName=envName.Length>0?CoopProtocol.Plain(envName,20):CoopAutoSummonPolicy.DefaultPartnerName(preferredPartnerIndex);
    }

    internal void Install() {
        helper.Events.GameLoop.GameLaunched+=(_,_)=>{
            if(!isAutoChild)return;
            ApplyChildPresentation(minimizeWindow:true);
            stage=JoinStage.WaitTitle;
            stageAt=DateTime.UtcNow;
            monitor.Log($"自动双开 AI 伙伴模式已启动，准备自动加入 {autoJoinAddress}（伙伴名：{preferredPartnerName}）。",LogLevel.Info);
        };

        helper.Events.GameLoop.SaveLoaded+=(_,_)=>{
            if(isAutoChild) {
                ApplyChildPresentation(minimizeWindow:false);
                return;
            }
            if(FarmhandHost.IsHost()) {
                config.CoopAutoSummon=helper.Data.ReadJsonFile<Config>("config.json")?.CoopAutoSummon??config.CoopAutoSummon;
                hostAutoSummonAt=DateTime.UtcNow.AddSeconds(2.5);
            }
        };

        helper.Events.GameLoop.ReturnedToTitle+=(_,_)=>{
            hostAutoSummonAt=null;
            foreach(var child in spawnedChildren)child.Process.Dispose();
            spawnedChildren.Clear();
            if(isAutoChild)StopChild("房间已关闭或连接断开。");
        };

        helper.Events.Multiplayer.PeerConnected+=(_,e)=>{
            var child=spawnedChildren.Find(c=>c.FarmerId==e.Peer.PlayerID);
            if(child!=null)child.Connected=true;
        };

        helper.Events.GameLoop.UpdateTicked+=(_,_)=>Tick();
    }

    internal int CountCabins() {
        if(!Context.IsWorldReady)return 0;
        var farm=Game1.getFarm();
        return farm==null?0:farm.buildings.Count(b=>b.isCabin);
    }

    internal int CountOnlineRemotePeers() {
        if(!Context.IsWorldReady||!Context.IsMultiplayer)return 0;
        return Game1.getOnlineFarmers().Count(f=>!ReferenceEquals(f,Game1.player));
    }

    internal (bool Ok,string Message) SummonPartner(bool automatic=false) {
        PruneChildren();
        int cabins=CountCabins();
        int online=CountOnlineRemotePeers();
        int pending=spawnedChildren.Count(c=>!c.Connected);
        var check=CoopAutoSummonPolicy.CanSummonAnother(FarmhandHost.IsHost(),isAutoChild,cabins,online,pending);
        if(!check.Ok) {
            if(automatic&&check.Code=="need_cabin")
                Game1.addHUDMessage(new HUDMessage("农场还没有联机小屋：先找罗宾花 100 金建一间小屋，再进联机档就会自动召唤 AI 伙伴啦！",HUDMessage.newQuest_type));
            return (false,check.Message);
        }

        // Only reuse marked AI farmhands or empty cabins; never take over another human player's farmhand.
        var offline=Game1.getOfflineFarmhands().Where(f=>(!f.isCustomized.Value||PartnerIndex(f)>=0)
            &&!spawnedChildren.Any(c=>c.FarmerId==f.UniqueMultiplayerID)
            &&(Game1.server is not GameServer server||server.IsFarmhandAvailable(f))).ToArray();
        var target=offline.Where(f=>f.isCustomized.Value).OrderBy(PartnerIndex).FirstOrDefault();
        int partnerIdx;
        if(target!=null)partnerIdx=PartnerIndex(target);
        else {
            target=offline.FirstOrDefault(f=>!f.isCustomized.Value);
            if(target==null)return (false,"没有可用的 AI 农工或空小屋。已有角色不会被接管，请建一间新小屋。");
            var used=Game1.getAllFarmhands().Select(PartnerIndex).Concat(spawnedChildren.Select(c=>c.Index)).ToHashSet();
            partnerIdx=0;
            while(used.Contains(partnerIdx))partnerIdx++;
        }

        string launcher=CoopAutoSummonPolicy.ResolveSmapiLauncher(Constants.GamePath,OperatingSystem.IsWindows(),File.Exists);
        if(string.IsNullOrEmpty(launcher))return (false,"未找到 SMAPI 启动程序，无法自动双开召唤 AI 伙伴。");
        string partnerName=target.isCustomized.Value&&!string.IsNullOrWhiteSpace(target.Name)
            ?CoopProtocol.Plain(target.Name,20)
            :CoopAutoSummonPolicy.DefaultPartnerName(partnerIdx);
        try {
            var psi=new ProcessStartInfo {
                FileName=launcher,
                WorkingDirectory=Constants.GamePath,
                UseShellExecute=false,
                WindowStyle=ProcessWindowStyle.Minimized
            };
            psi.Environment[CoopAutoSummonPolicy.EnvAutoJoin]="127.0.0.1";
            var args=Environment.GetCommandLineArgs();
            string? modsPath=null;
            for(int i=0;i<args.Length;i++) {
                if(args[i]=="--mods-path"&&i+1<args.Length)modsPath=args[++i];
                else if(args[i].StartsWith("--mods-path=",StringComparison.Ordinal))modsPath=args[i]["--mods-path=".Length..];
            }
            if(!string.IsNullOrEmpty(modsPath)) {
                psi.ArgumentList.Add("--mods-path");
                psi.ArgumentList.Add(modsPath);
            }
            psi.Environment[EnvFarmerId]=target.UniqueMultiplayerID.ToString();
            psi.Environment[CoopAutoSummonPolicy.EnvAutoStart]="1";
            psi.Environment[CoopAutoSummonPolicy.EnvAutoSilent]="1";
            psi.Environment[CoopAutoSummonPolicy.EnvPartnerName]=partnerName;
            psi.Environment[CoopAutoSummonPolicy.EnvPartnerIndex]=partnerIdx.ToString();

            var proc=Process.Start(psi);
            if(proc==null)return (false,"启动 AI 伙伴后台窗口失败。");

            spawnedChildren.Add(new(proc,target.UniqueMultiplayerID,partnerIdx));
            string okMsg=automatic
                ?$"正在自动召唤 AI 伙伴“{partnerName}”进房，稍等片刻就能看到 TA 啦！"
                :$"正在召唤 AI 伙伴“{partnerName}”进房（后台静音运行，不打扰你游玩）！";
            Game1.addHUDMessage(new HUDMessage(okMsg,HUDMessage.newQuest_type));
            monitor.Log($"已启动 AI 伙伴后台进程 PID={proc.Id}（{partnerName}）。",LogLevel.Info);
            return (true,okMsg);
        } catch(Exception ex) {
            string err=$"召唤 AI 伙伴失败：{ex.Message}";
            monitor.Log(err,LogLevel.Warn);
            return (false,err);
        }
    }

    private static int PartnerIndex(Farmer farmer)=>
        farmer.modData.TryGetValue(PartnerMarker,out string value)&&int.TryParse(value,out int index)?index:-1;

    private void PruneChildren() {
        spawnedChildren.RemoveAll(child=>{
            bool exited;
            try { exited=child.Process.HasExited; } catch(Exception boundaryError) when(boundaryError is InvalidOperationException or System.ComponentModel.Win32Exception){BoundaryLog.Failure("Read summoned partner process status",boundaryError); exited=true; }
            if(!exited)return false;
            child.Process.Dispose();
            if(!child.Connected&&Context.IsWorldReady)
                Game1.addHUDMessage(new HUDMessage("伙伴未能加入指定小屋，后台窗口已关闭。请确认槽位可用后再召唤。",HUDMessage.error_type));
            return true;
        });
    }

    private void Tick() {
        var now=DateTime.UtcNow;
        if(exitAt.HasValue&&now>=exitAt.Value) {
            exitAt=null;
            Game1.game1.Exit();
            return;
        }

        if(!isAutoChild) {
            if(now<nextPollAt)return;
            nextPollAt=now.AddSeconds(1);
            PruneChildren();
            if(hostAutoSummonAt.HasValue&&now>=hostAutoSummonAt.Value) {
                hostAutoSummonAt=null;
                string decision=CoopAutoSummonPolicy.ShouldAutoSummonOnHostLoad(
                    FarmhandHost.IsHost(),
                    config.CoopAutoSummon,
                    isAutoChild,
#if SIDEKICK_LAB
                    config.EnableLab,
#endif
                    CountCabins(),
                    CountOnlineRemotePeers(),
                    spawnedChildren.Count);
                if(decision=="need_cabin") {
                    Game1.addHUDMessage(new HUDMessage("农场还没有联机小屋：先找罗宾花 100 金建一间小屋，再进联机档就会自动召唤 AI 伙伴啦！",HUDMessage.newQuest_type));
                } else if(decision=="summon") {
                    var result=SummonPartner(automatic:true);
                    if(!result.Ok)Game1.addHUDMessage(new HUDMessage(result.Message,HUDMessage.error_type));
                }
            }
            return;
        }

        if(now<nextPollAt)return;
        nextPollAt=now.AddMilliseconds(400);

        if(stage==JoinStage.Running||stage==JoinStage.Stopped||stage==JoinStage.Idle)return;
        if((now-stageAt).TotalMinutes>2) { StopChild("等待入房超时。");return; }

        switch(stage) {
            case JoinStage.WaitTitle:TickWaitTitle(now);break;
            case JoinStage.PickFarmhand:TickPickFarmhand(now);break;
            case JoinStage.CustomizeOrLoad:TickCustomizeOrLoad(now);break;
            case JoinStage.WaitWorld:TickWaitWorld();break;
        }
    }

    private void TickWaitTitle(DateTime now) {
        if(Context.IsWorldReady){stage=JoinStage.WaitWorld;stageAt=now;return;}
        if(Game1.activeClickableMenu is not TitleMenu||TitleMenu.subMenu!=null)return;
        titleSeenAt??=now;
        if((now-titleSeenAt.Value).TotalSeconds<1.2)return;

        ApplyChildPresentation(minimizeWindow:false);
        try {
            var mp=helper.Reflection.GetField<Multiplayer>(typeof(Game1),"multiplayer").GetValue();
            var client=mp.InitClient(new LidgrenClient(autoJoinAddress));
            TitleMenu.subMenu=new FarmhandMenu(client);
            stage=JoinStage.PickFarmhand;
            stageAt=now;
            monitor.Log($"AI 伙伴正在自动连接房主 {autoJoinAddress} ...",LogLevel.Info);
        } catch(Exception ex) {
            monitor.Log($"自动连接房主暂未成功：{ex.Message}",LogLevel.Warn);
            RetryFromTitle(now);
        }
    }

    private void TickPickFarmhand(DateTime now) {
        if(Context.IsWorldReady){stage=JoinStage.WaitWorld;stageAt=now;return;}
        if((TitleMenu.subMenu??Game1.activeClickableMenu) is CharacterCustomization){stage=JoinStage.CustomizeOrLoad;stageAt=now;return;}
        if(TitleMenu.subMenu is FarmhandMenu fm) {
            if(fm.gettingFarmhands||fm.approvingFarmhand) {
                if((now-stageAt).TotalSeconds>25)RetryFromTitle(now);
                return;
            }
            if(fm.MenuSlots.Count==0) {
                if((now-stageAt).TotalSeconds>12)RetryFromTitle(now);
                return;
            }
            var slot=fm.MenuSlots.OfType<FarmhandMenu.FarmhandSlot>().FirstOrDefault(s=>
                !s.BelongsToAnotherPlayer()
                &&(targetFarmerId==0||s.Farmer.UniqueMultiplayerID==targetFarmerId)
                &&(!s.Farmer.isCustomized.Value||PartnerIndex(s.Farmer)>=0));
            if(slot==null) {
                StopChild("指定的小屋已不可用，不会选择其他玩家的角色。");
                return;
            }
            slot.Activate();
            stage=JoinStage.CustomizeOrLoad;
            stageAt=now;
            monitor.Log($"AI 伙伴已选择指定农工 {slot.Farmer.UniqueMultiplayerID}。",LogLevel.Info);
            return;
        }
        if((now-stageAt).TotalSeconds>4)RetryFromTitle(now);
    }

    private void TickCustomizeOrLoad(DateTime now) {
        if((TitleMenu.subMenu??Game1.activeClickableMenu) is CharacterCustomization cc) {
            try {
                helper.Reflection.GetField<TextBox>(cc,"nameBox").GetValue().Text=preferredPartnerName;
                helper.Reflection.GetField<TextBox>(cc,"favThingBox").GetValue().Text="星露谷";
                Game1.player.Name=preferredPartnerName;
                Game1.player.favoriteThing.Value="星露谷";
                ApplyPartnerAppearance(Game1.player,preferredPartnerIndex,preferredPartnerName);
                Game1.player.modData[PartnerMarker]=preferredPartnerIndex.ToString();
                var ok=cc.okButton.bounds.Center;
                cc.receiveLeftClick(ok.X,ok.Y);
                stage=JoinStage.WaitWorld;
                stageAt=now;
                monitor.Log($"已自动创建 AI 伙伴角色「{preferredPartnerName}」（外观预设 #{preferredPartnerIndex+1}）并进入农场。",LogLevel.Info);
            } catch(Exception ex) {
                StopChild($"自动填写 AI 伙伴角色信息失败：{ex.Message}");
            }
            return;
        }
        if(Context.IsWorldReady){stage=JoinStage.WaitWorld;stageAt=now;return;}
        if(Game1.activeClickableMenu is TitleMenu&&TitleMenu.subMenu==null&&(now-stageAt).TotalSeconds>5)
            RetryFromTitle(now);
    }

    internal static void ApplyPartnerAppearance(Farmer player,int index,string? partnerName) {
        var p=CoopAutoSummonPolicy.DefaultPartnerAppearance(index,partnerName);
        try {
            player.changeGender(p.IsMale);
            player.changeSkinColor(p.Skin,force:true);
            player.changeHairStyle(p.HairStyle);
            player.changeHairColor(new Color(p.HairR,p.HairG,p.HairB));
            player.changeEyeColor(new Color(p.EyeR,p.EyeG,p.EyeB));
            player.changeAccessory(p.Accessory);
        } catch(Exception e){BoundaryLog.Failure("Apply partner appearance",e);}
        try {
            player.changeShirt(p.ShirtId);
            player.changePantStyle(p.PantsId);
            player.changePantsColor(new Color(p.PantsR,p.PantsG,p.PantsB));
            player.ConvertClothingOverrideToClothesItems();
            if(player.shirtItem.Value is {} shirt)shirt.clothesColor.Value=new Color(p.ShirtR,p.ShirtG,p.ShirtB);
            if(!string.IsNullOrEmpty(p.HatId)) {
                string hid=p.HatId;
                if(!hid.StartsWith("(H)")) {
                    var match=DataLoader.Hats(Game1.content).FirstOrDefault(kv=>kv.Value.StartsWith(hid+"/",StringComparison.OrdinalIgnoreCase));
                    hid=string.IsNullOrEmpty(match.Key)?"":"(H)"+match.Key;
                }
                if(!string.IsNullOrEmpty(hid))player.hat.Value=ItemRegistry.Create<StardewValley.Objects.Hat>(hid);
            }
        } catch(Exception boundaryError) when(boundaryError is Microsoft.Xna.Framework.Content.ContentLoadException or InvalidOperationException or ArgumentException){BoundaryLog.Failure("Apply partner clothing",boundaryError); }
    }

    private void TickWaitWorld() {
        if((TitleMenu.subMenu??Game1.activeClickableMenu) is CharacterCustomization) {
            stage=JoinStage.CustomizeOrLoad;
            TickCustomizeOrLoad(DateTime.UtcNow);
            return;
        }
        if(!Context.IsWorldReady)return;
        if(!Game1.fadeToBlack&&!Game1.IsFading()&&Game1.locationRequest==null&&Game1.CurrentEvent is {skippable:true,isFestival:false,isWedding:false,skipped:false})
            Game1.CurrentEvent.skipEvent();
        if(!farmhand.IsActiveGuest)return;

        ApplyChildPresentation(minimizeWindow:false);
        if(farmhand.IsRunning||!autoStart) {
            stage=JoinStage.Running;
            return;
        }
        if(!Context.IsPlayerFree||Game1.player.controller!=null||Game1.activeClickableMenu!=null)return;
        if(farmhand.StartFromUi()) {
            stage=JoinStage.Running;
            monitor.Log($"AI 伙伴「{Game1.player.Name}」已自动入房并开始自主干活！",LogLevel.Info);
        }
    }

    private void RetryFromTitle(DateTime now) {
        joinRetries++;
        if(joinRetries>5) {
            StopChild("自动加入联机房多次超时，请确认房主仍在联机档。");
            return;
        }
        TitleMenu.subMenu=null;
        titleSeenAt=now.AddSeconds(1.2);
        stage=JoinStage.WaitTitle;
        stageAt=now;
        monitor.Log($"将在 2.5 秒后第 {joinRetries} 次重试自动连接房主...",LogLevel.Info);
    }

    private void StopChild(string reason) {
        stage=JoinStage.Stopped;
        exitAt=DateTime.UtcNow.AddMilliseconds(400);
        monitor.Log(reason+" AI 伙伴后台窗口即将关闭。",LogLevel.Info);
    }

    private void ApplyChildPresentation(bool minimizeWindow) {
        Game1.options.pauseWhenOutOfFocus=false;
        if(autoSilent) {
            Game1.options.musicVolumeLevel=0;
            Game1.options.soundVolumeLevel=0;
            Game1.options.ambientVolumeLevel=0;
            Game1.options.footstepVolumeLevel=0;
            Game1.initializeVolumeLevels();
        }
        if(minimizeWindow&&!windowMinimizedOnce&&OperatingSystem.IsWindows()) {
            windowMinimizedOnce=true;
            try {
                IntPtr gameHwnd=Game1.game1.Window.Handle;
                if(gameHwnd!=IntPtr.Zero)ShowWindow(gameHwnd,SwShowMinNoActive);
                IntPtr consoleHwnd=GetConsoleWindow();
                if(consoleHwnd!=IntPtr.Zero)ShowWindow(consoleHwnd,SwShowMinNoActive);
            } catch(Exception boundaryError) when(boundaryError is DllNotFoundException or EntryPointNotFoundException){BoundaryLog.Failure("Minimize summoned partner window",boundaryError); }
        }
    }

    private const int SwShowMinNoActive=7;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd,int nCmdShow);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();
}
