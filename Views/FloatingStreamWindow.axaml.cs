using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Corvus.ViewModels;

namespace Corvus.Views;

public partial class FloatingStreamWindow : Window
{
    public FloatingStreamWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        var screen = Screens.Primary;
        if (screen is not null)
        {
            var workArea = screen.WorkingArea;
            var x = workArea.Right - (int)(Width * screen.Scaling) - 24;
            var y = workArea.Bottom - (int)(Height * screen.Scaling) - 24;
            Position = new PixelPoint(Math.Max(workArea.X + 16, x), Math.Max(workArea.Y + 16, y));
        }
    }

    private void HeaderBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.IsStreamFloating)
        {
            vm.IsStreamFloating = false;
        }
    }
}
