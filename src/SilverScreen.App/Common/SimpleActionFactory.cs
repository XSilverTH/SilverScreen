using Gio;
using GObject;

namespace SilverScreen.Common;

internal static class SimpleActionFactory
{
    public static (SimpleAction Action, SignalHandler<SimpleAction, SimpleAction.ActivateSignalArgs> Handler)
        Create(string name, System.Action callback)
    {
        var action = SimpleAction.New(name, null);
        SignalHandler<SimpleAction, SimpleAction.ActivateSignalArgs> handler = (_, _) => callback();
        action.OnActivate += handler;
        return (action, handler);
    }
}
