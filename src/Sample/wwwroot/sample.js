// Starts the sample, for both of its pages. A page names the Cache Storage cache to keep the runtime in with
// data-runtime-cache on this script's tag (cached/index.html does); without it, BlazorBoot decides by the
// runtime's size. The tests vary the rest through the query string, and read the outcome off window.
(() => {
    const script = document.currentScript;
    const query = new URLSearchParams(location.search);

    // ?slow spreads every download over two seconds (?slow=5000 for five), its bytes let through a twentieth
    // at a time, so the loading screen and its percentage can be watched even from localhost. It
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

    // ?noWebCrypto hides WebCrypto, as a browser does away from HTTPS and localhost, which leaves checking each
    // download's hash to the browser even with the percentage on the loading screen. .NET 11's runtime does
    // not start without WebCrypto, so this is for .NET 10's.
    if (query.has('noWebCrypto')) {
        Object.defineProperty(Crypto.prototype, 'subtle', { get: () => undefined });
    }

    // Changes the boot config as BlazorBoot is handed it, which is before the runtime downloads anything.
    const changeConfig = change => {
        const configLoaded = BlazorBoot.configLoaded;
        BlazorBoot.configLoaded = config => {
            change(config);
            configLoaded(config);
        };
    };

    // ?runtimeSize=30000000 tells BlazorBoot the runtime is that many bytes, in place of the size the build
    // wrote, as a runtime compiled ahead of time can be: large enough for runtimeCache to be on when not given.
    // ?noRuntimeSize leaves the runtime's size out, as for a file the build gave no size for.
    if (query.has('runtimeSize') || query.has('noRuntimeSize')) {
        changeConfig(config => {
            const sizes = config?.extensions?.blazorBoot ?? {};
            for (const name of Object.keys(sizes)) {
                if (!name.startsWith('dotnet.native.')) {
                    continue;
                }

                if (query.has('noRuntimeSize')) {
                    delete sizes[name];
                } else {
                    sizes[name] = Number(query.get('runtimeSize'));
                }
            }
        });
    }

    // ?noIntegrity takes the integrity hashes out of the boot config, so each download comes with none to be
    // checked against.
    if (query.has('noIntegrity')) {
        changeConfig(config => {
            for (const assets of Object.values(config.resources)) {
                if (!Array.isArray(assets)) {
                    continue;
                }

                for (const asset of assets) {
                    delete asset.hash;
                }
            }
        });
    }

    // ?wrongHash gives System.Private.CoreLib an integrity hash in the boot config that its bytes do not have.
    if (query.has('wrongHash')) {
        changeConfig(config => {
            for (const assets of Object.values(config.resources)) {
                if (!Array.isArray(assets)) {
                    continue;
                }

                for (const asset of assets) {
                    if (asset.name.startsWith('System.Private.CoreLib.')) {
                        asset.hash = `sha256-${'A'.repeat(43)}=`;
                    }
                }
            }
        });
    }

    // ?throwingOnFailure has onFailure throw, once it has noted the reason, as an app's own code might.
    const options = {
        name: 'Sample',
        onFailure: reason => {
            window.bootFailures = (window.bootFailures ?? 0) + 1;
            window.bootFailure = String(reason?.message ?? reason);
            if (query.has('throwingOnFailure')) {
                throw new Error('onFailure threw.');
            }
        }
    };
    if (script.dataset.runtimeCache) {
        options.runtimeCache = script.dataset.runtimeCache;
    }

    if (query.has('noRuntimeCache')) {
        options.runtimeCache = false;
    }

    // ?progressDelay=0 has the percentage shown from the start of the downloads.
    if (query.has('progressDelay')) {
        options.progressDelay = Number(query.get('progressDelay'));
    }

    if (query.has('noRetry')) {
        options.retryDelays = [];
    }

    // ?own gives the sample a loadBootResource of its own, which notes what it is asked for and leaves it to the
    // package; ?own=uri has it send each .wasm file to a URL of its own instead. It is at the top level of
    // startOptions, which also gets a webAssembly of its own with ?webAssembly.
    const startOptions = {};
    if (query.has('own')) {
        const elsewhere = query.get('own') === 'uri';
        startOptions.loadBootResource = (type, name, defaultUri) => {
            (window.ownCalls ??= []).push(name);
            if (elsewhere && name.endsWith('.wasm')) {
                return `${defaultUri}?own`;
            }

            return null;
        };
    }

    if (query.has('webAssembly')) {
        startOptions.webAssembly = {};
    }

    // ?noIntegrityCheck tells the runtime not to check the integrity hashes, through its config.
    if (query.has('noIntegrityCheck')) {
        startOptions.configureRuntime = builder => builder.withConfig({ disableIntegrityCheck: true });
    }

    if (Object.keys(startOptions).length > 0) {
        options.startOptions = startOptions;
    }

    // ?loading=#app names the loading screen by a selector, ?loadingElement=#app hands over the element a
    // selector finds, and ?noLoading has none.
    if (query.has('loading')) {
        options.loading = query.get('loading');
    }

    if (query.has('loadingElement')) {
        options.loading = document.querySelector(query.get('loadingElement'));
    }

    if (query.has('noLoading')) {
        options.loading = null;
    }

    // ?gitHubRepo=SimonCropp/BlazorBoot has a failure link to a new issue there. ?reportUrl=https://example.test/help
    // has it link there instead, and ?reportFunction to what a function makes of the failure: nowhere with
    // ?reportFunction=null, and with ?reportFunction=throw it throws. The first two only pick from the addresses
    // here, and any other gets no link: this page is on a public site, where a link to it could otherwise have
    // its report link go anywhere, or run a script.
    const gitHubRepos = ['SimonCropp/BlazorBoot', 'https://github.example/team/app.git'];
    const reportUrls = ['https://example.test/help'];
    options.gitHubRepo = gitHubRepos.find(_ => _ === query.get('gitHubRepo'));
    options.reportUrl = reportUrls.find(_ => _ === query.get('reportUrl'));

    if (query.has('reportFunction')) {
        options.reportUrl = failure => {
            window.reported = failure;
            if (query.get('reportFunction') === 'throw') {
                throw new Error('reportUrl threw.');
            }

            if (query.get('reportFunction') === 'null') {
                return null;
            }

            return `https://example.test/report?${new URLSearchParams({ message: failure.message })}`;
        };
    }

    // ?ownReport puts a report link of the sample's own on the loading screen, above the message.
    if (query.has('ownReport')) {
        const link = document.createElement('a');
        link.className = 'blazor-boot-report';
        link.textContent = 'Tell us';
        link.hidden = true;
        document.querySelector('.blazor-boot').prepend(link);
    }

    // ?noName leaves the sample unnamed.
    if (query.has('noName')) {
        delete options.name;
    }

    BlazorBoot.start(options).then(started => window.bootStarted = started);
})();
