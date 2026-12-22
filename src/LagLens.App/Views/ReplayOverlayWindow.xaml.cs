using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using LagLens.App.ViewModels;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace LagLens.App.Views;

public partial class ReplayOverlayWindow : Window
{
    public ReplayOverlayWindow(ReplayOverlayViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    public void ShowOnCursorMonitor()
    {
        // Multi-monitor & DPI-aware placement centered near top of the active monitor.
        var cursorPos = System.Windows.Forms.Cursor.Position;
        var screen = Screen.FromPoint(cursorPos);
        var wa = screen.WorkingArea;

        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? (screen.BitsPerPixel > 0 ? GetPrimaryDpiScale() : 1.0);
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? dpiX;

        double leftDip = (wa.Left + (wa.Width - Width * dpiX) / 2.0) / dpiX;
        double topDip = (wa.Top + Math.Max(20, (wa.Height - Height * dpiY) / 3.0)) / dpiY;

        Left = Math.Max(wa.Left / dpiX, leftDip);
        Top = Math.Max(wa.Top / dpiY, topDip);

        Show();
        Activate();
    }

    private static double GetPrimaryDpiScale()
    {
        try
        {
            using var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
            return g.DpiX / 96.0;
        }
        catch
        {
            return 1.0;
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }

    private void Header_DragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}
