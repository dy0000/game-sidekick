namespace Together;

internal readonly record struct CropProjection(int GrowthDays,int RegrowDays,int SalePrice) {
    public int Count(int plantingDay,int lastDay) {
        int remaining=lastDay-plantingDay-GrowthDays;
        return remaining<0?0:1+(RegrowDays>0?remaining/RegrowDays:0);
    }
    public IEnumerable<int> Harvests(int plantingDay,int lastDay) {
        int count=Count(plantingDay,lastDay);
        for(int i=0;i<count;i++)yield return plantingDay+GrowthDays+i*RegrowDays;
    }
}
