namespace HighwayAccessMcp;

/// <summary>一般道の区間（地点から IC の入口まで、または IC の出口から地点まで）。Estimated は OSRM で引けず直線距離から見積もったもの。</summary>
public sealed record LocalLeg(double Minutes, double Km, bool Estimated, IReadOnlyList<OsrmStep> Steps);

/// <summary>高速道路を使う経路で、どの IC から入ってどの IC で出たか。</summary>
public sealed record HighwayUse(AccessIc? Entry, AccessIc? Exit);

/// <summary>
/// OSRM の経路から一般道の区間を切り出す。
/// IC の座標は IC の中心なので、そこまでの経路は本線やランプに乗ってしまうことがある（別の IC から高速に入って目的の IC で降りるなど）。
/// そこで、経路が最初に高速道路に入る地点で切り、その地点が目的の IC なら手前までを一般道の区間とする。
/// 別の IC から入っていたら OSRM の別の経路を試す。
/// IC の中心が出口（入口）のランプの上にあって一方通行のときは、どの経路も別の IC を回ってしまうので、
/// 逆向きの経路（IC → 地点）で IC から一般道に出た地点（取り付け道路の交差点）を求め、そこまでの経路にする。
/// それでもだめなら直線距離から見積もる。
/// </summary>
public static class LocalLegs
{
    // 入口のランプは IC の中心から 1〜2 km 離れていることがある
    private const double SameIcKm = 2.0;
    // 一般道の見積もり: 直線距離の 1.4 倍を時速 25 km
    private const double DetourFactor = 1.4;
    private const double LocalKmh = 25;

    /// <summary>地点から IC の入口まで。</summary>
    public static async Task<LocalLeg> ToIcAsync(OsrmClient osrm, Place from, AccessIc ic, IReadOnlyList<AccessIc> ics, CancellationToken ct)
    {
        foreach (var route in await osrm.RouteAsync(from.Lat, from.Lon, ic.Lat, ic.Lon, 2, ct))
        {
            var entry = IndexOf(route.Steps, s => s.EntersHighway);
            if (entry < 0) return FromSteps(route.Steps);
            var at = route.Steps[entry];
            if (IsAt(at, ic, ics)) return FromSteps(route.Steps.Take(entry).ToList());
        }

        // 逆向きに IC から出て、一般道に合流する地点を探す
        var reverse = (await osrm.RouteAsync(ic.Lat, ic.Lon, from.Lat, from.Lon, 0, ct))[0];
        var exit = IndexOf(reverse.Steps, s => s.Type == "off ramp");
        if (exit >= 0 && !IsAt(reverse.Steps[exit], ic, ics)) return Estimate(from, ic);
        var join = IndexOf(reverse.Steps, s => s.IsPublicRoad, Math.Max(exit + 1, 1));
        if (join < 0) return Estimate(from, ic);
        var approach = reverse.Steps.Take(join).ToList();

        var junction = reverse.Steps[join];
        var toJunction = (await osrm.RouteAsync(from.Lat, from.Lon, junction.Lat, junction.Lon, 0, ct))[0];
        var e = IndexOf(toJunction.Steps, s => s.EntersHighway);
        if (e >= 0 && !IsAt(toJunction.Steps[e], ic, ics)) return Estimate(from, ic);
        // 合流地点が反対車線にあると最後に U ターンが入るので除く。取り付け道路の分は逆向きの経路の長さで足す
        var steps = (e >= 0 ? toJunction.Steps.Take(e) : toJunction.Steps).Where(s => s.Type != "arrive").ToList();
        while (steps.Count > 1 && steps[^1].Modifier == "uturn" && steps[^1].Distance < 500) steps.RemoveAt(steps.Count - 1);
        return FromSteps(steps, approach);
    }

