using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AtlasPlayer.App.ViewModels;

namespace AtlasPlayer.App.Views;

/// <summary>
/// The queue (MainViewModel.Queue), a window of its own over the video's right edge, since
/// nothing can be drawn over the native video surface; placed by MainWindow.UpdateOverlays.
/// A row clicked plays it; pressed and dragged up or down, it moves there.
/// </summary>
public partial class QueuePanel : OverlayWindow
{
    public const double PanelWidth = 360;

    private QueueItem? _pressed;
    private Border? _pressedRow;
    private Point _pressedAt;
    private bool _dragging;
    private Border? _target;

    public QueuePanel()
    {
        InitializeComponent();
        Classes.Add("queue");
        Items.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        Items.AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        Items.AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        Items.AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag());
    }

    /// <summary>Slides in from the right as it shows.</summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SlideIn();
    }

    public void SlideIn()
    {
        // From a little to the right, faded, to where it stays: if the animation doesn't run, it's simply there.
        Card.Classes.Set("entering", true);
        Dispatcher.UIThread.Post(() => Card.Classes.Set("entering", false), DispatcherPriority.Background);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Items).Properties.IsLeftButtonPressed) return;
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null) return; // ✕
        if (FindRow(e.Source) is not { } row || row.DataContext is not QueueItem item) return;
        _pressed = item;
        _pressedRow = row;
        _pressedAt = e.GetPosition(Items);
        _dragging = false;
        e.Pointer.Capture(Items);
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is null) return;
        var at = e.GetPosition(Items);
        if (!_dragging)
        {
            if (!_pressed.CanEdit || Math.Abs(at.Y - _pressedAt.Y) < 6) return;
            _dragging = true;
            _pressedRow?.Classes.Add("dragged");
        }
        var target = RowAt(at.Y);
        if (target == _target) return;
        _target?.Classes.Remove("drop-target");
        _target = target;
        if (_target != _pressedRow) _target?.Classes.Add("drop-target");
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressed is not { } item || DataContext is not MainViewModel vm) { EndDrag(); return; }
        var dragging = _dragging;
        var target = _target?.DataContext as QueueItem;
        EndDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
        if (!dragging) vm.PlayQueueItemCommand.Execute(item);
        else if (target is not null && target.Index != item.Index) vm.MoveQueueItem(item.Index, target.Index);
    }

    private void EndDrag()
    {
        _pressedRow?.Classes.Remove("dragged");
        _target?.Classes.Remove("drop-target");
        (_pressed, _pressedRow, _target, _dragging) = (null, null, null, false);
    }

    private static Border? FindRow(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Border b && b.Classes.Contains("queue-row")) return b;
        return null;
    }

    /// <summary>The row under a height in the list (the first or last above or below them all).</summary>
    private Border? RowAt(double y)
    {
        Border? last = null;
        foreach (var row in Items.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("queue-row")))
        {
            var top = row.TranslatePoint(new Point(0, 0), Items)?.Y ?? 0;
            if (y < top + row.Bounds.Height) return row;
            last = row;
        }
        return last;
    }
}
