namespace Together;

internal static class FestivalRules {
    internal static bool Supported(string id)=>id is "festival_spring13" or "festival_spring24" or "festival_summer11" or "festival_summer28"
        or "festival_fall16" or "festival_fall27" or "festival_winter8" or "festival_winter25";
    internal static int SoupTaste(int price,int quality,int edibility)=>
        quality>=2&&price>=160||quality==1&&price>=300&&edibility>10?4:
        edibility>=20||price>=100||price>=70&&quality>=1?3:
        price>20&&edibility>=10||price>=40&&edibility>=5?2:edibility>=0?1:0;
    internal static int DisplayCategory(int category)=>category switch {
        -75=>1,-79=>2,-18 or -14 or -6 or -5=>3,-12 or -2=>4,-4=>5,-81 or -80 or -27=>6,-7=>7,-26=>8,_=>0
    };
}
