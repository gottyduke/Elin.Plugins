using System.Collections.Generic;

namespace Emmersive.Helper;

public static class PointScan
{
    public static List<Chara> LastNearby { get; private set; } = [];

    extension(Chara focus)
    {
        public List<Chara> Nearby =>
            LastNearby = focus.pos.ListCharasInRadius(focus, EmConfig.Context.NearbyRadius.Value + 1, c => !c.IsPC);
    }
}