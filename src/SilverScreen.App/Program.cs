using System.Diagnostics;
using System.Runtime.InteropServices;
using Giral;
using Giral.Adwaita;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Events;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Preferences;

if (args.Length > 0 && args.Contains("--auth"))
    return RunAuthHelper();

var applicationConfiguration = ApplicationConfiguration.FromEnvironment();
ConfigureLogging(applicationConfiguration);

try
{
    Log.Information(
        "Starting SilverScreen {Version} on {RuntimeIdentifier} ({OSArchitecture}, {Framework})",
        SilverScreen.Shell.ApplicationMetadata.Version,
        RuntimeInformation.RuntimeIdentifier,
        RuntimeInformation.OSArchitecture,
        RuntimeInformation.FrameworkDescription);

    var preferencesService = new FilePreferencesService();
    var shortcutStore = new PreferencesShortcutOverrideStore(() => preferencesService);

    var builder = AdwaitaApplication.CreateBuilder(SilverScreen.Shell.ApplicationMetadata.ApplicationId, args);
    builder.Services.AddSingleton<IPreferencesService>(preferencesService);
    builder.Services.AddSilverScreenServices(applicationConfiguration);
    builder.Services.AddSingleton<InitialQueryState>();

    builder
        .UseMetadata(
            SilverScreen.Shell.ApplicationMetadata.ApplicationName,
            version: SilverScreen.Shell.ApplicationMetadata.Version,
            iconId: SilverScreen.Shell.ApplicationMetadata.IconName)
        .UseCss("Styles/main.css")
        .UseCss("Styles/player.css")
        .UseIconPath("Assets")
        .UseShortcutOverrides(shortcutStore)
        .UseErrorHandling(static errors => errors
            .OnError(static report =>
            {
                Log.Error(
                    report.Exception,
                    "Unhandled Giral error in {Subsystem}/{Operation} ({Phase})",
                    report.Subsystem,
                    report.Operation,
                    report.Phase);
            })
            .WithPolicy(static report => report.Phase == ErrorPhase.Startup
                ? ErrorDisposition.StopApplication
                : ErrorDisposition.Continue))
        .ConfigureActions(static (actions, context) =>
        {
            actions.Add(
                "quit",
                () => context.Get<RunningApplication>().RequestStop(),
                shortcut: "<Control>q",
                metadata: new CommandMetadata
                {
                    Id = SilverScreenCommands.Quit,
                    Title = "Quit",
                    Description = "Quit SilverScreen",
                    Category = "General",
                    CategoryOrder = 0,
                    Order = 99
                });
        })
        .UseStartup((context, ct) =>
        {
            var appearance = new Appearance(context);
            var currentTheme = preferencesService.GetPreferences().ThemeMode;
            ApplyTheme(appearance, currentTheme);

            EventHandler<AppPreferences> onPrefsChanged = (_, updated) =>
            {
                if (!context.Lifetime.IsActive || updated.ThemeMode == currentTheme)
                    return;
                currentTheme = updated.ThemeMode;
                if (context.Dispatcher.CheckAccess())
                {
                    ApplyTheme(appearance, updated.ThemeMode);
                    return;
                }

                try
                {
                    context.Async.Post(() => ApplyTheme(appearance, updated.ThemeMode));
                }
                catch (InvalidOperationException)
                {
                    // Dispatcher stopping during shutdown.
                }
            };
            preferencesService.PreferencesChanged += onPrefsChanged;
            context.Lifetime.OnRetire(() => preferencesService.PreferencesChanged -= onPrefsChanged);

            if (Gdk.Display.GetDefault() is { } display)
            {
                // KDE Plasma writes gtk-primary-button-warps-slider=false into gtk-4.0/settings.ini.
                // Restore GTK's default click-to-seek behavior for timeline and volume sliders.
                Gtk.Settings.GetForDisplay(display).GtkPrimaryButtonWarpsSlider = true;
            }

            var initialPreferences = preferencesService.GetPreferences();
            _ = Task.Run(() =>
            {
                ApplicationComposition.SweepStaleTemporaryFiles();
                Program.LogExternalDependencyVersions(initialPreferences);
            }, ct);

            return Task.CompletedTask;
        })
        .UseCommandLine(static (app, commandArgs) =>
        {
            if (commandArgs.Contains("--smoke"))
            {
                app.OpenWindow();
                app.StartupContext.Async.Delay(TimeSpan.FromMilliseconds(350), () =>
                {
                    Console.WriteLine("silverscreen: smoke ok");
                    app.RequestStop();
                });
                return 0;
            }

            var query = commandArgs.FirstOrDefault(static a => !a.StartsWith('-'));
            if (!string.IsNullOrWhiteSpace(query))
            {
                app.StartupContext.Services.GetRequiredService<InitialQueryState>().Submit(query);
            }

            app.Activate();
            return 0;
        })
        .UseMainWindow<MainWindow>();

    return builder.Build().Run();
}
catch (Exception exception)
{
    Log.Fatal(exception, "SilverScreen terminated unexpectedly");
    return 1;
}
finally
{
    Log.Information("Stopping {ApplicationName}", ApplicationPaths.Name);
    Log.CloseAndFlush();
}

