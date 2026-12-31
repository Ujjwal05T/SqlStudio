using Avalonia.Controls;
using Avalonia.Interactivity;
using SqlStudio.ViewModels;

namespace SqlStudio.Views;

public partial class MigrateWindow : Window
{
    public MigrateWindow()
    {
        InitializeComponent();
        Closing += (_, _) =>
        {
            if (DataContext is MigrateViewModel { IsRunning: true } vm)
                vm.CancelCommand.Execute(null);
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // Ask from this window, so the prompt sits on top of it instead of behind it.
        if (DataContext is MigrateViewModel vm)
            vm.Confirm = (title, message, confirm, cancel) => Dialogs.ConfirmAsync(this, title, message, confirm, cancelLabel: cancel);
    }

    void OnClose(object? sender, RoutedEventArgs e) => Close();
}
