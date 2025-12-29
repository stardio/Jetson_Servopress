using LS_Ethercat.Services;

var builder = WebApplication.CreateBuilder(args);

// Ensure static web assets (_framework/blazor.server.js) are mapped even outside 'dotnet run'.
builder.WebHost.UseStaticWebAssets();

builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddSingleton<EtherCATService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

app.UseStaticFiles();

app.UseRouting();

app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

Console.WriteLine("╔═══════════════════════════════════════════════╗");
Console.WriteLine("║  L7NH 서보드라이브 웹 제어 서버 시작!        ║");
Console.WriteLine("║  URL: http://localhost:5000                   ║");
Console.WriteLine("╚═══════════════════════════════════════════════╝");

app.Run("http://localhost:5000");