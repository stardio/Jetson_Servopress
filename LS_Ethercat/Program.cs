using LS_Ethercat.Services;

var builder = WebApplication.CreateBuilder(args);
bool backendOnly = builder.Configuration.GetValue<bool>("BackendOnly")
    || string.Equals(Environment.GetEnvironmentVariable("BACKEND_ONLY"), "true", StringComparison.OrdinalIgnoreCase);

if (!backendOnly)
{
    builder.WebHost.UseStaticWebAssets();
    builder.Services.AddRazorPages();
    builder.Services.AddServerSideBlazor();
}
builder.Services.AddSingleton<EtherCATService>();
builder.Services.AddHttpClient<JetsonApiClient>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

if (!backendOnly)
{
    app.UseStaticFiles();
}

app.UseRouting();
app.MapBackendApi();

if (!backendOnly)
{
    app.MapBlazorHub();
    app.MapFallbackToPage("/_Host");
}

Console.WriteLine("╔═══════════════════════════════════════════════╗");
Console.WriteLine(backendOnly
    ? "║  L7NH EtherCAT Backend Mode 시작!            ║"
    : "║  L7NH 서보드라이브 웹 제어 서버 시작!        ║");
var listenUrlRaw = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
if (string.IsNullOrWhiteSpace(listenUrlRaw))
{
    listenUrlRaw = backendOnly ? "http://0.0.0.0:5000" : "http://localhost:5000";
}

var listenUrls = listenUrlRaw
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .ToArray();

if (listenUrls.Length == 0)
{
    listenUrls = new[] { backendOnly ? "http://0.0.0.0:5000" : "http://localhost:5000" };
}

app.Urls.Clear();
foreach (var url in listenUrls)
{
    app.Urls.Add(url);
}

Console.WriteLine($"║  URL: {string.Join(",", listenUrls),-37}║");
Console.WriteLine("╚═══════════════════════════════════════════════╝");

app.Run();