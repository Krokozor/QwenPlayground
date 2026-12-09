using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace QwenPlayground.App.Views;

public partial class ProcessesView : UserControl
{
    private readonly DispatcherTimer _timer;

    public ProcessesView()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Refresh();
        _timer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
    }

    private void Refresh()
    {
        if (DataContext is QwenPlayground.App.ViewModels.ProcessesViewModel vm)
        {
            if (vm.RefreshCommand.CanExecute(null))
            {
                vm.RefreshCommand.Execute(null);
            }
        }
    }
}
