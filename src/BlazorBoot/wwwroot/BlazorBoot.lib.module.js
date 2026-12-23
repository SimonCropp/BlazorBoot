// Hands boot.js the runtime's config: the size of each file the runtime is about to download, which the
// package's build target writes into it, and the settings the runtime's own downloads follow. The SDK lists
// every library initializer as a module the runtime imports once it has read the config, and the runtime
// calls onRuntimeConfigLoaded then, before it downloads anything. Named as a library initializer has to be
// for the SDK to take it, so Blazor imports it too, and finds nothing of its own to call.
//
// The runtime calls onRuntimeReady before the app's Main runs, which lets boot.js watch Main for what it throws.
export function onRuntimeConfigLoaded(config) {
    globalThis.BlazorBoot?.configLoaded?.(config);
}

export function onRuntimeReady(runtime) {
    globalThis.BlazorBoot?.runtimeReady?.(runtime);
}
