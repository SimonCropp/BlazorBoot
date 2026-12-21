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
//                   time can be.
//     onFailure     Called with the reason when the app cannot start.
//     startOptions  Passed on to Blazor.start, at its top level or under webAssembly. A loadBootResource
//                   of its own is asked first, and whatever it returns other than null is used.
//
// start returns a promise of true once the app has started, or false when it could not; it never rejects.
(() => {
    const defaultDelays = [250, 1000, 3000];
    const sha256 = /^sha256-[A-Za-z0-9+/]{43}=$/;
    const hashes = /^(sha256|sha384|sha512)-([A-Za-z0-9+/]+={0,2})$/;
    const algorithms = { sha256: 'SHA-256', sha384: 'SHA-384', sha512: 'SHA-512' };

    // A runtime this large is kept in Cache Storage when runtimeCache is not given: 25 MiB, the most
    // Chromium's HTTP cache keeps in one entry on Windows with 2-20 GB of disk free (a browser drops a larger
    // response whole: https://github.com/dotnet/runtime/issues/138636). A smaller one is left to the HTTP
    // cache, as Chromium keeps the code it compiled from a runtime that came from the network; it does not
    // for a runtime from Cache Storage, which is compiled again on every visit.
    const largeRuntime = 25 * 1024 * 1024;

    // The size of each file the runtime downloads, by name, which the package's build target writes into the
    // boot config, and BlazorBoot.lib.module.js hands over once the runtime has read it.
    let sizes;

    const pause = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));

    const describe = reason => String(reason?.message ?? reason ?? 'Unknown error');

    // The hash to check a download against here: a single sha256, sha384 or sha512 one, and only with
    // WebCrypto to hash with, which a browser offers on HTTPS and localhost alone.
    function hashOf(integrity) {
        const match = hashes.exec(integrity ?? '');
        if (!match || !globalThis.crypto?.subtle) {
            return null;
        }

        return { algorithm: algorithms[match[1]], expected: match[2] };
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

    // One attempt at a download. A file the loading screen counts is read as it arrives, which a download the
    // browser checks against its integrity hash does not allow: the browser hands that response over only
    // once the whole file is in and checked. So the hash is checked here instead, on a copy read as it
    // arrives, and the response is handed over only once it matches, as the browser would. It is the response
    // fetched, not one made from the bytes, so it keeps its URL, which Chromium keys its cache of compiled
    // WebAssembly on. A hash this cannot check is left to the browser, and the file counted once it is in.
    async function fetched(url, integrity, cache, file) {
        if (!file) {
            return fetch(url, { cache, integrity: integrity || undefined });
        }

        const hash = hashOf(integrity);
        if (integrity && !hash) {
            const checked = await fetch(url, { cache, integrity });
            if (checked.ok) {
                file.loaded(Infinity);
            }

            return checked;
        }

        const response = await fetch(url, { cache });
        if (!response.ok || !response.body) {
            return response;
        }

        const reading = read(response.clone(), file, hash !== null);
        if (!hash) {
            // Nothing to check: handed over as it streams in, and counted alongside.
            reading.catch(() => {});
            return response;
        }

        const digest = new Uint8Array(await crypto.subtle.digest(hash.algorithm, await reading));
        if (btoa(String.fromCharCode(...digest)) !== hash.expected) {
            throw new Error(`${url} does not match its integrity hash, ${integrity}.`);
        }

        return response;
    }

    // A download that fails, as a network error or an error status, is tried again after each delay in turn.
    // The runtime retries a failed download itself, but twice within about 100ms, and a dropped connection or
    // a host swapping files mid-deploy (GitHub Pages) outlasts that. The last attempt's response or error is
    // the runtime's to report.
    async function download(url, integrity, delays, cache, file) {
        for (let attempt = 0; ; attempt++) {
            const last = attempt >= delays.length;
            try {
                file?.loaded(0);
                const response = await fetched(url, integrity, cache, file);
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
        } else if (option === true || (option == null && sizes?.[name] >= largeRuntime)) {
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

    // A runtime compiled ahead of time can be tens of MB: more than a browser's HTTP cache keeps in one
    // entry, so it would be downloaded again on every visit. Cache Storage keeps it instead, under its
    // fingerprinted URL, which changes with its content, and only once it downloaded whole and passed its
    // integrity check (so only with a sha256 integrity to check it against).
    async function runtime(uri, integrity, delays, store, file) {
        const url = new URL(uri, document.baseURI).href;
        let cache;
        if (sha256.test(integrity)) {
            try {
                cache = await caches.open(store);
                const kept = await cache.match(url);
                if (kept) {
                    file?.loaded(Infinity);
                    return kept;
                }
            } catch {
                // Cache Storage unavailable or blocked: download as usual.
                cache = undefined;
            }
        }

        const response = await download(url, integrity, delays, 'reload', file);
        if (cache && response.ok && !response.redirected) {
            // Kept in the background, so the runtime compiles as it streams in. Earlier builds' runtimes go.
            cache
                .put(url, response.clone())
                .then(() => cache.keys())
                .then(requests => Promise.all(requests.filter(_ => _.url !== url).map(_ => cache.delete(_))))
                .catch(() => {});
        }

        return response;
    }

    // Blazor takes one loadBootResource, so retrying, the runtime cache and an app's own loader share it.
    // The options are handed over twice: at the top level, where .NET 10's blazor.webassembly.js reads them,
    // and under webAssembly, which .NET 11's reads in their place when there is one (as blazor.web.js does).
    function blazorOptions(options, delays, track) {
        const given = options.startOptions ?? {};
        const webAssembly = { ...(given.webAssembly ?? given) };
        const own = webAssembly.loadBootResource;
        webAssembly.loadBootResource = (type, name, defaultUri, integrity, behavior) => {
            const result = own?.(type, name, defaultUri, integrity, behavior);
            if (result != null) {
                return result;
            }

            // The runtime's JavaScript is imported by URL, so it is left to the default.
            if (type === 'dotnetjs' || behavior?.startsWith('js-module')) {
                return null;
            }

            if (type === 'dotnetwasm') {
                const store = runtimeStore(options.runtimeCache, name);
                if (store) {
                    return runtime(defaultUri, integrity, delays, store, track?.(name));
                }
            }

            if (delays.length === 0) {
                return null;
            }

            return download(defaultUri, integrity, delays, 'no-cache', track?.(name));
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
            const size = sizes?.[name];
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

    function start(options = {}) {
        const name = options.name ?? 'The app';
        const delays = options.retryDelays ?? defaultDelays;
        const screen = loadingScreen(options.loading);
        // With retryDelays [], the runtime does the downloads, and BlazorBoot has none to count.
        const track = delays.length === 0 ? null : progress(screen);

        const version = screen?.querySelector('.blazor-boot-version');
        if (version) {
            version.textContent = options.version ?? globalThis.blazorBootVersion ?? '';
        }

        // Whatever goes wrong while the app starts is shown, as it happens: a failure is otherwise only in
        // the console, which a phone does not show, and the spinner turns on. Once the app has rendered, the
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

        // Once the start is over, an error is the app's own, for its own error UI.
        const finish = started => {
            if (settled) {
                return;
            }

            settled = true;
            clearTimeout(quiet);
            removeEventListener('error', onError);
            removeEventListener('unhandledrejection', onRejection);
            if (!started) {
                show(last);
                options.onFailure?.(last);
            }

            resolve(started);
        };

        // When a file cannot be downloaded, Blazor.start never settles: the failure arrives only as unhandled
        // rejections, one per step that gave up, the last being Blazor's own "Failed to start platform.
        // Reason: ...". So an error while the app starts is taken as the start failing, once the errors have
        // stopped for a moment, and the last of them, the most specific, is the reason.
        const failing = reason => {
            last = reason;
            show(reason);
            clearTimeout(quiet);
            quiet = setTimeout(() => finish(false), 500);
        };
        const onError = event => failing(event.error ?? event.message);
        const onRejection = event => failing(event.reason);
        addEventListener('error', onError);
        addEventListener('unhandledrejection', onRejection);

        const fail = reason => {
            last = reason;
            finish(false);
        };

        if (typeof WebAssembly !== 'object') {
            fail(new Error(`This browser has WebAssembly turned off, and ${name} runs on it. On an iPhone or iPad, Lockdown Mode turns it off.`));
            return outcome;
        }

        if (typeof Blazor === 'undefined') {
            fail(new Error('_framework/blazor.webassembly.js did not load.'));
            return outcome;
        }

        preloadLibraryModule();
        try {
            Promise.resolve(Blazor.start(blazorOptions(options, delays, track))).then(() => finish(true), fail);
        } catch (error) {
            fail(error);
        }

        return outcome;
    }

    // configLoaded is BlazorBoot.lib.module.js's, not the app's: the runtime's boot config, once it is read.
    globalThis.BlazorBoot = {
        start,
        configLoaded: config => {
            sizes = config?.extensions?.blazorBoot;
        }
    };
})();
