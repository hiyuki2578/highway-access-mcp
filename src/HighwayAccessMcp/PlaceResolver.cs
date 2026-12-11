using System.Globalization;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace HighwayAccessMcp;

/// <summary>地点。IC を指定したときは Ic に入る。</summary>
public sealed record Place(string Label, double Lat, double Lon, AccessIc? Ic = null);

/// <summary>
/// ツールに渡された地点の文字列を緯度・経度にする。
/// 「自宅」（または省略）は環境変数 HIGHWAY_ACCESS_HOME、「35.81,139.97」は緯度・経度、「柏IC」のように IC・インターで終わるものは IC、
/// それ以外は住所として国土地理院の住所検索で調べる。
/// </summary>
public sealed partial class PlaceResolver(Geocoder geocoder, IcCatalog catalog)
{
    public const string HomeVariable = "HIGHWAY_ACCESS_HOME";

    [GeneratedRegex(@"^\s*(-?\d+(?:\.\d+)?)\s*[,，]\s*(-?\d+(?:\.\d+)?)\s*$")]
    private static partial Regex LatLonPattern();

    [GeneratedRegex(@"(IC|ＩＣ|インター|インターチェンジ)\s*$|^\s*IC\s*[:：]", RegexOptions.IgnoreCase)]
    private static partial Regex IcPattern();

    public static bool IsHome(string? input) =>
        string.IsNullOrWhiteSpace(input) || input.Trim() is "自宅" or "家" or "home" or "Home";

    public async Task<Place> ResolveAsync(string? input, string role, CancellationToken ct)
    {
        if (IsHome(input))
        {
            var home = Environment.GetEnvironmentVariable(HomeVariable);
            if (string.IsNullOrWhiteSpace(home))
                throw new McpException($"自宅が登録されていません。MCP サーバーの環境変数 {HomeVariable} に「緯度,経度」か住所を設定するか、{role}を住所で指定してください。");
            var p = await ResolveAsync(home, role, ct);
            return p with { Label = "自宅" };
        }

        var q = input!.Trim();
        if (LatLonPattern().Match(q) is { Success: true } m)
        {
            var lat = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var lon = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (lat is < 20 or > 46 || lon is < 122 or > 154)
                throw new McpException($"{role}「{q}」は日本の範囲の緯度・経度ではありません。「緯度,経度」の順で指定してください。");
            return new Place(q, lat, lon);
        }

        if (IcPattern().IsMatch(q))
        {
            var name = Regex.Replace(q, @"^\s*IC\s*[:：]\s*", "", RegexOptions.IgnoreCase);
            var ic = await catalog.ResolveAsync(name, role, ct);
            return new Place(ic.Name + (ic.Name.EndsWith("IC", StringComparison.Ordinal) ? "" : " IC"), ic.Lat, ic.Lon, ic);
        }

        var g = await geocoder.GeocodeAsync(q, ct);
        return new Place(g.Title, g.Lat, g.Lon);
    }
}
