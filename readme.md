# <img src="/src/icon.png" height="30px"> BlazorBoot

[![NuGet Status](https://img.shields.io/nuget/v/BlazorBoot.svg)](https://www.nuget.org/packages/BlazorBoot/)

Starts a Blazor WebAssembly app reliably, the same way in every app:

 * **Retries a framework download that fails.** A dropped connection, or a host swapping files mid-deploy
   (GitHub Pages does), otherwise stops the whole start until the reader reloads. The .NET runtime retries a
   download itself, but only twice within about 100ms; BlazorBoot tries again after 250ms, 1s and 3s.
 * **Says why the app could not start**, on its loading screen. A failure is otherwise only in the browser's
   console, which a phone does not show, and the spinner spins on. That includes a browser with WebAssembly
   turned off (Lockdown Mode on an iPhone or iPad), and `blazor.webassembly.js` itself not loading.
 * **Shows which build is loading** (`v1.2.3+abc1234`) before .NET is running, so a page the browser kept
   from an earlier deploy is plain to see.
 * **Keeps a large runtime in Cache Storage**, optionally. A runtime compiled ahead of time is tens of MB,
   more than Chromium's HTTP cache keeps in one entry, so it is otherwise downloaded on every visit.

It is for standalone Blazor WebAssembly apps (`blazor.webassembly.js`). Blazor Hybrid downloads nothing,
so has nothing for it to do.


## NuGet

 * https://nuget.org/packages/BlazorBoot/

```
dotnet add package BlazorBoot
```


## Usage

In `wwwroot/index.html`: the stylesheet, the loading screen inside the app's root element (the app replaces
it once it renders), and three scripts in place of Blazor's own start:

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

A page other than `index.html` works the same way, with its own paths (an `.aspx` page serving the app out
of a SharePoint library, say). The loading screen is optional: without one on the page nothing is shown, and
`onFailure` still hears of a failure.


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


### How a failure is noticed

When a file cannot be downloaded, `Blazor.start` never settles. The failure arrives only as unhandled
rejections, one per step that gave up, the last being Blazor's own "Failed to start platform. Reason: ...".
So BlazorBoot takes an uncaught error while the app starts as the start failing, once the errors have stopped
for 500ms, and the last of them is the reason shown and handed to `onFailure`. Once the app has started,
errors are the app's own again, for Blazor's error UI.


### The runtime cache

```js
BlazorBoot.start({ name: 'MyApp', runtimeCache: 'myapp-runtime' });
```

The runtime is kept under its fingerprinted URL, which changes with its content, and only once it downloaded
whole and passed its integrity check (so only with a sha256 integrity, which a publish gives it). Earlier
builds' runtimes are deleted as a new one is kept. Worth it for an app published with `RunAOTCompilation`.
For an interpreted app the browser's HTTP cache already keeps the runtime.


### The version

The package's build target writes `blazor-boot-version.js` into the app's `wwwroot` on every build and
publish, setting `window.blazorBootVersion` to `v$(Version)+<commit>`. It is a static web asset like any
other (compressed with the rest), and written to `obj`, so nothing generated lands in the source tree.

| MSBuild property | |
| --- | --- |
| `BlazorBootVersion` | The text to show instead. |
| `BlazorBootWriteVersion` | `false` writes no script. |


### Theming

`boot.css`'s colours are custom properties, each with a fallback, so an app themes the loading screen (dark
mode included) by setting them:

```css
:root {
    --blazor-boot-accent: #2b579a; /* the spinner and the message */
    --blazor-boot-track: #dee2e6;  /* the spinner's track */
    --blazor-boot-muted: #6c757d;  /* the version */
    --blazor-boot-text: inherit;   /* the error */
}
```


## Building and testing

```
dotnet build src --configuration Release
src/Tests/bin/Release/net11.0/Tests
```

The tests publish `src/Sample`, serve it, and drive it in Chromium through Playwright, failing downloads as
the network would.
