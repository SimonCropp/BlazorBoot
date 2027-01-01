// An ASP.NET Core project that hosts the app, and has a browser preload what a start imports with a Link header,
// as the SDK does not fill in a hosted app's page. The host takes BlazorBoot's files from the package, where it
// takes the rest from the app's build, so what marks a file to be preloaded in the one does not in the other.
// Served from PackageHost's publish, by the code the readme gives.

[NotInParallel]
public class HostTests
{
    static WebApplication? app;
    static IPlaywright? playwright;
    static IBrowser? browser;
    static IBrowser? firefox;

    [Before(Class)]
    public static async Task Start()
    {
        app = await Serve(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "package-host")));

        var exitCode = Program.Main(["install", "chromium", "firefox"]);
        if (exitCode != 0)
        {
            throw new($"Playwright could not install Chromium and Firefox: exit code {exitCode}");
        }

        playwright = await Playwright.CreateAsync();
        browser = await playwright.Chromium.LaunchAsync();
        firefox = await playwright.Firefox.LaunchAsync();
    }

    [After(Class)]
    public static async Task Stop()
    {
        if (browser != null)
        {
            await browser.CloseAsync();
        }

        if (firefox != null)
        {
            await firefox.CloseAsync();
        }

        playwright?.Dispose();

        if (app != null)
        {
            await app.DisposeAsync();
        }
    }

    static async Task<WebApplication> Serve(string published)
    {
        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions
            {
                ContentRootPath = published,
                WebRootPath = Path.Combine(published, "wwwroot")
            });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var host = builder.Build();
        host.MapStaticAssets(Path.Combine(published, "PackageHost.staticwebassets.endpoints.json"));

        // From here on, as in the readme.
        var preloads = new Lazy<string>(() => PreloadHeader(host));
        host.MapFallbackToFile(
            "index.html",
            new StaticFileOptions
            {
                OnPrepareResponse = _ =>
                {
                    var headers = _.Context.Response.Headers;
                    headers.Link = preloads.Value;
                    headers.CacheControl = "no-cache";
                }
            });
        await host.StartAsync();
        return host;
    }

    static string PreloadHeader(IEndpointRouteBuilder app)
    {
        var links = app.DataSources
            .SelectMany(_ => _.Endpoints)
            .Select(_ => _.Metadata.GetMetadata<StaticAssetDescriptor>())
            .OfType<StaticAssetDescriptor>()
            // A file has an endpoint for each form it is compressed in.
            .DistinctBy(_ => _.Route)
            .Select(_ => (_.Route, Properties: _.Properties.ToDictionary(property => property.Name, property => property.Value)))
            .Where(_ => _.Properties.GetValueOrDefault("PreloadGroup") == "webassembly")
            .OrderBy(_ => int.Parse(_.Properties["PreloadOrder"]))
            // As modules, which they all are: Firefox does not take a module from rel=preload.
            .Select(_ => $"</{_.Route}>; rel=modulepreload");
        return string.Join(", ", links);
    }

    // The header names the scripts a start imports and nothing else, dotnet.js first, as the SDK orders it.
    [Test]
    public async Task TheManifestMarksWhatAStartImports()
    {
        var links = PreloadHeader(app!).Split(", ");

        await Assert.That(links.Length).IsEqualTo(HeldBack.Scripts.Length);
        foreach (var script in HeldBack.Scripts)
        {
            await Assert.That(links.Count(_ => Regex.IsMatch(Address(_), script))).IsEqualTo(1);
        }

        await Assert.That(Address(links[0])).Matches(new Regex(HeldBack.DotnetScript));
    }

    static string Address(string link) =>
        link[1..link.IndexOf('>')];

    // All of them are fetched while blazor.webassembly.js, which the rest of the start waits for, is held back,
    // and each once: the address in the header is the one the runtime imports.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PreloadsFromALinkHeader(bool inFirefox)
    {
        var page = await (inFirefox ? firefox! : browser!).NewPageAsync();
        var held = await HeldBack.Start(page, HeldBack.BlazorScript, HeldBack.Scripts);

        await page.GotoAsync(app!.Urls.First());

        await page.WaitForSelectorAsync("#started");
        await Assert.That(held.Missing!).IsEmpty();
        await Assert.That(held.Requests.Values.All(_ => _ == 1)).IsTrue();
    }
}
