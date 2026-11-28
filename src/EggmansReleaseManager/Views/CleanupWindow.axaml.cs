using Avalonia.Controls;
using Avalonia.Interactivity;

namespace EggmansReleaseManager.Views;

public partial class CleanupWindow : Window
{
    public CleanupWindow()
    {
        InitializeComponent();
        WindowChrome.Attach(this, this.FindControl<Control>("TitleDrag")!, allowMaximize: true);
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close(true);
    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
