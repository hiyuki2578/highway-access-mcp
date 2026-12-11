using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using HighwayAccessMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// stdio transport では stdout が JSON-RPC 専用なので、ログはすべて stderr に出す
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Information);

void AddClient(string name, string? baseUrl) =>
    builder.Services
        .AddHttpClient(name, http =>
        {
            if (baseUrl is not null) http.BaseAddress = new Uri(baseUrl);
            http.Timeout = TimeSpan.FromSeconds(30);
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; highway-access-mcp)");
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        });

// IC の一覧は NEXCO 西日本（名前・注意書き）とドライブコンパス（座標）から読む
AddClient(IcCatalog.WestClientName, IcCatalog.WestBaseUrl);
AddClient(IcCatalog.CentralClientName, IcCatalog.CentralBaseUrl);
AddClient(Geocoder.HttpClientName, Geocoder.BaseUrl);
// 自前の OSRM サーバーに向けられるよう、OSRM_BASE_URL で接続先を変えられるようにしておく
AddClient(OsrmClient.HttpClientName, Environment.GetEnvironmentVariable("OSRM_BASE_URL") is { Length: > 0 } osrm
    ? osrm.TrimEnd('/') + "/"
    : OsrmClient.BaseUrl);

builder.Services.AddSingleton<IcCatalog>();
builder.Services.AddSingleton<Geocoder>();
builder.Services.AddSingleton<OsrmClient>();
builder.Services.AddSingleton<PlaceResolver>();

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly(serializerOptions: new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        // 日本語を \uXXXX にエスケープするとトークンを無駄に消費するのでそのまま出す
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    });

await builder.Build().RunAsync();
