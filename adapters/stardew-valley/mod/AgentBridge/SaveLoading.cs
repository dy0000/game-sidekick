using System.Text.Json;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
namespace StardewAgent;

public sealed partial class ModEntry {
    private sealed class SaveLoadReceipt {
        public string CommandId {get;init;}="";
        public string SaveFolder {get;init;}="";
        public string RequestedSession {get;init;}="";
        public string Status {get;set;}="loading";
        public string? LoadedSession {get;set;}
        public string? Error {get;set;}
    }
    private readonly Dictionary<string,(string Request,SaveLoadReceipt Receipt)> saveLoadReceipts=new();
    private SaveLoadReceipt? pendingSaveLoad;
    private void CompleteSaveLoad() {
        if(pendingSaveLoad is not {} receipt)return;
        receipt.LoadedSession=session;
        bool matches=Path.GetFileName(Constants.CurrentSavePath)==receipt.SaveFolder;
        receipt.Status=matches?"loaded":"failed";
        if(!matches)receipt.Error="loaded_save_identity_mismatch";
        pendingSaveLoad=null;
    }
    private Response ProcessSaveRequest(Request r) {
        if(r.Method=="GET"&&r.Path=="/saves")return Ok(new{session_id=session,ready=Context.IsWorldReady,title=Game1.activeClickableMenu is TitleMenu,
            loading=pendingSaveLoad!=null,storage=new{game_path=Constants.GamePath,saves_path=Constants.SavesPath},slots=SaveCatalog.List(Constants.SavesPath)});
        if(r.Method=="GET"&&r.Path.StartsWith("/saves/loads/",StringComparison.Ordinal)) {
            string id=r.Path[13..];
            return saveLoadReceipts.TryGetValue(id,out var previous)?Ok(previous.Receipt):new(404,"{\"error\":\"unknown_load_request\"}");
        }
        if(r.Method!="POST"||r.Path!="/saves/load")return new(404,"{\"error\":\"unknown_route\"}");
        using var doc=JsonDocument.Parse(r.Body);var body=doc.RootElement;
        string command=body.GetProperty("command_id").GetString()??"",folder=body.GetProperty("save_folder").GetString()??"";
        if(command.Length is <1 or >100)throw new InvalidOperationException("invalid_command_id");
        if(saveLoadReceipts.TryGetValue(command,out var known)) {
            if(known.Request!=r.Body)throw new InvalidOperationException("command_id_conflict");
            return Ok(known.Receipt);
        }
        RequireSession(r.Body);
        if(saveLoadReceipts.Count>=32)throw new InvalidOperationException("save_load_request_limit");
        if(Context.IsWorldReady||Context.IsMultiplayer||Game1.activeClickableMenu is not TitleMenu||pendingSaveLoad!=null||running.Count>0)
            throw new InvalidOperationException("save_load_requires_idle_title");
        var studio=Helper.ModRegistry.GetApi<ITogetherStudio>("StardewAgent.Together");
        if(studio!=null) {
            using var state=JsonDocument.Parse(studio.GetStudioStatus());var value=state.RootElement;
            if(value.GetProperty("running").GetBoolean()||value.GetProperty("lease_active").GetBoolean()||!value.GetProperty("released").GetBoolean())throw new InvalidOperationException("save_load_controller_not_released");
        }
        SaveCatalog.Require(Constants.SavesPath,folder);
        var receipt=new SaveLoadReceipt{CommandId=command,SaveFolder=folder,RequestedSession=session};
        saveLoadReceipts.Add(command,(r.Body,receipt));pendingSaveLoad=receipt;
        try { SaveGame.Load(folder);Game1.exitActiveMenu(); }
        catch(Exception e) {receipt.Status="unknown";receipt.Error=e.GetType().Name;}
        return Ok(receipt);
    }
}
