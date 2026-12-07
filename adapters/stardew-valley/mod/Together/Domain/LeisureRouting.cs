namespace Together;

// One bounded flood-fill chooses a reachable interior point and its exact route.
public static class LeisureRouting {
    public static List<(int X,int Y)>? Find((int X,int Y) start,Func<int,int,bool> passable,
        IReadOnlyList<(int X,int Y)> exits,Random random,Func<int,int,bool>? interior=null) {
        var parent=new Dictionary<(int X,int Y),(int X,int Y)>();
        var distance=new Dictionary<(int X,int Y),int>{{start,0}};
        var queue=new Queue<(int X,int Y)>();queue.Enqueue(start);
        while(queue.TryDequeue(out var at)&&distance.Count<512) {
            if(distance[at]>=18)continue;
            foreach(var next in new[]{(at.X+1,at.Y),(at.X-1,at.Y),(at.X,at.Y+1),(at.X,at.Y-1)}) {
                if(distance.ContainsKey(next)||exits.Contains(next)||!passable(next.Item1,next.Item2))continue;
                distance[next]=distance[at]+1;parent[next]=at;queue.Enqueue(next);
            }
        }
        var choices=distance.Where(p=>p.Value>=4&&(interior?.Invoke(p.Key.X,p.Key.Y)??true)&&exits.All(e=>Math.Abs(e.X-p.Key.X)+Math.Abs(e.Y-p.Key.Y)>=4)).Select(p=>p.Key).ToArray();
        if(choices.Length==0)return null;
        var end=choices[random.Next(choices.Length)];var route=new List<(int X,int Y)>{end};
        while(parent.TryGetValue(end,out var previous)){route.Add(previous);end=previous;}
        route.Reverse();return route;
    }
    public static bool IsLeisureWait(string plan,bool? leisure)=>leisure==true;
}
