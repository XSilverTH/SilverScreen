using Adw;
using Giral;
using SilverScreen.Core.Player;

namespace SilverScreen.Preferences;

[View]
public sealed partial class SponsorBlockSubpage(PreferencesViewModel viewModel)
    : View<Adw.NavigationPage, PreferencesViewModel>(viewModel)
{
    private static readonly (string Id, string Title, string Subtitle)[] Categories =
    [
        (SponsorBlockCategories.Sponsor, "Sponsors", "Paid promotions, referrals, and direct advertisements"),
        (SponsorBlockCategories.SelfPromotion, "Self-promotion",
            "Unpaid plugs for the creator’s own merch, channel, or links"),
        (SponsorBlockCategories.InteractionReminder, "Interaction reminders", "Prompts to like, subscribe, or follow"),
        (SponsorBlockCategories.Intro, "Intros and intermissions", "Opening animations, title cards, or pauses"),
        (SponsorBlockCategories.Outro, "Outros and credits", "End cards, credits, and sign-offs"),
        (SponsorBlockCategories.Preview, "Previews and recaps",
            "Teasers of upcoming content or recaps of previous videos"),
        (SponsorBlockCategories.Hook, "Hooks and greetings", "Brief openings or greetings before the main topic"),
        (SponsorBlockCategories.Filler, "Filler and tangents", "Off-topic jokes or tangents added for entertainment")
    ];

    private readonly List<(string Id, SwitchRow Row)> _categoryRows = [];
    private bool _syncing;

    protected override void OnViewModelBound()
    {
        Bind(AutoSkipRow, r => r.Active).From(vm => vm.SponsorBlockAutoSkipEnabled).TwoWay();
        Bind(DisplayRow, r => r.Active).From(vm => vm.SponsorBlockSegmentDisplayEnabled).TwoWay();
        Bind(CategoriesGroup, g => g.Sensitive).From(vm => vm.IsSponsorBlockActive);

        foreach (var (id, title, subtitle) in Categories)
        {
            var row = SwitchRow.New();
            row.Title = title;
            row.Subtitle = subtitle;
            row.Active = ViewModel.HasSponsorBlockCategory(id);
            row.OnNotify += (_, args) =>
            {
                if (!_syncing && args.Pspec.GetName() == "active")
                    ViewModel.SetSponsorBlockCategory(id, row.Active);
            };
            CategoriesGroup.Add(row);
            _categoryRows.Add((id, row));
        }

        Observe(ViewModel, vm => vm.SponsorBlockCategories, _ =>
        {
            _syncing = true;
            try
            {
                foreach (var (id, row) in _categoryRows)
                {
                    var active = ViewModel.HasSponsorBlockCategory(id);
                    if (row.Active != active)
                        row.Active = active;
                }
            }
            finally
            {
                _syncing = false;
            }
        }, false);
    }
}