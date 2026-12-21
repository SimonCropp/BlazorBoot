# <img src="/src/icon.png" height="30px"> BlazorBoot

[![NuGet Status](https://img.shields.io/nuget/v/BlazorBoot.svg)](https://www.nuget.org/packages/BlazorBoot/)

Starts a Blazor WebAssembly app reliably, the same way in every app. Where the `blazorwasm` template's `index.html` leaves `blazor.webassembly.js` to start the app itself, BlazorBoot:

 * **Retries a framework download that fails.** A dropped connection, or a host swapping files mid-deploy (GitHub Pages does), otherwise stops the whole start until the reader reloads. The .NET runtime retries a download itself, but only twice within about 100ms; BlazorBoot tries again after 250ms, 1s and 3s.
 * **Says why the app could not start**, on its loading screen. A failure is otherwise only in the browser's console, which a phone does not show, and the spinner spins on. That includes a browser with WebAssembly turned off (Lockdown Mode on an iPhone or iPad), and `blazor.webassembly.js` itself not loading.
 * **Shows which build is loading** (`v1.2.3+abc1234`) before .NET is running, so a page the browser kept from an earlier deploy is plain to see.
 * **Keeps a large runtime in Cache Storage**, optionally. A runtime compiled ahead of time is tens of MB, more than Chromium's HTTP cache keeps in one entry, so it is otherwise downloaded on every visit.

It is for standalone Blazor WebAssembly apps (`blazor.webassembly.js`). Blazor Hybrid downloads nothing, so has nothing for it to do.

An app read on desktop browsers over a steady connection, from a host that replaces a deploy's files all at once, and not compiled ahead of time, may need none of this: the template's start does.


## NuGet

 * https://nuget.org/packages/BlazorBoot/

```
dotnet add package BlazorBoot
```


## Sample

`src/Sample`, deployed to GitHub Pages from main, compiled ahead of time (so its runtime is about 14MB):

 * https://simoncropp.github.io/BlazorBoot/ leaves the runtime to the browser's HTTP cache.
 * https://simoncropp.github.io/BlazorBoot/cached/ keeps it in Cache Storage (`runtimeCache`): reload, and DevTools shows no request for `dotnet.native.*.wasm`.

Add `?slow` to either to hold every download back two seconds (`?slow=500` for half a second), so the loading screen can be watched on a fast connection, or from `dotnet run`.


## Usage

In `wwwroot/index.html`: the stylesheet, the loading screen inside the app's root element (the app replaces it once it renders), and three scripts in place of Blazor's own start:

```html
<head>
    ...
    <link rel="stylesheet" href="_content/BlazorBoot/boot.css" />
</head>

<body>
    <div id="app">
        <div class="blazor-boot">
            <div class="blazor-boot-spinner"></div>
            <p class="blazor-boot-message">Loading MyApp...</p>
            <p class="blazor-boot-version"></p>
            <p class="blazor-boot-error" hidden></p>
        </div>
    </div>

    <script src="_framework/blazor.webassembly.js" autostart="false"></script>
    <script src="blazor-boot-version.js"></script>
    <script src="_content/BlazorBoot/boot.js"></script>
    <script>
        BlazorBoot.start({ name: 'MyApp' });
    </script>
</body>
```

`autostart="false"` matters: BlazorBoot calls `Blazor.start` itself.

A page other than `index.html` works the same way, with its own paths (an `.aspx` page serving the app out of a SharePoint library, say). The loading screen is optional: without one on the page nothing is shown, and `onFailure` still hears of a failure.


### Options

All optional.

| Option | Default | |
| --- | --- | --- |
| `name` | `'The app'` | The app's name, for the failure message: "MyApp could not start". |
| `version` | `window.blazorBootVersion` | Shown on the loading screen. |
| `loading` | `'.blazor-boot'` | The loading screen, as an element or a selector. `null` for none. |
| `retryDelays` | `[250, 1000, 3000]` | The pauses, in milliseconds, before a failed download is tried again. `[]` leaves downloads to the runtime. |
| `runtimeCache` | off | The name of a Cache Storage cache to keep the runtime (`dotnet.native.*.wasm`) in. |
| `onFailure` | none | Called with the reason when the app cannot start. |
| `startOptions` | none | Passed on to `Blazor.start`, at its top level or under `webAssembly`. A `loadBootResource` of its own is asked first, and whatever it returns other than `null` is used. |

`start` returns a promise of `true` once the app has started, or `false` when it could not. It never rejects.


### The runtime cache

```js
BlazorBoot.start({ name: 'MyApp', runtimeCache: 'myapp-runtime' });
```

The runtime is kept under its fingerprinted URL, which changes with its content, and only once it downloaded whole and passed its integrity check (so only with a sha256 integrity, which a publish gives it). Earlier builds' runtimes are deleted as a new one is kept. Worth it for an app published with `RunAOTCompilation`. For an interpreted app the browser's HTTP cache already keeps the runtime.


### The version

The package's build target writes `blazor-boot-version.js` into the app's `wwwroot` on every build and publish, setting `window.blazorBootVersion` to `v$(Version)+<commit>`. It is a static web asset like any other (compressed with the rest), and written to `obj`, so nothing generated lands in the source tree.

| MSBuild property | |
| --- | --- |
| `BlazorBootVersion` | The text to show instead. |
| `BlazorBootWriteVersion` | `false` writes no script. |


### Theming

`boot.css`'s colours are custom properties, each with a fallback, so an app themes the loading screen (dark mode included) by setting them:

```css
:root {
    --blazor-boot-accent: #2b579a; /* the spinner and the message */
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
    listen["Listen for uncaught errors and unhandled rejections"]
    wasm{"WebAssembly turned on?"}
    script{"blazor.webassembly.js loaded?"}
    blazor["Blazor.start, with BlazorBoot's loadBootResource"]
    quiet["Show the error, and wait for 500ms without another"]
    started(["Started: stop listening, resolve true"])
    failed(["Could not start: show the last error, call onFailure, resolve false"])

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
```

The wait is there because when a file cannot be downloaded, `Blazor.start` never settles. The failure arrives only as unhandled rejections, one per step that gave up, the last being Blazor's own "Failed to start platform. Reason: ...". So an uncaught error while the app starts is taken as the start failing once the errors have stopped, and the last of them, the most specific, is the reason shown and handed to `onFailure`. Once the app has started, errors are the app's own again, for Blazor's error UI.

Blazor takes one `loadBootResource`, which the runtime asks for each file it needs. BlazorBoot's answers:

```mermaid
flowchart TD
    ask(["The runtime asks for a file"])
    own{"Does the app's own loadBootResource return one?"}
    useOwn["Use it"]
    module{"A JavaScript module, such as dotnet.js?"}
    byUrl["Leave it to the runtime, which imports it by URL"]
    isRuntime{"The runtime .wasm, with runtimeCache set?"}
    kept{"Kept in Cache Storage?"}
    fromCache["Hand over the kept copy"]
    download["Download it"]
    ok{"Downloaded?"}
    handOver["Hand it over; a runtime with runtimeCache set is also kept, in the background"]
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

With `retryDelays: []`, a file other than a cached runtime is left to the runtime's own download.


## Building and testing

```
dotnet build src --configuration Release
src/Tests/bin/Release/net11.0/Tests
```

The tests publish `src/Sample`, serve it, and drive it in Chromium through Playwright, failing downloads as the network would.


## Icon

https://thenounproject.com/icon/fire-boot-8206723/s