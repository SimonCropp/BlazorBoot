# <img src="/src/icon.png" height="30px"> BlazorBoot

[![NuGet Status](https://img.shields.io/nuget/v/BlazorBoot.svg)](https://www.nuget.org/packages/BlazorBoot/)

Starts a Blazor WebAssembly app reliably, the same way in every app. Where the `blazorwasm` template's `index.html` leaves `blazor.webassembly.js` to start the app itself, BlazorBoot:

 * **Retries a framework download that fails.** A dropped connection, or a host swapping files mid-deploy (GitHub Pages does), otherwise stops the whole start until the reader reloads. The .NET runtime retries a download itself, but only twice within about 100ms; BlazorBoot tries again after 250ms, 1s and 3s.
 * **Says why the app could not start**, on its loading screen. A failure is otherwise only in the browser's console, which a phone does not show, and the spinner spins on. That includes a browser with WebAssembly turned off (Lockdown Mode on an iPhone or iPad), `blazor.webassembly.js` itself not loading, and the app's own code throwing before it renders. Optionally, a link there reports the failure, as a new GitHub issue say.
 * **Shows which build is loading** (`v1.2.3+abc1234`) before .NET is running, so a page the browser kept from an earlier deploy is plain to see.
 * **Shows the percentage downloaded**, by bytes, optionally. Blazor's own percentage counts files, so a 14MB runtime compiled ahead of time counts the same as a 5KB assembly, and the count sits at about 97% for most of the wait.
 * **Keeps a large runtime in Cache Storage.** A runtime compiled ahead of time can be tens of MB, more than a browser's HTTP cache keeps in one entry, so it is otherwise downloaded on every visit. BlazorBoot keeps one of 25 MiB or more there by itself, from its size in the build.

It is for standalone Blazor WebAssembly apps (`blazor.webassembly.js`). Blazor Hybrid downloads nothing, so has nothing for it to do.

An app read on desktop browsers over a steady connection, from a host that replaces a deploy's files all at once, and not compiled ahead of time, may need none of this: the template's start does.


## NuGet

 * https://nuget.org/packages/BlazorBoot/

```
dotnet add package BlazorBoot
```

An app can also take it through a project of its own that references the package: its build target reaches the app either way.


## Sample

`src/Sample`, deployed to GitHub Pages from main, compiled ahead of time (so its runtime is about 14MB):

 * https://simoncropp.github.io/BlazorBoot/ leaves the runtime to the browser's HTTP cache, as BlazorBoot does by itself with one under 25 MiB.
 * https://simoncropp.github.io/BlazorBoot/cached/ keeps it in Cache Storage all the same (`runtimeCache`): reload, and DevTools shows no request for `dotnet.native.*.wasm`.

Add `?slow` to either to spread every download over two seconds (`?slow=5000` for five), so the loading screen and its percentage can be watched on a fast connection, or locally (`dotnet run --project src/Sample --framework net11.0`; the sample also targets .NET 10, for the tests).


## Usage

In `wwwroot/index.html`: the stylesheet, the loading screen inside the app's root element (the app replaces it once it renders), and three scripts in place of Blazor's own start. The preload link and the import map are the `blazorwasm` template's own (see [Preloading](#preloading)):

```html
<head>
    ...
    <script type="importmap"></script>
    <link rel="preload" id="webassembly" />
    <link rel="stylesheet" href="_content/BlazorBoot/boot.css" />
</head>

<body>
    <div id="app">
        <div class="blazor-boot">
            <div class="blazor-boot-spinner"></div>
            <p class="blazor-boot-message">Loading MyApp...</p>
            <p class="blazor-boot-progress"></p>
            <p class="blazor-boot-version"></p>
            <p class="blazor-boot-error" hidden></p>
        </div>
    </div>

    <script src="_framework/blazor.webassembly#[.{fingerprint}].js" autostart="false"></script>
    <script src="blazor-boot-version.js"></script>
    <script src="_content/BlazorBoot/boot.js"></script>
    <script>
        BlazorBoot.start({ name: 'MyApp' });
    </script>
</body>
```

`autostart="false"` matters: BlazorBoot calls `Blazor.start` itself.

A page other than `index.html` works the same way, with its own paths (an `.aspx` page serving the app out of a SharePoint library, say). The loading screen is optional: without one on the page nothing is shown, and `onFailure` still hears of a failure. So is each part of it: leave out `blazor-boot-progress`, say, for no percentage.


### Preloading

The SDK fills in the preload link, the import map and the `#[.{fingerprint}]` when the project sets `OverrideHtmlAssetPlaceholders`, as the `blazorwasm` template's does:

```xml
<PropertyGroup>
  <OverrideHtmlAssetPlaceholders>true</OverrideHtmlAssetPlaceholders>
</PropertyGroup>
```

The preload link has the browser fetch the scripts every start imports alongside the page's own, where each is otherwise fetched only once the one that leads to it has run:

 * `dotnet.js`, which `Blazor.start` asks for. The SDK marks this one to be preloaded, and fills the link in with it.
 * `BlazorBoot.lib.module.js`, which the runtime imports once it has read `dotnet.js`, and waits for before it downloads anything (see [The percentage](#the-percentage)).
 * `dotnet.runtime.js` and `dotnet.native.js`, which it imports next, as the downloads start.

The package's build target marks the last three as the SDK marks the first, so the SDK writes a link for each. The first two take a round trip each off the start, before the framework begins to download.

They are all modules, and Firefox does not take a module from the `rel="preload" as="script"` the SDK marks `dotnet.js` with: it asks for each again, and warns in the console that the preload was not used. So the build target has all four written as `rel="modulepreload"`, which every browser takes them from.

The preload link goes below the import map. With a `modulepreload` above it, a browser that allows no import map once a module has been asked for (Firefox 157, say) ignores the map, and the app never starts. So where a page has the link above its import map, the four keep `rel="preload"`, the app starts as before, and the build warns (`BLAZORBOOT001`) which page to move the link in.

On a page with an import map and no preload link, `boot.js` preloads `BlazorBoot.lib.module.js` itself, from the map, as the module's URL is fingerprinted.

Without the link and the map the app starts the same way, two round trips later. The SDK fills in only the `.html` pages in `wwwroot`, and with `OverrideHtmlAssetPlaceholders` set it publishes the framework's scripts under fingerprinted names. So an app started from a page the SDK does not fill in, such as an `.aspx` page, leaves the property unset, and keeps `_framework/blazor.webassembly.js`.

An app hosted by an ASP.NET Core project is one of these (as of the .NET 11.0.101 SDK). With the property set in the app, publishing the host publishes the app's page with its placeholders still in it, and the app never starts. The page is filled in when the host is only built, so this shows once it is published. Setting the property in the host as well changes nothing, and in the host alone fails the publish. Such an app leaves it unset in both, and is preloaded with a [Link header](#preloading-with-a-link-header).

A published import map lists only the modules the SDK takes to be fingerprinted, and it does not take a package's module to be: packing writes the fingerprint into the module's path, which loses the pattern the SDK looks for. So the package's build target gives the module its pattern back where the SDK reads it for the import map, and nothing else changes. That target and the item it changes are the SDK's own, in .NET 10 and 11, not a documented API: should a later SDK change them, the module is left out of the published import map, and fetched once `dotnet.js` is in.

The targets and tasks that mark the scripts are the SDK's own too. `BlazorBootPreload` turns the marking off, for an app whose own `loadBootResource` takes the scripts from elsewhere, say, and would otherwise download them twice.

| MSBuild property | |
| --- | --- |
| `BlazorBootPreload` | `false` marks none of the three. The SDK's own `WasmPreloadAssets`, as `false`, marks none of the four. |

Do not preload the framework's `.wasm` files as well. BlazorBoot downloads them itself, to retry them and count their bytes, and a preload of a runtime kept in [Cache Storage](#the-runtime-cache) would download it from the network on every visit.


### Preloading with a Link header

A page the SDK does not fill in can have the same scripts preloaded by the ASP.NET Core project that serves it. What marks a script is in the endpoints `MapStaticAssets` maps, so the server can write the links as a `Link` header, with the fingerprinted names of that build:

```cs
app.MapStaticAssets();

// Made on the first request, when every endpoint has been mapped.
var preloads = new Lazy<string>(() => PreloadHeader(app));
app.MapFallbackToFile(
    "index.html",
    new StaticFileOptions
    {
        OnPrepareResponse = _ =>
        {
            var headers = _.Context.Response.Headers;
            headers.Link = preloads.Value;

            // The header names this build's files, so a page kept from an earlier one would preload files
            // the app no longer asks for.
            headers.CacheControl = "no-cache";
        }
    });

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
```

`StaticAssetDescriptor` is in `Microsoft.AspNetCore.StaticAssets`. The addresses are from the root of the site, so an app served from a path of its own needs that path before each.

It is for a page with no import map, as one the SDK does not fill in has none: the header reaches the browser before the map would, and is then a `modulepreload` above it (see [Preloading](#preloading)).

The header and the link do the same: on such a page either takes two round trips off the start. A header does more only behind a server or CDN that sends it ahead of the page, as a `103 Early Hints`.

The app's build marks the runtime's two scripts and the server's marks BlazorBoot's module, which comes to it from the package. So `BlazorBootPreload` is for both projects, in a `Directory.Build.props`, say.


### Options

All optional.

| Option | Default | |
| --- | --- | --- |
| `name` | `'The app'` | The app's name, for the failure message: "MyApp could not start". |
| `version` | `window.blazorBootVersion` | Shown on the loading screen. |
| `loading` | `'.blazor-boot'` | The loading screen, as an element or a selector. `null` for none. |
| `retryDelays` | `[250, 1000, 3000]` | The pauses, in milliseconds, before a failed download is tried again. `[]` leaves downloads to the runtime. |
| `progressDelay` | `1000` | How long, in milliseconds, the downloads take before the percentage is shown (see [The percentage](#the-percentage)). `0` shows it from the start. |
| `runtimeCache` | by size | Whether to keep the runtime (`dotnet.native.*.wasm`) in Cache Storage: the name of the cache to keep it in, `true` for one of the app's own, or `false` for none. When not given, a runtime of 25 MiB or more is kept, in the app's own. |
| `onFailure` | none | Called with the reason when the app cannot start, or its own code throws before it renders. |
| `gitHubRepo` | none | The app's GitHub repository, as `'owner/name'` or a URL. A failure then has a link that opens a new issue there (see [Reporting a failure](#reporting-a-failure)). |
| `reportUrl` | none | Where that link goes instead: a URL, or a function given the failure that returns one. |
| `startOptions` | none | Passed on to `Blazor.start`, at its top level or under `webAssembly`. A `loadBootResource` of its own (under `webAssembly`, or else at the top level) is asked first, and whatever it returns other than `null` is used. |

`start` returns a promise of `true` once the app has started, or `false` when it could not. It never rejects or throws, even when `onFailure` throws: that is reported as an uncaught error, as it would be without BlazorBoot.

An app whose own code throws before it renders, in `Main` or as its root component initializes, has started as far as `Blazor.start` goes, so `start` has resolved `true`. The loading screen, still up, shows the error all the same, and `onFailure` hears of it.


### Reporting a failure

Off by default. With `gitHubRepo`, the loading screen has a link once the app could not start, which opens a new issue on that repository in a new tab:

```js
BlazorBoot.start({ name: 'MyApp', gitHubRepo: 'owner/myapp' });
```

The issue is filled in with the app's name and version, the browser's user agent, and the error with its stack trace, cut short where the link would be too long for GitHub. Nothing is filed until the reader submits it, but following the link sends those details to GitHub. The site's address is left out, as an app on an internal server would have it named in a public issue: an address in the error is given from the app's base path (`./_framework/dotnet.js`), or by its file name alone when it is elsewhere on the site, and without its query string.

For anywhere else, `reportUrl` is the URL to link to, or a function that makes one from the failure:

```js
BlazorBoot.start({
    name: 'MyApp',
    reportUrl: failure => `mailto:support@example.com?subject=${encodeURIComponent(failure.message)}`
});
```

| `failure` | |
| --- | --- |
| `name`, `version` | The app's, as on the loading screen. |
| `browser` | The browser's user agent. |
| `message` | The error, as on the loading screen. |
| `details` | The error with its stack trace. What a component throws has .NET's. What `Main` throws has only the browser's, as .NET hands it over without its own. Its addresses are whole, the site's own included, where a GitHub issue leaves that out. |

A function that returns `null` gives that failure no link. `reportUrl` is used ahead of `gitHubRepo`. A browser with WebAssembly turned off gets no link from either, as there is nothing in the app to put right.

The link, "Report this error", is added at the end of the loading screen. To place or word it otherwise, put one there, hidden, and it is used instead:

```html
<a class="blazor-boot-report" hidden>Tell us about it</a>
```


### The runtime cache

A browser keeps a response in its HTTP cache only up to about an eighth of the cache's size, and drops a larger one whole. The cache shrinks as the disk fills: Chromium on Windows keeps at most 40 MiB in one entry, and 25 MiB with 2-20 GB of disk free ([the figures for each browser](https://gist.github.com/pavelsavara/e9cf80e7ac3eb700182c08a717d0c50f)). A runtime compiled ahead of time can be more than that (41MB in [dotnet/runtime#138636](https://github.com/dotnet/runtime/issues/138636)), and is then downloaded whole on every visit. Cache Storage keeps it instead.

Cache Storage has a cost of its own. Chromium keeps the code it compiles from a runtime that came from the network, so that when the HTTP cache serves the runtime again, it need not be compiled again. For a runtime from Cache Storage it does not, so that one is compiled on every visit.

So by default, BlazorBoot keeps the runtime in Cache Storage only when the build says it is 25 MiB or more, and leaves a smaller one to the HTTP cache:

| `runtimeCache` | |
| --- | --- |
| not given | Kept when the build says the runtime is 25 MiB or more, in a cache of the app's own. With no sizes from the build (`BlazorBootWriteSizes`), never kept. |
| `true` | Always kept, in a cache of the app's own. |
| `'myapp-runtime'` | Always kept, in the cache named. |
| `false` | Never kept. |

```js
BlazorBoot.start({ name: 'MyApp', runtimeCache: true });
```

The size is the uncompressed one, which is what Safari counts. Chromium and Firefox count the compressed bytes, so from a host that compresses, a runtime of 25 MiB or more may fit their HTTP cache after all: give `false` to leave it there.

The app's own cache is named for the app's base path (`blazor-boot /BlazorBoot/`), so two apps on one origin (two SharePoint libraries, say) keep apart. A start that does not use it deletes it, so a runtime kept there does not stay once the app is given `false`, or a smaller runtime. A cache named by `runtimeCache` can hold the app's own entries too: BlazorBoot removes only the app's earlier runtimes from it.

The runtime is kept under its URL and its integrity hash, so a runtime of another build is never taken for it, even one under the same URL (an app that does not fingerprint its files). It is kept only once it downloaded whole and passed its integrity check, so only with a sha256 integrity, which a publish gives it. Earlier builds' runtimes are deleted as a new one is kept. Should the app not start with a kept runtime because it does not compile (a copy damaged on disk, say), that one is deleted too, and the next visit downloads it again.

When the runtime cannot be kept (no sha256 integrity, or no Cache Storage, which a browser offers on HTTPS and localhost alone), it is downloaded as any other file, so the HTTP cache still serves it if it can.


### The version

The package's build target writes `blazor-boot-version.js` into the app's `wwwroot` on every build and publish, setting `window.blazorBootVersion` to `v$(Version)+<commit>`. It is a static web asset like any other (compressed with the rest), and written to `obj`, so nothing generated lands in the source tree.

| MSBuild property | |
| --- | --- |
| `BlazorBootVersion` | The text to show instead. |
| `BlazorBootWriteVersion` | `false` writes no script. |


### The percentage

A `blazor-boot-progress` on the loading screen shows the share of the framework's bytes downloaded so far (`42%`). `boot.js` also sets `--blazor-boot-progress` on the loading screen to the same, for a bar of the app's own: `width: var(--blazor-boot-progress, 0%)`.

Neither is set until the downloads have taken a second (`progressDelay`), and not at all when every file is in by then. On a repeat visit the browser's cache serves the lot in a fraction of that, and a percentage would only flicker up to 100% and sit there while the runtime starts. `boot.css` keeps its line open, empty, from the first paint, and the version's too, so nothing on the loading screen moves when either appears. For no empty line, leave the element out.

The total comes from the build. A browser has none of its own until the last response is in, and a compressing host's `Content-Length` is the compressed size, where the bytes a page reads are unpacked. So the package's build target writes each file's size into the app's boot config, which the SDK puts in `dotnet.js` and fingerprints and compresses after. `BlazorBoot.lib.module.js`, which the runtime imports once it has read the config, before it downloads anything, hands the sizes to `boot.js`. The targets and items the build target reads are the SDK's own, in .NET 10 and 11, not a documented API: should a later SDK change them, no sizes are written, and no percentage is shown.

Counting bytes as they arrive means checking each file's integrity hash in `boot.js`, not the browser. The browser hands over a response it checks against a hash only once the whole file is in, so there is nothing to count until then. `boot.js` downloads without the hash, reads the file as it arrives, hashes it with WebCrypto, and hands it to the runtime only once the hash matches, as the browser would. A file that does not match is retried, then refused. An assembly is handed over as the bytes read, so it is held in memory once, as with the browser's own check. The runtime is handed over as the response fetched, as Chromium keys the code it compiles from it on its URL, so it is read from a copy and held twice while it downloads. WebCrypto is offered only on HTTPS and localhost, so over plain HTTP the browser checks the hash, and each file is counted once it is in.

Without a `blazor-boot-progress`, none of this happens, and the browser checks the hashes. Only the files BlazorBoot downloads are counted, so `retryDelays: []` shows no percentage, and a file an app's own `loadBootResource` returns is left out of it. The percentage reaches 100% once the last file is in, which can be a moment before the app starts: a runtime compiled ahead of time still has to be compiled by the browser.

Blazor imports `BlazorBoot.lib.module.js` too, as a library initializer, which is how the SDK has to be given it. Like `dotnet.js`, it is imported rather than downloaded through `loadBootResource`, so it is not retried: should it fail to load, the app does not start, and the loading screen says so.

| MSBuild property | |
| --- | --- |
| `BlazorBootWriteSizes` | `false` writes no sizes, so no percentage is shown. |


### Theming

`boot.css`'s colours are custom properties, each with a fallback, so an app themes the loading screen (dark mode included) by setting them:

```css
:root {
    --blazor-boot-accent: #2b579a; /* the spinner, the message, the percentage and the report link */
    --blazor-boot-track: #dee2e6;  /* the spinner's track */
    --blazor-boot-muted: #6c757d;  /* the version */
    --blazor-boot-text: inherit;   /* the error */
}
```


## How it works

`BlazorBoot.start` checks what the app needs before calling `Blazor.start`, and watches the start for errors:

```mermaid
flowchart TD
    start(["BlazorBoot.start(options)"])
    version["Show the version on the loading screen"]
    listen["Listen for uncaught errors and unhandled rejections from the start's scripts"]
    wasm{"WebAssembly turned on?"}
    script{"blazor.webassembly.js loaded?"}
    blazor["Blazor.start, with BlazorBoot's loadBootResource"]
    quiet["Show the error, and wait for 500ms without another"]
    started(["Started: stop listening, resolve true"])
    failed(["Could not start: show the last error, call onFailure, resolve false"])
    app{"The app's own code throws before it renders?"}
    appFailed(["Show the error, call onFailure"])
    rendered(["The app replaces the loading screen"])

    start --> version --> listen --> wasm
    wasm -->|"no"| failed
    wasm -->|"yes"| script
    script -->|"no"| failed
    script -->|"yes"| blazor
    blazor -->|"resolves"| started
    blazor -->|"rejects"| failed
    blazor -->|"an error while starting"| quiet
    quiet -->|"another error"| quiet
    quiet -->|"Blazor.start resolves first"| started
    quiet -->|"500ms pass"| failed
    started --> app
    app -->|"yes"| appFailed
    app -->|"no"| rendered
```

The wait is there because when a file cannot be downloaded, `Blazor.start` never settles. The failure arrives only as unhandled rejections, one per step that gave up, the last being Blazor's own "Failed to start platform. Reason: ...". So an uncaught error while the app starts is taken as the start failing once the errors have stopped, and the last of them, the most specific, is the reason shown and handed to `onFailure`. Once the app has rendered, errors are the app's own again, for Blazor's error UI.

Between the two, `Blazor.start` has resolved, as it does not wait for the app's `Main`, and the loading screen is still up. Blazor only logs what the app throws then, and shows the page's `#blazor-error-ui`, if it has one. So BlazorBoot wraps two functions: the runtime's `runMain`, for what `Main` throws, and Blazor's own for a critical log entry, which is where a component that throws as it renders ends up. The second is not a documented API: should a later Blazor change it, such an error is only in the console, as without BlazorBoot. The error is shown at once, and `onFailure` hears of it if the loading screen is still up 500ms later, as an app can render all the same (a component beside the root one broke, say). A loading screen outside the app's root element counts as up until it is removed or hidden with `display: none`. With no loading screen, only what `Main` throws counts.

Only the start's own errors count: those from Blazor's and the runtime's scripts (under `_framework/`) and BlazorBoot's, by the script an error was thrown in or the stack of what a promise was rejected with, and WebAssembly's compile, link and runtime errors, which name no script. An error from any other script while the app starts (an analytics script failing, say, during a long download) is the page's own: it is not shown, and the start goes on.

Blazor takes one `loadBootResource`, which the runtime asks for each file it needs. BlazorBoot's answers:

```mermaid
flowchart TD
    ask(["The runtime asks for a file"])
    own{"Does the app's own loadBootResource return one?"}
    useOwn["Use it"]
    module{"A JavaScript module, such as dotnet.js?"}
    byUrl["Leave it to the runtime, which imports it by URL"]
    isRuntime{"The runtime .wasm, to be kept (runtimeCache, or 25 MiB or more)?"}
    kept{"Kept in Cache Storage?"}
    fromCache["Hand over the kept copy"]
    download["Download it"]
    ok{"Downloaded?"}
    handOver["Hand it over; a runtime to be kept is also put in Cache Storage, in the background"]
    pause["Wait 250ms, then 1s, then 3s"]
    giveUp["Hand over the last failure, and the runtime gives up"]

    ask --> own
    own -->|"yes"| useOwn
    own -->|"no"| module
    module -->|"yes"| byUrl
    module -->|"no"| isRuntime
    isRuntime -->|"yes"| kept
    kept -->|"yes"| fromCache
    kept -->|"no"| download
    isRuntime -->|"no"| download
    download --> ok
    ok -->|"yes"| handOver
    ok -->|"no, with a retry left"| pause
    pause --> download
    ok -->|"no, with none left"| giveUp
```

With `retryDelays: []`, a file other than a cached runtime is left to the runtime's own download. With a percentage to show, "Download it" checks the file's integrity hash in `boot.js` (see [The percentage](#the-percentage)); a file that does not match counts as not downloaded.

"Download it" fetches the file as the runtime's own download would. It uses the cache mode the boot config gives the file: `force-cache` for a fingerprinted one, so a later visit takes it from the HTTP cache without asking the server. The file is checked against its integrity hash unless the app tells the runtime `disableIntegrityCheck`, and the app's `appsettings` are sent with credentials. A retry goes to the network, past the HTTP cache, so a failure the cache kept (a 404 from mid-deploy) is not all a retry gets.


## Building and testing

```
dotnet build src --configuration Release
src/Tests/bin/Release/net11.0/Tests
```

The tests publish `src/Sample` for .NET 10 and .NET 11, serve each, and drive both in Chromium through Playwright, failing downloads as the network would. Their `blazor.webassembly.js` differ: .NET 10's reads `Blazor.start`'s options only at the top level, .NET 11's from under `webAssembly` when there is one, so BlazorBoot hands them over at both.


## Icon

https://thenounproject.com/icon/fire-boot-8206723/s