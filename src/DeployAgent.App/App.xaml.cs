using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeployAgent.App.Services;
using DeployAgent.App.ViewModels;
using DeployAgent.App.Views;
using DeployAgent.Core;
using DeployAgent.Core.Deployment;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Publishing;
using DeployAgent.Core.Secrets;
using DeployAgent.Infrastructure;
using DeployAgent.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace DeployAgent.App;

public partial class App : Application
{
    private readonly CancellationTokenSource _stopping = new();
    private IHost? _host;
    private SingleInstance? _singleInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Some graphics drivers, virtual machines and remote sessions leave hardware-drawn WPF windows blank. This
        // interface is light enough to draw in software everywhere.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        DispatcherUnhandledException += OnUnhandledException;
        try
        {
            var customFolder = GetDataFolderArgument(e.Args);
            var folder = await Task.Run(() => AppDataFolder.Prepare(customFolder));
            // A second copy would treat the first one's running deployment as interrupted.
            _singleInstance = SingleInstance.TryAcquire(folder.Root);
            if (_singleInstance is null)
            {
                MessageBox.Show("GenixDeploy is already running.", "GenixDeploy", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            _host = BuildHost(folder);
            var services = _host.Services;

            await services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
            if (await services.GetRequiredService<IDeploymentRecorder>().MarkInterruptedAsync() is > 0 and var interrupted)
                Log.Warning("{Count} deployment(s) did not finish because GenixDeploy was closed", interrupted);
            services.GetRequiredService<IPackageBuilder>().RemoveLeftovers();
            await services.GetRequiredService<IThemeService>().LoadAsync();
            var logger = services.GetRequiredService<ILogger<App>>();
            var shell = services.GetRequiredService<ShellViewModel>();
            await shell.StartAsync();
            logger.LogInformation(LogEvents.Success, "GenixDeploy {Version} started", typeof(App).Assembly.GetName().Version?.ToString(3));

            MainWindow = new MainWindow { DataContext = shell };
            MainWindow.Show();
            _ = Task.Run(() => services.GetRequiredService<StatusMonitor>().RunAsync(_stopping.Token));
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "GenixDeploy could not start");
            MessageBox.Show($"GenixDeploy could not start.\n\n{ex.Message}", "GenixDeploy", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _stopping.Cancel();
        _host?.Dispose();
        Log.CloseAndFlush();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static IHost BuildHost(AppDataFolder folder)
    {
        var masker = new SecretMasker();
        var sink = new InMemoryLogSink(masker);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .WriteTo.File(new MaskingFormatter(masker), Path.Combine(folder.LogsPath, "deployagent-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 31)
            .WriteTo.Sink(sink)
            .CreateLogger();

        // The empty builder skips appsettings.json in the working folder, which an elevated app should not trust.
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSerilog();
        builder.Services.AddDeployAgentStorage(folder);
        builder.Services.AddSingleton<ISecretMasker>(masker);
        builder.Services.AddDeployAgentTargets();
        builder.Services.AddDeployAgentMonitoring();
        builder.Services.AddSingleton(sink);
        builder.Services.AddSingleton<INavigationService, NavigationService>();
        builder.Services.AddSingleton<IDialogService, MessageBoxDialogService>();
        builder.Services.AddSingleton<IUiDispatcher, WpfDispatcher>();
        builder.Services.AddSingleton<IThemeService, ThemeService>();
        builder.Services.AddSingleton<IProjectWizard, ProjectWizardDialog>();
        builder.Services.AddSingleton<IServerEditor, ServerEditorDialog>();
        builder.Services.AddSingleton<IFilePicker, FilePicker>();
        builder.Services.AddSingleton<ILinkOpener, LinkOpener>();
        builder.Services.AddSingleton<ITextFileWriter, TextFileWriter>();
        builder.Services.AddSingleton<NotificationCenter>();
        builder.Services.AddSingleton<INotifier>(s => s.GetRequiredService<NotificationCenter>());
        builder.Services.AddSingleton<StatusViewModel>();
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<LogViewModel>();
        builder.Services.AddTransient<HomeViewModel>();
        builder.Services.AddTransient<ProjectsViewModel>();
        builder.Services.AddTransient<ProjectWizardViewModel>();
        builder.Services.AddTransient<ProjectFormViewModel>();
        builder.Services.AddTransient<DatabaseFormViewModel>();
        builder.Services.AddTransient<FilesViewModel>();
        builder.Services.AddTransient<ReviewViewModel>();
        builder.Services.AddTransient<DeployViewModel>();
        builder.Services.AddTransient<HistoryViewModel>();
        builder.Services.AddTransient<ServersViewModel>();
        builder.Services.AddTransient<ServerEditorViewModel>();
        builder.Services.AddTransient<ServerViewModel>();
        builder.Services.AddTransient<SettingsViewModel>();
        return builder.Build();
    }

    private static string? GetDataFolderArgument(string[] args)
    {
        var index = Array.IndexOf(args, "--data-dir");
        if (index < 0)
            return null;
        return index + 1 < args.Length ? args[index + 1] : throw new ArgumentException("--data-dir needs a folder.");
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unexpected error");
        e.Handled = true;
        MessageBox.Show($"Something went wrong.\n\n{e.Exception.Message}\n\nThe activity log has the details.",
            "GenixDeploy", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
