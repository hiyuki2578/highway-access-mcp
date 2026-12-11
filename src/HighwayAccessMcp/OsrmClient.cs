using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace HighwayAccessMcp;

/// <summary>OSRM の経路の 1 区切り（曲がる・合流するなどの操作から次の操作まで）。秒・メートルで持つ。</summary>
public sealed record OsrmStep(
    string Type,
    string? Modifier,
    string Name,
    string? Ref,
    string? Destinations,
    double Distance,
    double Duration,
    double Lat,
    double Lon)
{
    /// <summary>高速道路（都市高速を含む）に入る操作か。入口のランプか、道路番号が E・C で始まる道路に出るところ。</summary>
    public bool EntersHighway => Type == "on ramp" || IsHighway;

    public bool IsHighway => Ref is { } r && OsrmClient.HighwayRef().IsMatch(r)
        || Name.Contains("自動車道", StringComparison.Ordinal) || Name.StartsWith("首都高", StringComparison.Ordinal);

    /// <summary>
    /// 番号のある一般道（国道・都道府県道）か。IC の取り付け道路やランプは番号がない
    /// （「十余二橋」のように名前だけ付いていることはあるので、名前では判定しない）。
    /// </summary>
    public bool IsPublicRoad => !IsHighway && Type is not ("on ramp" or "off ramp") && Ref is { Length: > 0 };
}

public sealed record OsrmRoute(double Distance, double Duration, IReadOnlyList<OsrmStep> Steps);

