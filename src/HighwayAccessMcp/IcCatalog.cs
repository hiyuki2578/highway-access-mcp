using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace HighwayAccessMcp;

/// <summary>
/// 乗り降りできる IC の 1 件。Name は nexco-mcp の search_highway_route にそのまま渡せる名前（NEXCO 西日本のサイトの名前）。
/// Note は出入りできる方向の制限などの注意書き。
/// </summary>
public sealed record AccessIc(string Name, string Code, string Road, string Company, double Lat, double Lon, string? Note)
{
    public bool IsSmart => Name.Contains("スマート", StringComparison.Ordinal);
}

/// <summary>
/// 全国の IC の一覧。座標と管轄の会社は NEXCO 中日本のドライブコンパス（json/icdata.json）、
/// 名前と注意書きは NEXCO 西日本の「高速料金・ルート検索」（route_master_vNNN.js）から読み、名前と道路で突き合わせる。
/// </summary>
public sealed partial class IcCatalog(IHttpClientFactory httpClientFactory, ILogger<IcCatalog> logger)
{
    public const string WestClientName = "west";
    public const string WestBaseUrl = "https://search.w-nexco.co.jp/";
    public const string CentralClientName = "central";
    public const string CentralBaseUrl = "https://dc.c-nexco.co.jp/";

    // 開通やサイト改修で変わるので、半日で読み直す
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private Catalog? _catalog;
    private DateTime _loadedAt;

    private sealed record Catalog(IcMaster West, IReadOnlyList<AccessIc> Ics, ILookup<string, AccessIc> ByCode);

    [GeneratedRegex(@"/js_navi/route_master_v\d+\.js[^""']*")]
    private static partial Regex MasterScriptPattern();

    public async Task<IReadOnlyList<AccessIc>> GetIcsAsync(CancellationToken ct) => (await LoadAsync(ct)).Ics;

    /// <summary>IC 名（または IC コード）を 1 つの IC に決める。決められなければ候補を添えてエラーにする。</summary>
    public async Task<AccessIc> ResolveAsync(string query, string role, CancellationToken ct)
    {
        var catalog = await LoadAsync(ct);
        var west = catalog.West.Resolve(query, role);
        return catalog.ByCode[west.Code].FirstOrDefault()
            ?? throw new McpException($"{role}「{west.Name}」の位置が分かりません（ドライブコンパスの IC 一覧に見つかりませんでした）。");
    }

