using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SoundBoard.Core.Models;
using SoundBoard.UI.Services;
using System.Linq;
using System.Threading.Tasks;

namespace SoundBoard.UI.Views;

/// <summary>Soundboard view (embedded in the main window). The grid of
/// shortcut buttons with drag-to-reorder, accepts drops from Library /
/// Presets / Playlists windows to spawn new buttons, and surfaces
/// per-button rename / icon-pick / remove context menus.
///
/// <para><b>Drag model.</b> Shortcut reordering uses the hybrid
/// "ghost overlay" pattern: intra-window reorder drives a snapshot
/// follower through
/// <see cref="GhostDragOverlay"/> and capture-the-pointer, NOT
/// <c>DragDrop.DoDragDropAsync</c>. The OS DnD path is reserved for
/// cross-window adds — Library / Presets / Playlists dropping into the
/// page to spawn a new button. The two paths coexist on the same
/// ItemsControl because they fire on different data formats.</para></summary>
public partial class ShortcutsView : UserControl
{
    /// <summary>Drag format retained for backwards compatibility — the
    /// PoppedShortcutPageView still uses OS DnD for its reorder gesture
    /// (Phase A converts only the main view; Phase B will fold the popped
    /// page into the ghost overlay too). Once both are converted this
    /// field can be removed.</summary>
    public static readonly DataFormat<ViewModels.ShortcutButtonViewModel> ButtonDragFormat =
        Services.DragFormats.ShortcutButton;

    private ItemsControl? _items;
    private GhostCardReorderController<ViewModels.ShortcutButtonViewModel>? _reorder;
    private LongPressStopController<ViewModels.ShortcutButtonViewModel>? _longPressStop;

    private TabStrip? _pageTabs;
    private GhostCardReorderController<ShortcutPage>? _tabReorder;

    public ShortcutsView()
    {
        InitializeComponent();

        // Register as a drop target for cross-window OS DnD (Library /
        // Presets / Playlists → page). Shortcut reorders never travel
        // through this pipeline anymore — see the ghost controller below.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);

        // Ghost-mode reorder controller. Tunnel routing on the items
        // panel is what makes the four pointer events reach us before
        // the per-button class handlers — Button consumes PointerMoved
        // during a held press, so XAML bubble-phase wiring on the
        // Buttons themselves wouldn't ever fire.
        _items = this.FindControl<ItemsControl>("ShortcutItems");
        if (_items != null)
        {
            _reorder = new GhostCardReorderController<ViewModels.ShortcutButtonViewModel>(
                root: this,
                getItems: () => _items,
                getTemplate: () => _items?.ItemTemplate,
                moveVisually: (s, t) => Vm?.SwapButtons(s, t),
                persistOrder: () => Vm?.PersistButtonOrder(),
                isEnabled: () => Vm?.IsLocked == false);
            _reorder.Attach(_items);

            // Locked-board gesture: long-press (Holding) a button to STOP its
            // target (vs the tap's play/pause). Inert while unlocked — the
            // reorder controller owns the gesture then. Uses the platform
            // Holding gesture so Windows' touch press-and-hold doesn't get
            // hijacked into a right-click.
            _longPressStop = new LongPressStopController<ViewModels.ShortcutButtonViewModel>(
                isEnabled: () => Vm?.IsLocked == true,
                onLongPress: vm => vm.Stop());
            _longPressStop.Attach(_items);
        }

        // Same ghost-mode pattern for the TabStrip — drag a tab horizontally
        // to reorder it within the visible run. TabStrip derives from
        // SelectingItemsControl which is an ItemsControl, so the controller
        // wires through unchanged. The `moveVisually` swaps inside the
        // bound VisiblePages collection; `persistOrder` walks that final
        // collection and stamps OrderIndex back onto every page row.
        _pageTabs = this.FindControl<TabStrip>("PageTabs");
        if (_pageTabs != null)
        {
            _tabReorder = new GhostCardReorderController<ShortcutPage>(
                root: this,
                getItems: () => _pageTabs,
                getTemplate: () => _pageTabs?.ItemTemplate,
                moveVisually: (s, t) => Vm?.SwapPages(s, t),
                persistOrder: () =>
                {
                    if (Vm == null) return;
                    var ids = Vm.VisiblePages.Select(p => p.Id).ToList();
                    Vm.ReorderPages(ids);
                },
                isEnabled: () => Vm?.IsLocked == false);
            _tabReorder.Attach(_pageTabs);
        }
    }

