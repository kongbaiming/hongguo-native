using System.Windows.Controls;
using System.Windows.Input;

namespace HongguoClient.Views;

public partial class SearchPage : UserControl
{
    public SearchPage()
    {
        InitializeComponent();
        SearchBox.KeyDown += OnSearchBoxKeyDown;
    }

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not ViewModels.MainViewModel vm)
        {
            return;
        }

        e.Handled = true;
        if (vm.SearchCommand.CanExecute(null))
        {
            vm.SearchCommand.Execute(null);
        }
    }
}