static void ApplyTheme(Appearance appearance, ThemeMode mode)
{
    appearance.Scheme = mode switch
    {
        ThemeMode.Light => Adw.ColorScheme.ForceLight,
        ThemeMode.Dark => Adw.ColorScheme.ForceDark,
        _ => Adw.ColorScheme.Default
    };
}

static void ConfigureLogging(ApplicationConfiguration configuration)
{
    var logDirectory = Path.Combine(ApplicationPaths.StateAppDirectory, "logs");
    try
    {
        Directory.CreateDirectory(logDirectory);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(ResolveLogLevel(configuration.LogLevelOverride))
            .WriteTo.Console()
            .WriteTo.File(
                Path.Combine(logDirectory, $"{ApplicationPaths.Slug}-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            .CreateLogger();
    }
    catch (Exception setupException)
    {
        Console.Error.WriteLine(
            $"{ApplicationPaths.Name}: file log setup failed ({setupException.Message}); continuing with console logging.");
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(ResolveLogLevel(configuration.LogLevelOverride))
            .CreateLogger();
    }
}

static LogEventLevel ResolveLogLevel(string? logLevelOverride) =>
    logLevelOverride?.Trim().ToLowerInvariant() switch
    {
        "debug" or "verbose" => LogEventLevel.Debug,
        "warning" or "warn" => LogEventLevel.Warning,
        "error" => LogEventLevel.Error,
        "fatal" => LogEventLevel.Fatal,
        _ => LogEventLevel.Information
    };

internal partial class Program
{
    [LibraryImport("auth_helper", EntryPoint = "run_auth_helper")]
    private static partial int RunAuthHelper();

    internal static void LogExternalDependencyVersions(AppPreferences preferences)
    {
        LogToolVersion("yt-dlp", preferences.YtDlpExecutablePath, AppPreferences.DefaultYtDlpExecutablePath,
            "--version",
            static output => output.Trim());
        if (PlaybackBackends.IsEmbedded(preferences.PlaybackBackendKind))
            return;

        LogToolVersion("mpv", preferences.MpvExecutablePath, AppPreferences.DefaultMpvExecutablePath, "--version",
            static output =>
            {
                var firstLine = output.Split('\n', 2)[0].Trim();
                var tokens = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length > 1 && tokens[0].Equals("mpv", StringComparison.OrdinalIgnoreCase))
                    return tokens[1].TrimStart('v', 'V');

                return firstLine.TrimStart('v', 'V');
            });
    }

    private static void LogToolVersion(
        string displayName,
        string configuredPath,
        string fallbackFileName,
        string arguments,
        Func<string, string> extractVersion)
    {
        var executablePath = string.IsNullOrWhiteSpace(configuredPath) ? fallbackFileName : configuredPath.Trim();
        var version = ProbeToolVersion(executablePath, arguments, TimeSpan.FromSeconds(5), extractVersion);
        if (version is null)
        {
            Log.Warning("{Tool} not found or failed to report a version", displayName);
            return;
        }

        Log.Information("{Tool} version {Version}", displayName, version);
    }

    private static string? ProbeToolVersion(
        string fileName,
        string arguments,
        TimeSpan timeout,
        Func<string, string> extractVersion)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            var output = Process.RunAndCaptureText(startInfo, timeout);
            if (output.ExitStatus is not { ExitCode: 0, Canceled: false, Signal: null } ||
                string.IsNullOrWhiteSpace(output.StandardOutput))
                return null;

            var version = extractVersion(output.StandardOutput);
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch
        {
            return null;
        }
    }
}
