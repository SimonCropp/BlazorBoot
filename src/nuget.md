Starts a Blazor WebAssembly app reliably, the same way in every app:

 * Retries a framework download that fails, after 250ms, 1s and 3s, so a dropped connection or a host
   swapping files mid-deploy does not stop the start.
 * Says why the app could not start, on its loading screen, including a browser with WebAssembly turned off,
   and the app's own code throwing before it renders.
 * Optionally links from there to a new GitHub issue, filled in with the error (`gitHubRepo: 'owner/name'`).
 * Shows which build is loading (`v1.2.3+abc1234`) before .NET is running.
 * Optionally shows the percentage downloaded, by bytes rather than by files.
 * Keeps a large (AOT) runtime in Cache Storage, which a browser's HTTP cache drops ([dotnet/runtime#138636](https://github.com/dotnet/runtime/issues/138636)): one of 25 MiB or more by default.

```html
<link rel="preload" id="webassembly" />
<link rel="stylesheet" href="_content/BlazorBoot/boot.css" />
<script type="importmap"></script>
...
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
```

See https://github.com/SimonCropp/BlazorBoot for the options.
