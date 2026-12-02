using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace CalDesk.App.Views;

/// <summary>The About box: the build version, derived from git at build time and never hard-coded.</summary>
public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = "版本 " + (Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev");
    }

    /// <summary>The 关闭 button. <c>IsCancel</c>/<c>IsDefault</c> alone only bind Escape/Enter in
    /// Avalonia 12 and do nothing on a click (v0.4.1), so the button closes the window itself.</summary>
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
