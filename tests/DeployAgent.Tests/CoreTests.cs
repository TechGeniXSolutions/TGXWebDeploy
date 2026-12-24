using DeployAgent.Core;
using DeployAgent.Core.Models;
using DeployAgent.Core.Validation;

namespace DeployAgent.Tests;

public class SiteUrlTests
{
    [Theory]
    [InlineData(WebProtocol.Http, "Server01", 8080, null, "http://server01:8080")]
    [InlineData(WebProtocol.Http, "server01", 80, null, "http://server01")]
    [InlineData(WebProtocol.Https, "server01", 443, "/api/", "https://server01/api")]
    [InlineData(WebProtocol.Https, "server01", 80, "", "https://server01:80")]
    [InlineData(WebProtocol.Http, "fe80::1", 5000, "api", "http://[fe80::1]:5000/api")]
    public void Builds_the_url_a_browser_uses(WebProtocol protocol, string host, int port, string? path, string expected) =>
        Assert.Equal(expected, SiteUrl.Build(protocol, host, port, path));

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("server01", false)]
    [InlineData("192.168.1.20", false)]
    public void Recognizes_loopback(string host, bool expected) => Assert.Equal(expected, SiteUrl.IsLoopback(host));
}

public class ProjectInputValidatorTests
{
    private static readonly ProjectInput Valid = new() { Name = "Shop", PublicHost = "server01" };

    private static ValidationIssue? Find(ProjectInput input, string field, params string[] otherNames) =>
        ProjectInputValidator.Validate(input, otherNames).FirstOrDefault(i => i.Field == field);

    private static void AssertIssue(IssueSeverity severity, ProjectInput input, string field, params string[] otherNames) =>
        Assert.Equal(severity, Find(input, field, otherNames)?.Severity);

