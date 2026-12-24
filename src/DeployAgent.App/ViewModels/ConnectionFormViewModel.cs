using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DeployAgent.Core.Models;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Validation;

namespace DeployAgent.App.ViewModels;

/// <summary>One setting of a settings file that can hold the backend's address.</summary>
public sealed record ConfigChoice(string File, string Key, string Value)
{
    // The list shows this text, and screen readers announce it.
    public override string ToString() => $"{File}: {Key}{(Value.Length == 0 ? "" : $" (now {Value})")}";
}

/// <summary>A compiled address that the user can choose to replace.</summary>
public sealed partial class OriginChoice(string origin, string detail) : ObservableObject
{
    public string Origin => origin;
    public string Detail => detail;
    public string AccessibleText => $"Replace {origin}, {detail}";
    [ObservableProperty] public partial bool IsSelected { get; set; }
}

/// <summary>How the frontend finds the backend, on the wizard's Connection step.</summary>
public sealed partial class ConnectionFormViewModel : ObservableObject
{
    private static readonly HashSet<string> Outputs =
        [nameof(Messages), nameof(Recommendation), nameof(ConfigChoices), nameof(BackendUrl), nameof(FrontendUrl), nameof(HasNoClue), nameof(Result)];

    private ConnectionInput _original = new();
    private bool _isDeployed;
    private bool _ready;

