using System.Diagnostics;
using System.Runtime.CompilerServices;

// Whether the build target has the scripts a start imports preloaded as modules, which the app's pages decide:
// not where a page has the link above its import map, as some browsers then ignore the map, and the app does not
// start. Only the target that reads the pages is run, in a project with nothing else in it.
public class PreloadPageTests
{
    const string link = """<link rel="preload" id="webassembly" />""";
    const string map = """<script type="importmap"></script>""";
    const string warning = "BLAZORBOOT001";

    [Test]
    [Arguments(map + "\n" + link, "true", false)]
    [Arguments(link, "true", false)]
    [Arguments(link + "\n" + map, "false", true)]
    // The SDK takes a link with no id to ask for every group.
    [Arguments("<link rel=\"preload\">\n" + map, "false", true)]
    // A link of the page's own is not the one the SDK fills in.
    [Arguments("<link rel=\"preload\" href=\"app.css\" as=\"style\" />\n" + map + "\n" + link, "true", false)]
    [Arguments(map, "false", false)]
    public async Task ThePageDecides(string head, string modulePreload, bool warns)
    {
        var (value, output) = await ReadPages([head]);

        await Assert.That(value).IsEqualTo(modulePreload);
        await Assert.That(output.Contains(warning)).IsEqualTo(warns);
    }

    [Test]
    public async Task NoPage()
    {
        var (value, output) = await ReadPages([]);

        await Assert.That(value).IsEqualTo("false");
        await Assert.That(output).DoesNotContain(warning);
    }

    // What marks the scripts is the same for every page, so one page with the link above its map decides for all.
    [Test]
    public async Task OnePageDecidesForAll()
    {
        var (value, output) = await ReadPages([map + link, link + map]);

        await Assert.That(value).IsEqualTo("false");
        await Assert.That(output).Contains("page1.html");
        await Assert.That(output).DoesNotContain("page0.html");
    }

    // The SDK fills in no page then, so what is on them says nothing of how the marks are read.
    [Test]
    public async Task NotWhereTheSdkFillsInNoPage()
    {
        var (value, output) = await ReadPages([link + map, map + link], overridePlaceholders: false);

        await Assert.That(value).IsEqualTo("false");
        await Assert.That(output).DoesNotContain(warning);
    }

    static async Task<(string Value, string Output)> ReadPages(string[] heads, bool overridePlaceholders = true)
    {
        var directory = Directory.CreateTempSubdirectory("blazorboot-pages");
        try
        {
            for (var i = 0; i < heads.Length; i++)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(directory.FullName, $"page{i}.html"),
                    $"<html><head>\n{heads[i]}\n</head></html>");
            }

            var project = Path.Combine(directory.FullName, "Pages.proj");
            await File.WriteAllTextAsync(
                project,
                $"""
                 <Project>
                   <PropertyGroup>
                     <OverrideHtmlAssetPlaceholders>{overridePlaceholders}</OverrideHtmlAssetPlaceholders>
                   </PropertyGroup>
                   <ItemGroup>
                     <Content Include="*.html" />
                   </ItemGroup>
                   <Import Project="{TargetsPath()}" />
                   <Target Name="Report" DependsOnTargets="_BlazorBootReadPages">
                     <Message Importance="high" Text="ModulePreload=$(_BlazorBootModulePreload);" />
                   </Target>
                 </Project>
                 """);

            using var process = Process.Start(
                new ProcessStartInfo("dotnet", ["msbuild", project, "-target:Report", "-nologo", "-nodeReuse:false", "-terminalLogger:off"])
                {
                    RedirectStandardOutput = true
                })!;
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            await Assert.That(process.ExitCode).IsEqualTo(0).Because(output);
            return (Regex.Match(output, "ModulePreload=(.*?);").Groups[1].Value, output);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    static string TargetsPath([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "BlazorBoot", "build", "BlazorBoot.targets"));
}
