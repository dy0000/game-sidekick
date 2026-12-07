using StardewValley;

namespace Together;
public sealed partial class ModEntry {
    // Item IDs belong to the audited native-source adapter, never to recursive
    // recipe expansion. A new recipe using an existing material needs no branch.
    private bool PrepareResourceMaterial(SharedGoal goal,GoalNode node,Action<string,object,string> add) {
        if(node.Item=="(O)80"&&node.Quality==0) {
            add("work.run",new{goal="mine_trip",region="normal",item=node.Item,count=Math.Min(node.ToPrepare,6),until=2100,reserve_stamina=60,goal_id=goal.Id},"普通石英按浅层原生拾取，回场熔炼；不为精炼石英追火水晶");return true;
        }
        string skill=ResourceRules.WorkKind(node.Item);if(skill.Length==0||node.Quality!=0)return false;
        string? location=FindGoalResourceLocation(node.Item,skill);if(location==null)return false;
        int count=Math.Min(node.ToPrepare,999);
        bool trees=skill=="wood";
        add("work.run",new{goal=skill,item=node.Item,count,location,include_trees=trees,goal_id=goal.Id},"为"+goal.Title+"准备"+node.Name+"，剩余 "+node.ToPrepare);
        return true;
    }
}
