using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace SqlStudio.Views;

public partial class CompanySignInView : UserControl
{
    public CompanySignInView()
    {
        InitializeComponent();
        // Tunnelled so Enter (Return on a Mac) signs in from either field before the text box can use the key up.
        AddHandler(KeyDownEvent, OnEnterToSignIn, RoutingStrategies.Tunnel);
    }

    void OnEnterToSignIn(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return) || e.KeyModifiers != KeyModifiers.None)
            return;
        e.Handled = true;
        if (SignInButton.Command is { } command && command.CanExecute(null))
            command.Execute(null);
    }
}
