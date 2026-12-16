using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HongguoClient.Views;

public partial class HomePage : UserControl
{
    public HomePage()
    {
        InitializeComponent();
    }

    private void OnTheatreClick(object sender, MouseButtonEventArgs e)
        => (Window.GetWindow(this) as MainWindow)?.Navigate("theatre");

    private void OnWatchlistMore(object sender, MouseButtonEventArgs e)
        => (Window.GetWindow(this) as MainWindow)?.Navigate("profile");
}
