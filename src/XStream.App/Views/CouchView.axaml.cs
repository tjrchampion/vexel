using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using XStream.App.ViewModels;

namespace XStream.App.Views;

/// <summary>
/// Couch mode's layout. It's drawn on a canvas 1920 wide (or taller, on a 16:10 screen) and scaled to fit the
/// window, so the type is the same size relative to the screen everywhere. Remembers the tile you were on so
/// the controller comes back to it after a panel or a stream.
/// </summary>
public partial class CouchView : UserControl
{
    private const double DesignWidth = 1920, MinDesignHeight = 1000;
    private Button? _last;
    private CouchViewModel? _vm;

    public CouchView()
    {
        InitializeComponent();
        Rows.AddHandler(GotFocusEvent, OnTileFocused, RoutingStrategies.Bubble);
        Rows.AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.RowJumpRequested -= JumpRow;
        _vm = DataContext as CouchViewModel;
        if (_vm is not null) _vm.RowJumpRequested += JumpRow;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var size = e.NewSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        double k = Math.Min(size.Width / DesignWidth, size.Height / MinDesignHeight);
        Scaler.LayoutTransform = new ScaleTransform(k, k);
        Board.Width = size.Width / k;
        Board.Height = size.Height / k;
    }

    /// <summary>The tile with focus becomes the one the controller returns to (GamepadNavigator looks for "focus-first").</summary>
    private void OnTileFocused(object? sender, GotFocusEventArgs e)
    {
        if (e.Source is not Button { } b || !b.Classes.Contains("ctile") || b == _last) return;
        _last?.Classes.Remove("focus-first");
        b.Classes.Add("focus-first");
        _last = b;
    }

    /// <summary>Right-click (or the menu key) on a tile: its options, as X does on a controller.</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var tile = (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
        if (tile?.DataContext is null || _vm is null) return;
        _vm.ShowOptions(tile.DataContext);
        e.Handled = true;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (_vm is null || !_vm.ShowCouch) return;
        // Keyboard: X for options (like the controller), F1 / the menu key for the menu.
        if (e.Key == Key.X && !_vm.HasOverlay && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control { DataContext: { } item })
        { _vm.ShowOptions(item); e.Handled = true; }
        else if (e.Key == Key.F1) { _vm.ToggleMenu(); e.Handled = true; }
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e) => _vm?.CloseOverlaysCommand.Execute(null);

    /// <summary>LB / RB: to the row above or below (its first tile, or the one you were on in it).</summary>
    private void JumpRow(int delta)
    {
        ItemsControl[] rows = [ConsoleRow, GameRow, CloudRow, FriendRow];
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        int at = Array.FindIndex(rows, r => focused is not null && (focused == r || focused.GetVisualAncestors().Contains(r)));
        if (at < 0) at = delta > 0 ? -1 : rows.Length;
        for (int i = at + delta; i >= 0 && i < rows.Length; i += delta)
        {
            var tiles = rows[i].GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("ctile")).ToList();
            if (tiles.Count == 0) continue;
            var pick = tiles.FirstOrDefault(b => b == _last) ?? tiles[0];
            pick.Focus(NavigationMethod.Directional);
            pick.BringIntoView();
            return;
        }
    }
}