    /// <summary>IC の出口から地点まで。</summary>
    public static async Task<LocalLeg> FromIcAsync(OsrmClient osrm, AccessIc ic, Place to, IReadOnlyList<AccessIc> ics, CancellationToken ct)
    {
        foreach (var route in await osrm.RouteAsync(ic.Lat, ic.Lon, to.Lat, to.Lon, 2, ct))
        {
            var exit = IndexOf(route.Steps, s => s.Type == "off ramp");
            // 出口のランプがなく、最初から高速道路でもなければ、IC の中心が一般道の上にある
            if (exit < 0 && !route.Steps.Any(s => s.IsHighway)) return FromSteps(route.Steps);
            if (exit < 0) continue;
            if (IsAt(route.Steps[exit], ic, ics)) return FromSteps(route.Steps.Skip(exit + 1).ToList());
        }

        var reverse = (await osrm.RouteAsync(to.Lat, to.Lon, ic.Lat, ic.Lon, 0, ct))[0];

        // IC の中心が入口側の道路にあると、IC から出る経路はいったん本線に乗ってしまう。
        // 逆向きの経路（地点 → IC）が IC の出口のランプを降りてくるなら、ランプを降りた先の地点から経路を引き直す
        var offRamp = reverse.Steps.Select((s, i) => (s, i)).LastOrDefault(x => x.s.Type == "off ramp" && IsAt(x.s, ic, ics));
        if (offRamp.s is not null && offRamp.i + 1 < reverse.Steps.Count)
        {
            var below = reverse.Steps[offRamp.i + 1];
            var fromRamp = (await osrm.RouteAsync(below.Lat, below.Lon, to.Lat, to.Lon, 0, ct))[0];
            if (!fromRamp.Steps.Any(s => s.EntersHighway)) return FromSteps(fromRamp.Steps);
        }

        // 逆向きに地点から IC へ向かい、一般道から取り付け道路に入る地点を探す
        var entry = IndexOf(reverse.Steps, s => s.EntersHighway);
        if (entry >= 0 && !IsAt(reverse.Steps[entry], ic, ics)) return Estimate(ic, to);
        var end = entry >= 0 ? entry : reverse.Steps.Count - 1;
        var leave = Enumerable.Range(1, Math.Max(end, 0)).LastOrDefault(i => reverse.Steps[i - 1].IsPublicRoad, -1);
        if (leave < 0) return Estimate(ic, to);
        var approach = reverse.Steps.Skip(leave).Take(end - leave).ToList();

        var junction = reverse.Steps[leave];
        var fromJunction = (await osrm.RouteAsync(junction.Lat, junction.Lon, to.Lat, to.Lon, 0, ct))[0];
        if (fromJunction.Steps.Any(s => s.EntersHighway)) return Estimate(ic, to);
        return FromSteps(fromJunction.Steps, approach);
    }

    /// <summary>経路が高速道路を使っていれば、最初に入る IC と最後に出る IC を返す。</summary>
    public static HighwayUse? FindHighwayUse(OsrmRoute route, IReadOnlyList<AccessIc> ics)
    {
        var entry = IndexOf(route.Steps, s => s.EntersHighway);
        if (entry < 0) return null;
        var exit = route.Steps.Select((s, i) => (s, i)).LastOrDefault(x => x.s.Type == "off ramp" && x.i > entry);
        // 東京 IC（東名）と用賀（首都高）のように近くに別の道路の IC があるので、入った（出る前に走っていた）道路の番号で選ぶ
        var entryRef = route.Steps.Skip(entry).Select(s => s.Ref).FirstOrDefault(r => r is not null && OsrmClient.HighwayRef().IsMatch(r));
        var exitRef = exit.s is null ? null : route.Steps.Take(exit.i).Select(s => s.Ref).LastOrDefault(r => r is not null && OsrmClient.HighwayRef().IsMatch(r));
        return new HighwayUse(Nearest(route.Steps[entry], ics, 3, entryRef), exit.s is null ? null : Nearest(exit.s, ics, 3, exitRef));
    }

    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double r = 6371.0;
        static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * r * Math.Asin(Math.Sqrt(a));
    }

    private static bool IsAt(OsrmStep step, AccessIc ic, IReadOnlyList<AccessIc> ics) =>
        DistanceKm(step.Lat, step.Lon, ic.Lat, ic.Lon) <= SameIcKm || Nearest(step, ics, SameIcKm)?.Name == ic.Name;

    private static AccessIc? Nearest(OsrmStep step, IReadOnlyList<AccessIc> ics, double maxKm, string? roadRef = null) =>
        ics.Select(i => (Ic: i, Km: DistanceKm(step.Lat, step.Lon, i.Lat, i.Lon)))
            .Where(x => x.Km <= maxKm)
            .OrderBy(x => roadRef is not null && x.Ic.Road.StartsWith(roadRef.Split(';')[0].Trim() + " ", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(x => x.Km)
            .Select(x => x.Ic)
            .FirstOrDefault();

    private static int IndexOf(IReadOnlyList<OsrmStep> steps, Func<OsrmStep, bool> pred, int start = 0)
    {
        for (var i = start; i < steps.Count; i++) if (pred(steps[i])) return i;
        return -1;
    }

    /// <summary>steps を道順にし、extra（取り付け道路など、道順には出さない部分）の時間と距離も足す。</summary>
    private static LocalLeg FromSteps(IReadOnlyList<OsrmStep> steps, IReadOnlyList<OsrmStep>? extra = null)
    {
        var all = steps.Concat(extra ?? []).ToList();
        return new(all.Sum(s => s.Duration) / 60, all.Sum(s => s.Distance) / 1000, false, steps);
    }

    private static LocalLeg Estimate(Place p, AccessIc ic) => Estimate(DistanceKm(p.Lat, p.Lon, ic.Lat, ic.Lon));

    private static LocalLeg Estimate(AccessIc ic, Place p) => Estimate(DistanceKm(p.Lat, p.Lon, ic.Lat, ic.Lon));

    private static LocalLeg Estimate(double straightKm)
    {
        var km = straightKm * DetourFactor;
        return new LocalLeg(km / LocalKmh * 60, km, true, []);
    }
}
