using System.Windows;

namespace AudioMixer.App;

public partial class PromptWindow : Window
{
    public PromptWindow(string title, string label, string value)
    {
        InitializeComponent();
        Title = title;
        TxLabel.Text = label;
        TxtValue.Text = value;
        Loaded += (_, _) =>
        {
            TxtValue.Focus();
            TxtValue.SelectAll();
        };
    }

    public string Value => TxtValue.Text.Trim();

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
