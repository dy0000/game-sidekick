using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;

namespace StardewAgent;

#if SIDEKICK_LAB
public interface ITogetherLab {string RunScenario(string json);string RunCoopLab(string json);string GetDiagnostics();}
#endif
public interface ITogetherStudio {string GetStudioStatus();string ExecuteStudioCommand(string json);string GetStudioReceipt(string id);}
public interface ITogetherCoopBridge {
    string GetCoopCapabilities();
    string GetCoopObserve(string sessionId);
    string GetCoopTools();
    string ExecuteCoopControl(string sessionId,string json);
    string GetCoopReceipt(string sessionId,string id);
    string ExecuteCoopChat(string sessionId,string json);
    string GetCoopEvents(long afterSeq,int limit);
}

public interface IGameControl {
    string GetState();
    string GetMap(string actorId);
    string StartAction(string request);
    string PollAction(string id);
    string CancelAction(string id);
#if SIDEKICK_LAB
    string PrepareLab();
#endif
    void Reset();
}

public sealed class Config {
    public int Port { get; set; } = 18765;
    public string Token { get; set; } = "";
    public bool EnableLab { get; set; } = false;
    public string Backend { get; set; } = "farmtronics";
    public bool Windowed { get; set; } = true;
    public bool Muted { get; set; } = true;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 720;
}

