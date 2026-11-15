using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Corvus.ViewModels;

namespace Corvus.Views;

public partial class FloatingStreamWindow : Window
{
    private Point _lastPointerPos;

    public FloatingStreamWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
        AddHandler(PointerMovedEvent, OnFloatingPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnFloatingPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnFloatingPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _lastPointerPos.X) > 1.5 || Math.Abs(pos.Y - _lastPointerPos.Y) > 1.5)
        {
            _lastPointerPos = pos;
            (DataContext as MainViewModel)?.NoteUserCallActivity();
        }
    }

    private void OnFloatingPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _lastPointerPos = e.GetPosition(this);
        (DataContext as MainViewModel)?.NoteUserCallActivity();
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
