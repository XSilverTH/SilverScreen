using Adw;
using Gtk;

namespace SilverScreen.Common;

/// <summary>Builds standard 3-state (loading skeleton / picture / fallback icon) media stacks.</summary>
internal static class MediaStackFactory
{
    public static (Stack Stack, Picture Picture) Create(
        int width,
        int height,
        string fallbackIconName,
        int fallbackPixelSize = 24,
        string? stackCssClass = null,
        string? skeletonCssClass = null,
        ContentFit contentFit = ContentFit.Cover)
    {
        var stack = Stack.New();
        stack.TransitionType = StackTransitionType.Crossfade;
        stack.TransitionDuration = 150;
        if (width > 0) stack.WidthRequest = width;
        if (height > 0) stack.HeightRequest = height;
        if (!string.IsNullOrEmpty(stackCssClass))
            stack.AddCssClass(stackCssClass);

        var skeleton = Bin.New();
        skeleton.AddCssClass("media-skeleton");
        if (!string.IsNullOrEmpty(skeletonCssClass))
            skeleton.AddCssClass(skeletonCssClass);

        var picture = Picture.New();
        picture.CanShrink = true;
        picture.ContentFit = contentFit;
        if (width > 0) picture.WidthRequest = width;
        if (height > 0) picture.HeightRequest = height;

        var fallback = Image.NewFromIconName(fallbackIconName);
        fallback.PixelSize = fallbackPixelSize;
        fallback.Halign = Align.Center;
        fallback.Valign = Align.Center;
        fallback.AddCssClass("media-fallback-icon");

        stack.AddNamed(skeleton, MediaStackState.Loading);
        stack.AddNamed(picture, MediaStackState.Picture);
        stack.AddNamed(fallback, MediaStackState.Fallback);
        stack.VisibleChildName = MediaStackState.Loading;

        return (stack, picture);
    }

    public static (Stack Stack, Avatar Avatar) CreateAvatar(int size, int fallbackPixelSize = 16)
    {
        var stack = Stack.New();
        stack.SetSizeRequest(size, size);
        stack.Halign = Align.Start;
        stack.Valign = Align.Start;
        stack.Hexpand = false;
        stack.Vexpand = false;
        stack.Overflow = Overflow.Hidden;
        stack.TransitionType = StackTransitionType.Crossfade;
        stack.TransitionDuration = 150;
        stack.AccessibleRole = AccessibleRole.Presentation;
        stack.AddCssClass("media-avatar-stack");

        var skeleton = Bin.New();
        skeleton.AddCssClass("media-skeleton");
        skeleton.AddCssClass("media-skeleton-circle");

        var avatar = Avatar.New(size, null, false);
        avatar.AccessibleRole = AccessibleRole.Presentation;

        var fallback = Image.NewFromIconName("avatar-default-symbolic");
        fallback.PixelSize = fallbackPixelSize;
        fallback.Halign = Align.Center;
        fallback.Valign = Align.Center;
        fallback.AccessibleRole = AccessibleRole.Presentation;
        fallback.AddCssClass("media-fallback-icon");

        stack.AddNamed(skeleton, MediaStackState.Loading);
        stack.AddNamed(avatar, MediaStackState.Picture);
        stack.AddNamed(fallback, MediaStackState.Fallback);
        stack.VisibleChildName = MediaStackState.Loading;

        return (stack, avatar);
    }
}
