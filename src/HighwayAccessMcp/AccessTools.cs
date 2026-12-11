using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace HighwayAccessMcp;

[McpServerToolType]
public sealed class AccessTools(PlaceResolver places, IcCatalog catalog, OsrmClient osrm)
{
    public const string FavoritesVariable = "HIGHWAY_ACCESS_FAVORITE_ICS";
    public const string ExcludesVariable = "HIGHWAY_ACCESS_EXCLUDE_ICS";

    // 高速道路の区間の見積もり: IC から相手の地点までの直線距離の 1.25 倍を時速 85 km
    private const double HighwayDetourFactor = 1.25;
    private const double HighwayKmh = 85;
    // いつも使う IC は、この距離までなら近くなくても候補に入れる
    private const double FavoriteMaxKm = 60;

    [McpServerTool(Name = "find_access_ics", ReadOnly = true, Idempotent = true)]
    [Description("""
        住所（省略すると自宅）から行きやすい高速道路の IC を探す。直線距離で近い IC を候補にし、
        OSRM（OpenStreetMap の道路データ）で一般道を走る時間と距離を調べて並べる。渋滞は入らない。
        mode=entry（既定）は高速に乗る IC（地点 → IC の入口）、mode=exit は高速を降りる IC（IC の出口 → 地点）。

        toward を渡すと、高速道路で向かう先（exit なら来る元）までの時間も直線距離から見積もって足し、合計の短い順に並べる。
        いちばん近い IC が向かう先と反対側にあるときに、一つ先の IC から乗る方が早いことが分かる。
        同時に、OSRM が地点と toward の間で実際に選んだ経路の入口・出口の IC も osrm_route に返す。
        正確な料金と高速道路の所要時間は、返した name を nexco-mcp の search_highway_route に渡して調べる。

        note には出入りできる方向の制限（ハーフ IC など）が入るので、向かう向きに乗れるか確かめる。
        OSRM の公開サーバーは 1 秒に 1 回までなので、候補の数だけ秒数がかかる（既定で 10 秒ほど）。

        例: 「自宅から名古屋方面に行くときの IC」→ toward="名古屋市"
            「富士スピードウェイの最寄りの IC」→ place="静岡県駿東郡小山町中日向694", mode="exit"
        """)]
    public async Task<object> FindAccessIcs(
        [Description("地点。住所、「緯度,経度」、または「自宅」（省略時は自宅）")] string? place = null,
        [Description("mode=entry では高速で向かう先、mode=exit では来る元（住所・「緯度,経度」・「〇〇IC」・「自宅」）。省略すると一般道の時間だけで並べる")] string? toward = null,
        [Description("entry=高速に乗る IC（既定）, exit=高速を降りる IC")] string mode = "entry",
        [Description("返す IC の数 (1〜8)。既定 5")] int count = 5,
        [Description("false ならスマート IC を除く（ETC 専用で、車種や時間の制限があることがある）")] bool include_smart = true,
        [Description("候補から除く IC の名前")] string[]? exclude = null,
        CancellationToken ct = default)
    {
        var isExit = mode switch
        {
            "entry" => false,
            "exit" => true,
            _ => throw new McpException($"mode「{mode}」は使えません。entry か exit を指定してください。"),
        };
        if (count is < 1 or > 8) throw new McpException("count は 1〜8 で指定してください。");

        var origin = await places.ResolveAsync(place, "place", ct);
        var other = string.IsNullOrWhiteSpace(toward) ? null : await places.ResolveAsync(toward, "toward", ct);
        var ics = await catalog.GetIcsAsync(ct);

        var excluded = Split(exclude).Concat(Split(Environment.GetEnvironmentVariable(ExcludesVariable)))
            .Select(Key).ToHashSet();
        var favorites = Split(Environment.GetEnvironmentVariable(FavoritesVariable)).Select(Key).ToHashSet();
        bool Usable(AccessIc ic) => !excluded.Contains(Key(ic.Name)) && (include_smart || !ic.IsSmart);
        double Straight(AccessIc ic) => LocalLegs.DistanceKm(origin.Lat, origin.Lon, ic.Lat, ic.Lon);

        // 直線距離で近いものに、いつも使う IC を足して候補にする
        var candidates = ics.Where(Usable).OrderBy(Straight).Take(Math.Min(count + 3, 10))
            .Concat(ics.Where(ic => Usable(ic) && favorites.Contains(Key(ic.Name)) && Straight(ic) <= FavoriteMaxKm))
            .DistinctBy(ic => ic.Name)
            .ToList();

        var rows = new List<(AccessIc Ic, LocalLeg Leg, double? HighwayMinutes)>();
        foreach (var ic in candidates)
        {
            var leg = isExit
                ? await LocalLegs.FromIcAsync(osrm, ic, origin, ics, ct)
                : await LocalLegs.ToIcAsync(osrm, origin, ic, ics, ct);
            double? highway = other is null
                ? null
                : LocalLegs.DistanceKm(ic.Lat, ic.Lon, other.Lat, other.Lon) * HighwayDetourFactor / HighwayKmh * 60;
            rows.Add((ic, leg, highway));
        }

        var ranked = rows.OrderBy(r => r.Leg.Minutes + (r.HighwayMinutes ?? 0)).Take(count).ToList();

        object? osrmRoute = null;
        if (other is not null)
        {
            var (from, to) = isExit ? (other, origin) : (origin, other);
            var route = (await osrm.RouteAsync(from.Lat, from.Lon, to.Lat, to.Lon, 0, ct))[0];
            var use = LocalLegs.FindHighwayUse(route, ics);
            osrmRoute = new
            {
                From = from.Label,
                To = to.Label,
                Minutes = Round(route.Duration / 60),
                Km = Round(route.Distance / 1000),
                EntryIc = use?.Entry?.Name,
                ExitIc = use?.Exit?.Name,
                Note = use is null ? "OSRM の経路は高速道路を使っていない。" : "OSRM は料金を考えずに速い道を選ぶので、有料道路の使い方は nexco-mcp の結果と違うことがある。",
            };
        }

        return new
        {
            Place = Describe(origin),
            Toward = other is null ? null : Describe(other),
            Mode = isExit ? "exit（IC の出口 → 地点）" : "entry（地点 → IC の入口）",
            Ics = ranked.Select(r => new
            {
                r.Ic.Name,
                r.Ic.Road,
                r.Ic.Company,
                Smart = r.Ic.IsSmart ? true : (bool?)null,
                Favorite = favorites.Contains(Key(r.Ic.Name)) ? true : (bool?)null,
                Note = r.Ic.Note,
                StraightKm = Round(Straight(r.Ic)),
                LocalKm = Round(r.Leg.Km),
                LocalMinutes = Round(r.Leg.Minutes),
                LocalEstimated = r.Leg.Estimated ? true : (bool?)null,
                HighwayMinutesEstimate = r.HighwayMinutes is { } h ? Round(h) : (double?)null,
                TotalMinutesEstimate = r.HighwayMinutes is { } t ? Round(r.Leg.Minutes + t) : (double?)null,
            }).ToList(),
            OsrmRoute = osrmRoute,
            Note = "local_minutes は OSRM の一般道の所要時間（渋滞なし。信号や混雑で実際は 1.2〜1.5 倍ほどかかる）。"
                + "local_estimated=true は OSRM の経路が別の IC から高速に入ってしまったため、直線距離から見積もった値。"
                + (other is null ? "" : "highway_minutes_estimate は IC から toward までの直線距離から見積もった目安で、比べるためだけの値。正確な時間と料金は search_highway_route で調べる。"),
        };
    }

