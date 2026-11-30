using System.Reflection;
using System.Windows;

namespace S7Relay.UI.Views;

public partial class AboutView : System.Windows.Controls.UserControl
{
    public AboutView()
    {
        InitializeComponent();

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        var verStr = version is not null ? $"{version.Major}.{version.Minor}.{version.Build}" : "2.1.0";
        VersionText.Text = $"v{verStr}";
        VersionDetailText.Text = $"v{verStr} (.NET 8.0 / WPF-UI)";
    }

    private void CopyEmail_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText("zkuangda@gmail.com");
            CopyHintText.Visibility = Visibility.Visible;
        }
        catch
        {
            // ignore clipboard lock error
        }
    }
}
