using System.ComponentModel;
using System.Windows;
using LagLens.App.ViewModels;

namespace LagLens.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly Func<bool> _minimizeToTray;
    private readonly Action _exitApplication;
    private bool _allowRealClose;

    public MainWindow(MainViewModel viewModel, Func<bool> minimizeToTray, Action exitApplication)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _minimizeToTray = minimizeToTray;
        _exitApplication = exitApplication;
        DataContext = viewModel;
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowRealClose && _minimizeToTray())
        {
            e.Cancel = true;
            _viewModel.IsMonitoringVisible = false;
            Hide();
            return;
        }

        if (!_allowRealClose)
        {
            _exitApplication();
        }
    }

    private void Window_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _viewModel.IsMonitoringVisible = IsVisible;
    }
}