    private async Task<Catalog> LoadAsync(CancellationToken ct)
    {
        if (_catalog is { } cached && DateTime.UtcNow - _loadedAt < Lifetime) return cached;
        await _lock.WaitAsync(ct);
        try
        {
            if (_catalog is { } again && DateTime.UtcNow - _loadedAt < Lifetime) return again;

            var westTask = LoadWestAsync(ct);
            var centralTask = LoadCentralAsync(ct);
            var west = await westTask;
            var (central, roads) = await centralTask;

            var westByName = west.Ics.ToLookup(i => Key(i.Name));
            var ics = new List<AccessIc>();
            foreach (var c in central)
            {
                // 一般道（会社 900）や無料になった旧有料道路（県道松戸野田線など）の出入口は、高速道路の IC ではないので除く
                var road = roads.GetValueOrDefault(c.Road, "");
                if (c.Company == "900" || road.StartsWith("県道", StringComparison.Ordinal) || road.StartsWith("国道", StringComparison.Ordinal)) continue;
                // 同じ IC が道路ごとに何件も入っていることがあるので、NEXCO 西日本の名前で 1 件にまとめる
                var w = ToWest(west, westByName, c);
                var name = w?.Name ?? c.Name;
                if (ics.Any(i => i.Name == name && Math.Abs(i.Lat - c.Lat) < 0.01 && Math.Abs(i.Lon - c.Lon) < 0.01)) continue;
                ics.Add(new AccessIc(name, w?.Code ?? c.Code, road.Length > 0 ? road : w?.Road ?? "", CompanyName(c.Company), c.Lat, c.Lon, w?.Note));
            }
            if (ics.Count == 0) throw new McpException("IC の一覧を読めませんでした。サイトが改修された可能性があります。");
            logger.LogInformation("IC の一覧を読み込みました（{Count} 件）", ics.Count);

            _catalog = new Catalog(west, ics, ics.ToLookup(i => i.Code));
            _loadedAt = DateTime.UtcNow;
            return _catalog;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IcMaster> LoadWestAsync(CancellationToken ct)
    {
        var http = httpClientFactory.CreateClient(WestClientName);
        // ファイル名にバージョンが入るので、トップページから今のファイル名を拾う
        var top = await GetStringAsync(http, "", ct);
        var path = MasterScriptPattern().Match(top) is { Success: true } m
            ? m.Value
            : throw new McpException("IC の一覧（route_master_vNNN.js）の場所がトップページから見つかりませんでした。サイトが改修された可能性があります。");
        return IcMaster.Parse(await GetStringAsync(http, path.TrimStart('/'), ct));
    }

    private sealed record CentralIc(string Code, string Name, string Road, string Company, double Lat, double Lon);

    private async Task<(List<CentralIc> Ics, Dictionary<string, string> Roads)> LoadCentralAsync(CancellationToken ct)
    {
        var http = httpClientFactory.CreateClient(CentralClientName);
        using var doc = JsonDocument.Parse(await GetStringAsync(http, "json/icdata.json", ct));

        // 1 件は [道路コード, IC コード, 名前, 読み, 会社, 種類, 緯度, 経度, 地域] の形。種類は 1 が乗り降りできる IC、0 が JCT など
        var ics = new List<CentralIc>();
        foreach (var ic in Array(doc.RootElement, "icData"))
        {
            if (ic.GetArrayLength() < 8 || ic[5].GetString() != "1") continue;
            if (ic[0].GetString() is { } road && ic[1].GetString() is { } code && ic[2].GetString() is { } name && ic[4].GetString() is { } company
                && Coordinate(ic[6]) is { } lat && Coordinate(ic[7]) is { } lon)
                ics.Add(new CentralIc(code, name, road, company, lat, lon));
        }
        // 道路は [道路コード, 正式名, 略称, 会社] の形
        var roads = new Dictionary<string, string>();
        foreach (var r in Array(doc.RootElement, "rosenData"))
        {
            if (r.GetArrayLength() >= 3 && r[0].GetString() is { } code && r[2].GetString() is { } shortName) roads.TryAdd(code, shortName);
        }
        if (ics.Count == 0) throw new McpException("ドライブコンパスの IC の一覧を読めませんでした。サイトが改修された可能性があります。");
        return (ics, roads);
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static double? Coordinate(JsonElement e) =>
        double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v != 0 ? v : null;

    private static string Key(string name) => IcMaster.Normalize(IcMaster.BaseName(name));

    private static string RoadOf(string code) => code.Length >= 4 ? code[..4] : code;

    // IC コードの付け方（道路 4 桁 + 位置 3 桁）は同じだが、同じ IC でコードが違うことがあるので、
    // コードと名前がそろうものを優先し、そろわなければ名前（括弧の前）と道路コードで探す
    private static Ic? ToWest(IcMaster west, ILookup<string, Ic> westByName, CentralIc c)
    {
        if (west.FindByCode(c.Code) is { } same && Key(same.Name) == Key(c.Name)) return same;
        var byName = westByName[Key(c.Name)].ToList();
        if (byName.FirstOrDefault(i => RoadOf(i.Code) == c.Road) is { } onRoad) return onRoad;
        return byName.Count == 1 ? byName[0] : null;
    }

    private static string CompanyName(string code) => code switch
    {
        "101" => "NEXCO 東日本",
        "102" => "NEXCO 中日本",
        "103" => "NEXCO 西日本",
        "104" => "本州四国連絡高速道路",
        "201" => "首都高速道路",
        "301" => "阪神高速道路",
        _ => "その他の道路会社",
    };

    private static async Task<string> GetStringAsync(HttpClient http, string path, CancellationToken ct)
    {
        try
        {
            using var res = await http.GetAsync(path, ct);
            res.EnsureSuccessStatusCode();
            return await res.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new McpException($"IC の一覧を読めませんでした（{http.BaseAddress}{path}）: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpException($"IC の一覧の読み込みがタイムアウトしました（{http.BaseAddress}{path}）。");
        }
    }
}
