var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
var host = builder.Build();

// ?throwInMain has the app throw before it renders, as one whose own startup code fails would.
var navigation = host.Services.GetRequiredService<NavigationManager>();
if (navigation.Uri.Contains("throwInMain"))
{
    throw new InvalidOperationException("Broke in Main.");
}

await host.RunAsync();
