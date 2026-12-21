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
//                   page nothing is shown, and onFailure still hears of a failure.
//     retryDelays   The pauses, in milliseconds, before a failed download is tried again. Default
//                   [250, 1000, 3000]; [] leaves downloads to the runtime.
//     runtimeCache  The name of a Cache Storage cache to keep the runtime (dotnet.native.*.wasm) in.
//                   Off by default.
//     onFailure     Called with the reason when the app cannot start.
//     startOptions  Passed on to Blazor.start, at its top level or under webAssembly. A loadBootResource
//                   of its own is asked first, and whatever it returns other than null is used.
//
// start returns a promise of true once the app has started, or false when it could not; it never rejects.
(() => {
    const defaultDelays = [250, 1000, 3000];
    const sha256 = /^sha256-[A-Za-z0-9+/]{43}=$/;

    const pause = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));

    const describe = reason => String(reason?.message ?? reason ?? 'Unknown error');

    // A download that fails, as a network error or an error status, is tried again after each delay in turn.
    // The runtime retries a failed download itself, but twice within about 100ms, and a dropped connection or
    // a host swapping files mid-deploy (GitHub Pages) outlasts that. The last attempt's response or error is
    // the runtime's to report.
    async function download(url, integrity, delays, cache) {
        for (let attempt = 0; ; attempt++) {
            const last = attempt >= delays.length;
            try {
                const response = await fetch(url, { cache, integrity: integrity || undefined });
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

    // A runtime compiled ahead of time is tens of MB: more than Chromium's HTTP cache keeps in one entry, so
    // it would be downloaded again on every visit. Cache Storage keeps it instead, under its fingerprinted
    // URL, which changes with its content, and only once it downloaded whole and passed its integrity check
    // (so only with a sha256 integrity to check it against).
    async function runtime(uri, integrity, delays, store) {
        const url = new URL(uri, document.baseURI).href;
        let cache;
        if (sha256.test(integrity)) {
            try {
                cache = await caches.open(store);
                const kept = await cache.match(url);
                if (kept) {
                    return kept;
                }
            } catch {
                // Cache Storage unavailable or blocked: download as usual.
                cache = undefined;
            }
        }

        const response = await download(url, integrity, delays, 'reload');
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
    // blazor.webassembly.js reads its options from webAssembly when there is one (as blazor.web.js does),
    // so they are always handed over there.
    function blazorOptions(options, delays) {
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

            if (type === 'dotnetwasm' && options.runtimeCache) {
                return runtime(defaultUri, integrity, delays, options.runtimeCache);
            }

            if (delays.length === 0) {
                return null;
            }

            return download(defaultUri, integrity, delays, 'no-cache');
        };

        if (given.webAssembly) {
            return { ...given, webAssembly };
        }

        return { webAssembly };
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

    function start(options = {}) {
        const name = options.name ?? 'The app';
        const delays = options.retryDelays ?? defaultDelays;
        const screen = loadingScreen(options.loading);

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

        try {
            Promise.resolve(Blazor.start(blazorOptions(options, delays))).then(() => finish(true), fail);
        } catch (error) {
            fail(error);
        }

        return outcome;
    }

    globalThis.BlazorBoot = { start };
})();
