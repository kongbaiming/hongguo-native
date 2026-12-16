using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HongguoClient.ViewModels;

namespace HongguoClient.Views;

public partial class SeriesDetailView : UserControl
{
    public SeriesDetailView()
    {
        InitializeComponent();
    }

    private void OnJumpClick(object sender, RoutedEventArgs e) => Jump();

    private void OnJumpKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Jump();
        }
    }

    private void Jump()
    {
        if (DataContext is MainViewModel vm && int.TryParse(JumpBox.Text.Trim(), out var index))
        {
            vm.SelectEpisodeByIndex(index);
            EpisodeList.ScrollIntoView(vm.SelectedEpisode);
        }
    }

    private void OnEpisodeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplySelectedEpisode(EpisodeList.SelectedItem as EpisodeItemViewModel);
    }

    private void OnEpisodeChipMouseUp(object sender, MouseButtonEventArgs e)
    {
        var node = e.OriginalSource as DependencyObject;
        while (node is not null && node is not ListBoxItem && node is not ListBox)
        {
            node = VisualTreeHelper.GetParent(node);
        }

        if (node is ListBoxItem { DataContext: EpisodeItemViewModel episode })
        {
            EpisodeList.SelectedItem = episode;
            ApplySelectedEpisode(episode);
        }
    }

    private void ApplySelectedEpisode(EpisodeItemViewModel? episode)
    {
        if (episode is null || DataContext is not MainViewModel vm)
        {
            return;
        }

        if (!ReferenceEquals(vm.SelectedEpisode, episode))
        {
            vm.SelectedEpisode = episode;
        }
    }

    private void OnEpisodeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.PlayEpisodeCommand.CanExecute(null))
        {
            vm.PlayEpisodeCommand.Execute(null);
        }
    }
}