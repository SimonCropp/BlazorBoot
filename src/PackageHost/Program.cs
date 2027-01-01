// Never run: the tests serve this project's publish themselves (HostTests.cs).
var app = WebApplication.CreateBuilder(args).Build();
app.MapStaticAssets();
app.MapFallbackToFile("index.html");
await app.RunAsync();
