using DeployAgent.App.Services;
using DeployAgent.App.ViewModels;
using DeployAgent.Core.Abstractions;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Core.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace DeployAgent.Tests;

public sealed class FakeServerStore : IServerRepository
{
    public List<ServerInput> Items { get; } = [];
    public Dictionary<int, string?> Credentials { get; } = [];
    public bool FailAsDuplicate { get; set; }
    public bool FailAsInUse { get; set; }

    public int Add(string name, string? credential = null)
    {
        var id = Items.Count + 1;
        Items.Add(new ServerInput { Id = id, Name = name, Host = $"{name}.local" });
        Credentials[id] = credential;
        return id;
    }

    public Task<IReadOnlyList<ServerSummary>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ServerSummary>>(
        [.. Items.Select(s => new ServerSummary(s.Id!.Value, s.Name, s.Host, s.Port!.Value, s.UseHttps, 0))]);

    public Task<ServerInput?> GetInputAsync(int id, CancellationToken ct = default) => Task.FromResult(Items.SingleOrDefault(s => s.Id == id));

    public Task<string?> GetCredentialReferenceAsync(int id, CancellationToken ct = default) => Task.FromResult(Credentials.GetValueOrDefault(id));

    public Task<int> SaveAsync(ServerInput input, CredentialChange? credential = null, CancellationToken ct = default)
    {
        if (FailAsDuplicate)
            throw new DuplicateServerException("taken");
        var id = input.Id ?? Items.Count + 1;
        Items.RemoveAll(s => s.Id == id);
        Items.Add(input with { Id = id });
        if (credential is not null)
            Credentials[id] = credential.Reference;
        return Task.FromResult(id);
    }

    public Task DeleteAsync(int id, CancellationToken ct = default)
    {
        if (FailAsInUse)
            throw new ServerInUseException("in use");
        Items.RemoveAll(s => s.Id == id);
        Credentials.Remove(id);
        return Task.CompletedTask;
    }
}

public class ServerInputValidatorTests
{
    private static readonly ServerInput Valid = new() { Name = "Production 1.0", Host = "web01" };

    private static IssueSeverity? Check(ServerInput input, string field) =>
        ServerInputValidator.Validate(input, ["Test"]).FirstOrDefault(i => i.Field == field)?.Severity;

    [Fact]
    public void Checks_every_field()
    {
        Assert.Empty(ServerInputValidator.Validate(Valid, []));
        Assert.Equal(IssueSeverity.Error, Check(Valid with { Name = " " }, "Name"));
        Assert.Equal(IssueSeverity.Error, Check(Valid with { Name = "TEST" }, "Name"));
        Assert.Equal(IssueSeverity.Error, Check(Valid with { Host = "" }, "Host"));
        Assert.Equal(IssueSeverity.Error, Check(Valid with { Host = "https://web01" }, "Host"));
        Assert.Equal(IssueSeverity.Error, Check(Valid with { Port = 0 }, "Port"));
        Assert.Equal(IssueSeverity.Warning, Check(Valid with { UseHttps = false }, "UseHttps"));
    }
}

public class ServerRepositoryTests
{
    private static readonly ServerInput Web = new() { Name = "Production", Host = "web01" };

    [Fact]
    public async Task Saves_lists_and_updates_a_server_without_losing_its_sign_in()
    {
        using var store = await TestStore.CreateAsync();
        var id = await store.Servers.SaveAsync(Web with { AcceptedCertificate = "AB12" }, new CredentialChange("ref"));
        Assert.Equal(Web with { Id = id, AcceptedCertificate = "AB12" }, await store.Servers.GetInputAsync(id));

        await store.Servers.SaveAsync(Web with { Id = id, Name = "Live", UseHttps = false, Port = 5985, AcceptedCertificate = "AB12" });
        Assert.Equal("ref", await store.Servers.GetCredentialReferenceAsync(id));
        // Without HTTPS there is no certificate, so the exception must not stay behind.
        Assert.Equal("", (await store.Servers.GetInputAsync(id))!.AcceptedCertificate);
        await store.Projects.SaveAsync(new ProjectInput { Name = "Shop", PublicHost = "a", TargetKind = TargetKind.Remote, ServerId = id });
        Assert.Equal(new ServerSummary(id, "Live", "web01", 5985, false, 1), Assert.Single(await store.Servers.ListAsync()));

        await store.Servers.SaveAsync(Web with { Id = id }, new CredentialChange(null));
        Assert.Null(await store.Servers.GetCredentialReferenceAsync(id));
    }

    [Fact]
    public async Task Names_and_addresses_are_unique()
    {
        using var store = await TestStore.CreateAsync();
        await store.Servers.SaveAsync(Web);
        var name = await Assert.ThrowsAsync<DuplicateServerException>(() => store.Servers.SaveAsync(Web with { Name = "PRODUCTION", Host = "web02" }));
        Assert.Contains("named", name.Message);
        var address = await Assert.ThrowsAsync<DuplicateServerException>(() => store.Servers.SaveAsync(Web with { Name = "Other", Host = "WEB01" }));
        Assert.Contains("another name", address.Message);
    }

