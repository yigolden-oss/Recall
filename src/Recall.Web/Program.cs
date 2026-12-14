using Microsoft.FluentUI.AspNetCore.Components;

using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Recall.Web;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

builder.Services.AddFluentUIComponents();
var host = builder.Build();
InteropJson.GetOptions((Microsoft.JSInterop.JSRuntime)host.Services.GetRequiredService<Microsoft.JSInterop.IJSRuntime>())
    .TypeInfoResolverChain.Add(InteropJson.Default);
await host.RunAsync();
