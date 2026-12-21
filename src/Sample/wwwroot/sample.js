// Starts the sample, for both of its pages. A page names the Cache Storage cache to keep the runtime in with
// data-runtime-cache on this script's tag (cached/index.html does). The tests vary the rest through the
// query string, and read the outcome off window.
(() => {
    const script = document.currentScript;
    const query = new URLSearchParams(location.search);

    // ?slow holds every download back two seconds (?slow=500 for half a second), so the loading screen can be
    // watched even from localhost. It wraps fetch, which the package downloads through, rather than giving a
    // loadBootResource of its own: that would be used in place of the package's retrying and runtime cache.
    if (query.has('slow')) {
        const delay = Number(query.get('slow')) || 2000;
        const original = window.fetch;
        window.fetch = async (...args) => {
            await new Promise(resolve => setTimeout(resolve, delay));
            return original.apply(window, args);
        };
    }
    const options = {
        name: 'Sample',
        onFailure: reason => window.bootFailure = String(reason?.message ?? reason)
    };
    if (script.dataset.runtimeCache) {
        options.runtimeCache = script.dataset.runtimeCache;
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