    private ViewModels.ShortcutsViewModel? Vm => DataContext as ViewModels.ShortcutsViewModel;

    /// <summary>Corner "⋮" affordance: open the owning shortcut button's
    /// context menu. Walks up to the nearest ancestor Button that actually
    /// has a ContextMenu (the card itself) and opens it there.</summary>
    private void OnShortcutMenuButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control c) return;
        foreach (var a in c.GetVisualAncestors())
        {
            if (a is Button owner && owner.ContextMenu is { } menu)
            {
                menu.Open(owner);
                break;
            }
        }
    }

    // ── Drag & Drop ──────────────────────────────────────────

    private void DragOver(object? sender, DragEventArgs e)
    {
        // Cross-window adds only. Shortcut reorders bypass DragDrop
        // entirely (ghost mode) so ButtonDragFormat never appears here.
        if (e.DataTransfer.Contains(LibraryView.TrackDragFormat) ||
            e.DataTransfer.Contains(PresetsView.PresetDragFormat) ||
            e.DataTransfer.Contains(PlaylistsView.PlaylistDragFormat))
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (Vm == null) { e.Handled = true; return; }

        var track = e.DataTransfer.TryGetValue(LibraryView.TrackDragFormat);
        if (track != null)
        {
            Vm.AddTrackToCurrentPage(track);
            e.Handled = true;
            return;
        }

        var preset = e.DataTransfer.TryGetValue(PresetsView.PresetDragFormat);
        if (preset != null)
        {
            Vm.AddPresetToCurrentPage(preset);
            e.Handled = true;
            return;
        }

        var playlist = e.DataTransfer.TryGetValue(PlaylistsView.PlaylistDragFormat);
        if (playlist != null)
        {
            Vm.AddPlaylistToCurrentPage(playlist);
            e.Handled = true;
        }
    }

    private void OnButtonDragOver(object? sender, DragEventArgs e)
    {
        // Per-button DragOver runs only for cross-window OS DnD now —
        // shortcut reorders bypass DragDrop entirely (ghost mode). We
        // accept tracks/presets/playlists so the user sees a "Copy"
        // cursor, but let the event bubble to the UserControl's Drop
        // handler which actually spawns the new button.
        if (e.DataTransfer.Contains(LibraryView.TrackDragFormat) ||
            e.DataTransfer.Contains(PresetsView.PresetDragFormat) ||
            e.DataTransfer.Contains(PlaylistsView.PlaylistDragFormat))
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnButtonDrop(object? sender, DragEventArgs e)
    {
        // No-op — cross-window adds are handled by the UserControl's
        // Drop. Buttons don't act as drop targets for tracks/presets/
        // playlists (that would overwrite them silently). Reorder drops
        // don't reach here anymore (ghost mode bypasses DragDrop).
    }

    // ── Page Tab Scroller ────────────────────────────────────

    // Route vertical mouse-wheel input over the page-tabs scroller to
    // horizontal scrolling. The strip is horizontal-only (no vertical
    // scroll), so the wheel would otherwise be unusable — and there's no
    // natural horizontal-wheel hardware on most desks. Trackpads with
    // genuine horizontal scroll still route through the scroller's normal
    // path because their delta arrives as Delta.X, which we leave alone.
    private void OnPageTabsWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        var dy = e.Delta.Y;
        if (dy == 0) return;
        // One "notch" of the wheel ≈ 1 unit. Multiply by a tab-ish width so
        // each notch moves about a tab's worth instead of a pixel.
        sv.Offset = new Avalonia.Vector(
            System.Math.Clamp(sv.Offset.X - dy * 60, 0, System.Math.Max(0, sv.Extent.Width - sv.Viewport.Width)),
            sv.Offset.Y);
        e.Handled = true;
    }

    // ── Page Tab Context Menu ────────────────────────────────

    private async void OnPageTabDoubleTapped(object? sender, TappedEventArgs e)
        => await SoundBoard.UI.Services.UiOps.RunGuarded(async () =>
        {
            if (sender is TextBlock tb && tb.DataContext is ShortcutPage page)
                await PromptRenamePageAsync(page);
        }, "Rename page");

    private async void OnRenamePageClicked(object? sender, RoutedEventArgs e)
        => await SoundBoard.UI.Services.UiOps.RunGuarded(async () =>
        {
            if (sender is MenuItem mi && mi.DataContext is ShortcutPage page)
                await PromptRenamePageAsync(page);
        }, "Rename page");

    private async Task PromptRenamePageAsync(ShortcutPage page)
    {
        if (Vm == null) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return;

        var newName = await Services.RenameDialogService.PromptAsync(owner, "Rename Page", page.Name);
        if (newName != null)
            Vm.RenamePageDirect(page.Id, newName);
    }

    private void OnDeletePageClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.DataContext is ShortcutPage page)
        {
            Vm?.DeletePageDirect(page.Id);
        }
    }

    private void OnHidePageClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.DataContext is ShortcutPage page)
        {
            Vm?.HidePageDirect(page.Id);
        }
    }

    private void OnShowHiddenPageClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is ShortcutPage page)
        {
            Vm?.ShowPageDirect(page.Id);
        }
        CloseBoardMenu();
    }

    // ── Board overflow menu (☰) ──────────────────────────────

    private void OnBoardMenuAddPage(object? sender, RoutedEventArgs e)
    {
        Vm?.AddPageCommand.Execute(null);
        CloseBoardMenu();
    }

    private void OnBoardMenuPopOut(object? sender, RoutedEventArgs e)
    {
        Vm?.PopOutCommand.Execute(null);
        CloseBoardMenu();
    }

    /// <summary>Dismiss the board overflow flyout after a one-shot action
    /// (Add / Pop out / Show hidden). The lock toggle deliberately leaves it
    /// open so the state change is visible.</summary>
    private void CloseBoardMenu() =>
        this.FindControl<Button>("BoardMenuButton")?.Flyout?.Hide();

    // ── Button Context Menu ──────────────────────────────────

    private async void OnRenameButtonClicked(object? sender, RoutedEventArgs e)
        => await SoundBoard.UI.Services.UiOps.RunGuarded(async () =>
        {
            if (sender is not MenuItem mi || mi.DataContext is not ViewModels.ShortcutButtonViewModel btnVm) return;
            if (Vm == null) return;
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner == null) return;

            var newName = await Services.RenameDialogService.PromptAsync(owner, "Rename Button", btnVm.Label);
            if (newName != null)
                Vm.RenameButtonDirect(btnVm.ModelId, newName);
        }, "Rename button");

    private void OnRemoveButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.DataContext is ViewModels.ShortcutButtonViewModel btnVm)
        {
            Vm?.RemoveButtonDirect(btnVm.ModelId);
        }
    }

    private async void OnSetButtonIconClicked(object? sender, RoutedEventArgs e)
        => await SoundBoard.UI.Services.UiOps.RunGuarded(async () =>
        {
            if (sender is not MenuItem mi || mi.DataContext is not ViewModels.ShortcutButtonViewModel btnVm) return;
            if (Vm == null) return;
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner == null) return;
            var result = await Services.IconPickerService.PickAsync(owner, btnVm.ButtonModel.Icon);
            Vm.SetButtonIconDirect(btnVm.ModelId, result.Icon);
        }, "Set button icon");

    private async void OnSetButtonIconColorClicked(object? sender, RoutedEventArgs e)
        => await SoundBoard.UI.Services.UiOps.RunGuarded(async () =>
        {
            if (sender is not MenuItem mi || mi.DataContext is not ViewModels.ShortcutButtonViewModel btnVm) return;
            if (Vm == null) return;
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner == null) return;
            var result = await Services.ColorPickerService.PickAsync(owner, "Icon color", btnVm.IconColor);
            if (result.Changed) Vm.SetButtonIconColorDirect(btnVm.ModelId, result.Color);
        }, "Set icon color");

    private async void OnSetButtonColorClicked(object? sender, RoutedEventArgs e)
        => await SoundBoard.UI.Services.UiOps.RunGuarded(async () =>
        {
            if (sender is not MenuItem mi || mi.DataContext is not ViewModels.ShortcutButtonViewModel btnVm) return;
            if (Vm == null) return;
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner == null) return;
            var result = await Services.ColorPickerService.PickAsync(owner, "Button color", btnVm.ButtonColor);
            if (result.Changed) Vm.SetButtonColorDirect(btnVm.ModelId, result.Color);
        }, "Set button color");

    private void OnConfigureShortcutSamplersClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.DataContext is not ViewModels.ShortcutButtonViewModel btnVm) return;
        if (Vm == null) return;
        Vm.OpenSamplerEditorFor(btnVm);
    }

    private void OnEditShortcutTargetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.DataContext is not ViewModels.ShortcutButtonViewModel btnVm) return;
        Vm?.OpenTargetEditorFor(btnVm);
    }

    /// <summary>Open a small dialog to set/clear the bus override for a
    /// Track-targeting shortcut. The combobox shows "(Inherit from track)"
    /// as the null option plus every configured bus. On Save the VM
    /// persists the new value; the menu item is only visible for Track
    /// targets (Preset / Playlist shortcuts ignore the field at play
    /// time per the design spec).</summary>
    private async void OnSetButtonBusOverrideClicked(object? sender, RoutedEventArgs e)
        => await SoundBoard.UI.Services.UiOps.RunGuarded(async () =>
        {
            if (sender is not MenuItem mi || mi.DataContext is not ViewModels.ShortcutButtonViewModel btnVm) return;
            if (Vm == null) return;

            var buses = Vm.ListBuses();
            // Build the choice list: "(Inherit from track)" (null) + every bus.
            // Use a real class, not a ValueTuple — DisplayMemberBinding resolves
            // CLR properties via reflection, and a tuple's named elements
            // (Id/Label) are compile-time only (fields Item1/Item2 at runtime),
            // so binding to "Label" silently fails and every row renders blank.
            var choices = new System.Collections.Generic.List<BusChoice>
            {
                new() { Id = null, Label = "(Inherit from track)" }
            };
            foreach (var b in buses) choices.Add(new BusChoice { Id = b.Id, Label = b.Name });

            var combo = new ComboBox
            {
                Margin = new Thickness(20, 20, 20, 10),
                ItemsSource = choices,
                DisplayMemberBinding = new Avalonia.Data.Binding(nameof(BusChoice.Label)),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            };
            // Pre-select the current value.
            var current = Vm.GetButtonBusOverride(btnVm.ModelId);
            combo.SelectedIndex = 0;
            for (int i = 0; i < choices.Count; i++)
            {
                if (choices[i].Id == current) { combo.SelectedIndex = i; break; }
            }

            var saveButton = new Button
            {
                Content = "Save",
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 20, 20),
                Padding = new Thickness(20, 8),
            };

            var dialog = new Window
            {
                Title = "Bus Override",
                Width = 380,
                Height = 190,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false,
                Background = SoundBoard.UI.Services.ThemeBrushes.Resolve("ContentBackground")
                             ?? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(0x1E, 0x29, 0x3B)),
            };

            saveButton.Click += (s, args) =>
            {
                if (combo.SelectedItem is BusChoice picked)
                    Vm.SetButtonBusOverrideDirect(btnVm.ModelId, picked.Id);
                dialog.Close();
            };

            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = "Force this shortcut's track through a specific bus, or leave as 'Inherit'.",
                Margin = new Thickness(20, 8, 20, 4),
                FontSize = 12,
            });
            panel.Children.Add(combo);
            panel.Children.Add(saveButton);
            dialog.Content = panel;

            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner != null) await dialog.ShowDialog(owner);
            else                dialog.Show();
        }, "Set button bus override");

    /// <summary>Row model for the bus-override combo. A class (not a
    /// ValueTuple) so <see cref="ComboBox.DisplayMemberBinding"/> can resolve
    /// <see cref="Label"/> as a real CLR property.</summary>
    private sealed class BusChoice
    {
        public int? Id { get; init; }
        public string Label { get; init; } = "";
    }
}