    [McpServerTool(Name = "get_drive_directions", ReadOnly = true, Idempotent = true)]
    [Description("""
        車の道順（曲がる場所と道路名）を、OSRM（OpenStreetMap の道路データ）で調べる。渋滞は入らない。
        from / to は住所、「緯度,経度」、「自宅」、または「〇〇IC」。
        to が IC なら IC の入口（高速に入るところ）まで、from が IC なら IC の出口（一般道に降りたところ）からの道順を返す。
        自宅から IC まで、IC から目的地までの一般道の案内に使う。高速道路の区間は nexco-mcp の search_highway_route で調べる。
        IC を指定しない地点どうしでは、OSRM が高速道路を使う経路を選ぶこともある（highway に入口・出口の IC を返す）。

        例: 「自宅から柏 IC までの道順」→ from="自宅", to="柏IC"
            「御殿場 IC から富士スピードウェイまで」→ from="御殿場IC", to="静岡県駿東郡小山町中日向694"
        """)]
    public async Task<object> GetDriveDirections(
        [Description("出発地（住所・「緯度,経度」・「自宅」・「〇〇IC」）")] string from,
        [Description("目的地（住所・「緯度,経度」・「自宅」・「〇〇IC」）")] string to,
        CancellationToken ct = default)
    {
        var a = await places.ResolveAsync(from, "from", ct);
        var b = await places.ResolveAsync(to, "to", ct);
        if (a.Ic is not null && b.Ic is not null)
            throw new McpException("IC から IC までは高速道路の区間なので、nexco-mcp の search_highway_route で調べてください。");

        var ics = await catalog.GetIcsAsync(ct);
        LocalLeg leg;
        HighwayUse? highway = null;
        if (b.Ic is { } toIc)
        {
            leg = await LocalLegs.ToIcAsync(osrm, a, toIc, ics, ct);
        }
        else if (a.Ic is { } fromIc)
        {
            leg = await LocalLegs.FromIcAsync(osrm, fromIc, b, ics, ct);
        }
        else
        {
            var route = (await osrm.RouteAsync(a.Lat, a.Lon, b.Lat, b.Lon, 0, ct))[0];
            leg = new LocalLeg(route.Duration / 60, route.Distance / 1000, false, route.Steps);
            highway = LocalLegs.FindHighwayUse(route, ics);
        }
        if (leg.Estimated)
            throw new McpException($"OSRM で {a.Label} から {b.Label} までの一般道の経路を切り出せませんでした（別の IC から高速に入る経路しか見つからない）。"
                + $"直線距離からの見積もりは約 {Round(leg.Km)} km・{Round(leg.Minutes)} 分です。");

        var steps = leg.Steps.Where(s => s.Distance > 0 || (s.Type == "arrive" && b.Ic is null)).ToList();
        if (b.Ic is not null) steps.Add(new OsrmStep("arrive", null, "", null, null, 0, 0, b.Lat, b.Lon));

        return new
        {
            From = Describe(a),
            To = Describe(b),
            Km = Round(leg.Km),
            Minutes = Round(leg.Minutes),
            Highway = highway is null ? null : new { EntryIc = highway.Entry?.Name, ExitIc = highway.Exit?.Name },
            Steps = steps.Select(s => new
            {
                Instruction = s.Type == "arrive" && b.Ic is not null ? $"{b.Label} の入口に到着" : OsrmClient.Instruction(s),
                Distance = s.Type == "arrive" ? null : FormatDistance(s.Distance),
                Minutes = s.Type == "arrive" ? (double?)null : Round(s.Duration / 60),
            }).ToList(),
            Note = "所要時間は OSRM の見積もり（渋滞・信号待ちなし）。道路名は OpenStreetMap のもので、案内板の表記と違うことがある。"
                + (b.Ic is not null ? $" {b.Label} の入口（高速道路に入るランプ）までの道順。" : "")
                + (a.Ic is not null ? $" {a.Label} の出口を降りたところからの道順。" : ""),
        };
    }

    private static object Describe(Place p) => new { p.Label, Lat = Math.Round(p.Lat, 5), Lon = Math.Round(p.Lon, 5) };

    private static IEnumerable<string> Split(IEnumerable<string>? values) =>
        (values ?? []).SelectMany(v => v.Split([',', '、', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static IEnumerable<string> Split(string? value) => Split(value is null ? null : [value]);

    private static string Key(string name) =>
        Regex.Replace(IcMaster.Normalize(name), "(IC|インターチェンジ|インター)$", "");

    private static double Round(double v) => Math.Round(v, 1);

    private static string FormatDistance(double meters) =>
        meters >= 1000 ? $"{meters / 1000:0.0} km" : $"{Math.Round(meters / 10) * 10:0} m";
}
