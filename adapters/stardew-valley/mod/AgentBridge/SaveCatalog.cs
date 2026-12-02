using System.Xml;
using System.Xml.Linq;
namespace StardewAgent;

public sealed record SaveSlot(string Folder,string Player,string Farm,string? Day,string? Season,string? Year,DateTime LastWriteUtc);
public static class SaveCatalog {
    public static SaveSlot[] List(string root) {
        if(!Directory.Exists(root))return Array.Empty<SaveSlot>();
        var slots=new List<SaveSlot>();
        foreach(string dir in Directory.EnumerateDirectories(root)) {
            string folder=Path.GetFileName(dir),save=Path.Combine(dir,folder),info=Path.Combine(dir,"SaveGameInfo");
            if(!File.Exists(save)||!File.Exists(info)||new[]{dir,save,info}.Any(p=>(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0))continue;
            try {
                using var reader=XmlReader.Create(info,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null});
                var xml=XDocument.Load(reader).Root!;
                string? Read(string key)=>xml.Element(key)?.Value;
                slots.Add(new(folder,Read("name")??folder,Read("farmName")??"",Read("dayOfMonthForSaveGame"),Read("seasonForSaveGame"),Read("yearForSaveGame"),File.GetLastWriteTimeUtc(save)));
            }catch(Exception e) when(e is IOException or XmlException or UnauthorizedAccessException){ /* Invalid/incomplete saves are not load targets. */ }
        }
        return slots.OrderByDescending(s=>s.LastWriteUtc).ToArray();
    }
    public static SaveSlot Require(string root,string folder) {
        if(string.IsNullOrWhiteSpace(folder)||folder!=Path.GetFileName(folder)||folder.Contains('/')||folder.Contains('\\')||folder is "." or "..")throw new InvalidOperationException("invalid_save_folder");
        return List(root).SingleOrDefault(s=>s.Folder==folder)??throw new InvalidOperationException("save_not_in_native_catalog");
    }
}
