using System.Collections.Concurrent;
using System.Text.Json;
using ModelContextProtocol;

namespace HighwayAccessMcp;

/// <summary>住所を緯度・経度にした結果。Title は見つかった住所（丁目・番地までのことが多い）。</summary>
public sealed record GeocodeResult(string Title, double Lat, double Lon);

/// <summary>国土地理院の住所検索 API（msearch.gsi.go.jp）で住所を緯度・経度にする。キーは要らない。</summary>
public sealed class Geocoder(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "gsi";
    public const string BaseUrl = "https://msearch.gsi.go.jp/";

    // 同じ住所を何度も送らないよう、起動中は覚えておく
    private readonly ConcurrentDictionary<string, GeocodeResult> _cache = new();

    public async Task<GeocodeResult> GeocodeAsync(string address, CancellationToken ct)
    {
        var q = address.Trim();
        if (_cache.TryGetValue(q, out var cached)) return cached;

        var http = httpClientFactory.CreateClient(HttpClientName);
        string body;
        try
        {
            body = await http.GetStringAsync("address-search/AddressSearch?q=" + Uri.EscapeDataString(q), ct);
        }
        catch (HttpRequestException ex)
        {
            throw new McpException($"住所検索（国土地理院）に接続できませんでした: {ex.Message}");
        }

        // 応答は GeoJSON の Feature の配列。座標は [経度, 緯度]
        using var doc = JsonDocument.Parse(body);
        foreach (var f in doc.RootElement.EnumerateArray())
        {
            if (f.TryGetProperty("geometry", out var g) && g.TryGetProperty("coordinates", out var c) && c.GetArrayLength() >= 2
                && f.TryGetProperty("properties", out var p) && p.TryGetProperty("title", out var t))
            {
                var result = new GeocodeResult(t.GetString() ?? q, c[1].GetDouble(), c[0].GetDouble());
                _cache[q] = result;
                return result;
            }
        }
        throw new McpException($"「{address}」の場所が見つかりませんでした。都道府県から書くか、「緯度,経度」で指定してください。");
    }
}