    /// <summary>Raised when the user changed something.</summary>
    public event EventHandler? Edited;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesConfigFile), nameof(ReplacesAddresses), nameof(UsesProxy), nameof(IsAlreadySet), nameof(NeedsCors), nameof(Result))]
    public partial ApiUrlStrategy Strategy { get; set; }

    public bool UsesConfigFile { get => Strategy == ApiUrlStrategy.RuntimeConfigFile; set { if (value) Strategy = ApiUrlStrategy.RuntimeConfigFile; } }
    public bool ReplacesAddresses { get => Strategy == ApiUrlStrategy.ReplaceInBundles; set { if (value) Strategy = ApiUrlStrategy.ReplaceInBundles; } }
    public bool UsesProxy { get => Strategy == ApiUrlStrategy.ReverseProxy; set { if (value) Strategy = ApiUrlStrategy.ReverseProxy; } }
    public bool IsAlreadySet { get => Strategy == ApiUrlStrategy.AlreadySet; set { if (value) Strategy = ApiUrlStrategy.AlreadySet; } }

    /// <summary>Browsers call the backend at another address than the frontend's, so it has to allow that.</summary>
    public bool NeedsCors => Strategy is not (ApiUrlStrategy.ReverseProxy or ApiUrlStrategy.Undecided);

    [ObservableProperty] public partial IReadOnlyList<ConfigChoice> ConfigChoices { get; private set; } = [];
    [ObservableProperty] public partial ConfigChoice? SelectedConfig { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Result))]
    public partial string ApiPath { get; set; } = "";

    [ObservableProperty] public partial IReadOnlyList<OriginChoice> Origins { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Result))]
    public partial string ProxyPath { get; set; } = "";
    [ObservableProperty] public partial bool AllowServerProxy { get; set; }
    [ObservableProperty] public partial string CorsKey { get; set; } = "";
    [ObservableProperty] public partial string HealthPath { get; set; } = "";

    /// <summary>What was found in the files, in one or two sentences.</summary>
    [ObservableProperty] public partial string Recommendation { get; private set; } = "";

    /// <summary>The files do not show how the frontend finds its backend.</summary>
    [ObservableProperty] public partial bool HasNoClue { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Result))]
    public partial string BackendUrl { get; private set; } = "";
    [ObservableProperty] public partial string FrontendUrl { get; private set; } = "";
    [ObservableProperty] public partial FieldMessages Messages { get; private set; } = new([]);

    /// <summary>The address that the frontend will call.</summary>
    public string Result => Strategy switch
    {
        ApiUrlStrategy.RuntimeConfigFile => $"The frontend will call {BackendUrl}{ApiPath.Trim()}",
        ApiUrlStrategy.ReplaceInBundles => $"The frontend will call {BackendUrl}; the paths behind the address stay as they are",
        ApiUrlStrategy.ReverseProxy => $"The frontend will call {ProxyPath.Trim()} on its own address, and the web server passes that on",
        ApiUrlStrategy.AlreadySet => $"The frontend must already call {BackendUrl}",
        _ => ""
    };

    public const string SampleCode = """
        // public/config.json
        { "apiUrl": "https://localhost:7001/api" }

        // main.ts: load it before the app starts
        const config = await (await fetch('config.json')).json();
        bootstrapApplication(App, {
          ...appConfig,
          providers: [...appConfig.providers, { provide: 'API_URL', useValue: config.apiUrl }],
        });

        // in a service
        private readonly apiUrl = inject<string>('API_URL' as any);
        """;

    public void Load(ConnectionInput input, bool isDeployed)
    {
        _isDeployed = isDeployed;
        _original = input;
        Strategy = input.Strategy;
        ApiPath = input.ApiPath;
        SetConfigChoices(input.ConfigFile.Length > 0 ? [new ConfigChoice(input.ConfigFile, input.ConfigKey, "")] : [], input.ConfigFile, input.ConfigKey);
        SetOrigins([.. input.Origins.Select(o => new OriginChoice(o, "chosen before") { IsSelected = true })]);
        ProxyPath = input.ProxyPath;
        AllowServerProxy = input.AllowServerProxy;
        CorsKey = input.CorsKey;
        HealthPath = input.HealthPath;
        _ready = true;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_ready && e.PropertyName is not null && !Outputs.Contains(e.PropertyName))
            Edited?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Fills the choices from the published files, and recommends one while nothing is decided yet.</summary>
    public void Suggest(FrontendClues clues, string backendUrl, string frontendUrl)
    {
        (BackendUrl, FrontendUrl) = (backendUrl, frontendUrl);
        var choices = clues.ConfigFiles.SelectMany(f => f.Values.Select(v => (v.IsLikely, Choice: new ConfigChoice(f.Path, v.Path, v.Value))))
            .OrderByDescending(c => c.IsLikely).ToList();
        var likely = choices.FirstOrDefault(c => c.IsLikely).Choice;
        var selected = SelectedConfig ?? likely;
        SetConfigChoices([.. choices.Select(c => c.Choice)], selected?.File, selected?.Key);

        var chosen = Origins.Where(o => o.IsSelected).Select(o => o.Origin).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Addresses of the developer's own computer can never work for others, so they are safe to suggest.
        bool IsSuggested(CompiledOrigin o) => o.IsLikely && Core.SiteUrl.IsLoopback(new Uri(o.Origin).Host);
        var isNew = Strategy == ApiUrlStrategy.Undecided;
        var origins = clues.Origins.Select(o => new OriginChoice(o.Origin,
            $"found {(o.Count == 1 ? "once" : $"{o.Count} times")} in {(o.Files.Count == 1 ? o.Files[0] : $"{o.Files.Count} files")}, for example {o.Example}")
        { IsSelected = chosen.Contains(o.Origin) || (isNew && chosen.Count == 0 && IsSuggested(o)) }).ToList();
        // Keep a choice that these files no longer contain visible, so that the user can correct it.
        origins.AddRange(chosen.Where(c => origins.All(o => !o.Origin.Equals(c, StringComparison.OrdinalIgnoreCase)))
            .Select(c => new OriginChoice(c, "not in these files") { IsSelected = true }));
        SetOrigins(origins);

        var isSet = clues.Origins.Any(o => o.Origin.Equals(backendUrl, StringComparison.OrdinalIgnoreCase));
        var (strategy, reason) =
            likely is not null ? (ApiUrlStrategy.RuntimeConfigFile, $"Recommended: the frontend has a settings file, {likely.File}, that seems to hold the backend's address.")
            : isSet ? (ApiUrlStrategy.AlreadySet, "Recommended: the frontend already contains the backend's address.")
            : clues.Origins.Any(o => o.IsLikely) ? (ApiUrlStrategy.ReplaceInBundles, $"Recommended: the address {clues.Origins[0].Origin} is compiled into the frontend and has to be replaced.")
            : clues.RelativePath is not null ? (ApiUrlStrategy.ReverseProxy, $"Recommended: the frontend calls {clues.RelativePath} without a server name, so the web server has to pass these calls on.")
            : (ApiUrlStrategy.Undecided, "GenixDeploy did not find how the frontend gets the backend's address. Choose below, or add a settings file to the frontend as shown at the bottom.");
        (Recommendation, HasNoClue) = (reason, strategy == ApiUrlStrategy.Undecided);
        if (isNew && strategy != ApiUrlStrategy.Undecided)
        {
            // The path in the old address is part of the app's own interface, so keep it.
            if (likely is not null && ApiPath.Length == 0)
                ApiPath = Uri.TryCreate(likely.Value, UriKind.Absolute, out var old) && old.Scheme.StartsWith("http") ? old.AbsolutePath.TrimEnd('/') : likely.Value.StartsWith('/') ? likely.Value.TrimEnd('/') : "";
            if (clues.RelativePath is not null)
                ProxyPath = clues.RelativePath;
            Strategy = strategy;
        }
    }

    private void SetConfigChoices(IReadOnlyList<ConfigChoice> choices, string? file, string? key)
    {
        var selected = string.IsNullOrEmpty(file) || string.IsNullOrEmpty(key) ? null : choices.FirstOrDefault(c => c.File == file && c.Key == key) ?? new ConfigChoice(file, key, "");
        // The list must contain the selected entry before it is selected.
        ConfigChoices = selected is null || choices.Contains(selected) ? choices : [selected, .. choices];
        SelectedConfig = selected;
    }

    private void SetOrigins(IReadOnlyList<OriginChoice> origins)
    {
        foreach (var origin in origins)
            origin.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Origins));
        Origins = origins;
    }

    /// <summary>Marks fields. A message about an empty choice waits until the user has been on the step.</summary>
    public void Show(IEnumerable<ValidationIssue> issues) =>
        Messages = new FieldMessages(issues.Select(i => i with { Field = i.Field["Connection.".Length..] }));

    public bool IsDeployed => _isDeployed;
    public ConnectionInput Original => _original;
    public void Accept(ConnectionInput saved) => _original = saved;

    public ConnectionInput ToInput() => new()
    {
        Strategy = Strategy,
        ApiPath = ApiPath.Trim().TrimEnd('/'),
        ConfigFile = SelectedConfig?.File ?? "",
        ConfigKey = SelectedConfig?.Key ?? "",
        Origins = [.. Origins.Where(o => o.IsSelected).Select(o => o.Origin)],
        ProxyPath = ProxyPath.Trim().TrimEnd('/'),
        AllowServerProxy = AllowServerProxy,
        CorsKey = CorsKey.Trim(),
        HealthPath = HealthPath.Trim()
    };

    /// <param name="localBackendUrl">The backend's address as the web server itself reaches it.</param>
    public FrontendConnection ToConnection(string localBackendUrl)
    {
        var input = ToInput();
        return new FrontendConnection(input.Strategy, BackendUrl)
        {
            ApiPath = input.ApiPath, ConfigFile = input.ConfigFile, ConfigKey = input.ConfigKey, Origins = input.Origins,
            ProxyPath = input.ProxyPath, ProxyTarget = localBackendUrl
        };
    }

    /// <summary>A path that the backend is likely to have, for testing whether it accepts the frontend.</summary>
    public string CorsTestPath => HealthPath.Trim() is { Length: > 0 } health ? health : ApiPath.Trim() is { Length: > 0 } api ? api : "/";
}
