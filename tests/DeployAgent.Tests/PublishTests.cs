using System.IO.Compression;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Validation;
using DeployAgent.Infrastructure.Publishing;

namespace DeployAgent.Tests;

/// <summary>A temporary folder that tests fill with made-up publish output.</summary>
public sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("DeployAgentTests").FullName;

    /// <summary>A real, portable .NET assembly.</summary>
    public static readonly byte[] Assembly = File.ReadAllBytes(typeof(TempFolder).Assembly.Location);

    public TempFolder Add(string relative, string content = "") => Add(relative, System.Text.Encoding.UTF8.GetBytes(content));

    public TempFolder Add(string relative, byte[] content)
    {
        var path = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return this;
    }

    public string Zip()
    {
        var path = Path + ".zip";
        File.Delete(path);
        ZipFile.CreateFromDirectory(Path, path);
        return path;
    }

    public void Dispose()
    {
        // Remove links first; deleting them as part of a tree needs administrator rights.
        var links = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        foreach (var link in new DirectoryInfo(Path).EnumerateDirectories("*", links).Where(d => d.LinkTarget is not null).ToList())
            link.Delete();
        Directory.Delete(Path, recursive: true);
        File.Delete(Path + ".zip");
    }
}

public class BackendInspectionTests : IDisposable
{
    private const string Web10 = """{"runtimeOptions":{"tfm":"net10.0","frameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},{"name":"Microsoft.AspNetCore.App","version":"10.0.1"}]}}""";
    private const string WebConfig = """<configuration><location path="."><system.webServer><handlers><add name="aspNetCore" modules="AspNetCoreModuleV2" /></handlers><aspNetCore processPath="dotnet" arguments=".\Shop.Api.dll" /></system.webServer></location></configuration>""";

    private readonly TempFolder _folder = new();
    public void Dispose() => _folder.Dispose();

    private static Task<PublishReport<BackendInfo>> InspectAsync(string path) => new PublishInspector().InspectBackendAsync(path);
    private TempFolder AddApp(string root = "") => _folder.Add(root + "Shop.Api.dll", TempFolder.Assembly).Add(root + "Shop.Api.runtimeconfig.json", Web10);

