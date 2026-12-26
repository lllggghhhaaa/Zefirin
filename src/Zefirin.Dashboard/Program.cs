using Zefirin.Dashboard;
using Zefirin.Dashboard.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using WaxUI;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<Routes>("#app");
builder.RootComponents.Add<FontMap>("head::after");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddWaxUI();
builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<KeySession>();
builder.Services.AddScoped<AuthenticationStateProvider>(services => services.GetRequiredService<KeySession>());
builder.Services.AddScoped(_ => new HttpClient
{
    // The API is at the top of the address that this page came from.
    BaseAddress = new Uri(new Uri(builder.HostEnvironment.BaseAddress), "/"),
    Timeout = TimeSpan.FromMinutes(30), // Completing a large upload reads the whole file once.
});
builder.Services.AddScoped<ZefirinClient>();
builder.Services.AddScoped<Preferences>();

var app = builder.Build();
await app.Services.GetRequiredService<Preferences>().LoadAsync();
await app.RunAsync();
