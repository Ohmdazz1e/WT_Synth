using System.Windows;

namespace WtSynth.Gui;

public partial class PasswordPromptWindow : Window
{
    public string EnteredPassword { get; private set; } = "";

    public PasswordPromptWindow(string title, string message)
    {
        InitializeComponent();
        PromptTitleText.Text = title;
        PromptMessageText.Text = message;
        Loaded += (_, _) => PwdBox.Focus();
    }

    private void OnShowPwdChanged(object sender, RoutedEventArgs e)
    {
        bool show = ShowPwdCheck.IsChecked == true;
        if (show)
        {
            PlainPwdBox.Text = PwdBox.Password;
            PwdBox.Visibility = Visibility.Collapsed;
            PlainPwdBox.Visibility = Visibility.Visible;
            PlainPwdBox.Focus();
            PlainPwdBox.CaretIndex = PlainPwdBox.Text.Length;
        }
        else
        {
            PwdBox.Password = PlainPwdBox.Text;
            PlainPwdBox.Visibility = Visibility.Collapsed;
            PwdBox.Visibility = Visibility.Visible;
            PwdBox.Focus();
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        EnteredPassword = ShowPwdCheck.IsChecked == true ? PlainPwdBox.Text : PwdBox.Password;
        DialogResult = true;
    }
}
