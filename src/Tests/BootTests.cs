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
    static Dictionary<string, string> packageRoots = [];
    static IPlaywright? playwright;
    static IBrowser? browser;

    // Where the sample published for this run's framework is served.
    string Root => roots[framework];

    // Where PackageConsumer, which references the package rather than the project, is served.
    string PackageRoot => packageRoots[framework];

    [Before(Class)]
    public static async Task Start()
    {
        await ServeEach("sample-publish", roots);
        await ServeEach("package-publish", packageRoots);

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

    // Serves each framework's publish under a folder next to the tests (sample-publish\net10.0\).
    static async Task ServeEach(string folder, Dictionary<string, string> urls)
    {
        var published = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", folder));
        foreach (var directory in Directory.GetDirectories(published))
        {
            var app = await Serve(Path.Combine(directory, "wwwroot"));
            apps.Add(app);
            urls[Path.GetFileName(directory)] = app.Urls.First() + "/";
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
    // nothing goes in Cache Storage. The same holds with no integrity hashes in the boot config and no
    // percentage on the loading screen, where each download has nothing to check or count.
    [Test]
    [Arguments("")]
    [Arguments("?noIntegrity&noProgress")]
    public async Task Starts(string query)
    {
        var page = await browser!.NewPageAsync();
        var requests = Count(page);

        await page.GotoAsync(Root + query);

        await AssertStartedAsync(page);
        await Assert.That(requests.Count).IsGreaterThan(0);
        await Assert.That(requests.Values.Max()).IsEqualTo(1);
        var version = await page.EvaluateAsync<string>("window.blazorBootVersion");
        await Assert.That(version).StartsWith("v");
        var caches = await page.EvaluateAsync<int>("async () => (await caches.keys()).length");
        await Assert.That(caches).IsEqualTo(0);
    }

    // The first two files the runtime imports are preloaded, so neither waits on the file that leads to it.
    // dotnet.js is fetched while blazor.webassembly.js, which imports it, is held back: from the
    // <link rel="preload"> the SDK fills in (OverrideHtmlAssetPlaceholders). BlazorBoot.lib.module.js is
    // fetched while dotnet.js, which imports it, is held back: from the <link rel="modulepreload"> boot.js adds,
    // from the page's import map. Each is still fetched once, as the runtime's import takes what was preloaded.
    // The same holds in an app that references the package: packed, the module's path loses the pattern that
    // marks it fingerprinted, and the package's build target gives it back, so the module is in the map.
    [Test]
    [Arguments(sample, "", blazorScript, dotnetScript)]
    [Arguments(sample, "", dotnetScript, libraryModule)]
    [Arguments(sample, "cached/", blazorScript, dotnetScript)]
    [Arguments(sample, "cached/", dotnetScript, libraryModule)]
    [Arguments(package, "", blazorScript, dotnetScript)]
    [Arguments(package, "", dotnetScript, libraryModule)]
    public async Task PreloadsWhatTheRuntimeImportsFirst(string app, string path, string held, string preloaded)
    {
        var page = await browser!.NewPageAsync();
        var requests = 0;
        var requested = new TaskCompletionSource();
        page.Request += (_, request) =>
        {
            if (Regex.IsMatch(request.Url, preloaded))
            {
                Interlocked.Increment(ref requests);
                requested.TrySetResult();
            }
        };
        var whileHeld = false;
        await page.RouteAsync(
            new Regex(held),
            async _ =>
            {
                try
                {
                    await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    whileHeld = true;
                }
                catch (TimeoutException)
                {
                    // Never preloaded: let it go, for the runtime to import it once this is in.
                }

                await _.ContinueAsync();
            });

        await page.GotoAsync(RootOf(app) + path);

        await AssertStartedAsync(page);
        await Assert.That(whileHeld).IsTrue();
        await Assert.That(requests).IsEqualTo(1);
    }

    // The sample references the project; PackageConsumer, the package.
    const string sample = "sample";
    const string package = "package";

    string RootOf(string app)
    {
        if (app == package)
        {
            return PackageRoot;
        }

        return Root;
    }

    const string blazorScript = @"/_framework/blazor\.webassembly(\.[a-z0-9]+)?\.js$";
    const string dotnetScript = @"/_framework/dotnet\.[a-z0-9]+\.js$";
    const string libraryModule = @"/_content/BlazorBoot/BlazorBoot\.[a-z0-9]+\.lib\.module\.js$";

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

    // A Blazor.start that throws, rather than returning a promise that rejects, is caught and shown too: here a
    // stand-in for blazor.webassembly.js.
    [Test]
    public async Task ShowsWhatBlazorStartThrows()
    {
        var page = await browser!.NewPageAsync();
        await page.RouteAsync(
            "**/_framework/blazor.webassembly*.js",
            _ => _.FulfillAsync(
                new()
                {
                    ContentType = "text/javascript",
                    Body = "window.Blazor = { start() { throw new Error('Blazor.start threw.'); } };"
                }));

        await page.GotoAsync(Root);

        await AssertFailedAsync(page);
        var error = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(error).IsEqualTo("Blazor.start threw.");
    }

    // An error while the app starts is taken as the start failing, and is shown as the reason: one thrown and
    // not caught, one from a script of another origin (which the browser hides but for "Script error."), and a
    // promise rejected with a string or with nothing. Blazor's download of System.Private.CoreLib is held
    // meanwhile, so that error is the only one. Once the download is let go, Blazor finishes starting after
    // all, which does not change the outcome.
    [Test]
    [Arguments("thrown", "Broke while starting.")]
    [Arguments("crossOrigin", "Script error.")]
    [Arguments("rejected", "Broke while starting.")]
    [Arguments("rejectedWithNothing", "Unknown error")]
    public async Task ShowsAnErrorThatArrivesWhileTheAppStarts(string error, string expected)
    {
        var page = await browser!.NewPageAsync();
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await page.RouteAsync(
            "**/_framework/System.Private.CoreLib.*.wasm",
            async _ =>
            {
                held.TrySetResult();
                await release.Task;
                await _.ContinueAsync();
            });
        await page.RouteAsync(
            "http://elsewhere.test/broken.js",
            _ => _.FulfillAsync(
                new()
                {
                    ContentType = "text/javascript",
                    Body = "throw new Error('Hidden from other origins.');"
                }));

        await page.GotoAsync(Root);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await page.EvaluateAsync(errors[error]);

        await AssertFailedAsync(page);
        var shown = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(shown).IsEqualTo(expected);

        release.SetResult();
        await page.WaitForSelectorAsync("#started");
        var started = await page.EvaluateAsync<bool>("window.bootStarted");
        await Assert.That(started).IsFalse();
    }

    // Each run in the page, and returns nothing, so a rejected promise is left unhandled.
    static Dictionary<string, string> errors = new()
    {
        ["thrown"] = "() => { setTimeout(() => { throw new Error('Broke while starting.'); }); }",
        ["crossOrigin"] = "() => { const script = document.createElement('script'); script.src = 'http://elsewhere.test/broken.js'; document.head.append(script); }",
        ["rejected"] = "() => { Promise.reject('Broke while starting.'); }",
        ["rejectedWithNothing"] = "() => { Promise.reject(); }"
    };

    // loading names the loading screen, by a selector or as an element. Here it is #app, around the sample's
    // .blazor-boot, so the failure is shown on #app, not on .blazor-boot, as it would be by default.
    [Test]
    [Arguments("?loading=%23app")]
    [Arguments("?loadingElement=%23app")]
    public async Task ShowsTheFailureOnTheLoadingScreenGiven(string query)
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync("delete globalThis.WebAssembly;");

        await page.GotoAsync(Root + query);

        await AssertFailedAsync(page, "#app");
        var failed = await page.EvaluateAsync<bool>("document.querySelector('.blazor-boot').classList.contains('blazor-boot-failed')");
        await Assert.That(failed).IsFalse();
    }

    // With no loading screen (loading: null, or a selector that finds none), nothing on the page changes, and
    // onFailure still hears why the app could not start.
    [Test]
    [Arguments("?noLoading")]
    [Arguments("?loading=.missing")]
    public async Task WithoutALoadingScreen_OnFailureStillHears(string query)
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync("delete globalThis.WebAssembly;");

        await page.GotoAsync(Root + query);

        await Assert.That(await OutcomeAsync(page)).IsFalse();
        var failure = await page.EvaluateAsync<string?>("window.bootFailure");
        await Assert.That(failure).StartsWith("This browser has WebAssembly turned off");
        var failed = await page.EvaluateAsync<bool>("document.querySelector('.blazor-boot').classList.contains('blazor-boot-failed')");
        await Assert.That(failed).IsFalse();
        var message = await page.TextContentAsync(".blazor-boot-message");
        await Assert.That(message).IsEqualTo("Loading Sample...");
        var hidden = await page.EvaluateAsync<bool>("document.querySelector('.blazor-boot-error').hidden");
        await Assert.That(hidden).IsTrue();
    }

    // Without a name, the failure message calls it "The app".
    [Test]
    public async Task CallsItTheAppWithoutAName()
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync("delete globalThis.WebAssembly;");

        await page.GotoAsync(Root + "?noName");

        await AssertFailedAsync(page, name: "The app");
    }

    // Without blazor-boot-version.js, and no version given, the loading screen shows no version.
    [Test]
    public async Task ShowsNoVersionWithoutTheVersionScript()
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync("delete globalThis.WebAssembly;");
        await page.RouteAsync(
            "**/blazor-boot-version.js",
            _ => _.AbortAsync("failed"));

        await page.GotoAsync(Root);

        await AssertFailedAsync(page);
        var version = await page.TextContentAsync(".blazor-boot-version");
        await Assert.That(version).IsEqualTo("");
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

    // A runtime kept by an earlier build, under its own fingerprinted URL, goes once this build's is kept.
    [Test]
    public async Task RuntimeCache_RemovesAnEarlierBuildsRuntime()
    {
        var page = await browser!.NewPageAsync();
        // Any page of the app's origin reaches its Cache Storage.
        await page.GotoAsync(Root + "blazor-boot-version.js");
        await page.EvaluateAsync(
            """
            async () => {
                const cache = await caches.open('blazor-boot-sample');
                await cache.put(new URL('_framework/dotnet.native.earlier.wasm', location.href).href, new Response('An earlier build.'));
            }
            """);

        await page.GotoAsync(Root + "cached/");
        await AssertStartedAsync(page);

        await WaitForAsync(
            page,
            """
            async () => {
                const kept = await (await caches.open('blazor-boot-sample')).keys();
                return kept.length === 1 && !kept[0].url.includes('earlier');
            }
            """,
            "The earlier build's runtime was left in Cache Storage.");
    }

    // Cache Storage can be blocked: caches throwing as it is read, as in a sandboxed frame, or its methods
    // rejecting. The runtime is then downloaded as usual, and nothing is left unhandled.
    [Test]
    [Arguments("throws")]
    [Arguments("rejects")]
    public async Task RuntimeCache_DownloadsWhenCacheStorageIsBlocked(string blocked)
    {
        var page = await browser!.NewPageAsync();
        var script = """
                     CacheStorage.prototype.open = CacheStorage.prototype.delete = () =>
                         Promise.reject(new DOMException('The operation is insecure.', 'SecurityError'));
                     """;
        if (blocked == "throws")
        {
            script = """
                     Object.defineProperty(window, 'caches', {
                         get() { throw new DOMException('The operation is insecure.', 'SecurityError'); }
                     });
                     """;
        }

        await page.AddInitScriptAsync(script);
        await page.AddInitScriptAsync(recordRejections);
        var requests = Count(page, "/_framework/dotnet.native.");

        await page.GotoAsync(Root + "cached/");

        await AssertStartedAsync(page);
        var runtime = requests.Keys.Single(_ => _.EndsWith(".wasm"));
        await Assert.That(requests[runtime]).IsEqualTo(1);
        await Assert.That(await RejectionsAsync(page)).IsEmpty();
    }

    // A runtime that cannot be kept, as when the disk is full, is simply not kept, and nothing is left
    // unhandled.
    [Test]
    public async Task RuntimeCache_GoesOnWhenTheRuntimeCannotBeKept()
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync(
            """
            Cache.prototype.put = () => {
                window.putRefused = true;
                return Promise.reject(new DOMException('The quota has been exceeded.', 'QuotaExceededError'));
            };
            """);
        await page.AddInitScriptAsync(recordRejections);

        await page.GotoAsync(Root + "cached/");

        await AssertStartedAsync(page);
        await WaitForAsync(page, "() => window.putRefused === true", "The runtime was never put in Cache Storage.");
        await Assert.That(await RejectionsAsync(page)).IsEmpty();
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

    // When an app's own loadBootResource returns something, here a URL of its own for each .wasm file, that is
    // used in place of the package's loading, which downloads none of them itself.
    [Test]
    public async Task UsesWhatTheAppsOwnLoaderReturns()
    {
        var page = await browser!.NewPageAsync();
        var requests = Count(page, ".wasm");

        await page.GotoAsync(Root + "?own=uri");

        await AssertStartedAsync(page);
        await Assert.That(requests.Count).IsGreaterThan(0);
        await Assert.That(requests.Keys.All(_ => _.EndsWith(".wasm?own"))).IsTrue();
    }

    // The loading screen shows the share of the framework's bytes downloaded, rising to 100% as the last file
    // comes in. ?slow spreads each download out, so the percentages between are seen too, not only files
    // landing whole. The same holds:
    //   - for a runtime larger than the build said (?runtimeSize=1000), which is still read whole and checked
    //     against its hash, and counts for no more than its size;
    //   - for a runtime the build gave no size for (?noRuntimeSize), which is left out of the count;
    //   - with no integrity hashes (?noIntegrity), where each file is handed over as it streams in;
    //   - without WebCrypto (?noWebCrypto), where the browser checks each hash and a file counts once it is in.
    [Test]
    [Arguments("")]
    [Arguments("&runtimeSize=1000")]
    [Arguments("&noRuntimeSize")]
    [Arguments("&noIntegrity")]
    [Arguments("&noWebCrypto")]
    public async Task ShowsThePercentageDownloaded(string query)
    {
        SkipWithoutWebCryptoOnNet11(query);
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

        await page.GotoAsync(Root + "?slow=500" + query);

        await AssertStartedAsync(page);
        var seen = await page.EvaluateAsync<string[]>("window.progressSeen");
        var percents = seen.Select(_ => int.Parse(_.TrimEnd('%'))).ToList();
        await Assert.That(percents.Count(_ => _ is > 0 and < 100)).IsGreaterThan(5);
        await Assert.That(percents.SequenceEqual(percents.Order())).IsTrue();
        await Assert.That(percents.Last()).IsEqualTo(100);
    }

    // A file that does not match its integrity hash is refused, whether boot.js checks the hash, to count the
    // bytes for the percentage as they arrive, or the browser does: with no percentage on the page
    // (?noProgress), or with no WebCrypto for boot.js to hash with (?noWebCrypto). Either way it is tried
    // again, as a download that failed, and then given up on.
    [Test]
    [Arguments("")]
    [Arguments("?noProgress")]
    [Arguments("?noWebCrypto")]
    public async Task RefusesAFileThatDoesNotMatchItsHash(string query)
    {
        SkipWithoutWebCryptoOnNet11(query);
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

    // .NET 11's runtime will not start without WebCrypto at all ("This engine doesn't support crypto.subtle"),
    // so boot.js's checking without it is for .NET 10's alone.
    void SkipWithoutWebCryptoOnNet11(string query) =>
        Skip.When(
            framework == "net11.0" &&
            query.Contains("noWebCrypto"),
            ".NET 11's runtime does not start without WebCrypto.");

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

    // What BlazorBoot.start resolved to, once it has.
    static async Task<bool> OutcomeAsync(IPage page)
    {
        await page.WaitForFunctionAsync(
            "() => window.bootStarted !== undefined",
            null,
            new()
            {
                Timeout = 60000
            });
        return await page.EvaluateAsync<bool>("window.bootStarted");
    }

    static async Task AssertStartedAsync(IPage page)
    {
        await Assert.That(await OutcomeAsync(page)).IsTrue();
        await page.WaitForSelectorAsync("#started");
    }

    // The loading screen, found by its selector, is marked failed and names the app.
    static async Task AssertFailedAsync(IPage page, string screen = ".blazor-boot", string name = "Sample")
    {
        await Assert.That(await OutcomeAsync(page)).IsFalse();
        var failed = await page.EvaluateAsync<bool>("screen => document.querySelector(screen).classList.contains('blazor-boot-failed')", screen);
        await Assert.That(failed).IsTrue();
        var message = await page.TextContentAsync(".blazor-boot-message");
        await Assert.That(message).IsEqualTo($"{name} could not start");
    }

    // An init script that notes each promise rejection nothing handled.
    const string recordRejections = "window.rejections = []; addEventListener('unhandledrejection', event => window.rejections.push(String(event.reason)));";

    // The rejections noted, once any still in flight have had a moment to be reported.
    static Task<string[]> RejectionsAsync(IPage page) =>
        page.EvaluateAsync<string[]>("async () => { await new Promise(resolve => setTimeout(resolve, 500)); return window.rejections; }");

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
