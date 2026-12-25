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
        var fullVersion = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        // Show only the readable SemVer prefix (0.8.4 / 0.8.4-dirty); the full git-derived
        // version with its commit hash stays available in the tooltip.
        var shortVersion = fullVersion.Split('+', 2)[0];
        VersionText.Text = "版本 " + shortVersion;
        ToolTip.SetTip(VersionText, "完整版本：" + fullVersion);
    }

    /// <summary>The 关闭 button. <c>IsCancel</c>/<c>IsDefault</c> alone only bind Escape/Enter in
    /// Avalonia 12 and do nothing on a click (v0.4.1), so the button closes the window itself.</summary>
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