    private async Task<PublishIssue> FailAsync()
    {
        var report = await InspectAsync(_folder.Path);
        Assert.False(report.IsUsable);
        return report.Issues.Single(i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public async Task Reads_a_framework_dependent_app_from_a_folder_and_a_zip()
    {
        AddApp().Add("web.config", WebConfig);
        foreach (var path in new[] { _folder.Path, _folder.Zip() })
        {
            var report = await InspectAsync(path);
            Assert.True(report.IsUsable);
            Assert.Empty(report.Issues);
            var info = report.Info!;
            Assert.Equal(("", "Shop.Api.dll", new Version(10, 0, 1), false, false, null),
                (info.Root, info.EntryPoint, info.Runtime, info.IsSelfContained, info.Is32Bit, info.WebConfig));
            Assert.True(info.TotalBytes > TempFolder.Assembly.Length);
        }
    }

    [Fact]
    public async Task Finds_the_app_in_a_subfolder()
    {
        AddApp("publish/").Add("publish/web.config", WebConfig);
        Assert.Equal("publish", (await InspectAsync(_folder.Zip())).Info!.Root);
    }

    [Fact]
    public async Task A_missing_web_config_is_generated_but_not_written()
    {
        AddApp();
        var report = await InspectAsync(_folder.Path);
        Assert.True(report.IsUsable);
        Assert.Equal(IssueSeverity.Warning, Assert.Single(report.Issues).Severity);
        Assert.False(File.Exists(Path.Combine(_folder.Path, "web.config")));

        // The generated file must itself pass the check.
        _folder.Add("web.config", report.Info!.WebConfig!);
        Assert.Empty((await InspectAsync(_folder.Path)).Issues);
    }

    [Fact]
    public async Task Source_code_shows_the_publish_command()
    {
        AddApp("bin/Release/net10.0/publish/").Add("Shop.Api.csproj", "<Project />");
        Assert.Contains("dotnet publish", (await FailAsync()).Command);
    }

    [Fact]
    public async Task Explains_what_makes_a_backend_unusable()
    {
        Assert.Contains("No published ASP.NET Core app", (await FailAsync()).Message);

        _folder.Add("Shop.Api.runtimeconfig.json", """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""").Add("Shop.Api.dll", TempFolder.Assembly);
        Assert.Contains("not an ASP.NET Core web app", (await FailAsync()).Message);

        _folder.Add("Shop.Api.runtimeconfig.json", "{ broken");
        Assert.Contains("damaged", (await FailAsync()).Message);

        AddApp().Add("web.config", WebConfig.Replace("AspNetCoreModuleV2", "AspNetCoreModule"));
        Assert.Contains("AspNetCoreModuleV2", (await FailAsync()).Message);
        _folder.Add("web.config", "<configuration>");
        Assert.Contains("not valid XML", (await FailAsync()).Message);
        _folder.Add("web.config", WebConfig.Replace("Shop.Api", "Other"));
        Assert.Contains("\"Other\"", (await FailAsync()).Message);

        _folder.Add("web.config", WebConfig);
        File.Delete(Path.Combine(_folder.Path, "Shop.Api.dll"));
        Assert.Contains("Shop.Api.dll is missing", (await FailAsync()).Message);
    }

    [Fact]
    public async Task A_self_contained_app_needs_no_runtime_but_must_be_built_for_windows()
    {
        const string selfContained = """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.AspNetCore.App","version":"10.0.1"}]}}""";
        AddApp().Add("Shop.Api.runtimeconfig.json", selfContained).Add("web.config", WebConfig.Replace("processPath=\"dotnet\"", @"processPath="".\Shop.Api.exe"""));
        Assert.Contains("another operating system", (await FailAsync()).Message);

        // A 32-bit and a 64-bit program that every Windows has.
        foreach (var (folder, is32Bit) in new[] { ("SysWOW64", true), ("System32", false) })
        {
            _folder.Add("Shop.Api.exe", File.ReadAllBytes(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), folder, "cmd.exe")));
            var info = (await InspectAsync(_folder.Path)).Info!;
            Assert.Equal((true, null, is32Bit, "Shop.Api.exe"), (info.IsSelfContained, info.Runtime, info.Is32Bit, info.EntryPoint));
        }
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("web.config:stream")]
    public async Task Unsafe_zip_entries_are_refused(string name)
    {
        var path = _folder.Path + ".zip";
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            zip.CreateEntry(name);
        var report = await InspectAsync(path);
        Assert.Contains("not safe", Assert.Single(report.Issues).Message);
        Assert.Null(report.Info);
    }

    [Fact]
    public async Task Bad_paths_are_reported()
    {
        Assert.Contains("does not exist", (await InspectAsync(@"C:\no\such\folder")).Issues[0].Message);
        var notZip = _folder.Add("fake.zip", "text").Path + @"\fake.zip";
        Assert.Contains("damaged", (await InspectAsync(notZip)).Issues[0].Message);
    }

    [Fact]
    public async Task Reads_the_output_of_a_real_publish()
    {
        // Created by: dotnet publish samples/SampleApi -o samples/SampleApi/publish
        var publish = Path.Combine(Repository.Root, "samples", "SampleApi", "publish");
        Assert.SkipUnless(Directory.Exists(publish), "Publish samples/SampleApi first.");
        var report = await InspectAsync(publish);
        Assert.Empty(report.Issues);
        Assert.Equal(("SampleApi.exe", 10, false), (report.Info!.EntryPoint, report.Info.Runtime!.Major, report.Info.Is32Bit));
    }
}

public static class Repository
{
    public static string Root { get; } = Find();

    private static string Find([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));
}

