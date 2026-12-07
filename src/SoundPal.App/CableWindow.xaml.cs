using System.Diagnostics;
using System.Windows;

namespace SoundPal.App;

public partial class CableWindow : Window
{
    public CableWindow() => InitializeComponent();

    private void Later_Click(object sender, RoutedEventArgs e) => Close();

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
        }
        catch
        {
            // 打不开浏览器就算了，用户自己搜也行
        }

        Close();
    }
}
