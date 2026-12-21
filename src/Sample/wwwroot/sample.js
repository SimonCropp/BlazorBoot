// Starts the sample, for both of its pages. A page names the Cache Storage cache to keep the runtime in with
// data-runtime-cache on this script's tag (cached/index.html does). The tests vary the rest through the
// query string, and read the outcome off window.
(() => {
    const script = document.currentScript;
    const query = new URLSearchParams(location.search);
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