public class FrontendInspectionTests : IDisposable
{
    private const string Index = """<html><head><base href="/"></head></html>""";
    private readonly TempFolder _folder = new();
    public void Dispose() => _folder.Dispose();

    private Task<PublishReport<FrontendInfo>> InspectAsync(string? root = null) => new PublishInspector().InspectFrontendAsync(_folder.Path, root);

    [Fact]
    public async Task Prefers_the_browser_folder_and_accepts_another_choice()
    {
        _folder.Add("shop/browser/index.html", Index).Add("shop/browser/main.js").Add("other/index.html", Index).Add("other/main.js");
        var report = await InspectAsync();
        Assert.Empty(report.Issues);
        Assert.Equal("shop/browser", report.Info!.Root);
        Assert.Equal(["shop/browser", "other"], report.Info.Roots);
        Assert.Equal("other", (await InspectAsync("other")).Info!.Root);
    }

    [Fact]
    public async Task Warns_about_the_base_path_and_missing_scripts()
    {
        _folder.Add("index.html", "<html><head><base target='x' href='/shop/'></head>");
        var report = await InspectAsync();
        Assert.True(report.IsUsable);
        Assert.Equal("/shop/", report.Info!.BaseHref);
        Assert.Contains(report.Issues, i => i.Command == "ng build --base-href /");
        Assert.Contains(report.Issues, i => i.Message.Contains(".js"));
        _folder.Add("index.html", "<html>");
        Assert.Contains((await InspectAsync()).Issues, i => i.Message.Contains("no <base href>"));
    }

    [Fact]
    public async Task Explains_server_side_rendering()
    {
        _folder.Add("browser/index.html", Index).Add("browser/main.js").Add("server/server.mjs").Add("server/index.html");
        var report = await InspectAsync();
        Assert.True(report.IsUsable);
        Assert.Equal(["browser"], report.Info!.Roots);
        Assert.Contains("SSR", Assert.Single(report.Issues).Message);

        File.Move(Path.Combine(_folder.Path, "browser", "index.html"), Path.Combine(_folder.Path, "browser", "index.csr.html"));
        report = await InspectAsync();
        Assert.False(report.IsUsable);
        Assert.Contains("server-side rendering", Assert.Single(report.Issues).Message);
    }

    [Theory]
    [InlineData("angular.json")]
    [InlineData("src/index.html")]
    public async Task Source_code_shows_the_build_command(string file)
    {
        _folder.Add("dist/index.html", Index).Add(file, "{}");
        Assert.Equal("ng build", Assert.Single((await InspectAsync()).Issues).Command);
    }
}

public class PackageBuilderTests
{
    [Fact]
    public async Task Packs_only_the_app_folder_with_added_files_and_cleans_up()
    {
        using var store = await TestStore.CreateAsync();
        using var folder = new TempFolder().Add("app/a.txt", "a").Add("app/sub/b.txt", "b").Add("app/.hidden", "h").Add("other.txt", "x").Add("app/web.config", "old");
        File.SetAttributes(Path.Combine(folder.Path, "app", ".hidden"), FileAttributes.Hidden);
        var builder = new PackageBuilder(store.Folder);
        string path;
        using (var package = await builder.BuildAsync(new PackageSource(folder.Path, "app", new Dictionary<string, string> { ["web.config"] = "new" })))
        {
            path = package.Path;
            Assert.Equal(4, package.FileCount);
            Assert.StartsWith(store.Folder.Root, path);
            using var zip = ZipFile.OpenRead(path);
            Assert.Equal([".hidden", "a.txt", "sub/b.txt", "web.config"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
            using var reader = new StreamReader(zip.GetEntry("web.config")!.Open());
            Assert.Equal("new", await reader.ReadToEndAsync());
        }
        Assert.False(File.Exists(path));

        await File.WriteAllTextAsync(Path.Combine(store.Folder.Root, "packages", "left.zip"), "");
        builder.RemoveLeftovers();
        Assert.Empty(Directory.GetFiles(Path.Combine(store.Folder.Root, "packages")));
    }
}
