// Hands boot.js the boot config, for the size of each file the runtime is about to download, which the
// package's build target writes into it. The build lists this module as a WasmModuleAfterConfigLoaded, so
// the runtime imports it once it has read the config and calls onRuntimeConfigLoaded, before it downloads
// anything. Named as a library initializer has to be for the SDK to take it, so Blazor imports it too, and
// finds nothing of its own to call.
export function onRuntimeConfigLoaded(config) {
    globalThis.BlazorBoot?.configLoaded?.(config);
}
