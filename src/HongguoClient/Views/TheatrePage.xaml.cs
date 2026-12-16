using System.Windows;
using System.Windows.Controls;
using HongguoClient.ViewModels;

namespace HongguoClient.Views;

public partial class TheatrePage : UserControl
{
    public TheatrePage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => SyncBoardChips();
        Loaded += (_, _) => SyncBoardChips();
    }

    private void OnBoardChipChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true, Tag: string key })
        {
            return;
        }

        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var board = vm.Boards.FirstOrDefault(b => b.Key == key);
        if (board is not null && !ReferenceEquals(vm.SelectedBoard, board))
        {
            vm.SelectedBoard = board;
        }
    }

    private void SyncBoardChips()
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var key = vm.SelectedBoard.Key;
        BoardHot.IsChecked = key == "hot";
        BoardRecommend.IsChecked = key == "recommend";
        BoardNew.IsChecked = key == "new";
    }
}
