using Giral;
using Gtk;

namespace SilverScreen.Common;

/// <summary>
///     Shared 3-state transition helper for async image <see cref="Stack" /> widgets
///     with <c>loading</c>, <c>picture</c>, and <c>fallback</c> pages.
/// </summary>
internal static class MediaStackState
{
    public const string Loading = "loading";
    public const string Picture = "picture";
    public const string Fallback = "fallback";

    public static void Apply(Stack stack, AsyncOperationSnapshot state, bool hasImage)
    {
        if (state.IsRunning)
        {
            stack.VisibleChildName = Loading;
            return;
        }

        if (state.IsSucceeded && hasImage)
        {
            stack.VisibleChildName = Picture;
            return;
        }

        if (state.HasError || state.IsSucceeded)
            stack.VisibleChildName = Fallback;
    }

    public static void Reset(Stack stack, bool hasSource)
    {
        stack.VisibleChildName = hasSource ? Loading : Fallback;
    }
}
