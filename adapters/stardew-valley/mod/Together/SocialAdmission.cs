namespace Together;

// Report the failed native precondition before the strategic social preference.
public static class SocialAdmission {
    public static string? Error(string name,string mode,string questId,bool npcKnown,bool questKnown,bool completed,string? recipient) {
        if(!npcKnown)return "unknown_npc:"+name+":use_canonical_recipient_from_progress_read";
        if(mode is not ("deliver" or "greet"))return null;
        if(completed)return "quest_already_completed:do_not_repeat:"+questId;
        if(questId.Length==0||!questKnown)return "active_quest_id_required:"+questId;
        if(mode=="deliver"&&recipient!=null&&recipient!=name)return "quest_recipient_mismatch:expected="+recipient;
        return null;
    }
}
