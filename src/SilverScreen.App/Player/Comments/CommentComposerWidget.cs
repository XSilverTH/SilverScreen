using Adw;
using Gdk;
using GObject;
using Gtk;
using SilverScreen.Common;
using Constants = Gdk.Constants;
using Spinner = Adw.Spinner;

namespace SilverScreen.Player.Comments;

/// <summary>
///     Shared comment composer widget used for top-level comments, inline replies, and inline comment edits.
/// </summary>
internal sealed class CommentComposerWidget : IDisposable
{
    private readonly Button? _cancelButton;
    private readonly Action _cleanup;
    private readonly Label _errorLabel;
    private readonly Label? _placeholderLabel;
    private readonly Button _submitButton;
    private readonly Stack _submitStack;
    private readonly TextView _textView;
    private bool _isBusy;
    private bool _suppressBufferChanged;

    public CommentComposerWidget(
        string submitLabel,
        int minHeight,
        int maxHeight,
        Action<string> onSubmit,
        Action? onCancel = null,
        Action<string>? onTextChanged = null,
        string? placeholderText = null,
        int avatarSize = 0,
        int avatarFallbackPixelSize = 14,
        int spacing = 8,
        int avatarRowSpacing = 10,
        int spinnerSize = 14,
        string? containerCssClass = null)
    {
        Root = Box.New(Orientation.Vertical, spacing);
        if (containerCssClass is not null)
            Root.AddCssClass(containerCssClass);

        var scroller = ScrolledWindow.New();
        scroller.SetHexpand(true);
        scroller.SetPolicy(PolicyType.Never, PolicyType.Automatic);
        scroller.SetPropagateNaturalHeight(true);
        scroller.SetMinContentHeight(minHeight);
        scroller.SetMaxContentHeight(maxHeight);

        _textView = TextView.New();
        _textView.SetWrapMode(WrapMode.Word);
        _textView.SetAcceptsTab(false);
        _textView.SetHexpand(true);
        _textView.AddCssClass("comment-composer-text");
        scroller.SetChild(_textView);

        Widget editorWidget = scroller;
        if (placeholderText is not null)
        {
            var overlay = Overlay.New();
            overlay.SetHexpand(true);
            overlay.SetChild(scroller);

            _placeholderLabel = Label.New(placeholderText);
            _placeholderLabel.SetHalign(Align.Start);
            _placeholderLabel.SetValign(Align.Start);
            _placeholderLabel.SetCanTarget(false);
            _placeholderLabel.AddCssClass("dimmed");
            overlay.AddOverlay(_placeholderLabel);
            editorWidget = overlay;
        }

        if (avatarSize > 0)
        {
            var inputRow = Box.New(Orientation.Horizontal, avatarRowSpacing);
            inputRow.SetHexpand(true);
            (AvatarStack, AvatarPicture) = MediaStackFactory.CreateAvatar(avatarSize, avatarFallbackPixelSize);
            inputRow.Append(AvatarStack);
            inputRow.Append(editorWidget);
            Root.Append(inputRow);
        }
        else
        {
            Root.Append(editorWidget);
        }

        _errorLabel = Label.New(string.Empty);
        _errorLabel.SetVisible(false);
        _errorLabel.SetWrap(true);
        _errorLabel.SetXalign(0);
        _errorLabel.AddCssClass("caption");
        _errorLabel.AddCssClass("error");

        var actionsBox = Box.New(Orientation.Horizontal, 8);
        actionsBox.SetHalign(Align.End);

        SignalHandler<Button>? cancelHandler = null;
        if (onCancel is not null)
        {
            _cancelButton = Button.NewWithLabel("Cancel");
            _cancelButton.AddCssClass("comment-composer-button");
            cancelHandler = (_, _) => onCancel();
            _cancelButton.OnClicked += cancelHandler;
            actionsBox.Append(_cancelButton);
        }

        (_submitButton, _submitStack, var unbindSubmit) = CreateLoadingActionButton(
            submitLabel, "suggested-action", false, spinnerSize, () =>
            {
                var text = GetText();
                if (!string.IsNullOrWhiteSpace(text))
                    onSubmit(text);
            });
        actionsBox.Append(_submitButton);

        Root.Append(_errorLabel);
        Root.Append(actionsBox);

        SignalHandler<TextBuffer>? onBufferChanged = null;
        if (_textView.Buffer is { } buffer)
        {
            onBufferChanged = (_, _) =>
            {
                if (_suppressBufferChanged)
                    return;
                var text = UpdateInputState();
                onTextChanged?.Invoke(text);
            };
            buffer.OnChanged += onBufferChanged;
        }

        var keyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey =
            static (_, args) => args.Keyval == Constants.KEY_Escape;
        keyController.OnKeyPressed += onKey;
        _textView.AddController(keyController);

        _cleanup = () =>
        {
            if (_textView.Buffer is { } b && onBufferChanged is not null)
                b.OnChanged -= onBufferChanged;
            keyController.OnKeyPressed -= onKey;
            _textView.RemoveController(keyController);
            if (_cancelButton is not null && cancelHandler is not null)
                _cancelButton.OnClicked -= cancelHandler;
            unbindSubmit();
        };
    }

