// BlazorBoot: starts a Blazor WebAssembly app so that a download that fails on its own does not stop it,
// and so that when the app cannot start, the loading screen says which build it is and why. Loaded after
// blazor.webassembly.js, which is given autostart="false":
//
//     BlazorBoot.start({ name: 'Morph' });
//
// Every option is optional:
//
//     name          The app's name, for the failure message ("<name> could not start"). Default 'The app'.
//     version       Shown on the loading screen. Default window.blazorBootVersion, which the package's build
//                   target writes into blazor-boot-version.js.
//     loading       The loading screen: an element or a selector. Default '.blazor-boot'. With none on the
//                   page nothing is shown, and onFailure still hears of a failure. A .blazor-boot-progress
//                   in it shows the percentage downloaded.
//     retryDelays   The pauses, in milliseconds, before a failed download is tried again. Default
//                   [250, 1000, 3000]; [] leaves downloads to the runtime.
//     runtimeCache  Whether to keep the runtime (dotnet.native.*.wasm) in Cache Storage: the name of the
//                   cache to keep it in, true for one of the app's own, or false for none. Default: in the
//                   app's own when the build says the runtime is 25 MiB or more, as one compiled ahead of
//                   time can be. A named cache can hold the app's own entries too: only the app's earlier
//                   runtimes are removed from it.
//     onFailure     Called with the reason when the app cannot start.
//     startOptions  Passed on to Blazor.start, at its top level or under webAssembly. A loadBootResource
//                   of its own (under webAssembly, or else at the top level) is asked first, and whatever it
//                   returns other than null is used.
//
// start returns a promise of true once the app has started, or false when it could not. It never rejects or
// throws, even should onFailure.
(() => {
    const defaultDelays = [250, 1000, 3000];
    const sha256 = /^sha256-[A-Za-z0-9+/]{43}=$/;
    const hashes = /^(sha256|sha384|sha512)-([A-Za-z0-9+/]+={0,2})$/;
    const algorithms = { sha256: 'SHA-256', sha384: 'SHA-384', sha512: 'SHA-512' };

    // The runtime, by its path: dotnet.native.wasm, fingerprinted (dotnet.native.y8zzxuvadh.wasm) or not.
    const runtimeFile = /\/dotnet\.native\.([^/]+\.)?wasm$/;

    // The scripts an error has to come from to be the start's: Blazor's and the runtime's, and BlazorBoot's own.
    const startScripts = /\/_framework\/|\/_content\/BlazorBoot\//;

    // A runtime this large is kept in Cache Storage when runtimeCache is not given: 25 MiB, the most
    // Chromium's HTTP cache keeps in one entry on Windows with 2-20 GB of disk free (a browser drops a larger
    // response whole: https://github.com/dotnet/runtime/issues/138636). A smaller one is left to the HTTP
    // cache, as Chromium keeps the code it compiled from a runtime that came from the network; it does not
    // for a runtime from Cache Storage, which is compiled again on every visit.
    const largeRuntime = 25 * 1024 * 1024;

    // The runtime's config, which BlazorBoot.lib.module.js hands over once the runtime has read it, before it
    // downloads anything: the size of each file, by name (its blazorBoot extension, which the package's build
    // target writes), and the settings the runtime's own downloads follow.
    let config;

    const sizeOf = name => config?.extensions?.blazorBoot?.[name];

    const pause = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));

    function describe(reason) {
        try {
            return String(reason?.message ?? reason ?? 'Unknown error');
        } catch {
            return 'Unknown error';
        }
    }

    // Whether an error is one of WebAssembly's own kinds (CompileError, say), with WebAssembly perhaps off.
    function wasmError(error, kinds) {
        const wasm = globalThis.WebAssembly;
        return kinds.some(kind => typeof wasm?.[kind] === 'function' && error instanceof wasm[kind]);
    }

    // An error compiling or instantiating a .wasm file: what a damaged runtime gives.
    const brokenWasm = error => wasmError(error, ['CompileError', 'LinkError']);

    // Whether an error while the app starts is the start's: one from Blazor's, the runtime's or BlazorBoot's
    // scripts, by the script an uncaught error was thrown in or the stack of what a promise was rejected
    // with, or a WebAssembly error, which has no script in its stack. An error from any other script (an
    // analytics script failing, say) is the page's own, and the start goes on.
    function fromTheStart(error, filename) {
        if (startScripts.test(filename ?? '')) {
            return true;
        }

        if (wasmError(error, ['CompileError', 'LinkError', 'RuntimeError'])) {
            return true;
        }

        try {
            return startScripts.test(String(error?.stack ?? error ?? ''));
        } catch {
            return false;
        }
    }

    // The hash to check a download against here: a single sha256, sha384 or sha512 one, and only with
    // WebCrypto to hash with, which a browser offers on HTTPS and localhost alone.
    function hashOf(integrity) {
        const match = hashes.exec(integrity ?? '');
        if (!match || !globalThis.crypto?.subtle) {
            return null;
        }

        return { algorithm: algorithms[match[1]], expected: match[2] };
    }

    // Each file the boot config lists, by name, with the cache mode and credentials the runtime fetches it
    // with: force-cache for every fingerprinted one, as its URL changes with its content.
    let assets;

    function assetOf(name) {
        if (!assets) {
            assets = new Map();
            const collect = value => {
                if (Array.isArray(value)) {
                    for (const asset of value) {
                        if (typeof asset?.name === 'string') {
                            assets.set(asset.name, asset);
                        }
                    }

                    return;
                }

                if (value && typeof value === 'object') {
                    for (const inner of Object.values(value)) {
                        collect(inner);
                    }
                }
            };
            collect(config?.resources);
        }

        return assets.get(name);
    }

    // The fetch the runtime would make for a file, so that a file BlazorBoot downloads is fetched as the
    // runtime would fetch it, and what an app tells the runtime holds for it too. The cache mode is the boot
    // config's for the file, else no-cache unless the config says disableNoCacheFetch. A file fetched with
    // credentials is not checked; any other is checked against its integrity hash unless the config says
    // disableIntegrityCheck. The app's appsettings, which the runtime adds to the files itself, are fetched
    // afresh and with credentials.
    function requestFor(name, integrity) {
        if (config?.appsettings?.includes(name)) {
            return { cache: 'no-cache', credentials: 'include' };
        }

        const asset = assetOf(name);
        const request = {};
        if (asset?.cache) {
            request.cache = asset.cache;
        } else if (!config?.disableNoCacheFetch) {
            request.cache = 'no-cache';
        }

        if (asset?.useCredentials) {
            request.credentials = 'include';
        } else if (integrity && !config?.disableIntegrityCheck) {
            request.integrity = integrity;
        }

        return request;
    }

    // Reads a response as it arrives, telling the file how many bytes are in so far, and returns the bytes
    // when asked to keep them (in one buffer of the file's size, as it is to be hashed whole).
    async function read(response, file, keep) {
        const reader = response.body.getReader();
        let bytes = keep ? new Uint8Array(file.size) : null;
        let length = 0;
        for (;;) {
            const { done, value } = await reader.read();
            if (done) {
                break;
            }

            if (keep) {
                if (length + value.byteLength > bytes.length) {
                    const larger = new Uint8Array(Math.max(bytes.length * 2, length + value.byteLength));
                    larger.set(bytes.subarray(0, length));
                    bytes = larger;
                }

                bytes.set(value, length);
            }

            length += value.byteLength;
            file.loaded(length);
        }

        return bytes?.subarray(0, length);
    }

    async function check(bytes, hash, url, integrity) {
        const digest = new Uint8Array(await crypto.subtle.digest(hash.algorithm, bytes));
        if (btoa(String.fromCharCode(...digest)) !== hash.expected) {
            throw new Error(`${url} does not match its integrity hash, ${integrity}.`);
        }
    }

    // One attempt at a download. A file the loading screen counts is read as it arrives, which a download the
    // browser checks against its integrity hash does not allow: the browser hands that response over only
    // once the whole file is in and checked. So the hash is checked here instead, on the bytes read as they
    // arrive, and the file is handed over only once they match, as the browser would. A file the runtime
    // reads whole (an assembly) is handed over as those bytes, so it is held once. The runtime itself
    // (original) is handed over as the response fetched, which keeps its URL, which Chromium keys its cache of
    // compiled WebAssembly on: it is read from a copy, so it is held twice while it downloads. A hash this
    // cannot check is left to the browser, and the file counted once it is in.
    async function fetched(url, request, file, original) {
        if (!file) {
            return fetch(url, request);
        }

        const hash = hashOf(request.integrity);
        if (request.integrity && !hash) {
            const checked = await fetch(url, request);
            if (checked.ok) {
                file.loaded(Infinity);
            }

            return checked;
        }

        const response = await fetch(url, { ...request, integrity: undefined });
        if (!response.ok || !response.body) {
            return response;
        }

        if (!hash) {
            // Nothing to check: handed over as it streams in, and counted alongside.
            read(response.clone(), file, false).catch(() => {});
            return response;
        }

        if (original) {
            await check(await read(response.clone(), file, true), hash, url, request.integrity);
            return response;
        }

        const bytes = await read(response, file, true);
        await check(bytes, hash, url, request.integrity);
        return new Response(bytes, {
            status: response.status,
            statusText: response.statusText,
            headers: response.headers
        });
    }

    // A download that fails, as a network error or an error status, is tried again after each delay in turn.
    // The runtime retries a failed download itself, but twice within about 100ms, and a dropped connection or
    // a host swapping files mid-deploy (GitHub Pages) outlasts that. The last attempt's response or error is
    // the runtime's to report. A retry is fetched from the network, past the HTTP cache: with force-cache, a
    // failure the cache kept (a 404 from mid-deploy, say) would otherwise be all a retry ever got.
    async function download(url, request, delays, file, original) {
        for (let attempt = 0; ; attempt++) {
            const last = attempt >= delays.length;
            try {
                file?.loaded(0);
                let attemptRequest = request;
                if (attempt > 0) {
                    attemptRequest = { ...request, cache: 'reload' };
                }

                const response = await fetched(url, attemptRequest, file, original);
                if (response.ok || last) {
                    return response;
                }
            } catch (error) {
                if (last) {
                    throw error;
                }
            }

            await pause(delays[attempt]);
        }
    }

    // The Cache Storage cache to keep the runtime in, or null for none: runtimeCache's name; with true, the
    // app's own, named for its base path, so two apps on one origin keep apart; none with false; and when
    // runtimeCache is not given, the app's own for a runtime the build says is large. The app's own is
    // emptied whenever it is not used, so a runtime kept there before does not outstay the need for it.
    function runtimeStore(option, name) {
        const own = `blazor-boot ${new URL('.', document.baseURI).pathname}`;
        let store = null;
        if (typeof option === 'string' && option !== '') {
            store = option;
        } else if (option === true || (option == null && sizeOf(name) >= largeRuntime)) {
            store = own;
        }

        if (store !== own) {
            try {
                globalThis.caches?.delete(own).catch(() => {});
            } catch {
                // Cache Storage blocked: nothing was kept.
            }
        }

        return store;
    }

    // The runtime is kept under its URL and its integrity hash, so a runtime of another build is never taken
    // for it, even under the same URL (an app that does not fingerprint its files).
    function keyOf(url, integrity) {
        const key = new URL(url);
        key.searchParams.set('blazor-boot-integrity', integrity);
        return key.href;
    }

    // Whether a request kept in Cache Storage is an earlier build's runtime of this app: a runtime in the same
    // folder as this one, kept under another key. Anything else in the cache is left alone.
    function earlierRuntime(kept, url, key) {
        if (kept === key) {
            return false;
        }

        const keptUrl = new URL(kept);
        return runtimeFile.test(keptUrl.pathname) && new URL('.', keptUrl).href === new URL('.', url).href;
    }

    // A runtime compiled ahead of time can be tens of MB: more than a browser's HTTP cache keeps in one
    // entry, so it would be downloaded again on every visit. Cache Storage keeps it instead, and only once
    // it downloaded whole and passed its integrity check (so only with a sha256 integrity to check it
    // against). Without that, or with Cache Storage unavailable, it is downloaded as any other file, so the
    // HTTP cache still serves it if it can.
    async function runtime(uri, request, boot, store, file) {
        const url = new URL(uri, document.baseURI).href;
        let cache;
        let key;
        if (sha256.test(request.integrity ?? '')) {
            key = keyOf(url, request.integrity);
            try {
                cache = await caches.open(store);
                const kept = await cache.match(key);
                if (kept) {
                    file?.loaded(Infinity);
                    // Should the app not start with it (a copy that was damaged on disk, say), it is not kept,
                    // so the next visit downloads it again.
                    boot.forget = () => cache.delete(key).catch(() => {});
                    return kept;
                }
            } catch {
                // Cache Storage unavailable or blocked: download as usual.
                cache = undefined;
            }
        }

        const response = await download(url, request, boot.delays, file, true);
        if (cache && response.ok && !response.redirected) {
            // Kept in the background, so the runtime is handed over without waiting on it. Earlier builds'
            // runtimes go.
            cache
                .put(key, response.clone())
                .then(() => cache.keys())
                .then(requests => Promise.all(requests.filter(_ => earlierRuntime(_.url, url, key)).map(_ => cache.delete(_))))
                .catch(() => {});
        }

        return response;
    }

    // Blazor takes one loadBootResource, so retrying, the runtime cache and an app's own loader share it.
    // The options are handed over twice: at the top level, where .NET 10's blazor.webassembly.js reads them,
    // and under webAssembly, which .NET 11's reads in their place when there is one (as blazor.web.js does).
    function blazorOptions(options, boot) {
        const given = options.startOptions ?? {};
        const webAssembly = { ...(given.webAssembly ?? given) };
        const own = webAssembly.loadBootResource ?? given.loadBootResource;
        webAssembly.loadBootResource = (type, name, defaultUri, integrity, behavior) => {
            const result = own?.(type, name, defaultUri, integrity, behavior);
            if (result != null) {
                return result;
            }

            // The runtime's JavaScript is imported by URL, so it is left to the default.
            if (type === 'dotnetjs' || behavior?.startsWith('js-module')) {
                return null;
            }

            const request = requestFor(name, integrity);
            if (type === 'dotnetwasm') {
                const store = runtimeStore(options.runtimeCache, name);
                if (store) {
                    return runtime(defaultUri, request, boot, store, boot.track?.(name));
                }
            }

            if (boot.delays.length === 0) {
                return null;
            }

            return download(defaultUri, request, boot.delays, boot.track?.(name), type === 'dotnetwasm');
        };

        return { ...given, ...webAssembly, webAssembly };
    }

    // The runtime imports BlazorBoot.lib.module.js once it has read the boot config, and downloads nothing
    // until it has, so fetching the module then would be a round trip of its own before the downloads start.
    // Preloaded as the app starts, it is in by then. Its URL is fingerprinted, so it is read off the import map
    // the SDK writes into the page (OverrideHtmlAssetPlaceholders), with the hash the map lists for it. With no
    // import map naming the module, nothing is preloaded, and the runtime fetches it as before. Either way it
    // is fetched once: a preload that fails leaves the runtime's import failing, as its own fetch would.
    function preloadLibraryModule() {
        const resolve = specifier => {
            try {
                return new URL(specifier, document.baseURI).href;
            } catch {
                return null;
            }
        };
        const unfingerprinted = resolve('_content/BlazorBoot/BlazorBoot.lib.module.js');
        for (const script of document.querySelectorAll('script[type="importmap"]')) {
            let map;
            try {
                map = JSON.parse(script.textContent);
            } catch {
                continue;
            }

            const mapped = Object.entries(map?.imports ?? {}).find(([key]) => resolve(key) === unfingerprinted)?.[1];
            const url = typeof mapped === 'string' ? resolve(mapped) : null;
            if (!url) {
                continue;
            }

            const link = document.createElement('link');
            link.rel = 'modulepreload';
            link.href = url;
            const integrity = Object.entries(map.integrity ?? {}).find(([key]) => resolve(key) === url)?.[1];
            if (typeof integrity === 'string') {
                link.integrity = integrity;
            }

            document.head.append(link);
            return;
        }
    }

    function loadingScreen(loading) {
        if (loading === null) {
            return null;
        }

        if (loading === undefined || typeof loading === 'string') {
            return document.querySelector(loading ?? '.blazor-boot');
        }

        return loading;
    }

    // The loading screen's percentage: the bytes in so far, out of the bytes of every file being downloaded,
    // shown in its .blazor-boot-progress and set as its --blazor-boot-progress, for a bar of the app's own.
    // The total comes from the build, as a browser has none until the last response is in. Only the files
    // BlazorBoot downloads are counted: one an app's own loadBootResource fetches, or one the build gave no
    // size for, is left out of both. Returns what starts counting a file, given its name.
    function progress(screen) {
        const element = screen?.querySelector('.blazor-boot-progress');
        if (!element) {
            return null;
        }

        const files = new Map();
        let total = 0;
        let shown;
        const update = () => {
            let loaded = 0;
            for (const bytes of files.values()) {
                loaded += bytes;
            }

            const percent = Math.floor(loaded * 100 / total);
            if (percent === shown || !screen.isConnected) {
                return;
            }

            shown = percent;
            element.textContent = `${percent}%`;
            screen.style.setProperty('--blazor-boot-progress', `${percent}%`);
        };

        return name => {
            const size = sizeOf(name);
            if (!(size > 0)) {
                return undefined;
            }

            if (!files.has(name)) {
                files.set(name, 0);
                total += size;
            }

            update();
            return {
                size,
                // The bytes in so far: 0 as an attempt starts, Infinity once the file is in whole.
                loaded: bytes => {
                    files.set(name, Math.min(bytes, size));
                    update();
                }
            };
        };
    }

    function start(given) {
        const options = given ?? {};
        const name = options.name ?? 'The app';
        const delays = options.retryDelays ?? defaultDelays;

        // A selector that is not one is a failure to report, like any other, rather than a throw.
        let screen = null;
        let invalid;
        try {
            screen = loadingScreen(options.loading);
        } catch (error) {
            invalid = error;
        }

        const boot = {
            delays,
            // With retryDelays [], the runtime does the downloads, and BlazorBoot has none to count.
            track: delays.length === 0 ? null : progress(screen),
            // What forgets the runtime handed over from Cache Storage, when there was one.
            forget: null
        };

        const version = screen?.querySelector('.blazor-boot-version');
        if (version) {
            version.textContent = options.version ?? globalThis.blazorBootVersion ?? '';
        }

        // What goes wrong while the app starts is shown, as it happens: a failure is otherwise only in the
        // console, which a phone does not show, and the spinner turns on. Once the app has rendered, the
        // loading screen is gone and nothing is written.
        const show = reason => {
            if (!screen?.isConnected) {
                return;
            }

            screen.classList.add('blazor-boot-failed');
            const message = screen.querySelector('.blazor-boot-message');
            if (message) {
                message.textContent = `${name} could not start`;
            }

            const error = screen.querySelector('.blazor-boot-error');
            if (error) {
                error.textContent = describe(reason);
                error.hidden = false;
            }
        };
        let resolve;
        const outcome = new Promise(_ => resolve = _);
        let settled = false;
        let last;
        let quiet;
        let brokenRuntime = false;

        // Once the start is over, an error is the app's own, for its own error UI. start settles before
        // onFailure is called, so an onFailure that throws does not keep it from settling.
        const finish = started => {
            if (settled) {
                return;
            }

            settled = true;
            clearTimeout(quiet);
            removeEventListener('error', onError);
            removeEventListener('unhandledrejection', onRejection);
            resolve(started);
            if (started) {
                return;
            }

            show(last);
            if (brokenRuntime) {
                boot.forget?.();
            }

            try {
                options.onFailure?.(last);
            } catch (error) {
                // The app's own error, reported as uncaught, as it would be without BlazorBoot.
                setTimeout(() => {
                    throw error;
                });
            }
        };

        // When a file cannot be downloaded, Blazor.start never settles: the failure arrives only as unhandled
        // rejections, one per step that gave up, the last being Blazor's own "Failed to start platform.
        // Reason: ...". So an error from Blazor, the runtime or BlazorBoot while the app starts is taken as the
        // start failing, once the errors have stopped for a moment, and the last of them, the most specific,
        // is the reason.
        const failing = reason => {
            if (settled) {
                return;
            }

            last = reason;
            brokenRuntime ||= brokenWasm(reason);
            show(reason);
            clearTimeout(quiet);
            quiet = setTimeout(() => finish(false), 500);
        };
        const onError = event => {
            if (fromTheStart(event.error, event.filename)) {
                failing(event.error ?? event.message);
            }
        };
        const onRejection = event => {
            if (fromTheStart(event.reason)) {
                failing(event.reason);
            }
        };
        addEventListener('error', onError);
        addEventListener('unhandledrejection', onRejection);

        const fail = reason => {
            last = reason;
            finish(false);
        };

        if (invalid) {
            fail(invalid);
            return outcome;
        }

        if (typeof WebAssembly !== 'object') {
            fail(new Error(`This browser has WebAssembly turned off, and ${name} runs on it. On an iPhone or iPad, Lockdown Mode turns it off.`));
            return outcome;
        }

        if (typeof Blazor === 'undefined') {
            fail(new Error('_framework/blazor.webassembly.js did not load.'));
            return outcome;
        }

        try {
            preloadLibraryModule();
            Promise.resolve(Blazor.start(blazorOptions(options, boot))).then(() => finish(true), fail);
        } catch (error) {
            fail(error);
        }

        return outcome;
    }

    // configLoaded is BlazorBoot.lib.module.js's, not the app's: the runtime's config, once it is read.
    globalThis.BlazorBoot = {
        start,
        configLoaded: loaded => {
            config = loaded;
            assets = undefined;
        }
    };
})();
