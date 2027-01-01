// Holds one of a page's files back until the browser has asked for each of some scripts, to show that none of
// them waits on that file. Each is given as a pattern its URL matches. A script never asked for lets the file
// go after ten seconds, so that the test fails on what is missing rather than on a page that never loads.
class HeldBack
{
    public const string BlazorScript = @"/_framework/blazor\.webassembly(\.[a-z0-9]+)?\.js$";
    // Named with its fingerprint, which is always ten characters, only where the page has an import map.
    public const string DotnetScript = @"/_framework/dotnet(\.[a-z0-9]{10})?\.js$";
    public const string RuntimeScript = @"/_framework/dotnet\.runtime\.[a-z0-9]+\.js$";
    public const string NativeScript = @"/_framework/dotnet\.native\.[a-z0-9]+\.js$";
    public const string LibraryModule = @"/_content/BlazorBoot/BlazorBoot\.[a-z0-9]+\.lib\.module\.js$";

    // Every script a start imports.
    public static string[] Scripts { get; } = [DotnetScript, LibraryModule, RuntimeScript, NativeScript];

    ConcurrentDictionary<string, int> requests = [];
    TaskCompletionSource allRequested = new();

    HeldBack(IEnumerable<string> scripts)
    {
        foreach (var script in scripts)
        {
            requests[script] = 0;
        }
    }

    // The scripts the browser had not asked for when the file was let go. Null until it has been.
    public IReadOnlyList<string>? Missing { get; private set; }

    // How many times each was asked for, over the whole start.
    public IReadOnlyDictionary<string, int> Requests => requests;

    public static async Task<HeldBack> Start(IPage page, string file, params string[] scripts)
    {
        var held = new HeldBack(scripts);
        page.Request += (_, request) => held.Requested(request.Url);
        await page.RouteAsync(
            new Regex(file),
            async _ =>
            {
                await Task.WhenAny(held.allRequested.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                held.Missing ??= held.NotRequested();
                await _.ContinueAsync();
            });
        return held;
    }

    void Requested(string url)
    {
        foreach (var script in requests.Keys.Where(_ => Regex.IsMatch(url, _)))
        {
            requests.AddOrUpdate(script, 1, (_, previous) => previous + 1);
        }

        if (NotRequested().Count == 0)
        {
            allRequested.TrySetResult();
        }
    }

    IReadOnlyList<string> NotRequested() =>
        requests
            .Where(_ => _.Value == 0)
            .Select(_ => _.Key)
            .ToList();
}
