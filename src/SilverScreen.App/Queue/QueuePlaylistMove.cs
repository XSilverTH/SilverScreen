using SilverScreen.Core.Domain;

namespace SilverScreen.Queue;

/// <summary>
///     Translates a queue reorder into the single playlist move represented by a
///     drag operation. The item identity, rather than the first positional
///     mismatch, identifies the item that was moved.
/// </summary>
internal static class QueuePlaylistMove
{
    public static bool TryTranslate(
        IReadOnlyList<VideoSummary> current,
        IReadOnlyList<VideoSummary> next,
        out int fromIndex,
        out int toIndex)
    {
        fromIndex = -1;
        toIndex = -1;

        if (current.Count != next.Count || current.Count < 2)
            return false;

        for (var candidateIndex = 0; candidateIndex < current.Count; candidateIndex++)
        {
            var candidateId = current[candidateIndex].Id;
            var destinationIndex = IndexOf(next, candidateId);
            if (destinationIndex < 0 || destinationIndex == candidateIndex)
                continue;

            // Remove the candidate from the old order, then insert it where it
            // appears in the new order. Only that identity can explain a
            // single drag reorder; this also handles moves in either direction
            // and swaps.
            var index1 = candidateIndex;
            List<string> expected =
            [
                with(current.Count - 1),
                .. current.Where((_, index) => index != index1).Select(t => t.Id)
            ];
            expected.Insert(destinationIndex, candidateId);

            var matches = !next.Where((t, index) => !string.Equals(expected[index], t.Id, StringComparison.Ordinal))
                .Any();

            if (!matches) continue;
            fromIndex = candidateIndex;
            toIndex = destinationIndex;
            return true;
        }

        return false;
    }

    private static int IndexOf(IReadOnlyList<VideoSummary> videos, string id)
    {
        for (var index = 0; index < videos.Count; index++)
            if (string.Equals(videos[index].Id, id, StringComparison.Ordinal))
                return index;

        return -1;
    }
}