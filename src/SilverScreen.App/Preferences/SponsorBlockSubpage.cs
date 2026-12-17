using Adw;
using Giral;

namespace SilverScreen.Preferences;

[View]
public sealed partial class SponsorBlockSubpage(PreferencesViewModel viewModel)
    : View<Adw.NavigationPage, PreferencesViewModel>(viewModel)
{
    protected override void OnViewModelBound()
    {
        Bind(AutoSkipRow, r => r.Active)
            .From(vm => vm.SponsorBlockAutoSkipEnabled)
            .TwoWay();

        Bind(DisplayRow, r => r.Active)
            .From(vm => vm.SponsorBlockSegmentDisplayEnabled)
            .TwoWay();

        Bind(CategoriesGroup, g => g.Sensitive)
            .From(vm => vm.IsSponsorBlockActive);

        Bind(SponsorRow, r => r.Active)
            .From(vm => vm.SponsorBlockSponsor)
            .TwoWay();

        Bind(SelfpromoRow, r => r.Active)
            .From(vm => vm.SponsorBlockSelfPromotion)
            .TwoWay();

        Bind(InteractionRow, r => r.Active)
            .From(vm => vm.SponsorBlockInteractionReminder)
            .TwoWay();

        Bind(IntroRow, r => r.Active)
            .From(vm => vm.SponsorBlockIntro)
            .TwoWay();

        Bind(OutroRow, r => r.Active)
            .From(vm => vm.SponsorBlockOutro)
            .TwoWay();

        Bind(PreviewRow, r => r.Active)
            .From(vm => vm.SponsorBlockPreview)
            .TwoWay();

        Bind(HookRow, r => r.Active)
            .From(vm => vm.SponsorBlockHook)
            .TwoWay();

        Bind(FillerRow, r => r.Active)
            .From(vm => vm.SponsorBlockFiller)
            .TwoWay();
    }
}
