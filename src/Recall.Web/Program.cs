using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

using Recall.Web;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

builder.Services.AddScoped<Browser>();
builder.Services.AddScoped<ApiClient>();
builder.Services.AddScoped<WorkspaceState>();
builder.Services.AddFluentUIComponents();
WebAssemblyHost host = builder.Build();
InteropJson.GetOptions((JSRuntime)host.Services.GetRequiredService<IJSRuntime>())
    .TypeInfoResolverChain.Add(InteropJson.Default);
await host.RunAsync();
