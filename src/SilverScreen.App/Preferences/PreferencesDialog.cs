using System.Diagnostics.CodeAnalysis;
using Adw;
using Giral;
using Gtk;
using Microsoft.Extensions.DependencyInjection;

namespace SilverScreen.Preferences;

[View]
public sealed partial class PreferencesDialog(
    PreferencesViewModel viewModel,
    INotificationService? notifications = null)
    : View<Adw.PreferencesDialog>, IFeatureScope
{
    private SponsorBlockSubpage? _sponsorBlockSubpage;

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<PreferencesViewModel>();
    }

    protected override void OnInitialized()
    {
        viewModel.PersistenceError += OnPersistenceError;
        Lifetime.OnRetire(() =>
        {
            viewModel.PersistenceError -= OnPersistenceError;
            viewModel.CommitAllPendingText();
        });

        var generalPage = MountPage<GeneralPreferencesPage>();
        generalPage.SponsorBlockRequested += OpenSponsorBlockSubpage;
        Lifetime.OnRetire(() => generalPage.SponsorBlockRequested -= OpenSponsorBlockSubpage);

        MountPage<PlaybackPreferencesPage>();
        MountPage<DownloadsPreferencesPage>();

        var shortcutsPage = MountPage<ShortcutsPreferencesPage>();
        shortcutsPage.ToastRequested += ShowToast;
        Lifetime.OnRetire(() => shortcutsPage.ToastRequested -= ShowToast);
    }

    public void SelectPage(PreferencesPageId page)
    {
        Root.VisiblePageName = page switch
        {
            PreferencesPageId.Playback => "playback",
            PreferencesPageId.Downloads => "downloads",
            PreferencesPageId.Shortcuts => "shortcuts",
            _ => "general"
        };
    }

    private TView CreateView<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView,
        TRoot>()
        where TRoot : Widget
        where TView : View<TRoot, PreferencesViewModel>
    {
        var view = ActivatorUtilities.CreateInstance<TView>(Context.Services);
        view.AttachContext(Context);
        view.CreateRoot();
        view.Activate();
        return view;
    }

    private TPage MountPage<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPage>()
        where TPage : View<PreferencesPage, PreferencesViewModel>
    {
        var page = CreateView<TPage, PreferencesPage>();
        Root.Add(page.Root);
        return page;
    }

    private void OpenSponsorBlockSubpage()
    {
        _sponsorBlockSubpage ??= CreateView<SponsorBlockSubpage, Adw.NavigationPage>();
        Root.PushSubpage(_sponsorBlockSubpage.Root);
    }

    private void OnPersistenceError(object? sender, string message)
    {
        ShowToast(message);
        notifications?.ShowToast(message);
    }

    private void ShowToast(string message)
    {
        if (!IsRetired)
            Root.AddToast(Toast.New(message));
    }
}