    [Fact]
    public void Accepts_valid_input() => Assert.Empty(ProjectInputValidator.Validate(Valid, ["Other"]));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("-shop")]
    [InlineData("shop.")]
    [InlineData("shop'; --")]
    [InlineData("nul")]
    [InlineData("COM1")]
    public void Rejects_names_that_are_unsafe_as_folder_or_site_names(string name) =>
        AssertIssue(IssueSeverity.Error, Valid with { Name = name }, nameof(ProjectInput.Name));

    [Fact]
    public void Rejects_a_name_that_is_too_long() =>
        AssertIssue(IssueSeverity.Error, Valid with { Name = new string('a', 51) }, nameof(ProjectInput.Name));

    [Fact]
    public void Rejects_a_duplicate_name_ignoring_case() =>
        AssertIssue(IssueSeverity.Error, Valid, nameof(ProjectInput.Name), "SHOP");

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Rejects_ports_out_of_range(int? port)
    {
        AssertIssue(IssueSeverity.Error, Valid with { BackendPort = port }, nameof(ProjectInput.BackendPort));
        AssertIssue(IssueSeverity.Error, Valid with { FrontendPort = port }, nameof(ProjectInput.FrontendPort));
    }

    [Fact]
    public void Rejects_equal_ports() =>
        AssertIssue(IssueSeverity.Error, Valid with { BackendPort = 81, FrontendPort = 81 }, nameof(ProjectInput.FrontendPort));

    [Fact]
    public void Warns_about_ports_browsers_block() =>
        AssertIssue(IssueSeverity.Warning, Valid with { FrontendPort = 6000 }, nameof(ProjectInput.FrontendPort));

    [Theory]
    [InlineData("")]
    [InlineData("http://server01")]
    [InlineData("server01:8080")]
    [InlineData("server 01")]
    public void Rejects_invalid_public_hosts(string host) =>
        AssertIssue(IssueSeverity.Error, Valid with { PublicHost = host }, nameof(ProjectInput.PublicHost));

    [Fact]
    public void Warns_about_localhost() =>
        AssertIssue(IssueSeverity.Warning, Valid with { PublicHost = "localhost" }, nameof(ProjectInput.PublicHost));

    [Fact]
    public void Blocks_mixed_content()
    {
        AssertIssue(IssueSeverity.Error, Valid with { FrontendProtocol = WebProtocol.Https }, nameof(ProjectInput.BackendProtocol));
        Assert.Null(Find(Valid with { BackendProtocol = WebProtocol.Https }, nameof(ProjectInput.BackendProtocol)));
    }

    [Theory]
    [InlineData("uploads", true)]
    [InlineData(@"data\logs", true)]
    [InlineData("..", false)]
    [InlineData(@"..\x", false)]
    [InlineData(@"C:\x", false)]
    [InlineData("a/b", false)]
    [InlineData("nul", false)]
    [InlineData("a.", false)]
    public void Persistent_folders(string folder, bool valid) =>
        Assert.Equal(valid ? null : IssueSeverity.Error, Find(Valid with { PersistentFolders = [folder] }, nameof(ProjectInput.PersistentFolders))?.Severity);

    [Fact]
    public void Checks_hosting_settings()
    {
        AssertIssue(IssueSeverity.Error, Valid with { PersistentFolders = ["a", @"a\b"] }, nameof(ProjectInput.PersistentFolders));
        AssertIssue(IssueSeverity.Error, Valid with { Settings = [new("A:B", "1"), new("a__b", "2")] }, nameof(ProjectInput.Settings));
        AssertIssue(IssueSeverity.Error, Valid with { Settings = [new("A=B", "1")] }, nameof(ProjectInput.Settings));
        AssertIssue(IssueSeverity.Error, Valid with { Settings = [new("aspnetcore_environment", "1")] }, nameof(ProjectInput.Settings));
        AssertIssue(IssueSeverity.Error, Valid with { BackendProtocol = WebProtocol.Https }, nameof(ProjectInput.CertificateThumbprint));
        AssertIssue(IssueSeverity.Error, Valid with { BackendSiteName = "x", FrontendSiteName = "X" }, nameof(ProjectInput.FrontendSiteName));
        AssertIssue(IssueSeverity.Error, Valid with { HostName = "10.0.0.1" }, nameof(ProjectInput.HostName));
        AssertIssue(IssueSeverity.Error, Valid with { EnvironmentName = "" }, nameof(ProjectInput.EnvironmentName));
    }

    [Fact]
    public void Checks_database_details()
    {
        var database = new DatabaseInput { Mode = DatabaseMode.CreateNew, AdminServer = "db01", Name = "Shop" };
        void Fails(DatabaseInput input, string field) => AssertIssue(IssueSeverity.Error, Valid with { Database = input }, $"Database.{field}");
        Assert.Empty(ProjectInputValidator.Validate(Valid with { Database = database }, []));
        Assert.Empty(ProjectInputValidator.Validate(Valid with { Database = new DatabaseInput() }, []));
        foreach (var local in new[] { @"localhost\SQLEXPRESS", ".", "(local)", "127.0.0.1,1433", "tcp:localhost", @"(localdb)\MSSQLLocalDB" })
        {
            var remote = Valid with { TargetKind = TargetKind.Remote, ServerId = 1, Database = database with { AdminServer = local } };
            AssertIssue(IssueSeverity.Error, remote, "Database.RuntimeServer");
            Assert.Empty(ProjectInputValidator.Validate(remote with { Database = remote.Database with { RuntimeServer = local } }, []));
            Assert.Empty(ProjectInputValidator.Validate(remote with { TargetKind = TargetKind.Local, ServerId = null }, []));
        }
        Fails(database with { AdminServer = " " }, "AdminServer");
        Fails(database with { Name = "" }, "Name");
        Fails(database with { Name = "Master" }, "Name");
        Fails(database with { Schema = SchemaMode.SqlScript }, "SchemaSource");
        Fails(database with { RuntimeAuthentication = RuntimeAuthentication.SqlLogin }, "RuntimeLogin");
        Fails(database with { RuntimeAuthentication = RuntimeAuthentication.SqlLogin, RuntimeLogin = "SA" }, "RuntimeLogin");
        Fails(database with { RuntimeLogin = "nodomain" }, "RuntimeLogin");
        Fails(database with { ConnectionStringKey = "a b" }, "ConnectionStringKey");
        AssertIssue(IssueSeverity.Error, Valid with { Database = database, Settings = [new("connectionstrings__defaultconnection", "x")] }, nameof(ProjectInput.Settings));
    }

    [Fact]
    public void A_remote_target_needs_a_saved_server()
    {
        var remote = Valid with { TargetKind = TargetKind.Remote };
        AssertIssue(IssueSeverity.Error, remote, nameof(ProjectInput.ServerId));
        Assert.Empty(ProjectInputValidator.Validate(remote with { ServerId = 1 }, []));
    }
}
