using Adw;
using Giral;
using Giral.Adwaita;
using Gtk;
using SilverScreen.Core.Player.Live;

namespace SilverScreen.Player.Live;

public sealed record LiveRecordDialogRequest(bool IsDvrEnabled, IReadOnlyList<string> QualityTracks);

[View]
public sealed partial class LiveRecordDialog(
    LiveRecordDialogRequest request,
    DialogTicket<LiveRecordingOptions> ticket)
    : View<Adw.Dialog>
{
    private readonly List<string> _qualities = [];

    protected override void OnInitialized()
    {
        StartRow.Sensitive = request.IsDvrEnabled;
        if (!request.IsDvrEnabled)
            StartRow.Selected = 0;

        _qualities.Clear();
        _qualities.Add("Best");
        foreach (var q in request.QualityTracks)
        {
            if (!string.IsNullOrWhiteSpace(q) &&
                !q.Equals("Best", StringComparison.OrdinalIgnoreCase) &&
                !_qualities.Contains(q, StringComparer.OrdinalIgnoreCase))
                _qualities.Add(q);
        }
        _qualities.Add("Audio only");

        QualityModel.Splice(0, QualityModel.GetNItems(), _qualities.ToArray());
        QualityRow.Selected = 0;
    }

    private void OnCancelClicked(Button sender, EventArgs args)
    {
        ticket.Close();
    }

    private void OnRecordClicked(Button sender, EventArgs args)
    {
        var fromStart = request.IsDvrEnabled && StartRow.Selected == 1;
        var selectedIdx = (int)Math.Min(QualityRow.Selected, (uint)(_qualities.Count - 1));
        var selectedQuality = _qualities[selectedIdx];
        var audioOnly = selectedQuality.Equals("Audio only", StringComparison.OrdinalIgnoreCase);

        ticket.Complete(new LiveRecordingOptions(
            FromStart: fromStart,
            Quality: audioOnly ? "Best" : selectedQuality,
            AudioOnly: audioOnly,
            ArchiveChat: ArchiveChatRow.Active));
    }
}