/// <summary>
/// OSRM（既定は公開のデモサーバー router.project-osrm.org）で、OpenStreetMap の道路データから車の経路を調べる。
/// 渋滞は入らない。デモサーバーは 1 秒に 1 回までの決まりなので、間を空けて呼ぶ。
/// デモサーバーでは「高速道路を通らない」指定（exclude）が使えないので、呼び出し側で経路の高速道路の部分を切り取る。
/// </summary>
public sealed partial class OsrmClient(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "osrm";
    public const string BaseUrl = "https://router.project-osrm.org/";

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1.1);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTime _lastRequest = DateTime.MinValue;

    [GeneratedRegex(@"^\s*[EC]\d")]
    internal static partial Regex HighwayRef();

    /// <summary>from から to への経路。alternatives が 0 より大きければ別の経路も返す（OSRM が見つけた分だけ）。</summary>
    public async Task<IReadOnlyList<OsrmRoute>> RouteAsync(double fromLat, double fromLon, double toLat, double toLon, int alternatives, CancellationToken ct)
    {
        var coords = string.Create(CultureInfo.InvariantCulture, $"{fromLon:0.######},{fromLat:0.######};{toLon:0.######},{toLat:0.######}");
        var alt = alternatives > 0 ? alternatives.ToString(CultureInfo.InvariantCulture) : "false";
        var body = await GetAsync($"route/v1/driving/{coords}?overview=false&steps=true&alternatives={alt}", ct);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var code = root.TryGetProperty("code", out var c) ? c.GetString() : null;
        if (code == "NoRoute") throw new McpException("車で通れる経路が見つかりませんでした（島や海の上などを指定していないか確かめてください）。");
        if (code != "Ok")
            throw new McpException($"経路を調べられませんでした（OSRM: {code} {(root.TryGetProperty("message", out var m) ? m.GetString() : "")}）。");

        var routes = new List<OsrmRoute>();
        foreach (var r in root.GetProperty("routes").EnumerateArray())
        {
            var steps = new List<OsrmStep>();
            foreach (var leg in r.GetProperty("legs").EnumerateArray())
            foreach (var s in leg.GetProperty("steps").EnumerateArray())
            {
                var man = s.GetProperty("maneuver");
                var loc = man.GetProperty("location");
                steps.Add(new OsrmStep(
                    Type: man.GetProperty("type").GetString() ?? "",
                    Modifier: man.TryGetProperty("modifier", out var mod) ? mod.GetString() : null,
                    Name: s.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    Ref: s.TryGetProperty("ref", out var rf) ? rf.GetString() : null,
                    Destinations: s.TryGetProperty("destinations", out var d) ? d.GetString() : null,
                    Distance: s.GetProperty("distance").GetDouble(),
                    Duration: s.GetProperty("duration").GetDouble(),
                    Lat: loc[1].GetDouble(),
                    Lon: loc[0].GetDouble()));
            }
            routes.Add(new OsrmRoute(r.GetProperty("distance").GetDouble(), r.GetProperty("duration").GetDouble(), steps));
        }
        return routes;
    }

    private async Task<string> GetAsync(string path, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var wait = _lastRequest + Interval - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _lastRequest = DateTime.UtcNow;

            var http = httpClientFactory.CreateClient(HttpClientName);
            using var res = await http.GetAsync(path, ct);
            // 経路がないときなどは 400 で JSON が返るので、本文を読んで呼び出し側で判定する
            if ((int)res.StatusCode == 429) throw new McpException("OSRM のサーバーが混んでいます（429）。少し待ってからもう一度試してください。");
            return await res.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new McpException($"OSRM に接続できませんでした: {ex.GetBaseException().Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpException("OSRM の応答がタイムアウトしました。");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>1 区切りの操作を日本語の案内文にする。</summary>
    public static string Instruction(OsrmStep s)
    {
        var dir = s.Modifier switch
        {
            "left" => "左",
            "right" => "右",
            "slight left" => "斜め左",
            "slight right" => "斜め右",
            "sharp left" => "大きく左",
            "sharp right" => "大きく右",
            "uturn" => "U ターン",
            "straight" => "直進",
            _ => null,
        };
        var road = RoadLabel(s);
        var onto = road is null ? "" : $"{road}へ";
        var toward = s.Destinations is { Length: > 0 } d ? $"（{d} 方面）" : "";
        return s.Type switch
        {
            "depart" => road is null ? "出発" : $"{road}を出発",
            "arrive" => "到着",
            "turn" or "end of road" when dir == "U ターン" => $"U ターンして{onto}",
            "turn" => dir is null or "直進" ? $"直進して{onto}" : $"{dir}折して{onto}",
            "end of road" => $"突き当たりを{dir ?? ""}折して{onto}",
            "new name" => road is null ? "道なりに進む" : $"道なりに{road}を進む",
            "continue" => dir is null or "直進" ? $"道なりに進む{(road is null ? "" : $"（{road}）")}" : $"{dir}方向へ続く{(road is null ? "" : $"（{road}）")}",
            "fork" => $"分かれ道を{dir ?? ""}へ{toward}",
            "merge" => road is null ? $"合流{toward}" : $"{road}に合流{toward}",
            "on ramp" => $"入口のランプへ{toward}",
            "off ramp" => $"出口のランプで降りる{toward}",
            "roundabout" or "rotary" or "exit roundabout" or "exit rotary" => $"ロータリーを抜けて{onto}",
            "notification" => road is null ? "道なりに進む" : $"道なりに{road}を進む",
            _ => $"{dir ?? "進む"}{(road is null ? "" : $"（{road}）")}",
        } + (s.Type is "turn" or "end of road" && toward.Length > 0 ? toward : "");
    }

    /// <summary>道路の呼び名。名前と道路番号があれば両方（例: 松戸野田線（県道 5））。</summary>
    public static string? RoadLabel(OsrmStep s)
    {
        var name = s.Name.Trim();
        var number = s.Ref?.Trim() switch
        {
            null or "" => null,
            var r when HighwayRef().IsMatch(r) => r,
            // 日本の OSM では国道も都道府県道も番号だけなので、100 番未満でも国道とは限らない。番号だけ添える
            var r => $"{r} 号",
        };
        return (name.Length > 0, number) switch
        {
            (true, null) => name,
            (true, { } n) => $"{name}（{n}）",
            (false, { } n) => n,
            _ => null,
        };
    }
}