    public Box Root { get; }
    public Stack? AvatarStack { get; }
    public Avatar? AvatarPicture { get; }

    public void Dispose()
    {
        _cleanup();
    }

    private string GetText()
    {
        if (_textView.Buffer is not { } buffer)
            return string.Empty;
        buffer.GetBounds(out var start, out var end);
        return buffer.GetText(start, end, false);
    }

    public void SetText(string text, bool moveCursorToEnd = false)
    {
        if (_textView.Buffer is not { } buffer)
            return;

        _suppressBufferChanged = true;
        try
        {
            buffer.SetText(text, -1);
            if (moveCursorToEnd)
            {
                buffer.GetEndIter(out var endIter);
                buffer.PlaceCursor(endIter);
            }
        }
        finally
        {
            _suppressBufferChanged = false;
        }

        UpdateInputState();
    }

    public void SetState(bool isBusy, string? error)
    {
        _isBusy = isBusy;
        _textView.SetSensitive(!isBusy);
        _cancelButton?.SetSensitive(!isBusy);
        _submitStack.VisibleChildName = isBusy ? "loading" : "idle";
        UpdateInputState();
        SetError(error);
    }

    public void SetError(string? error)
    {
        var hasError = !string.IsNullOrWhiteSpace(error);
        _errorLabel.SetVisible(hasError);
        _errorLabel.SetText(error ?? string.Empty);
    }

    public void SetAvatarTexture(Texture? texture)
    {
        if (AvatarPicture is null || AvatarStack is null)
            return;
        AvatarPicture.CustomImage = texture!;
        AvatarStack.VisibleChildName = texture is not null ? MediaStackState.Picture : MediaStackState.Fallback;
    }

    public void Focus()
    {
        _textView.GrabFocus();
    }

    public void Reset()
    {
        SetText(string.Empty);
        SetState(false, null);
    }

    private string UpdateInputState()
    {
        var text = GetText();
        _placeholderLabel?.SetVisible(string.IsNullOrEmpty(text));
        _submitButton.SetSensitive(!_isBusy && !string.IsNullOrWhiteSpace(text));
        return text;
    }

    public static (Button Button, Stack Stack, Action Unbind) CreateLoadingActionButton(
        string label,
        string actionCssClass,
        bool initiallySensitive,
        int spinnerSize,
        Action onClick)
    {
        var button = Button.New();
        button.SetSensitive(initiallySensitive);
        button.AddCssClass(actionCssClass);
        button.AddCssClass("comment-composer-button");

        var stack = Stack.New();
        stack.SetHhomogeneous(true);
        stack.SetVhomogeneous(true);
        stack.AddNamed(Label.New(label), "idle");

        var spinner = Spinner.New();
        spinner.SetSizeRequest(spinnerSize, spinnerSize);
        spinner.SetHalign(Align.Center);
        spinner.SetValign(Align.Center);
        stack.AddNamed(spinner, "loading");
        button.SetChild(stack);

        SignalHandler<Button> handler = (_, _) => onClick();
        button.OnClicked += handler;
        return (button, stack, () => button.OnClicked -= handler);
    }
}