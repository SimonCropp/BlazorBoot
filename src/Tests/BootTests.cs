// Drives the published sample in Chromium, failing downloads through Playwright as the network would, once
// for each .NET the package supports: Tests.csproj publishes the sample for each, and their
// blazor.webassembly.js differ. What is preloaded is tested in Firefox too, as the two differ in what a module
// is taken from. Each test boots a WebAssembly runtime, which is CPU-heavy, so they run one at a time.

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
    static IBrowser? firefox;

    // Where the sample published for this run's framework is served.
    string Root => roots[framework];

    // Where PackageConsumer, which references the package rather than the project, is served.
    string PackageRoot => packageRoots[framework];

    [Before(Class)]
    public static async Task Start()
    {
        await ServeEach("sample-publish", roots);
        await ServeEach("package-publish", packageRoots);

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

    // On the next visit, each framework file comes from the HTTP cache without asking the server, as the
    // runtime's own download would take it: the boot config gives each fingerprinted file force-cache. The
    // same whether boot.js reads the file as it arrives, for the percentage, or not (?noProgress).
    [Test]
    [Arguments("")]
    [Arguments("?noProgress")]
    public async Task TakesEachFileFromTheHttpCacheOnTheNextVisit(string query)
    {
        var page = await browser!.NewPageAsync();
        await page.GotoAsync(Root + query);
        await AssertStartedAsync(page);

        await RevisitAsync(page, Root + query);

        var transferred = await TransferredAsync(page, @"/_framework/[^/]+\.wasm$");
        await Assert.That(transferred.Count).IsGreaterThan(0);
        await Assert.That(transferred.Values.All(_ => _ == 0)).IsTrue();
    }

    // A file is checked against its integrity hash unless the app tells the runtime not to check
    // (disableIntegrityCheck, through configureRuntime), as the runtime's own download would be. Here
    // System.Private.CoreLib has a hash in the boot config that its bytes do not have: checked, the app
    // cannot start; not checked, it starts.
    [Test]
    [Arguments("?wrongHash", false)]
    [Arguments("?wrongHash&noIntegrityCheck", true)]
    public async Task ChecksHashesUnlessTheRuntimeIsToldNotTo(string query, bool starts)
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync(Root + query);

        if (starts)
        {
            await AssertStartedAsync(page);
            return;
        }

        await AssertFailedAsync(page);
    }

    // Every script a start imports is preloaded, so none waits on the one that leads to it. All four are fetched
    // while blazor.webassembly.js is held back, which everything that would import them waits for: from the
    // <link rel="preload"> the SDK fills in (OverrideHtmlAssetPlaceholders), for dotnet.js, which it marks itself,
    // and for the three the package's build target marks as it does. Each is still fetched once, as the
    // runtime's import takes what was preloaded, which Firefox does only from the rel="modulepreload" the
    // target makes of each. The same holds in an app that references the package, where the module comes to it
    // another way.
    [Test]
    [Arguments(sample, "", false)]
    [Arguments(sample, "cached/", false)]
    [Arguments(package, "", false)]
    [Arguments(sample, "", true)]
    [Arguments(sample, "cached/", true)]
    [Arguments(package, "", true)]
    public async Task PreloadsWhatAStartImports(string app, string path, bool inFirefox)
    {
        var page = await (inFirefox ? firefox! : browser!).NewPageAsync();
        var held = await HeldBack.Start(page, HeldBack.BlazorScript, HeldBack.Scripts);

        await page.GotoAsync(RootOf(app) + path);

        await AssertStartedAsync(page);
        await Assert.That(held.Missing!).IsEmpty();
        await Assert.That(held.Requests.Values.All(_ => _ == 1)).IsTrue();
    }

    // On a page with an import map and no preload link, boot.js preloads BlazorBoot.lib.module.js itself, from
    // the map: it is fetched while dotnet.js, which imports it, is held back. The same holds in an app that
    // references the package: packed, the module's path loses the pattern that marks it fingerprinted, and the
    // package's build target gives it back, so the module is in the map.
    [Test]
    [Arguments(sample)]
    [Arguments(package)]
    public async Task PreloadsItsModuleFromTheImportMap(string app)
    {
        var page = await browser!.NewPageAsync();
        await page.RouteAsync(
            RootOf(app),
            async _ =>
            {
                var response = await _.FetchAsync();
                var links = new Regex("""<link [^>]*rel="modulepreload"[^>]*>""");
                await _.FulfillAsync(
                    new()
                    {
                        Response = response,
                        Body = links.Replace(await response.TextAsync(), "")
                    });
            });
        var held = await HeldBack.Start(page, HeldBack.DotnetScript, HeldBack.LibraryModule);

        await page.GotoAsync(RootOf(app));

        await AssertStartedAsync(page);
        await Assert.That(held.Missing!).IsEmpty();
        await Assert.That(held.Requests.Values.Single()).IsEqualTo(1);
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

    // An error from Blazor's or the runtime's scripts while the app starts is the start's, and ends it, once the
    // errors have stopped for a moment: one thrown and not caught, or a promise rejected, here from a stand-in
    // script under _framework/. It is shown as the reason, and onFailure hears of it. Blazor's download of
    // System.Private.CoreLib is held meanwhile, so that error is the only one. Once the download is let go,
    // Blazor finishes starting after all, which does not change the outcome.
    [Test]
    [Arguments("throw new Error('Broke in the framework.');")]
    [Arguments("Promise.reject(new Error('Broke in the framework.'));")]
    public async Task EndsTheStartOnAnErrorOfTheFrameworks(string script)
    {
        var page = await browser!.NewPageAsync();
        var (held, release) = await HoldCoreLibAsync(page);
        await page.RouteAsync(
            "**/_framework/broken.js",
            _ => _.FulfillAsync(
                new()
                {
                    ContentType = "text/javascript",
                    Body = script
                }));

        await page.GotoAsync(Root);
        await held.WaitAsync(TimeSpan.FromSeconds(60));
        await page.EvaluateAsync("() => { const script = document.createElement('script'); script.src = '_framework/broken.js'; document.head.append(script); }");

        await AssertFailedAsync(page);
        var shown = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(shown).IsEqualTo("Broke in the framework.");
        var failure = await page.EvaluateAsync<string?>("window.bootFailure");
        await Assert.That(failure).IsEqualTo(shown);

        release.SetResult();
        await page.WaitForSelectorAsync("#started");
        var started = await page.EvaluateAsync<bool>("window.bootStarted");
        await Assert.That(started).IsFalse();
    }

    // An error from anywhere else on the page while the app starts (an analytics script failing, say) is the
    // page's own, not the start's: one thrown and not caught, one from a script of another origin (which the
    // browser hides but for "Script error."), and a promise rejected with a string or with nothing. Nothing is
    // shown, and the start goes on: Blazor's download of System.Private.CoreLib is held past the moment an error
    // of the start's would have ended it, then let go, and the app starts.
    [Test]
    [Arguments("thrown")]
    [Arguments("crossOrigin")]
    [Arguments("rejected")]
    [Arguments("rejectedWithNothing")]
    public async Task IgnoresAnErrorFromElsewhereWhileTheAppStarts(string error)
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync(recordErrors);
        var (held, release) = await HoldCoreLibAsync(page);
        await page.RouteAsync(
            "http://elsewhere.test/broken.js",
            _ => _.FulfillAsync(
                new()
                {
                    ContentType = "text/javascript",
                    Body = "throw new Error('Hidden from other origins.');"
                }));

        await page.GotoAsync(Root);
        await held.WaitAsync(TimeSpan.FromSeconds(60));
        await page.EvaluateAsync(errors[error]);
        await WaitForAsync(page, "() => window.pageErrors.length > 0", "The error never arrived.");
        await Task.Delay(1000);

        var pending = await page.EvaluateAsync<bool>("window.bootStarted === undefined");
        await Assert.That(pending).IsTrue();
        var failed = await page.EvaluateAsync<bool>("document.querySelector('.blazor-boot').classList.contains('blazor-boot-failed')");
        await Assert.That(failed).IsFalse();

        release.SetResult();
        await AssertStartedAsync(page);
    }

    // Each run in the page, and returns nothing, so a rejected promise is left unhandled.
    static Dictionary<string, string> errors = new()
    {
        ["thrown"] = "() => { setTimeout(() => { throw new Error('Broke while starting.'); }); }",
        ["crossOrigin"] = "() => { const script = document.createElement('script'); script.src = 'http://elsewhere.test/broken.js'; document.head.append(script); }",
        ["rejected"] = "() => { Promise.reject('Broke while starting.'); }",
        ["rejectedWithNothing"] = "() => { Promise.reject(); }"
    };

    // An init script that notes each uncaught error and each promise rejection nothing handled.
    const string recordErrors = "window.pageErrors = []; addEventListener('error', event => window.pageErrors.push(event.message)); addEventListener('unhandledrejection', event => window.pageErrors.push(String(event.reason)));";

    // Holds Blazor's download of System.Private.CoreLib, once it is asked for, until released: the start is then
    // under way, and stays so.
    static async Task<(Task Held, TaskCompletionSource Release)> HoldCoreLibAsync(IPage page)
    {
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
        return (held.Task, release);
    }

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

    // A loading selector that is not one is the reason the app could not start, for onFailure, not a throw.
    [Test]
    public async Task ReportsALoadingSelectorThatIsNotOne()
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync(Root + "?loading=%23");

        await Assert.That(await OutcomeAsync(page)).IsFalse();
        var failure = await page.EvaluateAsync<string?>("window.bootFailure");
        await Assert.That(failure).Contains("not a valid selector");
    }

    // An onFailure that throws does not keep start from settling: start resolves false all the same, and the
    // throw is reported as uncaught, as it would be without BlazorBoot. Whether the start fails at once
    // (WebAssembly turned off) or once it is under way (a download that never arrives).
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SettlesWhenOnFailureThrows(bool atOnce)
    {
        var page = await browser!.NewPageAsync();
        if (atOnce)
        {
            await page.AddInitScriptAsync("delete globalThis.WebAssembly;");
        }
        else
        {
            await page.RouteAsync(
                "**/_framework/System.Private.CoreLib.*.wasm",
                _ => _.AbortAsync("failed"));
        }

        var thrown = new TaskCompletionSource();
        page.PageError += (_, error) =>
        {
            if (error.Contains("onFailure threw."))
            {
                thrown.TrySetResult();
            }
        };

        await page.GotoAsync(Root + "?throwingOnFailure");

        await AssertFailedAsync(page);
        await thrown.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // An app whose own code throws before it renders, in Main or as its root component initializes, has started
    // as far as Blazor.start goes, so start resolves true. The loading screen says why all the same, rather than
    // spinning on, and onFailure hears of it, once. The same with the app's root element as the loading screen.
    [Test]
    [Arguments("?throwInMain", ".blazor-boot", "Broke in Main.")]
    [Arguments("?throwInRender", ".blazor-boot", "Unhandled exception rendering component: Broke in App.\nSystem.InvalidOperationException: Broke in App.")]
    [Arguments("?throwInMain&loading=%23app", "#app", "Broke in Main.")]
    public async Task ShowsWhatTheAppThrowsBeforeItRenders(string query, string screen, string error)
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync(Root + query);

        await Assert.That(await OutcomeAsync(page)).IsTrue();
        await AssertAppFailedAsync(page, screen);
        var shown = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(shown).IsEqualTo(error);
        var failure = await page.EvaluateAsync<string?>("window.bootFailure");
        await Assert.That(failure).IsEqualTo(shown);
        await Task.Delay(1000);
        var failures = await page.EvaluateAsync<int>("window.bootFailures");
        await Assert.That(failures).IsEqualTo(1);
    }

    // With no loading screen, onFailure still hears of what Main throws.
    [Test]
    public async Task WithoutALoadingScreen_OnFailureHearsWhatMainThrows()
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync(Root + "?throwInMain&noLoading");

        await Assert.That(await OutcomeAsync(page)).IsTrue();
        await WaitForAsync(page, "() => window.bootFailure !== undefined", "onFailure was never called.");
        var failure = await page.EvaluateAsync<string?>("window.bootFailure");
        await Assert.That(failure).IsEqualTo("Broke in Main.");
    }

    // Once the app has rendered, what it throws is for its own error UI: onFailure does not hear of it, whether
    // the loading screen was inside the app's root element, was the root element, or there was none.
    [Test]
    [Arguments("")]
    [Arguments("&loading=%23app")]
    [Arguments("&noLoading")]
    public async Task LeavesWhatTheAppThrowsOnceRendered(string query)
    {
        var page = await browser!.NewPageAsync();
        var thrown = new TaskCompletionSource();
        page.Console += (_, message) =>
        {
            if (message.Text.Contains("Broke once rendered."))
            {
                thrown.TrySetResult();
            }
        };

        await page.GotoAsync($"{Root}?throwOnceRendered{query}");

        await AssertStartedAsync(page);
        await thrown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(1000);
        var failures = await page.EvaluateAsync<int>("window.bootFailures ?? 0");
        await Assert.That(failures).IsEqualTo(0);
        var failed = await page.Locator(".blazor-boot-failed").CountAsync();
        await Assert.That(failed).IsEqualTo(0);
    }

    // A failure has a link to report it only when the app asks for one, and reportUrl's function returned one,
    // and there is something in the app to put right, which a browser with WebAssembly turned off is not.
    [Test]
    [Arguments("?throwInMain", false)]
    [Arguments("?throwInMain&reportFunction=null", false)]
    [Arguments("?gitHubRepo=SimonCropp/BlazorBoot", true)]
    public async Task ShowsNoReportLink(string query, bool wasmOff)
    {
        var page = await browser!.NewPageAsync();
        if (wasmOff)
        {
            await page.AddInitScriptAsync("delete globalThis.WebAssembly;");
        }

        await page.GotoAsync(Root + query);

        await WaitForAsync(page, "() => window.bootFailure !== undefined", "onFailure was never called.");
        var links = await page.Locator(".blazor-boot-report").CountAsync();
        await Assert.That(links).IsEqualTo(0);
    }

    // The sample is on a public site, so its query string only picks where the report link goes from the
    // addresses the sample lists: one it does not list, a script included, gets no link.
    [Test]
    [Arguments("reportUrl=javascript:alert(document.domain)")]
    [Arguments("reportUrl=https://elsewhere.test/help")]
    [Arguments("gitHubRepo=https://elsewhere.test/team/app")]
    public async Task TheSampleLinksOnlyToAddressesItLists(string query)
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync($"{Root}?throwInMain&{query}");

        await AssertAppFailedAsync(page);
        var links = await page.Locator(".blazor-boot-report").CountAsync();
        await Assert.That(links).IsEqualTo(0);
    }

    // gitHubRepo, as owner/name or a URL, links to a new issue there, saying which app and version could not
    // start, in which browser, and the error with its stack trace: .NET's for what a component throws, and only
    // the browser's for what Main does, which .NET hands over without one.
    [Test]
    [Arguments("throwInMain", "SimonCropp/BlazorBoot", "https://github.com/SimonCropp/BlazorBoot/issues/new", "Broke in Main.", "(Broke in Main.)\n    at ")]
    [Arguments("throwInMain", "https://github.example/team/app.git", "https://github.example/team/app/issues/new", "Broke in Main.", "(Broke in Main.)\n    at ")]
    [Arguments("throwInRender", "SimonCropp/BlazorBoot", "https://github.com/SimonCropp/BlazorBoot/issues/new", "Unhandled exception rendering component: Broke in App.", "System.InvalidOperationException: Broke in App.\nat Sample.App.OnInitialized()")]
    public async Task LinksToANewGitHubIssue(string query, string repo, string address, string message, string details)
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync($"{Root}?{query}&gitHubRepo={Uri.EscapeDataString(repo)}");

        var link = await ReportLinkAsync(page);
        await Assert.That(link.Address).IsEqualTo(address);
        await Assert.That(link.Text).IsEqualTo("Report this error");
        await Assert.That(link.Query["title"]).IsEqualTo($"Sample could not start: {message}");
        var version = await page.EvaluateAsync<string>("window.blazorBootVersion");
        var userAgent = await page.EvaluateAsync<string>("navigator.userAgent");
        var body = link.Query["body"];
        await Assert.That(body).StartsWith($" * App: Sample\n * Version: {version}\n * Browser: {userAgent}\n * Error:\n```\n");
        await Assert.That(body).Contains(details);
        await Assert.That(body).DoesNotContain(new Uri(Root).Authority);
        await Assert.That(body).EndsWith("\n```");
        var target = await page.GetAttributeAsync(".blazor-boot-report", "target");
        await Assert.That(target).IsEqualTo("_blank");
    }

    // The issue does not say where the app is: each address on its site is given from the app's base path, or
    // by its file name alone when it is elsewhere on the site, and without its query string. An address on
    // another site is kept, one that begins the same included. The base path has a bracket and a quote in it,
    // as the name of a SharePoint site can.
    [Test]
    [Arguments("{origin}/team(a)'s/app/_framework/dotnet.js:3:27", "./_framework/dotnet.js:3:27")]
    [Arguments("{origin}/team(a)'s/app/copy(1).js:3:27", "./copy(1).js:3:27")]
    [Arguments("{origin}/team(a)'s/app/_framework/dotnet.native.wasm:wasm-function[80]:0x21f", "./_framework/dotnet.native.wasm:wasm-function[80]:0x21f")]
    [Arguments("{origin}/team(a)'s/app/?code=secret:62:45", "./:62:45")]
    [Arguments("{origin}/team(a)'s/app/a.wasm?code=secret:wasm-function[80]:0x21f", "./a.wasm:wasm-function[80]:0x21f")]
    [Arguments("{origin}/team(a)'s/secret/site.js?code=secret#secret:1:2", ".../site.js:1:2")]
    [Arguments("{origin}?code=secret", ".../")]
    [Arguments("{origin}", ".../")]
    [Arguments("{origin}0/other.js:1:2", "{origin}0/other.js:1:2")]
    [Arguments("https://cdn.example/_framework/dotnet.js?v=1:3:27", "https://cdn.example/_framework/dotnet.js?v=1:3:27")]
    public async Task LeavesTheSiteOutOfTheIssue(string address, string reported)
    {
        var origin = Root.TrimEnd('/');
        address = address.Replace("{origin}", origin);
        reported = reported.Replace("{origin}", origin);
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync($"window.failingAddress = {JsonSerializer.Serialize(address)};");
        await page.RouteAsync(
            "**/_framework/blazor.webassembly*.js",
            _ => _.FulfillAsync(
                new()
                {
                    ContentType = "text/javascript",
                    Body = "window.Blazor = { start() { document.querySelector('base').href = \"/team(a)'s/app/\"; const error = new Error(`Could not load '${failingAddress}'.`); error.stack = `Error: ${error.message}\\n    at start (${failingAddress})\\n    at ${failingAddress}`; throw error; } };"
                }));

        await page.GotoAsync(Root + "?gitHubRepo=SimonCropp/BlazorBoot");

        var link = await ReportLinkAsync(page);
        await Assert.That(link.Query["title"]).IsEqualTo($"Sample could not start: Could not load '{reported}'.");
        await Assert.That(link.Query["body"]).EndsWith($"\n```\nError: Could not load '{reported}'.\n    at start ({reported})\n    at {reported}\n```");
        var shown = await page.TextContentAsync(".blazor-boot-error");
        await Assert.That(shown).IsEqualTo($"Could not load '{address}'.");
    }

    // GitHub turns away a link that is too long, so a deep stack trace is cut short from its end, and says so.
    // A '#' or '&' in the message does not end the title, and nor does half an emoji break the link.
    [Test]
    public async Task CutsALongErrorToWhatALinkCanHold()
    {
        var page = await browser!.NewPageAsync();
        await page.RouteAsync(
            "**/_framework/blazor.webassembly*.js",
            _ => _.FulfillAsync(
                new()
                {
                    ContentType = "text/javascript",
                    Body = "window.Blazor = { start() { const error = new Error('Broke in C# & R&D \\ud83d'); error.stack = `Error: ${error.message}\\n` + Array.from({ length: 500 }, (_, index) => `    at frame${index} (app.js)`).join('\\n'); throw error; } };"
                }));

        await page.GotoAsync(Root + "?gitHubRepo=SimonCropp/BlazorBoot");

        var link = await ReportLinkAsync(page);
        await Assert.That(link.Url.Length).IsLessThanOrEqualTo(7500);
        await Assert.That(link.Url.Length).IsGreaterThan(7000);
        await Assert.That(link.Query["title"]).IsEqualTo("Sample could not start: Broke in C# & R&D \ufffd");
        var body = link.Query["body"];
        await Assert.That(body).Contains("at frame0 (app.js)");
        await Assert.That(body).DoesNotContain("at frame499 (app.js)");
        await Assert.That(body).EndsWith("… cut short, the whole of it being too long for a link.\n```");
    }

    // reportUrl is where the link goes, as it is or as a function makes it from the failure, ahead of gitHubRepo.
    [Test]
    [Arguments("reportUrl=https://example.test/help", "https://example.test/help")]
    [Arguments("reportFunction", "https://example.test/report?message=Broke+in+Main.")]
    public async Task LinksToTheReportUrl(string query, string url)
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync($"{Root}?throwInMain&gitHubRepo=SimonCropp/BlazorBoot&{query}");

        var link = await ReportLinkAsync(page);
        await Assert.That(link.Url).IsEqualTo(url);
        if (query == "reportFunction")
        {
            var keys = await page.EvaluateAsync<string[]>("Object.keys(window.reported).sort()");
            await Assert.That(string.Join(' ', keys)).IsEqualTo("browser details message name version");
        }
    }

    // A reportUrl that throws leaves the failure shown without a link, and onFailure still hears of it.
    [Test]
    public async Task ShowsTheFailureWhenReportUrlThrows()
    {
        var page = await browser!.NewPageAsync();
        var thrown = new TaskCompletionSource();
        page.PageError += (_, error) =>
        {
            if (error.Contains("reportUrl threw."))
            {
                thrown.TrySetResult();
            }
        };

        await page.GotoAsync(Root + "?throwInMain&reportFunction=throw");

        await AssertAppFailedAsync(page);
        await thrown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var links = await page.Locator(".blazor-boot-report").CountAsync();
        await Assert.That(links).IsEqualTo(0);
    }

    // A report link of the app's own on the loading screen is used, where it is and worded as it is.
    [Test]
    public async Task UsesTheAppsOwnReportLink()
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync(Root + "?throwInMain&ownReport&gitHubRepo=SimonCropp/BlazorBoot");

        var link = await ReportLinkAsync(page);
        await Assert.That(link.Text).IsEqualTo("Tell us");
        await Assert.That(link.Address).IsEqualTo("https://github.com/SimonCropp/BlazorBoot/issues/new");
        var first = await page.EvaluateAsync<bool>("document.querySelector('.blazor-boot').firstElementChild.matches('.blazor-boot-report')");
        await Assert.That(first).IsTrue();
    }

    // The one report link on the loading screen, once it is visible, with its query taken apart.
    static async Task<(string Url, string Address, string? Text, Dictionary<string, string> Query)> ReportLinkAsync(IPage page)
    {
        // Strict, so more than one link is an error.
        var link = page.Locator(".blazor-boot-report");
        await link.WaitForAsync();
        var url = (await link.GetAttributeAsync("href"))!;
        var parts = url.Split('?', 2);
        var query = parts
            .Skip(1)
            .SelectMany(_ => _.Split('&'))
            .Select(_ => _.Split('=', 2))
            .ToDictionary(_ => _[0], _ => WebUtility.UrlDecode(_[1]));
        return (url, parts[0], await link.TextContentAsync(), query);
    }

    // The app threw before it rendered: once onFailure has heard, the loading screen is marked failed, names the
    // app, and no longer spins.
    static async Task AssertAppFailedAsync(IPage page, string screen = ".blazor-boot")
    {
        await WaitForAsync(page, "() => window.bootFailure !== undefined", "onFailure was never called.");
        var failed = await page.EvaluateAsync<bool>("screen => document.querySelector(screen).classList.contains('blazor-boot-failed')", screen);
        await Assert.That(failed).IsTrue();
        var message = await page.TextContentAsync(".blazor-boot-message");
        await Assert.That(message).IsEqualTo("Sample could not start");
        var spinning = await page.IsVisibleAsync(".blazor-boot-spinner");
        await Assert.That(spinning).IsFalse();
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

    // A runtime kept by an earlier build, under its own fingerprinted URL, goes once this build's is kept. The
    // cache is named by the app, which may keep entries of its own in it, and those stay.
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
                await cache.put(new URL('api/offline-data.json', location.href).href, new Response("The app's own."));
            }
            """);

        await page.GotoAsync(Root + "cached/");
        await AssertStartedAsync(page);

        await WaitForAsync(
            page,
            """
            async () => {
                const kept = (await (await caches.open('blazor-boot-sample')).keys()).map(_ => _.url);
                return kept.length === 2 &&
                    kept.some(_ => _.endsWith('/api/offline-data.json')) &&
                    kept.some(_ => _.includes('/dotnet.native.') && !_.includes('earlier'));
            }
            """,
            "The cache does not hold this build's runtime and the app's own entry alone.");
    }

    // A runtime kept under the runtime's URL alone, without its integrity hash, is not taken for this build's: an
    // earlier build that does not fingerprint its files keeps its runtime under the same URL (as does BlazorBoot
    // 1.0). The runtime is downloaded, and that one goes.
    [Test]
    public async Task RuntimeCache_TakesNoRuntimeKeptWithoutItsHash()
    {
        var page = await browser!.NewPageAsync();
        await page.GotoAsync(Root + "cached/");
        await AssertStartedAsync(page);
        await WaitForCachedRuntimeAsync(page, "blazor-boot-sample");
        await page.EvaluateAsync(
            """
            async () => {
                const cache = await caches.open('blazor-boot-sample');
                const [kept] = await cache.keys();
                await cache.delete(kept);
                const url = new URL(kept.url);
                url.search = '';
                await cache.put(url.href, new Response('Another build.', { headers: { 'Content-Type': 'application/wasm' } }));
            }
            """);

        await page.ReloadAsync();

        await AssertStartedAsync(page);
        await WaitForAsync(
            page,
            """
            async () => {
                const kept = await (await caches.open('blazor-boot-sample')).keys();
                return kept.length === 1 && new URL(kept[0].url).search !== '';
            }
            """,
            "The runtime kept without its hash was left in Cache Storage.");
    }

    // A runtime from Cache Storage the app cannot start with, as one damaged on disk, is not kept: that start
    // fails, and the next visit downloads the runtime again, and starts.
    [Test]
    public async Task RuntimeCache_ForgetsARuntimeTheAppCannotStartWith()
    {
        var page = await browser!.NewPageAsync();
        await page.GotoAsync(Root + "cached/");
        await AssertStartedAsync(page);
        await WaitForCachedRuntimeAsync(page, "blazor-boot-sample");
        await page.EvaluateAsync(
            """
            async () => {
                const cache = await caches.open('blazor-boot-sample');
                const [kept] = await cache.keys();
                await cache.put(kept, new Response('Damaged.', { headers: { 'Content-Type': 'application/wasm' } }));
            }
            """);

        await page.ReloadAsync();
        await AssertFailedAsync(page);
        await WaitForAsync(
            page,
            "async () => (await (await caches.open('blazor-boot-sample')).keys()).length === 0",
            "The damaged runtime was left in Cache Storage.");

        await page.ReloadAsync();
        await AssertStartedAsync(page);
    }

    // When the runtime is to be kept in Cache Storage but cannot be, it is downloaded as any other file, so the
    // HTTP cache serves the next visit without asking the server: here with no sha256 integrity to keep it by
    // (?noIntegrity, for a runtime the build says is large), and with Cache Storage blocked.
    [Test]
    [Arguments("?noIntegrity&runtimeSize=30000000", false)]
    [Arguments("cached/", true)]
    public async Task RuntimeCache_WhenTheRuntimeCannotBeKept_TheHttpCacheServesIt(string path, bool blocked)
    {
        var page = await browser!.NewPageAsync();
        if (blocked)
        {
            await page.AddInitScriptAsync(cacheStorageThrows);
        }

        await page.GotoAsync(Root + path);
        await AssertStartedAsync(page);

        await RevisitAsync(page, Root + path);

        var transferred = await TransferredAsync(page, @"/_framework/dotnet\.native\.[a-z0-9]+\.wasm$");
        await Assert.That(transferred.Values.Single()).IsEqualTo(0);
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
            script = cacheStorageThrows;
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
    // returns null. It is found at the top level of startOptions even when startOptions also has a
    // webAssembly of its own.
    [Test]
    [Arguments("?own")]
    [Arguments("?own&webAssembly")]
    public async Task AsksTheAppsOwnLoaderFirst(string query)
    {
        var page = await browser!.NewPageAsync();

        await page.GotoAsync(Root + query);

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
    // ?progressDelay=0 shows it from the start, rather than once the downloads have taken a second.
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
        await page.AddInitScriptAsync(recordProgress);

        await page.GotoAsync(Root + "?slow=500&progressDelay=0" + query);

        await AssertStartedAsync(page);
        var percents = await ProgressSeenAsync(page);
        await Assert.That(percents.Count(_ => _ is > 0 and < 100)).IsGreaterThan(5);
        await Assert.That(percents.SequenceEqual(percents.Order())).IsTrue();
        await Assert.That(percents.Last()).IsEqualTo(100);
    }

    // By default the percentage waits until the downloads have taken a second. ?slow has them take two, so the
    // first percentage shown is well on its way.
    [Test]
    public async Task ShowsThePercentageOnceTheDownloadsHaveTakenAWhile()
    {
        var page = await browser!.NewPageAsync();
        await page.AddInitScriptAsync(recordProgress);

        await page.GotoAsync(Root + "?slow");

        await AssertStartedAsync(page);
        var percents = await ProgressSeenAsync(page);
        await Assert.That(percents.First()).IsBetween(10, 90);
        await Assert.That(percents.Last()).IsEqualTo(100);
    }

    // When every file is in before the percentage is due, as they are from the HTTP cache on a repeat visit, it
    // is never shown, not even as 100% while the runtime starts, and nor is the bar's. The start is held there
    // here, by holding dotnet.runtime.js until well after the percentage was due. Its line is kept all the same.
    [Test]
    public async Task ShowsNoPercentageWhenEveryFileIsInBeforeItIsDue()
    {
        var page = await browser!.NewPageAsync();
        var release = new TaskCompletionSource();
        await page.RouteAsync(
            "**/_framework/dotnet.runtime.*.js",
            async _ =>
            {
                await release.Task;
                await _.ContinueAsync();
            });
        await page.AddInitScriptAsync(recordProgress);

        await page.GotoAsync(
            Root + "?progressDelay=3000",
            new()
            {
                WaitUntil = WaitUntilState.Commit
            });
        await WaitForAsync(
            page,
            "() => performance.getEntriesByType('resource').some(_ => /\\/dotnet\\.native\\.[^/]*wasm$/.test(_.name) && _.responseEnd > 0)",
            "The runtime was never downloaded.");
        await Task.Delay(4000);

        var line = await page.TextContentAsync(".blazor-boot-progress");
        await Assert.That(line).IsEqualTo("");
        var height = await page.EvaluateAsync<int>("document.querySelector('.blazor-boot-progress').offsetHeight");
        await Assert.That(height).IsGreaterThan(0);
        var bar = await page.EvaluateAsync<string>("document.querySelector('.blazor-boot').style.getPropertyValue('--blazor-boot-progress')");
        await Assert.That(bar).IsEqualTo("");
        release.SetResult();
        await AssertStartedAsync(page);
        var percents = await ProgressSeenAsync(page);
        await Assert.That(percents.Count).IsEqualTo(0);
    }

    // Nothing on the loading screen moves from its first paint until the app renders: not as boot.js fills in the
    // version, nor as the downloads start, nor as the percentage appears. boot.js is held until the loading
    // screen has been painted without it, as it is on a first visit.
    [Test]
    public async Task KeepsTheLoadingScreenStill()
    {
        var page = await browser!.NewPageAsync();
        var release = new TaskCompletionSource();
        await page.RouteAsync(
            "**/_content/BlazorBoot/boot.js",
            async _ =>
            {
                await release.Task;
                await _.ContinueAsync();
            });
        await page.AddInitScriptAsync(recordProgress);
        await page.AddInitScriptAsync(recordPlaces);

        await page.GotoAsync(
            Root + "?slow",
            new()
            {
                WaitUntil = WaitUntilState.Commit
            });
        await WaitForAsync(
            page,
            "() => window.placesSeen.length > 0",
            "The loading screen was never painted.");
        release.SetResult();

        await AssertStartedAsync(page);
        var percents = await ProgressSeenAsync(page);
        await Assert.That(percents.Count).IsGreaterThan(0);
        var places = await page.EvaluateAsync<string[]>("window.placesSeen");
        await Assert.That(string.Join('\n', places)).IsEqualTo(places[0]);
    }

    // An init script that notes, each frame, where the parts of the loading screen are, when any has moved.
    const string recordPlaces = """
                                window.placesSeen = [];
                                const notePlaces = () => {
                                    const parts = ['spinner', 'message', 'progress', 'version']
                                        .map(_ => document.querySelector(`.blazor-boot-${_}`));
                                    if (parts.every(_ => _)) {
                                        const places = parts.map(_ => `${_.className}: ${_.offsetTop}`).join(', ');
                                        if (places !== window.placesSeen.at(-1)) {
                                            window.placesSeen.push(places);
                                        }
                                    }

                                    requestAnimationFrame(notePlaces);
                                };
                                requestAnimationFrame(notePlaces);
                                """;

    // An init script that notes each percentage the loading screen shows.
    const string recordProgress = """
                                  window.progressSeen = [];
                                  new MutationObserver(() => {
                                      const text = document.querySelector('.blazor-boot-progress')?.textContent.trim();
                                      if (text && text !== window.progressSeen.at(-1)) {
                                          window.progressSeen.push(text);
                                      }
                                  }).observe(document, { childList: true, subtree: true, characterData: true });
                                  """;

    // The percentages noted, in the order shown.
    static async Task<List<int>> ProgressSeenAsync(IPage page)
    {
        var seen = await page.EvaluateAsync<string[]>("window.progressSeen");
        return seen.Select(_ => int.Parse(_.TrimEnd('%'))).ToList();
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

    // An init script that has Cache Storage throw as it is read, as in a sandboxed frame.
    const string cacheStorageThrows = """
                                      Object.defineProperty(window, 'caches', {
                                          get() { throw new DOMException('The operation is insecure.', 'SecurityError'); }
                                      });
                                      """;

    // Visits a page again, as a new navigation rather than a reload, after the app on it has started.
    static async Task RevisitAsync(IPage page, string url)
    {
        await page.GotoAsync("about:blank");
        await page.GotoAsync(url);
        await AssertStartedAsync(page);
    }

    // The bytes each file whose URL matches the pattern took over the network on the page's last visit, by URL:
    // 0 for one the HTTP cache served without asking the server.
    static Task<Dictionary<string, long>> TransferredAsync(IPage page, string pattern) =>
        page.EvaluateAsync<Dictionary<string, long>>(
            "pattern => Object.fromEntries(performance.getEntriesByType('resource').filter(_ => new RegExp(pattern).test(_.name)).map(_ => [_.name, _.transferSize]))",
            pattern);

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
