using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace FileStar.Views;

/// <summary>
/// The main window's view. Everything with state or rules lives in <see cref="MainViewModel"/>; what stays here is
/// what only a view can do: keyboard routing that depends on focus, mouse gestures (selection rectangle, drag and
/// drop), the tree's scrolling, GridView columns, the Windows shell menu, previews and the window's own layout.
/// </summary>
public partial class MainWindow : Window
{
    readonly MainViewModel _vm;
    readonly DispatcherTimer _detailsTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    readonly DispatcherTimer _periodicSave = new() { Interval = TimeSpan.FromSeconds(20) };
    bool _altShortcutRan;

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        ContentRendered += (_, _) => Perf.Log("first frame on screen");
        InitializeComponent();
        Perf.Log("window xaml loaded");

        ApplyLayout(vm.Settings);
        WireViewModel();
        WireWindow();
        vm.Start();
        Perf.Log("window built");
    }

    void WireViewModel()
    {
        _vm.LayoutProvider = CurrentLayout;
        _vm.IsShiftDown = () => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        _vm.FocusRequested += MoveFocus;
        _vm.SaveRequested += ScheduleSave;
        // Shell property lookups take a moment; wait until selection settles (e.g. while arrowing through files).
        _vm.DetailsRequested += () =>
        {
            _detailsTimer.Stop();
            _detailsTimer.Start();
        };
        _vm.SortChanged += () =>
        {
            UpdateSortHeaders();
            SyncDualColumns();
        };
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.Notes.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NotePaneViewModel.IsEditing) && _vm.Notes.IsEditing)
                MoveFocus(ViewModels.FocusTarget.NoteBox);
        };
        _vm.FileList.SelectionRequested += SelectRows;
        _vm.FileList.ScrollToTopRequested += () =>
        {
            if (FileList.Items.Count > 0)
                FileList.ScrollIntoView(FileList.Items[0]);
        };
        _vm.Tree.BringIntoViewRequested += chain =>
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => BringTreeChainIntoView(chain));
        MenuBuilder.Fill(FavoritesMenu.Items, _vm.FavoritesMenu);
    }

    void WireWindow()
    {
        _detailsTimer.Tick += (_, _) =>
        {
            _detailsTimer.Stop();
            _vm.UpdateProperties();
            UpdatePreviewPane();
        };
        // Save the session as it changes, not only on a normal close: a Windows restart or sign-out skips
        // Closing, and so would a crash. Moves and tab changes save shortly after; everything else is
        // picked up by the periodic save.
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _vm.SaveSettings();
        };
        _periodicSave.Tick += (_, _) => _vm.SaveSettings();
        _periodicSave.Start();
        Application.Current.SessionEnding += (_, _) => _vm.SaveSettings();
        LocationChanged += (_, _) => ScheduleSave();
        SizeChanged += (_, _) => ScheduleSave();

        // Which list has the keyboard decides the "active pane" line in 두 창 보기.
        FileList.IsKeyboardFocusWithinChanged += (_, e) =>
        {
            if ((bool)e.NewValue)
                _vm.SetActiveList(false);
        };
        DualPane.IsKeyboardFocusWithinChanged += (_, e) =>
        {
            if ((bool)e.NewValue)
                _vm.SetActiveList(true);
        };
        SearchPanel.IsVisibleChanged += (_, _) => ApplyListOffsets();
        DualPane.HeaderClicked += _vm.SortBy;
        // Coming back to this window: another FileStar window may have changed memos, and files may have been
        // moved in another program while FileStar was closed or in the background.
        Activated += async (_, _) => await _vm.OnActivatedAsync();
        // Cut files are drawn faded, whether they were cut here or in Explorer (and also before FileStar started).
        SourceInitialized += (_, _) =>
        {
            ClipboardWatcher.Watch(this, _vm.OnClipboardChanged);
            _vm.OnClipboardChanged();
        };
        _windowsMenuHover.Tick += WindowsMenuHover_Tick;
        Loaded += async (_, _) =>
        {
            using (Perf.Step("go menu icons"))
                SetGoMenuIcons();
            // Once the window is up and idle, load the Windows menu's shell extensions in the background.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var sampleFile = _vm.FileList.AllItems.FirstOrDefault(i => !i.IsDirectory)?.FullPath ?? Environment.ProcessPath;
                _ = ShellMenus.PrewarmAsync(sampleFile,
                    _vm.InVirtual ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : _vm.ActiveTab.FullPath);
            });
            await _vm.OnLoadedAsync();
        };
    }

    void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsDualVisible):
                ApplyDualLayout(_vm.IsDualVisible);
                break;
            case nameof(MainViewModel.IsInfoPaneVisible):
                ApplyInfoPaneLayout(_vm.IsInfoPaneVisible);
                break;
            case nameof(MainViewModel.IsCompareOn):
                ShowAutoColumn("Compare", _vm.IsCompareOn);
                SyncDualColumns();
                ApplyListOffsets();
                break;
            case nameof(MainViewModel.IsResultList):
                ShowAutoColumn("Folder", _vm.IsResultList);
                break;
            case nameof(MainViewModel.FavoritesMenu):
                MenuBuilder.Fill(FavoritesMenu.Items, _vm.FavoritesMenu);
                break;
        }
    }

    void MoveFocus(FocusTarget target)
    {
        switch (target)
        {
            case ViewModels.FocusTarget.FileList:
                if (FileList.SelectedItem != null && FileList.ItemContainerGenerator.ContainerFromItem(FileList.SelectedItem) is ListViewItem row)
                    row.Focus();
                else
                    FileList.Focus();
                break;
            case ViewModels.FocusTarget.ActiveList:
                if (_vm.IsDualActive)
                    DualPane.FocusList();
                else
                    MoveFocus(ViewModels.FocusTarget.FileList);
                break;
            case ViewModels.FocusTarget.Tree:
                FolderTree.Focus();
                break;
            case ViewModels.FocusTarget.TreeIfFocused:
                if (FolderTree.IsKeyboardFocusWithin || Keyboard.FocusedElement == null)
                    FolderTree.Focus();
                break;
            case ViewModels.FocusTarget.SearchBox:
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    SearchQueryBox.Focus();
                    SearchQueryBox.SelectAll();
                });
                break;
            case ViewModels.FocusTarget.NoteBox:
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    NoteBox.Focus();
                    NoteBox.CaretIndex = NoteBox.Text.Length;
                });
                break;
        }
    }

    // ───────────── Keyboard ─────────────

    static bool IsTypingInTextBox =>
        Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox || Keyboard.FocusedElement is FrameworkElement { TemplatedParent: ComboBox };

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt)
        {
            if (!e.IsRepeat)
                _altShortcutRan = false;   // a fresh Alt: releasing it alone should still open the menu bar
            return;
        }
        var mods = Keyboard.Modifiers;
        bool none = mods == ModifierKeys.None;
        bool ctrl = mods == ModifierKeys.Control;
        bool alt = mods == ModifierKeys.Alt;
        bool shift = mods == ModifierKeys.Shift;
        bool ctrlShift = mods == (ModifierKeys.Control | ModifierKeys.Shift);
        bool altShift = mods == (ModifierKeys.Alt | ModifierKeys.Shift);
        bool typing = IsTypingInTextBox;
        // The second pane handles its own list keys (Backspace, Del, F2, F5, Ctrl+A/C/X/V, Alt+↑).
        if (DualPane.HasFocus && (key is Key.Back or Key.Delete or Key.F2 or Key.F5 || ctrl && key is Key.A or Key.C or Key.X or Key.V ||
                                  alt && key == Key.Up))
        {
            _altShortcutRan |= alt;
            return;
        }
        bool inList = FileList.IsKeyboardFocusWithin && !typing;

        // ── Windows Explorer shortcuts ──
        // Navigation
        if (alt && key == Key.Left) _vm.GoBack();
        else if (alt && key == Key.Right) _vm.GoForward();
        else if (alt && key == Key.Up) _vm.GoUp();
        else if (none && key == Key.Back && !typing) _vm.GoBack();                    // Windows 10/11: Backspace = back
        else if ((ctrl && key == Key.L) || (alt && key == Key.D) || (none && key == Key.F4))
        {
            AddressBox.Focus();
            AddressBox.SelectAll();
        }
        else if ((ctrl && key is Key.E or Key.F) || (none && key == Key.F3)) _vm.OpenSearch();
        else if ((none && key == Key.F5) || (ctrl && key == Key.R)) _vm.Refresh();
        else if ((none || shift) && key == Key.F6) CyclePaneFocus(forward: none);
        else if (none && key == Key.F11) ToggleFullScreen();
        // Files
        else if (ctrl && key == Key.A && !typing)
        {
            FileList.Focus();
            FileList.SelectAll();
        }
        else if (FolderTree.IsKeyboardFocusWithin && !typing && HandleTreeKey(key, mods)) { }
        else if (ctrl && key is Key.C or Key.X or Key.V && HandleFileClipboardKey(key)) { }
        else if (inList && ((key == Key.Delete && (none || shift)) || (ctrl && key == Key.D))) _ = _vm.DeleteSelectedAsync(permanently: shift);
        else if (inList && ctrl && key == Key.Enter) _vm.OpenSelectedFoldersInNewTabs();
        else if (ctrlShift && key == Key.N) _vm.NewFolder();
        // Windows and tabs
        else if (ctrl && key == Key.N) _vm.OpenNewWindow();
        else if (ctrl && key == Key.T) _vm.NewTab(_vm.ActiveTab.FullPath);
        else if (ctrl && key == Key.W) _vm.CloseTab(_vm.ActiveTab);
        else if (ctrl && key == Key.Tab) _vm.CycleTab(1);
        else if (ctrlShift && key == Key.Tab) _vm.CycleTab(-1);
        else if (ctrlShift && key == Key.PageUp) _vm.ShiftTab(_vm.ActiveTab, -1);
        else if (ctrlShift && key == Key.PageDown) _vm.ShiftTab(_vm.ActiveTab, 1);
        // Panes
        else if (alt && key == Key.P) _vm.ToggleInfoTab(MainViewModel.PreviewTab);
        else if (altShift && key == Key.P) _vm.ToggleInfoTab(MainViewModel.PropertiesTab);
        else if (ctrlShift && key == Key.P) _vm.Navigate(Locations.ThisPc);
        else if (ctrlShift && key == Key.H) _vm.ShowNoteMarks = !_vm.ShowNoteMarks;
        else if (ctrl && key == Key.Z && !typing) _ = _vm.UndoLastAsync();
        else if (ctrlShift && key == Key.D) _vm.IsDualVisible = !_vm.IsDualVisible;
        else if (ctrlShift && key == Key.K) _vm.IsCompareOn = !_vm.IsCompareOn;
        else if (ctrlShift && key == Key.E)                                          // expand tree to current folder
        {
            _vm.Tree.Sync(_vm.ActiveTab.FullPath);
            FolderTree.Focus();
        }
        else if (none && key == Key.F1) _vm.ShortcutHelpCommand.Execute(null);
        // ── FileStar's own ──
        else if (ctrl && key == Key.H) _vm.ShowHidden = !_vm.ShowHidden;
        else if (ctrl && key == Key.B) _vm.ToggleFavorite();
        else if (ctrl && key == Key.M) _vm.EditNote();
        else if (ctrlShift && key == Key.M) _ = _vm.RunAiSummaryAsync();
        else if (none && key == Key.F9) _vm.IsInfoPaneVisible = !_vm.IsInfoPaneVisible;
        else if (ctrl && key == Key.S && _vm.Notes.IsEditing) _vm.Notes.SaveEdit();
        else if (none && key == Key.Escape && NoteBox.IsKeyboardFocusWithin)
        {
            _vm.Notes.ResolvePendingEdit();
            FileList.Focus();
        }
        else if (ctrl && key is >= Key.D1 and <= Key.D9 && Keyboard.FocusedElement is not TextBox) _vm.OpenFavorite(key - Key.D1);
        else return;
        e.Handled = true;
        _altShortcutRan |= mods.HasFlag(ModifierKeys.Alt);
    }

    /// <summary>
    /// Swallows the Alt release that ends an Alt shortcut (Alt+D, Alt+←, …). When Alt comes up before the other key,
    /// WPF enters menu mode, and the menu bar takes the keyboard from where the shortcut put it: after Alt+D the
    /// address bar still looked selected but Ctrl+C copied nothing. A plain Alt tap still opens the menu bar.
    /// </summary>
    void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is not (Key.LeftAlt or Key.RightAlt) || !_altShortcutRan)
            return;
        _altShortcutRan = false;
        e.Handled = true;
    }

    /// <summary>Ctrl+C/X/V act on files unless the user is typing in a text box (there they copy text).</summary>
    bool HandleFileClipboardKey(Key key)
    {
        if (IsTypingInTextBox || !FileList.IsKeyboardFocusWithin)
            return false;
        switch (key)
        {
            case Key.C:
                _vm.ClipboardSelected(cut: false);
                return true;
            case Key.X:
                _vm.ClipboardSelected(cut: true);
                return true;
            case Key.V:
                _ = _vm.PasteIntoCurrentFolderAsync();
                return true;
            default:
                return false;
        }
    }

    bool HandleTreeKey(Key key, ModifierKeys mods)
    {
        bool none = mods == ModifierKeys.None, ctrl = mods == ModifierKeys.Control, shift = mods == ModifierKeys.Shift;
        if (ctrl && key == Key.C) _vm.TreeClipboard(cut: false);
        else if (ctrl && key == Key.X) _vm.TreeClipboard(cut: true);
        else if (ctrl && key == Key.V) _ = _vm.TreePasteAsync();
        else if ((key == Key.Delete && (none || shift)) || (ctrl && key == Key.D)) _ = _vm.TreeDeleteAsync(permanently: shift);
        else if (none && key == Key.F2) _vm.BeginTreeRename();
        else
            return false;
        return true;
    }

    /// <summary>F6 / Shift+F6: address bar → folder tree → file list → info pane → …, like Explorer.</summary>
    void CyclePaneFocus(bool forward)
    {
        var panes = new List<FrameworkElement> { AddressBox, FolderTree, FileList };
        if (NotePane.Visibility == Visibility.Visible)
            panes.Add(InfoTabs);
        int current = panes.FindIndex(p => p.IsKeyboardFocusWithin);
        var next = panes[((current < 0 ? (forward ? -1 : 0) : current) + (forward ? 1 : panes.Count - 1)) % panes.Count];
        if (next == FileList)
            MoveFocus(ViewModels.FocusTarget.FileList);
        else if (next == FolderTree && _vm.Tree.PathChain.Count > 0)
        {
            FolderTree.Focus();
            BringTreeChainIntoView(_vm.Tree.PathChain);
        }
        else
            next.Focus();
    }

    void Window_MouseUp(object sender, MouseButtonEventArgs e)
    {
        // Mouse side buttons
        if (e.ChangedButton == MouseButton.XButton1) _vm.GoBack();
        else if (e.ChangedButton == MouseButton.XButton2) _vm.GoForward();
    }

    // ───────────── Address bar, search box, memo box ─────────────

    void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            _vm.ResetAddress();
        else if (e.Key == Key.Enter)
            _vm.CommitAddress();
    }

    void AddressBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => AddressBox.SelectAll();

    /// <summary>
    /// A click on a path button goes there. Anywhere else in the bar, the first click turns it into the address as
    /// text, all of it selected; letting the click through would move the caret to the click point and undo the
    /// selection. Later clicks place the caret normally.
    /// </summary>
    void AddressFrame_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (AddressBox.IsKeyboardFocusWithin || IsInCrumbButton(e.OriginalSource as DependencyObject))
            return;
        AddressBox.Focus();
        e.Handled = true;
    }

    bool IsInCrumbButton(DependencyObject? element)
    {
        for (; element != null && element != AddressFrame;
             element = element is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
        {
            if (element is Button)
                return true;
        }
        return false;
    }

    /// <summary>
    /// A click anywhere outside the address bar ends editing it, as in Explorer, also on spots that don't take the
    /// focus themselves (the list's empty space, the toolbar). The keyboard goes to the list being used, so the click
    /// doesn't change which list that is; whatever was clicked can still take the focus after this.
    /// </summary>
    void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!AddressBox.IsKeyboardFocused || AddressFrame.IsMouseOver)
            return;
        MoveFocus(ViewModels.FocusTarget.ActiveList);
    }

    // Left without Enter (a click in the list, Tab): show where the list is, not the half-typed address.
    void AddressBox_LostFocus(object sender, RoutedEventArgs e) => _vm.RestoreAddress();

    // A long path shows its end (the folder being shown), as Explorer's does; the start scrolls out on the left.
    void CrumbScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentWidthChange != 0 || e.ViewportWidthChange != 0)
            CrumbScroller.ScrollToRightEnd();
    }

    void SearchQueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm.Search.Run();
            e.Handled = true;
        }
        else if (e.Key is Key.Down or Key.Escape)
        {
            FileList.Focus();
            e.Handled = true;
        }
    }

    void SearchPanel_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyListOffsets();

    void NoteBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.Notes.IsEditing)
            _vm.Notes.BeginEdit();
    }

    void TagInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        _vm.Notes.AddTypedTags();
        e.Handled = true;
    }

    // Suggest tags used elsewhere that this item doesn't have yet.
    void TagInput_DropDownOpened(object sender, EventArgs e) => TagInput.ItemsSource = _vm.Notes.TagSuggestions();

    void TagInput_DropDownClosed(object sender, EventArgs e)
    {
        if (TagInput.SelectedItem is string tag)
            _vm.Notes.AddTags(tag);
        TagInput.SelectedItem = null;
        _vm.Notes.TagInput = "";
    }

    // ───────────── Info pane ─────────────

    void InfoTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != InfoTabs)
            return;
        _vm.UpdateProperties();
        // Release the previewed file (and any preview handler process) as soon as the tab is left.
        if (_vm.IsPreviewTabVisible)
            UpdatePreviewPane(force: true);
        else
            ClearPreview();
    }

    void PropsChooser_Click(object sender, RoutedEventArgs e)
    {
        var properties = _vm.Properties;
        var menu = new ContextMenu { PlacementTarget = PropsChooserButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, FontFamily = FontFamily, FontSize = FontSize };
        menu.Items.Add(new MenuItem { Header = "표시할 속성", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (var (label, visible) in properties.ChooserItems())
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = visible, StaysOpenOnClick = true };
            item.Checked += (_, _) => properties.SetVisible(label, true);
            item.Unchecked += (_, _) => properties.SetVisible(label, false);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuBuilder.Create(MenuItemViewModel.Action("모두 표시", properties.ShowAll, properties.AnyHidden)));
        menu.Items.Add(MenuBuilder.Create(MenuItemViewModel.Action($"이름 칸 폭 기본값 ({PropertiesViewModel.DefaultLabelWidth:0})", properties.ResetLabelWidth)));
        menu.IsOpen = true;
    }

    void PropsSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        _vm.Properties.CommitLabelWidth();

    // ───────────── Menus and buttons that open a menu of their own ─────────────

    void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.FavoriteButtonClicked() is { } choices)
            MenuBuilder.ShowBelow(FavoriteButton, choices, FontFamily, FontSize);   // groups exist: let the user pick where to put it
    }

    void RecentMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem menu && (menu == RecentFoldersMenu || menu == RecentFilesMenu))
            MenuBuilder.Fill(menu.Items, _vm.RecentMenu(folders: menu == RecentFoldersMenu));
    }

    /// <summary>내 PC, 바탕 화면, 문서 … in the 이동 menu show the same icons Windows uses for them.</summary>
    void SetGoMenuIcons()
    {
        foreach (var item in GoMenu.Items.OfType<MenuItem>())
        {
            if (ThisPcItems.SpecialFolder(item.Tag as string) is not string path)
                continue;
            var icon = Locations.IsThisPc(path) ? ShellInfo.ThisPcIcon
                : Directory.Exists(path) ? ShellInfo.GetIcon(path, true, exact: true) : null;
            if (icon != null)
                item.Icon = new Image { Source = icon, Width = 16, Height = 16 };
        }
    }

    void MainPaneHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => FileList.Focus();

    void Exit_Click(object sender, RoutedEventArgs e) => Close();

    // On release, not press (a MouseBinding acts on press): moving off before letting go still cancels.
    void Tab_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && sender is FrameworkElement { DataContext: BrowserTab tab })
            _vm.CloseTabCommand.Execute(tab);
    }

    // ───────────── Dragging a tab to another place in the strip ─────────────

    /// <summary>Marks a drag as a tab of this window. The tab itself stays in <see cref="_draggedTab"/>: nothing is read out of drag data, which another program could have put there.</summary>
    const string TabDragFormat = "FileStar.Tab";

    BrowserTab? _pressedTab, _draggedTab;
    Point _tabPressPoint;

    // Tunnels to the strip before the tab: a press anywhere in the strip forgets an earlier one that never saw its release
    // (a double-click opens the alias prompt, which takes the mouse-up).
    void TabStrip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _pressedTab = null;

    void Tab_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Not from the pin and close buttons: a press there is a click on them.
        if ((e.OriginalSource as DependencyObject).FindAncestor<Button>() != null)
            return;
        _pressedTab = (sender as FrameworkElement)?.DataContext as BrowserTab;
        _tabPressPoint = e.GetPosition(this);
    }

    void Tab_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _pressedTab = null;

    void Tab_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pressedTab is not BrowserTab tab)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _pressedTab = null;
            return;
        }
        var delta = e.GetPosition(this) - _tabPressPoint;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        // The tab that was pressed, even if a quick move already left it for its neighbour.
        _pressedTab = null;
        _draggedTab = tab;
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(TabDragFormat, ""), DragDropEffects.Move);
        }
        finally
        {
            _draggedTab = null;
        }
    }

    /// <summary>The tab being dragged, if the drag is one this window started.</summary>
    BrowserTab? DraggedTab(DragEventArgs e) =>
        e.Data.GetDataPresent(TabDragFormat) && _draggedTab is { } tab && _vm.Tabs.Contains(tab) ? tab : null;

    // Files and anything else can't be dropped on the strip.
    void TabStrip_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DraggedTab(e) == null ? DragDropEffects.None : DragDropEffects.Move;
        e.Handled = true;
    }

    // On a tab: takes that tab's place. Between or above tabs: the nearest one's. After the last: goes last.
    void TabStrip_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DraggedTab(e) is not BrowserTab dragged)
            return;
        int index = sender is FrameworkElement { DataContext: BrowserTab target } ? _vm.Tabs.IndexOf(target) : TabIndexAt(e.GetPosition(TabStrip).X);
        _vm.MoveTab(dragged, index);
    }

    /// <summary>The tab at or right after <paramref name="x"/> (in the strip's coordinates); the last one beyond them all.</summary>
    int TabIndexAt(double x)
    {
        for (int i = 0; i < _vm.Tabs.Count; i++)
        {
            if (TabStrip.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container &&
                x < container.TranslatePoint(new Point(container.ActualWidth, 0), TabStrip).X)
                return i;
        }
        return _vm.Tabs.Count - 1;
    }

    void TagChip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string tag })
            _vm.Notes.OpenTagCommand.Execute(tag);
    }

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        _saveTimer.Stop();
        _periodicSave.Stop();
        PreviewHandlerHost.Unload();
        _vm.OnClosing();
    }
}