public sealed partial class ModEntry : Mod {
    private Config config = new();
    private IGameControl? api;
    private readonly ConcurrentQueue<Request> pending = new();
    private readonly Dictionary<string, string> commands = new();
    private readonly Dictionary<string, string> running = new();
    private string session = Guid.NewGuid().ToString("N");
    private HttpListener? listener;
    private int count;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public override void Entry(IModHelper helper) {
        config = helper.ReadConfig<Config>();
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GAME_SIDEKICK_AUTO_JOIN"))) {
            Monitor.Log($"Auto-summoned AI partner client detected; skipping local HTTP bridge on port {config.Port}.", LogLevel.Info);
            return;
        }
        if (config.Token.Length < 24) { Monitor.Log("Missing local bridge token; run scripts/launch.py.", LogLevel.Error); return; }
        helper.Events.GameLoop.GameLaunched += (_, _) => {
            ApplyPresentation();
            string modId = config.Backend == "squad" ? "ThaliaFawnheart.TheStardewSquad" : "strout.farmtronics";
            api = helper.ModRegistry.GetApi<IGameControl>(modId);
#if SIDEKICK_LAB
            if (config.EnableLab) Game1.options.pauseWhenOutOfFocus = false;
#endif
            bool togetherLoaded = helper.ModRegistry.IsLoaded("StardewAgent.Together");
            if (api != null) Monitor.Log("Game control API connected: " + config.Backend, LogLevel.Info);
            else if (togetherLoaded) Monitor.Log("AgentBridge ready for Together / CoopBridge/v1 (optional " + config.Backend + " API not installed).", LogLevel.Info);
            else Monitor.Log("Game control API missing: " + config.Backend, LogLevel.Error);
        };
        helper.Events.GameLoop.SaveLoaded += (_, _) => { ResetSession(); CompleteSaveLoad(); };
        helper.Events.GameLoop.SaveCreated += (_, _) => ResetSession();
        helper.Events.GameLoop.ReturnedToTitle += (_, _) => ResetSession();
        helper.Events.GameLoop.UpdateTicked += Tick;
#if SIDEKICK_LAB
        helper.ConsoleCommands.Add("agent_lab", "Initialize fixture in an AgentLab test save only.", (_, _) => {
            try { Monitor.Log(PrepareLab(), LogLevel.Info); } catch (Exception e) { Monitor.Log(e.Message, LogLevel.Error); }
        });
        helper.ConsoleCommands.Add("agent_new", "Create a NEW AgentLab test farmer from the title screen only.", (_, _) => {
            if (!config.EnableLab || Context.IsWorldReady || Game1.activeClickableMenu is not StardewValley.Menus.TitleMenu title) {
                Monitor.Log("agent_new requires lab mode and the title screen.", LogLevel.Error); return;
            }
            Game1.options.pauseWhenOutOfFocus = false;
            Game1.whichFarm = 0;
            Game1.player.Name = "AgentLab";
            Game1.player.farmName.Value = "AgentLab";
            Game1.player.favoriteThing.Value = "Robots";
            title.createdNewCharacter(true);
            Monitor.Log("Creating a separate AgentLab test save.", LogLevel.Info);
        });
        helper.ConsoleCommands.Add("agent_quit", "Exit this development session (AgentLab or title only).", (_, _) => {
            if (!Context.IsWorldReady || Game1.player.Name == "AgentLab") Game1.game1.Exit();
        });
        helper.ConsoleCommands.Add("agent_load", "Load an existing AgentLab_<digits> test save from title only.", (_, args) => {
            if (!config.EnableLab || Context.IsWorldReady || args.Length != 1
                || !System.Text.RegularExpressions.Regex.IsMatch(args[0], "^AgentLab_[0-9]+$")) {
                Monitor.Log("agent_load requires lab mode, title, and an AgentLab save name.", LogLevel.Error); return;
            }
            SaveGame.Load(args[0]);
            Game1.exitActiveMenu();
        });
#endif
        try {
            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{config.Port}/");
            listener.Start();
            _ = Task.Run(Listen);
            Monitor.Log($"Local state bridge listening on 127.0.0.1:{config.Port}; token is not logged.", LogLevel.Info);
        } catch (HttpListenerException ex) {
            listener = null;
            Monitor.Log($"Local state bridge port {config.Port} is already in use by another game window ({ex.Message}); skipping duplicate HTTP listener.", LogLevel.Info);
        }
    }

    private void ResetSession() {
        // Native save loading can replace Options, including its volume levels.
        ApplyPresentation();
        session = Guid.NewGuid().ToString("N");
        commands.Clear(); running.Clear(); api?.Reset();
    }

    private void ApplyPresentation() {
        if (config.Windowed) {
            Game1.options.setWindowedOption("Windowed");
            Game1.options.preferredResolutionX = Math.Clamp(config.WindowWidth, 800, 2560);
            Game1.options.preferredResolutionY = Math.Clamp(config.WindowHeight, 600, 1440);
            Game1.graphics.PreferredBackBufferWidth = Game1.options.preferredResolutionX;
            Game1.graphics.PreferredBackBufferHeight = Game1.options.preferredResolutionY;
            Game1.graphics.ApplyChanges();
        }
        if (config.Muted) {
            Game1.options.musicVolumeLevel = Game1.options.soundVolumeLevel = Game1.options.ambientVolumeLevel = Game1.options.footstepVolumeLevel = 0;
            Game1.initializeVolumeLevels();
        }
    }

    private async Task Listen() {
        while (listener?.IsListening == true) {
            try { var ctx = await listener.GetContextAsync(); _ = Task.Run(() => Receive(ctx)); }
            catch (HttpListenerException) { break; }
        }
    }

    private async Task Receive(HttpListenerContext ctx) {
        bool counted = false;
        try {
            if (ctx.Request.Headers["Origin"] != null) { await Reply(ctx, 403, "{\"error\":\"browser_origin_rejected\"}"); return; }
            if (ctx.Request.Url?.AbsolutePath != "/health" && ctx.Request.Headers["Authorization"] != "Bearer " + config.Token) {
                await Reply(ctx, 401, "{\"error\":\"unauthorized\"}"); return;
            }
            if (Interlocked.Increment(ref count) > 32) { Interlocked.Decrement(ref count); await Reply(ctx, 429, "{\"error\":\"queue_full\"}"); return; }
            counted = true;
            if (ctx.Request.ContentLength64 > 16384 || ctx.Request.ContentLength64 < 0) { await Reply(ctx, 413, "{\"error\":\"body_too_large\"}"); return; }
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var request = new Request(ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath, ctx.Request.QueryString["actor_id"], body, ctx.Request.QueryString["after"], ctx.Request.QueryString["limit"]);
            pending.Enqueue(request);
            // If it has not started by timeout, the game thread must skip it.
            if (await Task.WhenAny(request.Result.Task, Task.Delay(5000)) != request.Result.Task) {
                request.Result.TrySetCanceled();
                await Reply(ctx, 504, "{\"error\":\"game_thread_timeout\",\"detail\":\"Query command ID before retrying a write.\"}");
            } else {
                var result = await request.Result.Task;
                await Reply(ctx, result.Status, result.Body);
            }
        } catch (Exception ex) {
            Monitor.LogOnce("AgentBridge HTTP request failed: " + ex.GetType().Name, LogLevel.Warn);
            try { await Reply(ctx, 500, "{\"error\":\"request_failed\"}"); }
            catch (Exception replyError) {
                Monitor.LogOnce("AgentBridge HTTP error reply failed: " + replyError.GetType().Name, LogLevel.Warn);
            }
        } finally {
            if (counted) Interlocked.Decrement(ref count);
            try { ctx.Response.Close(); }
            catch (Exception closeError) {
                Monitor.LogOnce("AgentBridge HTTP response close failed: " + closeError.GetType().Name, LogLevel.Warn);
            }
        }
    }

    private static async Task Reply(HttpListenerContext ctx, int status, string body) {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
    }

    private void Tick(object? sender, UpdateTickedEventArgs e) {
        if (api != null && Context.IsWorldReady) {
            foreach (var id in running.Keys.ToArray()) {
                try {
                    string result = api.PollAction(id);
                    using var doc = JsonDocument.Parse(result);
                    if (doc.RootElement.GetProperty("status").GetString() != "running") running.Remove(id);
                } catch (Exception ex) { Monitor.Log("Action observation failed: " + ex.Message, LogLevel.Warn); running.Remove(id); }
            }
        }
        for (int n = 0; n < 8 && pending.TryDequeue(out var request); n++) {
            if (request.Result.Task.IsCanceled) continue;
            try { request.Result.TrySetResult(Process(request)); }
            catch (JsonException) { request.Result.TrySetResult(new(400, "{\"error\":\"invalid_json\"}")); }
            catch (Exception ex) when (ex.GetBaseException().Data["coop_bridge_code"] is "command_id_required") {
                request.Result.TrySetResult(new(400, "{\"error\":\"command_id_required\"}"));
            }
            catch (Exception ex) { request.Result.TrySetResult(new(409, JsonSerializer.Serialize(new {error = ex.GetBaseException().Message}, Json))); }
        }
    }

    private Response Process(Request r) {
        if(r.Path.StartsWith("/coop/v1/",StringComparison.Ordinal)) {
            var together=Helper.ModRegistry.GetApi<ITogetherCoopBridge>("StardewAgent.Together")??throw new InvalidOperationException("together_api_missing");
            if(r.Method=="GET"&&r.Path=="/coop/v1/capabilities")return new(200,together.GetCoopCapabilities());
            if(r.Method=="GET"&&r.Path=="/coop/v1/observe")return new(200,together.GetCoopObserve(session));
            if(r.Method=="GET"&&r.Path=="/coop/v1/tools")return new(200,together.GetCoopTools());
            if(r.Method=="GET"&&r.Path=="/coop/v1/events") {
                long after=long.TryParse(r.After,out var a)?a:0;
                int limit=int.TryParse(r.Limit,out var l)?l:50;
                return new(200,together.GetCoopEvents(after,limit));
            }
            if(r.Method=="GET"&&r.Path.StartsWith("/coop/v1/receipts/",StringComparison.Ordinal))
                return new(200,together.GetCoopReceipt(session,r.Path[18..]));
            if(r.Method=="POST"&&r.Path=="/coop/v1/control")return new(200,together.ExecuteCoopControl(session,r.Body));
            if(r.Method=="POST"&&r.Path=="/coop/v1/chat")return new(200,together.ExecuteCoopChat(session,r.Body));
            return new(404,"{\"error\":\"unknown_route\"}");
        }
#if SIDEKICK_LAB
        if(r.Path is "/coop-lab" or "/coop-lab/status") {
            if(!config.EnableLab)throw new InvalidOperationException("coop_lab_requires_enable_lab");
            var together=Helper.ModRegistry.GetApi<ITogetherLab>("StardewAgent.Together")??throw new InvalidOperationException("together_api_missing");
            if(r.Method=="GET")return new(200,together.RunCoopLab("{\"action\":\"status\"}"));
            if(r.Method=="POST"&&r.Path=="/coop-lab"){RequireSession(r.Body);return new(200,together.RunCoopLab(r.Body));}
            return new(404,"{\"error\":\"unknown_route\"}");
        }
#endif
        if(r.Path.StartsWith("/saves",StringComparison.Ordinal))return ProcessSaveRequest(r);
        if(r.Path.StartsWith("/studio/",StringComparison.Ordinal)) {
            var together=Helper.ModRegistry.GetApi<ITogetherStudio>("StardewAgent.Together")??throw new InvalidOperationException("together_api_missing");
            Response StudioReply(string raw){var state=JsonSerializer.Deserialize<Dictionary<string,object>>(raw)!;state["session_id"]=session;return Ok(state);}
            if(r.Method=="GET"&&r.Path=="/studio/status")return StudioReply(together.GetStudioStatus());
            if(r.Method=="GET"&&r.Path.StartsWith("/studio/receipts/",StringComparison.Ordinal))return StudioReply(together.GetStudioReceipt(r.Path[17..]));
            if(r.Method=="POST"&&r.Path=="/studio/commands"){RequireSession(r.Body);return StudioReply(together.ExecuteStudioCommand(r.Body));}
            return new(404,"{\"error\":\"unknown_route\"}");
        }
        if (r.Method == "GET" && r.Path == "/health") return Ok(new {ready = Context.IsWorldReady, api_connected = api != null, session_id = session, protocol = 1, backend = config.Backend,
#if SIDEKICK_LAB
            saves_path = config.EnableLab ? Constants.SavesPath : null,
#else
            saves_path = (string?)null,
#endif
            presentation = new {windowed = Game1.options.isCurrentlyWindowed(), width = GameRunner.instance.Window.ClientBounds.Width, height = GameRunner.instance.Window.ClientBounds.Height,
                music = Game1.options.musicVolumeLevel, sound = Game1.options.soundVolumeLevel, ambient = Game1.options.ambientVolumeLevel, footsteps = Game1.options.footstepVolumeLevel}});
#if SIDEKICK_LAB
        if(r.Path=="/lab/together") {
            if(!config.EnableLab || !Context.IsWorldReady || Game1.player.Name!="AgentLab")throw new InvalidOperationException("isolated_lab_required");
            var together=Helper.ModRegistry.GetApi<ITogetherLab>("StardewAgent.Together")??throw new InvalidOperationException("together_api_missing");
            if(r.Method=="GET")return new(200,together.GetDiagnostics());
            RequireSession(r.Body);
            return new(200,together.RunScenario(r.Body));
        }
        if (r.Method == "POST" && r.Path == "/lab/reset") {
            RequireSession(r.Body);
            if (running.Count > 0) throw new InvalidOperationException("lab_has_active_commands");
            return new(200, PrepareLab());
        }
#endif
        if(r.Path is not ("/state" or "/map" or "/commands")&&!r.Path.StartsWith("/commands/",StringComparison.Ordinal))
            return new(404,"{\"error\":\"unknown_route\"}");
        if (api == null || !Context.IsWorldReady) return new(503, "{\"error\":\"world_not_ready\"}");
        if (r.Method == "GET" && r.Path == "/state") {
            var state = JsonSerializer.Deserialize<Dictionary<string, object>>(api.GetState())!;
            state["session_id"] = session;
            return Ok(state);
        }
        if (r.Method == "GET" && r.Path == "/map") return new(200, api.GetMap(r.Actor ?? "bot-1"));
        if (r.Method == "POST" && r.Path == "/commands") {
            var studio=Helper.ModRegistry.GetApi<ITogetherStudio>("StardewAgent.Together");
            if(studio!=null){using var status=JsonDocument.Parse(studio.GetStudioStatus());if(status.RootElement.GetProperty("lease_active").GetBoolean()||status.RootElement.GetProperty("running").GetBoolean())throw new InvalidOperationException("together_owns_native_control");}
            RequireSession(r.Body);
            using var doc = JsonDocument.Parse(r.Body);
            var root = doc.RootElement;
            string id = root.GetProperty("command_id").GetString() ?? "";
            if (id.Length is < 1 or > 100) throw new InvalidOperationException("invalid_command_id");
            if (commands.TryGetValue(id, out string? original)) {
                if (original != r.Body) throw new InvalidOperationException("command_id_conflict");
                return new(200, api.PollAction(id));
            }
            if (commands.Count >= 10000) throw new InvalidOperationException("session_command_limit");
            string result = api.StartAction(r.Body);
            commands[id] = r.Body;
            using var value = JsonDocument.Parse(result);
            if (value.RootElement.GetProperty("status").GetString() == "running") running[id] = r.Body;
            return new(202, result);
        }
        var segments = r.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 && segments[0] == "commands") {
            string id = segments[1];
            if (!commands.ContainsKey(id)) return new(404, "{\"error\":\"unknown_command\"}");
            if (r.Method == "GET" && segments.Length == 2) return new(200, api.PollAction(id));
            if (r.Method == "POST" && segments.Length == 3 && segments[2] == "cancel") { RequireSession(r.Body); return new(200, api.CancelAction(id)); }
        }
        return new(404, "{\"error\":\"unknown_route\"}");
    }

#if SIDEKICK_LAB
    private string PrepareLab() {
        if (!config.EnableLab || api == null) throw new InvalidOperationException("lab_disabled");
        if (!Context.IsWorldReady || Game1.player.Name != "AgentLab") throw new InvalidOperationException("isolated_lab_required");
        ResetSession();
        // Reset first. Resetting after preparation discarded managed ownership
        // and let default Squad mimic actions compete with the test controller.
        return api.PrepareLab();
    }
#endif
    private void RequireSession(string body) {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.GetProperty("session_id").GetString() != session) throw new InvalidOperationException("stale_session");
    }
    private static Response Ok(object value) => new(200, JsonSerializer.Serialize(value, Json));
    private record Response(int Status, string Body);
    private record Request(string Method, string Path, string? Actor, string Body, string? After = null, string? Limit = null) {
        public TaskCompletionSource<Response> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
