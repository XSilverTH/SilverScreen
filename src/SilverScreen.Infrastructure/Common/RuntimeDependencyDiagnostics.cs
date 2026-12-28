using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Infrastructure.Common;

/// <summary>Checks whether runtime dependencies configured for SilverScreen are reachable and executable.</summary>
public sealed class RuntimeDependencyDiagnostics
{
    private static readonly ILogger Logger = Log.ForContext<RuntimeDependencyDiagnostics>();

    private readonly Func<string, bool> _isExecutableAvailable;
    private readonly Func<bool> _isLibMpvAvailable;
    private readonly IPreferencesService _preferencesService;
    private readonly ISecretServiceAvailability _secretServiceAvailability;

    public RuntimeDependencyDiagnostics(
        IPreferencesService preferencesService,
        ISecretServiceAvailability secretServiceAvailability)
        : this(preferencesService, secretServiceAvailability,
            static path => ApplicationPaths.TryFindExecutable(path) is not null,
            LibMpvNative.IsAvailable)
    {
    }

    internal RuntimeDependencyDiagnostics(
        IPreferencesService preferencesService,
        ISecretServiceAvailability secretServiceAvailability,
        Func<string, bool> isExecutableAvailable,
        Func<bool> isLibMpvAvailable)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _secretServiceAvailability = secretServiceAvailability ??
                                     throw new ArgumentNullException(nameof(secretServiceAvailability));
        _isExecutableAvailable =
            isExecutableAvailable ?? throw new ArgumentNullException(nameof(isExecutableAvailable));
        _isLibMpvAvailable = isLibMpvAvailable ?? throw new ArgumentNullException(nameof(isLibMpvAvailable));
    }

    /// <summary>Returns actionable setup warnings for dependencies unavailable at application startup.</summary>
    public IReadOnlyList<string> GetStartupWarnings()
    {
        var preferences = _preferencesService.GetPreferences();
        var warnings = new List<string>(2);

        if (preferences.PlaybackBackendKind == PlaybackBackendKind.Embedded)
        {
            if (!_isLibMpvAvailable())
            {
                Logger.Warning("Startup dependency warning: {Warning}", RuntimeDependencyGuidance.LibMpvUnavailable);
                warnings.Add(RuntimeDependencyGuidance.LibMpvUnavailable);
            }
        }
        else
        {
            var mpvPath = string.IsNullOrWhiteSpace(preferences.MpvExecutablePath)
                ? AppPreferences.DefaultMpvExecutablePath
                : preferences.MpvExecutablePath.Trim();
            if (!_isExecutableAvailable(mpvPath))
            {
                var mpvMsg = RuntimeDependencyGuidance.MpvUnavailable(mpvPath);
                Logger.Warning("Startup dependency warning: {Warning}", mpvMsg);
                warnings.Add(mpvMsg);
            }
        }

        if (!_secretServiceAvailability.IsAvailable)
        {
            Logger.Warning("Startup dependency warning: {Warning}", RuntimeDependencyGuidance.SecretServiceUnavailable);
            warnings.Add(RuntimeDependencyGuidance.SecretServiceUnavailable);
        }

        if (warnings.Count == 0)
            Logger.Debug("No runtime dependency warnings");

        return warnings;
    }
}
