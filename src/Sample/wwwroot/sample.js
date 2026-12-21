// Starts the sample, for both of its pages. A page names the Cache Storage cache to keep the runtime in with
// data-runtime-cache on this script's tag (cached/index.html does); without it, BlazorBoot decides by the
// runtime's size. The tests vary the rest through the query string, and read the outcome off window.
(() => {
    const script = document.currentScript;
    const query = new URLSearchParams(location.search);

    // ?slow spreads every download over two seconds (?slow=500 for half a second), its bytes let through a
    // twentieth at a time, so the loading screen and its percentage can be watched even from localhost. It
    // wraps fetch, which the package downloads through, rather than giving a loadBootResource of its own:
    // that would be used in place of the package's retrying, hash checking and runtime cache. The response
    // passed on is made from the bytes, so it has no URL, and Chromium does not cache the runtime compiled
    // from it.
    if (query.has('slow')) {
        const duration = Number(query.get('slow')) || 2000;
        const steps = 20;
        const original = window.fetch;
        window.fetch = async (...args) => {
            const response = await original.apply(window, args);
            if (!response.ok || !response.body) {
                return response;
            }

            const bytes = new Uint8Array(await response.arrayBuffer());
            const body = new ReadableStream({
                async start(controller) {
                    for (let step = 1; step <= steps; step++) {
                        await new Promise(resolve => setTimeout(resolve, duration / steps));
                        const from = Math.floor(bytes.length * (step - 1) / steps);
                        controller.enqueue(bytes.slice(from, Math.floor(bytes.length * step / steps)));
                    }

                    controller.close();
                }
            });
            return new Response(body, {
                status: response.status,
                statusText: response.statusText,
                headers: response.headers
            });
        };
    }

    // ?noProgress takes the percentage off the loading screen, which leaves checking each download's hash to
    // the browser, as BlazorBoot does when there is nothing to count for.
    if (query.has('noProgress')) {
        document.querySelector('.blazor-boot-progress')?.remove();
    }

    // ?runtimeSize=30000000 tells BlazorBoot the runtime is that many bytes, in place of the size the build
    // wrote, as a runtime compiled ahead of time can be: large enough for runtimeCache to be on when not given.
    if (query.has('runtimeSize')) {
        const configLoaded = BlazorBoot.configLoaded;
        BlazorBoot.configLoaded = config => {
            const sizes = config?.extensions?.blazorBoot ?? {};
            for (const name of Object.keys(sizes)) {
                if (name.startsWith('dotnet.native.')) {
                    sizes[name] = Number(query.get('runtimeSize'));
                }
            }

            configLoaded(config);
        };
    }

    const options = {
        name: 'Sample',
        onFailure: reason => window.bootFailure = String(reason?.message ?? reason)
    };
    if (script.dataset.runtimeCache) {
        options.runtimeCache = script.dataset.runtimeCache;
    }

    if (query.has('noRuntimeCache')) {
        options.runtimeCache = false;
    }

    if (query.has('noRetry')) {
        options.retryDelays = [];
    }

    if (query.has('own')) {
        options.startOptions = {
            loadBootResource: (type, name) => {
                (window.ownCalls ??= []).push(name);
                return null;
            }
        };
    }

    BlazorBoot.start(options).then(started => window.bootStarted = started);
})();