    [Fact]
    public async Task A_server_in_use_cannot_be_deleted()
    {
        using var store = await TestStore.CreateAsync();
        var id = await store.Servers.SaveAsync(Web);
        var project = await store.Projects.SaveAsync(new ProjectInput { Name = "Shop", PublicHost = "a", TargetKind = TargetKind.Remote, ServerId = id });
        Assert.Contains("Shop", (await Assert.ThrowsAsync<ServerInUseException>(() => store.Servers.DeleteAsync(id))).Message);

        await store.Projects.DeleteAsync(project);
        await using (var db = store.Open())
        {
            db.ManagedResources.Add(new ManagedResource { TargetId = id, Name = "Shop-api", CreatedUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ServerInUseException>(() => store.Servers.DeleteAsync(id));

        await using (var db = store.Open())
            await db.ManagedResources.ExecuteDeleteAsync();
        await store.Servers.DeleteAsync(id);
        Assert.Empty(await store.Servers.ListAsync());
    }

    [Fact]
    public async Task Servers_from_before_profiles_get_a_name_and_keep_their_projects_and_sign_in()
    {
        using var store = new TestStore();
        await using (var db = store.Open())
        {
            await db.GetService<IMigrator>().MigrateAsync("InitialCreate");
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO Targets (Id, Kind, Host, WinRmPort, UseHttps, AllowUntrustedCertificate, CredentialReference) VALUES
                    (1, 'Local', 'localhost', 0, 0, 0, NULL), (2, 'Remote', 'web01', 5986, 1, 1, 'ref'),
                    (3, 'Remote', 'web02', 5986, 1, 0, NULL), (4, 'Remote', 'WEB02', 5985, 0, 0, NULL);
                INSERT INTO Projects (Id, Name, TargetId, BackendSiteName, FrontendSiteName, BackendProtocol, BackendPort, FrontendProtocol,
                    FrontendPort, PublicHost, InstallRoot, ReleasesToKeep, PersistentFolders, ApiUrlStrategy, CorsOriginKey, Database_Mode,
                    Database_Schema, Database_RuntimeAuthentication, Database_ConnectionStringKey, CreatedUtc, UpdatedUtc)
                VALUES (1, 'Shop', 2, 'a', 'b', 'Http', 5000, 'Http', 8080, 'web01', 'c', 5, '[]', 'Undecided', 'd', 'Skip', 'None',
                    'SqlLogin', 'e', '2026-01-01', '2026-01-01');
                """);
        }

        await store.Initializer.InitializeAsync();

        Assert.Equal(["web01", "WEB02 5985 HTTP", "web02 5986 HTTPS"], (await store.Servers.ListAsync()).Select(s => s.Name));
        Assert.Equal("ref", await store.Servers.GetCredentialReferenceAsync(2));
        // It accepted any certificate. Now the user has to choose one.
        Assert.Equal("", (await store.Servers.GetInputAsync(2))!.AcceptedCertificate);
        Assert.Equal((2, "web01"), ((await store.Projects.ListAsync()).Select(p => (p.ServerId!.Value, p.TargetName)).Single()));
        Assert.Single(Directory.GetFiles(store.Folder.BackupsPath));
        // The local target still works for new projects.
        await store.Projects.SaveAsync(new ProjectInput { Name = "Local", PublicHost = "a" });
        await using var after = store.Open();
        Assert.Equal(4, await after.Targets.CountAsync());
    }
}

public class ServerEditorTests
{
    private sealed class Dialogs : IDialogService
    {
        public bool Answer { get; set; }
        public int Questions { get; private set; }
        public int Errors { get; private set; }
        public Task<bool> ConfirmAsync(string title, string question) { Questions++; return Task.FromResult(Answer); }
        public Task ShowErrorAsync(string title, string message) { Errors++; return Task.CompletedTask; }
    }

    private readonly FakeServerStore _store = new();
    private readonly MemorySecrets _secrets = new();
    private readonly FakeServers _servers = new();
    private readonly Dialogs _dialogs = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly CredentialVault _vault;
    private int _closed;

    public ServerEditorTests() => _vault = new CredentialVault(_secrets, new SecretMasker(), new FakeProjects { References = () => _store.Credentials.Values });

    private StatusMonitor Monitor => new([], new FakeProbe(), _store, new FakeTimeProvider(), NullLogger<StatusMonitor>.Instance);

    private async Task<ServerEditorViewModel> OpenAsync(int? id = null)
    {
        var editor = new ServerEditorViewModel(_store, _vault, _servers, _dialogs, _notifier, Monitor, NullLogger<ServerEditorViewModel>.Instance);
        editor.CloseRequested += (_, _) => _closed++;
        await editor.LoadAsync(id);
        return editor;
    }

    /// <summary>Opens a saved server that signs in as admin.</summary>
    private async Task<ServerEditorViewModel> OpenSavedAsync() =>
        await OpenAsync(_store.Add("web01", await _secrets.SaveAsync("""{"UserName":"admin","Password":"old"}""")));

    [Fact]
    public async Task Creates_a_server_with_an_encrypted_sign_in()
    {
        var editor = await OpenAsync();
        Assert.Equal("New server", editor.Title);
        Assert.Contains("\"Name\"", editor.SaveBlockedReason);
        Assert.Null(editor.Messages["Name"]);
        Assert.False(editor.TestConnectionCommand.CanExecute(null));

        (editor.Name, editor.Host, editor.UserName) = ("Production", "web01", "admin");
        Assert.True(editor.Messages["Password"]!.IsError);
        editor.Password = "secret";
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal((1, 1), (editor.SavedId, _closed));
        Assert.Contains("secret", _secrets.Items[_store.Credentials[1]!]);
        Assert.Equal("Production", Assert.Single(_notifier.Sent).Detail);
    }

    [Fact]
    public async Task Tests_the_connection_with_the_saved_sign_in_or_a_new_one()
    {
        var editor = await OpenSavedAsync();
        Assert.Equal(("admin", ""), (editor.UserName, editor.Password));
        await editor.TestConnectionCommand.ExecuteAsync(null);
        editor.Name = "Renamed";
        Assert.True(editor.Report!.IsConnected);

        editor.Password = "new";
        Assert.Null(editor.Report);
        await editor.TestConnectionCommand.ExecuteAsync(null);
        Assert.Equal(["old", "new"], _servers.Connections.Select(c => c.Credential!.Password));
        Assert.Single(_secrets.Items);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Contains("new", Assert.Single(_secrets.Items).Value);
    }

    [Fact]
    public async Task Renaming_keeps_the_saved_password()
    {
        var editor = await OpenSavedAsync();
        editor.Name = "Production";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Contains("old", Assert.Single(_secrets.Items).Value);
        Assert.NotNull(_store.Credentials[1]);
    }

    [Fact]
    public async Task A_saved_password_is_never_sent_to_another_address()
    {
        var editor = await OpenSavedAsync();
        editor.Host = "other";
        Assert.True(editor.Messages["Password"]!.IsError);
        Assert.False(editor.SaveCommand.CanExecute(null));
        Assert.False(editor.TestConnectionCommand.CanExecute(null));

        editor.UserName = "";
        await editor.TestConnectionCommand.ExecuteAsync(null);
        Assert.Null(Assert.Single(_servers.Connections).Credential);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(_store.Credentials[1]);
        Assert.Empty(_secrets.Items);
    }

    [Fact]
    public async Task An_unreadable_password_is_explained_and_not_replaced_silently()
    {
        var editor = await OpenAsync(_store.Add("web01", "gone"));
        Assert.Contains("another Windows user", editor.SignInHelp);
        await editor.TestConnectionCommand.ExecuteAsync(null);
        Assert.Equal("Password needed", editor.Report!.Title);
        Assert.Empty(_servers.Connections);
        editor.Name = "Production";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("gone", _store.Credentials[1]);
    }

    [Fact]
    public async Task One_certificate_can_be_accepted_and_only_for_this_address()
    {
        var editor = await OpenSavedAsync();
        _servers.Error = new TargetException(TargetProblem.CertificateNotTrusted, "raw") { Certificate = "AB12" };
        await editor.TestConnectionCommand.ExecuteAsync(null);
        Assert.True(editor.CanAcceptCertificate);
        Assert.False(editor.HasAcceptedCertificate);
        _servers.Error = null;
        await editor.AcceptCertificateCommand.ExecuteAsync(null);
        Assert.Equal(["", "AB12"], _servers.Connections.Select(c => c.AcceptedCertificate));
        Assert.Equal((true, false), (editor.Report!.IsConnected, editor.CanAcceptCertificate));
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("AB12", (await _store.GetInputAsync(1))!.AcceptedCertificate);

        editor = await OpenAsync(1);
        Assert.True(editor.HasAcceptedCertificate);
        editor.Host = "other";
        Assert.False(editor.HasAcceptedCertificate);
    }

    [Fact]
    public async Task The_port_follows_https_unless_customized()
    {
        var editor = await OpenAsync();
        editor.UseHttps = false;
        Assert.Equal("5985", editor.Port);
        editor.Port = "7000";
        editor.UseHttps = true;
        Assert.Equal("7000", editor.Port);
    }

    [Fact]
    public async Task Closing_asks_only_about_changes_and_a_duplicate_keeps_the_form_open()
    {
        var editor = await OpenSavedAsync();
        await editor.CancelCommand.ExecuteAsync(null);
        Assert.Equal((1, 0), (_closed, _dialogs.Questions));

        editor.Password = "typed";
        await editor.CancelCommand.ExecuteAsync(null);
        Assert.Equal((1, 1), (_closed, _dialogs.Questions));

        _store.FailAsDuplicate = true;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal((1, 1), (_closed, _dialogs.Errors));
        Assert.Null(editor.SavedId);
        // The password that was not used must not stay in the store.
        Assert.Contains("old", Assert.Single(_secrets.Items).Value);
    }
}
