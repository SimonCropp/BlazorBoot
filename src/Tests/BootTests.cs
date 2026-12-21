// Drives the published sample in Chromium, failing downloads through Playwright as the network would, once
// for each .NET the package supports: Tests.csproj publishes the sample for each, and their
// blazor.webassembly.js differ. Each test boots a WebAssembly runtime, which is CPU-heavy, so they run one at
// a time.

[NotInParallel]
[Arguments("net11.0")]
[Arguments("net10.0")]
public class BootTests(string framework)
{
    static List<WebApplication> apps = [];
    static Dictionary<string, string> roots = [];
    static IPlaywright? playwright;
    static IBrowser? browser;

    // Where the sample published for this run's framework is served.
    string Root => roots[framework];

    [Before(Class)]
    public static async Task Start()
    {
        var published = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "sample-publish"));
        foreach (var directory in Directory.GetDirectories(published))
        {
            var app = await Serve(Path.Combine(directory, "wwwroot"));
            apps.Add(app);
            roots[Path.GetFileName(directory)] = app.Urls.First() + "/";
        }

        var exitCode = Program.Main(["install", "chromium"]);
        if (exitCode != 0)
        {
            throw new($"Playwright could not install Chromium: exit code {exitCode}");
        }

        playwright = await Playwright.CreateAsync();
        browser = await playwright.Chromium.LaunchAsync();
    }

    [After(Class)]
    public static async Task Stop()
    {
        if (browser != null)
        {
            await browser.CloseAsync();
        }

        playwright?.Dispose();

        foreach (var app in apps)
        {
            await app.DisposeAsync();
        }
    }

    static async Task<WebApplication> Serve(string wwwroot)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var files = new PhysicalFileProvider(wwwroot);
        app.UseDefaultFiles(
            new DefaultFilesOptions
            {
                FileProvider = files
            });
        app.UseStaticFiles(
            new StaticFileOptions
            {
                FileProvider = files,
                ServeUnknownFileTypes = true
            });
        await app.StartAsync();
        return app;
    }

    // With nothing wrong, each framework file is downloaded once, and the loading screen was given the
    // version the build wrote. A retry that a normal start set off (an expected 404, say) would show here.
    // Without runtimeCache, a runtime this small (not compiled ahead of time) is left to the HTTP cache, so
    // nothing goes in Cache Storage.
    [Test]
    public async Task Starts()
    {
        var page = await browser!.NewPageAsync();
        var requests = Count(page);

        await page.GotoAsync(Root);

        await AssertStartedAsync(page);
        await Assert.That(requests.Count).IsGreaterThan(0);
        await Assert.That(requests.Values.Max()).IsEqualTo(1);
        var version = await page.EvaluateAsync<string>("window.blazorBootVersion");
        await Assert.That(version).StartsWith("v");
        var caches = await page.EvaluateAsync<int>("async () => (await caches.keys()).length");
        await Assert.That(caches).IsEqualTo(0);
    }

    // Every .wasm file's first three downloads fail as a network error. The runtime's own retries (two,
    // within about 100ms) would be spent by then, so the app starts only because each file was tried a
    // fourth time, after the package's pauses.
    [Test]
    public async Task RetriesPastTheRuntimesOwnRetries()
    {
        var page = await browser!.NewPageAsync();
        var requests = new ConcurrentDictionary<string, int>();
        await page.RouteAsync(
            "**/_framework/*.wasm",
            async _ =>
            {
                var count = requests.AddOrUpdate(_.Request.Url, 1, (_, previous) => previous + 1);
                if (count <= 3)
                {
                    await _.AbortAsync("failed");
                    return;
                }

                await _.ContinueAsync();
            });

        await page.GotoAsync(Root);

        await AssertStartedAsync(page);
        await Assert.That(requests.Count).IsGreaterThan(0);
        await Assert.That(requests.Values.All(_ => _ == 4)).IsTrue();
    }

    // The same failures with the package's retrying turned off stop the app: the runtime's own retries
    // alone do not outlast them, which is what the package is for.
    [Test]
    public async Task WithoutRetrying_TheRuntimesOwnRetriesAreNotEnough()
    {
        var page = await browser!.NewPageAsync();
        var requests = new ConcurrentDictionary<string, int>();
        await page.RouteAsync(
            "**/_framework/*.wasm",
            async _ =>
            {
                var count = requests.AddOrUpdate(_.Request.Url, 1, (_, previous) => previous + 1);
                if (count <= 3)
                {
                    await _.AbortAsync("failed");
                    return;
                }

                await _.ContinueAsync();
            });

        await page.GotoAsync(Root + "?noRetry");

        await AssertFailedAsync(page);
        await Assert.That(requests.Values.Max()).IsLessThanOrEqualTo(3);
    }

    // A host swapping files mid-deploy can answer 404 for a moment: that is tried again too.
    [Test]
    public async Task RetriesAnErrorStatus()
    {
        var page = await browser!.NewPageAsync();
        var requests = new ConcurrentDictionary<string, int>();
        await page.RouteAsync(
            "**/_framework/*.wasm",
            async _ =>
            {
                var count = requests.AddOrUpdate(_.Request.Url, 1, (_, previous) => previous + 1);
                if (count == 1)
                {
                    await _.FulfillAsync(
                        new()
                        {
                            Status = 404
                        });
                    return;
                }

                await _.ContinueAsync();
            });

        await page.GotoAsync(Root);

        await AssertStartedAsync(page);
        await Assert.That(requests.Values.All(_ => _ == 2)).IsTrue();
    }

    // A file that never downloads is tried four times. Then the loading screen says the app could not start
    // and why, still showing the version, and onFailure hears of it.
    [Test]
    public async Task GivesUpAfterRetrying()
    {
        var page = await browser!.NewPageAsync();
        var requests = 0;
        await page.RouteAsync(
            "**/_framework/System.Private.CoreLib.*.wasm",
            _ =>
            {
                Interlocked.Increment(ref requests);
                return _.AbortAsync("failed");
            });

        await page.GotoAsync(Root);

        await AssertFailedAsync(page);
        await Assert.That(requests).IsEqualTo(4);
        var version = await page.TextContentAsync(".blazor-boot-version");
        var expected = await page.EvaluateAsync<string>("window.blazorBootVersion");
        await Assert.That(version).IsEqualTo(expected);
        // Blazor.start never settles here: the failure is read off the unhandled rejections, the last of
        // which names the file.
        var error = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(error).Contains("System.Private.CoreLib");
        var failure = await page.EvaluateAsync<string?>("window.bootFailure");
        await Assert.That(failure).IsEqualTo(error);
    }

    // With WebAssembly turned off (Lockdown Mode on an iPhone or iPad), the screen says so rather than spinning.
    [Test]
    public async Task SaysWhenWebAssemblyIsOff()
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync("delete globalThis.WebAssembly;");

        await page.GotoAsync(Root);

        await AssertFailedAsync(page);
        var error = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(error).IsEqualTo("This browser has WebAssembly turned off, and Sample runs on it. On an iPhone or iPad, Lockdown Mode turns it off.");
    }

    // When blazor.webassembly.js itself never loads, the screen names it rather than "Blazor is not defined".
    [Test]
    public async Task SaysWhenBlazorsScriptDidNotLoad()
    {
        var page = await browser!.NewPageAsync();
        await page.RouteAsync(
            "**/_framework/blazor.webassembly*.js",
            _ => _.AbortAsync("failed"));

        await page.GotoAsync(Root);

        await AssertFailedAsync(page);
        var error = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(error).IsEqualTo("_framework/blazor.webassembly.js did not load.");
    }

    // runtimeCache keeps the runtime in Cache Storage: the next visit takes it from there, not the network.
    // The sample's cached/ page sets it.
    [Test]
    public async Task RuntimeCache_ServesTheNextVisit()
    {
        var page = await browser!.NewPageAsync();
        var requests = Count(page, "/_framework/dotnet.native.");

        await page.GotoAsync(Root + "cached/");
        await AssertStartedAsync(page);
        await WaitForCachedRuntimeAsync(page, "blazor-boot-sample");

        await page.ReloadAsync();
        await AssertStartedAsync(page);

        var runtime = requests.Keys.Single(_ => _.EndsWith(".wasm"));
        await Assert.That(requests[runtime]).IsEqualTo(1);
    }

    // Without runtimeCache, a runtime the build says is 25 MiB or more, as one compiled ahead of time can be,
    // is kept in Cache Storage anyway, in a cache named for the app's base path. ?runtimeSize stands in for
    // such a runtime.
    [Test]
    public async Task RuntimeCache_IsOnForALargeRuntime()
    {
        var page = await browser!.NewPageAsync();
        var requests = Count(page, "/_framework/dotnet.native.");

        await page.GotoAsync(Root + "?runtimeSize=30000000");
        await AssertStartedAsync(page);
        await WaitForCachedRuntimeAsync(page, "blazor-boot /");

        await page.ReloadAsync();
        await AssertStartedAsync(page);

        var runtime = requests.Keys.Single(_ => _.EndsWith(".wasm"));
        await Assert.That(requests[runtime]).IsEqualTo(1);
    }

    // runtimeCache: false leaves even a large runtime to the HTTP cache, and empties the cache BlazorBoot kept
    // it in before, as it does whenever that cache goes unused.
    [Test]
    public async Task RuntimeCache_False_LeavesItOut()
    {
        var page = await browser!.NewPageAsync();
        await page.GotoAsync(Root + "?runtimeSize=30000000");
        await AssertStartedAsync(page);
        await WaitForCachedRuntimeAsync(page, "blazor-boot /");

        await page.GotoAsync(Root + "?runtimeSize=30000000&noRuntimeCache");
        await AssertStartedAsync(page);

        await WaitForAsync(page, "async () => (await caches.keys()).length === 0", "The runtime was left in Cache Storage.");
    }

    // An app's own loadBootResource is asked first, and the package's loading still follows when it
    // returns null.
    [Test]
    public async Task AsksTheAppsOwnLoaderFirst()
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync(Root + "?own");

        await AssertStartedAsync(page);
        var calls = await page.EvaluateAsync<string[]>("window.ownCalls");
        await Assert.That(calls.Length).IsGreaterThan(0);
    }

    // The loading screen shows the share of the framework's bytes downloaded, rising to 100% as the last file
    // comes in. ?slow spreads each download out, so the percentages between are seen too, not only files
    // landing whole.
    [Test]
    public async Task ShowsThePercentageDownloaded()
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync(
            """
            window.progressSeen = [];
            new MutationObserver(() => {
                const text = document.querySelector('.blazor-boot-progress')?.textContent;
                if (text && text !== window.progressSeen.at(-1)) {
                    window.progressSeen.push(text);
                }
            }).observe(document, { childList: true, subtree: true, characterData: true });
            """);

        await page.GotoAsync(Root + "?slow=500");

        await AssertStartedAsync(page);
        var seen = await page.EvaluateAsync<string[]>("window.progressSeen");
        var percents = seen.Select(_ => int.Parse(_.TrimEnd('%'))).ToList();
        await Assert.That(percents.Count(_ => _ is > 0 and < 100)).IsGreaterThan(5);
        await Assert.That(percents.SequenceEqual(percents.Order())).IsTrue();
        await Assert.That(percents.Last()).IsEqualTo(100);
    }

    // A file that does not match its integrity hash is refused, whether boot.js checks the hash, to count the
    // bytes for the percentage as they arrive, or the browser does, with no percentage on the page
    // (?noProgress). Either way it is tried again, as a download that failed, and then given up on.
    [Test]
    [Arguments("")]
    [Arguments("?noProgress")]
    public async Task RefusesAFileThatDoesNotMatchItsHash(string query)
    {
        var page = await browser!.NewPageAsync();
        var requests = 0;
        await page.RouteAsync(
            "**/_framework/System.Private.CoreLib.*.wasm",
            async _ =>
            {
                Interlocked.Increment(ref requests);
                var response = await _.FetchAsync();
                var body = await response.BodyAsync();
                body[^1] ^= 1;
                await _.FulfillAsync(
                    new()
                    {
                        Response = response,
                        BodyBytes = body
                    });
            });

        await page.GotoAsync(Root + query);

        await AssertFailedAsync(page);
        await Assert.That(requests).IsEqualTo(4);
        var error = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(error).Contains("System.Private.CoreLib");
        if (query == "")
        {
            await Assert.That(error).Contains("does not match its integrity hash");
        }
    }

    static ConcurrentDictionary<string, int> Count(IPage page, string fragment = "/_framework/")
    {
        var requests = new ConcurrentDictionary<string, int>();
        page.Request += (_, request) =>
        {
            if (request.Url.Contains(fragment))
            {
                requests.AddOrUpdate(request.Url, 1, (_, previous) => previous + 1);
            }
        };
        return requests;
    }

    static async Task AssertStartedAsync(IPage page)
    {
        await page.WaitForFunctionAsync(
            "() => window.bootStarted !== undefined",
            null,
            new()
            {
                Timeout = 60000
            });
        var started = await page.EvaluateAsync<bool>("window.bootStarted");
        await Assert.That(started).IsTrue();
        await page.WaitForSelectorAsync("#started");
    }

    static async Task AssertFailedAsync(IPage page)
    {
        await page.WaitForFunctionAsync(
            "() => window.bootStarted !== undefined",
            null,
            new()
            {
                Timeout = 60000
            });
        var started = await page.EvaluateAsync<bool>("window.bootStarted");
        await Assert.That(started).IsFalse();
        var failed = await page.EvaluateAsync<bool>("document.querySelector('.blazor-boot').classList.contains('blazor-boot-failed')");
        await Assert.That(failed).IsTrue();
        var message = await page.TextContentAsync(".blazor-boot-message");
        await Assert.That(message).IsEqualTo("Sample could not start");
    }

    // The runtime is put in the cache in the background, after the app has started.
    static Task WaitForCachedRuntimeAsync(IPage page, string store) =>
        WaitForAsync(
            page,
            $"async () => await caches.has('{store}') && (await (await caches.open('{store}')).keys()).length === 1",
            $"The runtime was never put in the Cache Storage cache '{store}'.");

    // Cache Storage changes in the background, so the page is asked until the condition holds.
    static async Task WaitForAsync(IPage page, string condition, string failure)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await page.EvaluateAsync<bool>(condition))
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new(failure);
    }
}
