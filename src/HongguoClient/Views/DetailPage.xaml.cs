using System.Windows;
using System.Windows.Controls;

namespace HongguoClient.Views;

public partial class DetailPage : UserControl
{
    public DetailPage()
    {
        InitializeComponent();
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
        => (Window.GetWindow(this) as MainWindow)?.NavigateBackFromDetail();
}