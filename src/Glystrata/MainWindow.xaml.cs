using Microsoft.Win32;
using System.Windows.Interop;
using System.Windows.Shell;
using Glystrata.Controls;
using Glystrata.Input;
using Glystrata.Preview;
using Glystrata.Syntax;
using Glystrata.Views;
using Rectangle = System.Windows.Shapes.Rectangle;
using WpfDataObject = System.Windows.IDataObject;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;

namespace Glystrata;

public partial class MainWindow : Window
{
    private readonly DocumentManager _documents = new();
    private readonly GroupManager _groups = new();
    private readonly JsonStateStore _stateStore = new();
    private readonly ISnapshotService _snapshots = new SnapshotService();
    private readonly IMarkdownPreviewService _markdown = new MarkdownPreviewService();
    private readonly TextDiffService _diff = new();
    private readonly FileCodec _codec = new();
    private readonly LocalizationService _localization = new();
    private readonly ThemeService _theme = new();
    private readonly SyntaxHighlightingService _syntax = new();
    private readonly ShortcutService _shortcuts = new();
    private readonly RecentFilesService _recent = new();
    private readonly WpfMarkdownRenderer _renderer = new();
    private readonly PreviewWindowManager _previewWindows;
    private readonly string[] _startupPaths;
    private readonly HashSet<Guid> _attachedDocuments = new();
    private readonly Dictionary<Guid, DispatcherTimer> _autoSaveTimers = new();
    private readonly Dictionary<Guid, DispatcherTimer> _externalCheckTimers = new();
    private readonly Dictionary<Guid, FileSystemWatcher> _watchers = new();
    // The version of each file written by another program that the user was last asked about, so the
    // periodic check does not ask about the same version over and over.
    private readonly Dictionary<Guid, FileFingerprint> _promptedExternalFingerprints = new();
    // Documents whose external change is still undecided: auto-save is paused until the user answers.
    private readonly HashSet<Guid> _pendingExternalChanges = new();
    private readonly HashSet<Guid> _externalPromptsOpen = new();
    private readonly HashSet<Guid> _saveErrorsShown = new();
    private readonly HashSet<Guid> _missingFiles = new();
    private readonly Dictionary<Guid, DateTime> _lastChangedUtc = new();

    private readonly Dictionary<AppCommandId, Action> _commandActions;

    private AppSettings _settings = new();
    private PaneLayoutNode _layoutRoot;
    private Guid _activePaneId;
    private Guid? _activeViewId;
    private Guid? _selectedGroupId;
    private bool _loaded;
    private bool _isClosing;
    private bool _isApplyingSettings;
    private bool _suppressGroupSelection;
    private double _editorZoom = 1.0;

    private CustomTitleBar _titleBar = null!;
    private Grid _paneHost = null!;
    private TreeView _groupTree = null!;
    private Button _allTabsFilter = null!;
    private TextBlock _sidebarTitle = null!;
    private TextBlock _statusText = null!;
    private TextBlock _documentInfoText = null!;
    private TextBlock _positionText = null!;
    private TextBlock _characterCountText = null!;
    private Slider _zoomSlider = null!;
    private TextBlock _zoomPercentText = null!;
    private readonly Dictionary<Guid, TreeViewItem> _groupNodes = new();
    private readonly Dictionary<Guid, EditorPaneControl> _paneControls = new();
    // Keyed by pane id. A view whose PaneId is one of these lives in that window instead of the main layout.
    private readonly Dictionary<Guid, FloatingEditorWindow> _floatingWindows = new();

    public MainWindow(IEnumerable<string>? startupPaths = null)
    {
        _startupPaths = startupPaths?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim())
            .ToArray() ?? Array.Empty<string>();
        InitializeComponent();
        _titleBar = CustomTitleBar.Attach(this, _localization);
        AllowDrop = true;
        PreviewDragOver += Window_PreviewDragOver;
        PreviewDrop += Window_PreviewDrop;
        Activated += (_, _) => FollowMainWindow();
        _layoutRoot = new PaneLayoutNode.EditorPane(Guid.NewGuid());
        _activePaneId = _layoutRoot.Id;
        _previewWindows = new PreviewWindowManager(_markdown, _renderer, _localization, () => _settings);
        _previewWindows.StateChanged += (_, view) => RefreshPanePreviewState(view);
        _localization.LanguageChanged += Localization_LanguageChanged;
        _theme.ThemeChanged += Theme_ThemeChanged;

        _settings = _stateStore.LoadSettingsForStartup();
        _snapshots.HideSidecarFiles = _settings.HideSnapshotFiles;
        _localization.Apply(_settings.Language);
        _theme.Apply(_settings.Theme);

        _commandActions = CreateCommandActions();
        BuildShell();
    }

    /// <summary>
    /// What each command in <see cref="AppCommands"/> actually does. The menu and the keyboard both go
    /// through here, so a command can never end up wired to one and not the other.
    /// </summary>
    private Dictionary<AppCommandId, Action> CreateCommandActions() => new()
    {
        [AppCommandId.FileNew] = NewUntitled,
        [AppCommandId.FileOpen] = OpenFiles,
        [AppCommandId.FileSave] = () => _ = SaveActiveAsync(),
        [AppCommandId.FileSaveAs] = () => _ = SaveActiveAsAsync(),
        [AppCommandId.FileSnapshotHistory] = () => OpenSnapshotHistory(),
        [AppCommandId.FileCreateSnapshot] = () => CreateSnapshotNow(),
        [AppCommandId.FileExit] = Close,
        [AppCommandId.SettingsOpen] = OpenSettings,
        [AppCommandId.EditUndo] = Undo,
        [AppCommandId.EditRedo] = Redo,
        [AppCommandId.EditFindReplace] = () => OpenFindReplace(focusReplace: false),
        [AppCommandId.EditReplace] = () => OpenFindReplace(focusReplace: true),
        [AppCommandId.ViewSplitHorizontal] = () => SplitActivePane(SplitOrientation.Horizontal),
        [AppCommandId.ViewSplitVertical] = () => SplitActivePane(SplitOrientation.Vertical),
        [AppCommandId.ViewClosePane] = CloseActivePane,
        [AppCommandId.ViewResetLayout] = CollapseToSinglePane,
        [AppCommandId.ViewNewView] = OpenNewView,
        [AppCommandId.ViewToggleReader] = ToggleActiveReader,
        [AppCommandId.ViewCloseTab] = CloseActiveView,
        [AppCommandId.GroupNew] = NewGroup,
        [AppCommandId.GroupOpenFile] = () => OpenFilesIntoGroup(),
        [AppCommandId.HelpMarkdownGuide] = ShowMarkdownGuide,
        [AppCommandId.HelpAbout] = ShowAbout
    };

    private void ToggleActiveReader()
    {
        if (ActiveView is { } view)
        {
            Pane_PreviewRequested(this, view);
        }
    }

    private void CloseActiveView()
    {
        if (ActiveView is { } view)
        {
            CloseView(view);
        }
    }

    /// <summary>The view commands act on: the selected tab of whichever window — main or floating — the
    /// user is working in. <see cref="_activePaneId"/> on the other hand always names a pane of the main
    /// layout, because that is where new tabs go.</summary>
    private DocumentViewState? ActiveView => _activeViewId is { } id ? _documents.FindView(id) : null;

    private ICSharpCode.AvalonEdit.TextEditor? ActiveEditor
    {
        get
        {
            if (_activeViewId is not { } viewId)
            {
                return null;
            }
            return AllPanes.Select(pane => pane.GetEditor(viewId)).FirstOrDefault(editor => editor is not null);
        }
    }

    /// <summary>The panes of the main layout followed by those of the floating windows.</summary>
    private IEnumerable<EditorPaneControl> AllPanes =>
        _paneControls.Values.Concat(_floatingWindows.Values.Select(window => window.Pane).OfType<EditorPaneControl>());

    private bool IsInMainLayout(DocumentViewState view) => PaneLayoutOperations.ContainsPane(_layoutRoot, view.PaneId);

    private IEnumerable<DocumentViewState> MainLayoutViews => _documents.Views.Where(IsInMainLayout);

    /// <summary>The view the main window's status bar describes: the active one when it is in the main
    /// window, otherwise the tab the main window has selected.</summary>
    private DocumentViewState? MainActiveView =>
        ActiveView is { } active && IsInMainLayout(active)
            ? active
            : _paneControls.GetValueOrDefault(_activePaneId)?.SelectedView;

    /// <summary>The window dialogs should belong to: the floating window the user is in, if any. A
    /// dialog owned by a minimized main window would be hidden along with it.</summary>
    private Window DialogOwner => _floatingWindows.Values.FirstOrDefault(window => window.IsActive) ?? (Window)this;

    /// <summary>The window showing <paramref name="document"/>, preferring the main window. For prompts
    /// that come from a timer or file watcher rather than from something the user just did.</summary>
    private Window OwnerFor(DocumentSession document)
    {
        if (MainLayoutViews.Any(view => ReferenceEquals(view.Document, document)))
        {
            return this;
        }
        var floating = _documents.Views
            .Where(view => ReferenceEquals(view.Document, document))
            .Select(view => _floatingWindows.GetValueOrDefault(view.PaneId))
            .FirstOrDefault(window => window is not null);
        return (Window?)floating ?? this;
    }

    private Window OwnerFor(DocumentViewState view) =>
        _floatingWindows.TryGetValue(view.PaneId, out var window) ? window : this;

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _ = LoadWorkspaceAsync();
    }

    private void Window_PreviewDragOver(object sender, WpfDragEventArgs e)
    {
        // Only claim drags that actually carry external files. Anything else - tab/group reordering,
        // AvalonEdit's own text-move drag, etc. - must tunnel/bubble past the window untouched, or its
        // real DragOver/Drop handler further down the tree never runs: a Preview handler that sets
        // Handled=true here suppresses both the rest of the tunnel and the corresponding bubbling event
        // for every handler that didn't opt into handledEventsToo.
        if (!e.Data.GetDataPresent(WpfDataFormats.FileDrop, true))
        {
            return;
        }

        e.Effects = GetDroppedFiles(e.Data).Length > 0
            ? WpfDragDropEffects.Copy
            : WpfDragDropEffects.None;
        e.Handled = true;
    }

    private void Window_PreviewDrop(object sender, WpfDragEventArgs e)
    {
        if (!e.Data.GetDataPresent(WpfDataFormats.FileDrop, true))
        {
            return;
        }

        var paths = GetDroppedFiles(e.Data);
        if (paths.Length == 0)
        {
            e.Effects = WpfDragDropEffects.None;
            e.Handled = true;
            return;
        }

        var group = ResolveCurrentGroup();
        var opened = 0;
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            _groups.AddPath(group.Id, path, GroupItemKind.File);
            OpenPath(path, group.Id, selectGroup: false);
            opened++;
        }

        if (opened > 0)
        {
            RebuildGroupsTree();
            ScheduleSessionSave();
        }

        e.Effects = opened > 0 ? WpfDragDropEffects.Copy : WpfDragDropEffects.None;
        e.Handled = true;
    }

    private void OpenStartupFiles()
    {
        if (_startupPaths.Length == 0)
        {
            return;
        }

        OpenExternalPaths(_startupPaths);
    }

    /// <summary>Restores and focuses this window after a second instance handed over to it. A plain
    /// double-click on the exe carries no paths, so without this the second process would forward
    /// nothing, exit, and leave this window buried — indistinguishable from the app failing to start.</summary>
    public void BringToFront()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            // No HWND yet (still starting up); the best we can do is ask WPF.
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
            return;
        }

        // Activate() is not enough on its own: Windows refuses a foreground change requested by a
        // background process and flashes the taskbar button instead. By the time we get here the
        // second instance has either raised us already or handed us its rights, so ask natively —
        // that path also un-minimizes back to maximized when that is where the window came from.
        WindowActivation.RestoreAndRaise(handle);
        Activate();
    }

    /// <summary>Opens files handed to a second app instance (e.g. via file-type association) in this,
    /// the already-running window, instead of letting that second instance spawn its own.</summary>
    public void OpenExternalPaths(IEnumerable<string> paths)
    {
        var validPaths = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists)
            .ToArray();
        if (validPaths.Length == 0)
        {
            return;
        }

        BringToFront();

        // A snapshot file is not something to edit: opening one means "show this document's history".
        var snapshotFiles = validPaths.Where(path => SnapshotSidecarStore.GetSourcePathForSidecar(path) is not null).ToArray();
        var documentPaths = validPaths.Except(snapshotFiles, StringComparer.OrdinalIgnoreCase).ToArray();
        if (documentPaths.Length > 0)
        {
            var group = ResolveCurrentGroup();
            foreach (var path in documentPaths)
            {
                _groups.AddPath(group.Id, path, GroupItemKind.File);
                OpenPath(path, group.Id, selectGroup: false);
            }

            RebuildGroupsTree();
            ScheduleSessionSave();
        }

        foreach (var path in snapshotFiles)
        {
            OpenSnapshotFile(path);
        }
    }

    /// <summary>Opens the document a snapshot file belongs to — or switches to it if it is already open —
    /// and shows its snapshot history.</summary>
    private void OpenSnapshotFile(string snapshotPath)
    {
        if (SnapshotSidecarStore.GetSourcePathForSidecar(snapshotPath) is not { } source)
        {
            return;
        }

        if (!File.Exists(source))
        {
            // Exported settings share the extension, and are the likelier file to be double-clicked alone.
            var message = IsExportedSettingsFile(snapshotPath)
                ? _localization.Get("snapshot.open.isSettings")
                : string.Format(CultureInfo.CurrentCulture, _localization.Get("snapshot.open.noDocument"), Path.GetFileName(source));
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("snapshot.title"), message);
            return;
        }

        var key = DocumentManager.CanonicalizePath(source);
        DocumentViewState? FindOpenView() =>
            _documents.Views.FirstOrDefault(view => string.Equals(view.Document.DocumentKey, key, StringComparison.OrdinalIgnoreCase));

        if (FindOpenView() is { } existing)
        {
            if (IsInMainLayout(existing) && !IsViewVisible(existing))
            {
                _selectedGroupId = null;
                RebuildGroupsTree();
            }
            OpenPath(source, existing.SourceGroupId, selectGroup: false);
        }
        else
        {
            var group = ResolveCurrentGroup();
            _groups.AddPath(group.Id, source, GroupItemKind.File);
            OpenPath(source, group.Id, selectGroup: false);
            RebuildGroupsTree();
            ScheduleSessionSave();
        }

        if (FindOpenView() is { } view)
        {
            OpenSnapshotHistory(view);
        }
    }

    private static bool IsExportedSettingsFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var json = System.Text.Json.JsonDocument.Parse(stream, new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("kind", out var kind) &&
                   kind.ValueKind == System.Text.Json.JsonValueKind.String &&
                   kind.GetString() == SettingsWindow.SettingsFileKind;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private Group ResolveCurrentGroup()
    {
        if (GetSelectedGroup() is { } selected)
        {
            return selected;
        }

        if (ActiveView?.SourceGroupId is { } sourceGroupId && _groups.Find(sourceGroupId) is { } activeGroup)
        {
            return activeGroup;
        }

        return EnsureDefaultGroup();
    }

    private static string[] GetDroppedFiles(WpfDataObject data)
    {
        if (!data.GetDataPresent(WpfDataFormats.FileDrop, true))
        {
            return Array.Empty<string>();
        }

        return (data.GetData(WpfDataFormats.FileDrop, true) as string[] ?? Array.Empty<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        FollowMainWindow();
        RunShortcut(e);
    }

    /// <summary>Makes the main window's selected tab the active view again once the user is back in
    /// the main window, so its menus and shortcuts stop acting on a floating window's document.</summary>
    private void FollowMainWindow()
    {
        if (ActiveView is { } active && IsInMainLayout(active))
        {
            return;
        }

        var selected = _paneControls.GetValueOrDefault(_activePaneId)?.SelectedView ?? MainLayoutViews.FirstOrDefault(IsViewVisible);
        if (selected?.ViewId == _activeViewId)
        {
            return;
        }

        _activeViewId = selected?.ViewId;
        if (selected is not null)
        {
            _activePaneId = selected.PaneId;
        }
        UpdateStatus();
    }

    private void RunShortcut(KeyEventArgs e)
    {
        // Mid-composition IME keys must reach the editor untouched: a 繁中 user typing 注音 sends
        // plain letters that would otherwise look exactly like the start of a shortcut.
        if (e.Key == Key.ImeProcessed)
        {
            return;
        }

        // Nothing in the command table is a bare keystroke, so bail before we can ever swallow one.
        if (Keyboard.Modifiers == ModifierKeys.None)
        {
            return;
        }

        if (_shortcuts.Resolve(e) is not { } id || !_commandActions.TryGetValue(id, out var action))
        {
            return;
        }

        action();
        e.Handled = true;
    }

    private async Task LoadWorkspaceAsync()
    {
        var groupsState = await _stateStore.LoadGroupsAsync();
        groupsState.ApplyTo(_groups);
        if (_groups.Groups.Count == 0)
        {
            _groups.CreateGroup(_localization.Get("sidebar.groups"));
        }

        _recent.LoadFrom(await _stateStore.LoadRecentFilesAsync());

        var session = await _stateStore.LoadSessionAsync();
        var restoredLayout = BuildLayoutFromState(session);
        if (restoredLayout is not null)
        {
            _layoutRoot = restoredLayout;
        }
        _activePaneId = PaneLayoutOperations.GetFirstPaneId(_layoutRoot);
        BuildShell();
        var floatingWindows = RestoreViews(session);
        PruneEmptyPanes();
        RebuildPaneLayout();
        foreach (var (window, paneId) in floatingWindows)
        {
            RestoreFloatingWindow(window, paneId);
        }
        if (_floatingWindows.Count > 0)
        {
            Activate();
        }
        StartTimers();
        UpdateStatus();
        OpenStartupFiles();
        SweepSnapshotVisibility(_settings.HideSnapshotFiles);
    }

    private void SweepSnapshotVisibility(bool hidden)
    {
        var paths = _groups.Groups
            .SelectMany(group => group.Items)
            .Where(item => item.Kind == GroupItemKind.File)
            .Select(item => item.Path)
            .Concat(_documents.Documents.Select(document => document.FilePath).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _ = Task.Run(() =>
        {
            foreach (var path in paths)
            {
                SnapshotSidecarStore.MigrateIfNeeded(path);
                SnapshotSidecarStore.ApplyVisibility(path, hidden);
            }
        });
    }

    private void BuildShell()
    {
        RootGrid.Children.Clear();
        _paneControls.Clear();

        var dock = new DockPanel();
        var menu = BuildMenu();
        DockPanel.SetDock(menu, Dock.Top);
        dock.Children.Add(menu);

        var toolbar = BuildToolbar();
        DockPanel.SetDock(toolbar, Dock.Top);
        dock.Children.Add(toolbar);

        // The rule above the status bar belongs to the status bar, not to the panes, so it runs the
        // full width of the window instead of stopping where the sidebar begins.
        var status = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = BuildStatusBar() };
        status.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        DockPanel.SetDock(status, Dock.Bottom);
        dock.Children.Add(status);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(258) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sidebar = BuildSidebar();
        Grid.SetColumn(sidebar, 0);
        body.Children.Add(sidebar);
        var sidebarSplitter = new GridSplitter
        {
            Width = 5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = (Brush)Application.Current.FindResource("BorderBrush"),
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext
        };
        Grid.SetColumn(sidebarSplitter, 1);
        body.Children.Add(sidebarSplitter);

        _paneHost = new Grid { Background = (Brush)Application.Current.FindResource("WindowBackgroundBrush") };
        Grid.SetColumn(_paneHost, 2);
        body.Children.Add(_paneHost);
        dock.Children.Add(body);
        RootGrid.Children.Add(dock);

        RebuildGroupsTree();
        RebuildPaneLayout();
        RebuildFloatingPanes();
        UpdateStatus();
    }

    private Border BuildMenu()
    {
        var menu = new Menu
        {
            Background = (Brush)Application.Current.FindResource("MenuBackgroundBrush"),
            Foreground = (Brush)Application.Current.FindResource("MenuForegroundBrush"),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };

        var file = CreateTopLevelMenuItem("menu.file");
        file.Items.Add(CreateMenuItem(AppCommandId.FileNew));
        file.Items.Add(CreateMenuItem(AppCommandId.FileOpen));
        file.Items.Add(CreateRecentFilesMenu());
        file.Items.Add(CreateMenuItem(AppCommandId.FileSave));
        file.Items.Add(CreateMenuItem(AppCommandId.FileSaveAs));
        file.Items.Add(CreateMenuItem(AppCommandId.FileSnapshotHistory));
        file.Items.Add(CreateMenuItem(AppCommandId.FileCreateSnapshot));
        file.Items.Add(CreateMenuItem(AppCommandId.FileExit));
        file.Items.Add(CreateMenuItem(AppCommandId.SettingsOpen));
        menu.Items.Add(file);

        var edit = CreateTopLevelMenuItem("menu.edit");
        edit.Items.Add(CreateMenuItem(AppCommandId.EditUndo));
        edit.Items.Add(CreateMenuItem(AppCommandId.EditRedo));
        edit.Items.Add(CreateMenuItem(AppCommandId.EditFindReplace));
        menu.Items.Add(edit);

        var view = CreateTopLevelMenuItem("menu.view");
        view.Items.Add(CreateMenuItem(AppCommandId.ViewSplitHorizontal));
        view.Items.Add(CreateMenuItem(AppCommandId.ViewSplitVertical));
        view.Items.Add(CreateMenuItem(AppCommandId.ViewClosePane));
        view.Items.Add(CreateMenuItem(AppCommandId.ViewResetLayout));
        view.Items.Add(CreateMenuItem(AppCommandId.ViewNewView));
        menu.Items.Add(view);

        var groups = CreateTopLevelMenuItem("menu.group");
        groups.Items.Add(CreateMenuItem(AppCommandId.GroupNew));
        groups.Items.Add(CreateMenuItem(AppCommandId.GroupOpenFile));
        menu.Items.Add(groups);

        var help = CreateTopLevelMenuItem("menu.help");
        help.Items.Add(CreateMenuItem(AppCommandId.HelpMarkdownGuide));
        help.Items.Add(CreateMenuItem(AppCommandId.HelpAbout));
        menu.Items.Add(help);

        var host = new Grid
        {
            Height = 32,
            Background = (Brush)Application.Current.FindResource("MenuBackgroundBrush")
        };
        host.Children.Add(menu);
        // Full-width rules between the title bar, the menu bar and the toolbar.
        var border = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 1),
            Child = host
        };
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return border;
    }

    private MenuItem CreateTopLevelMenuItem(string resourceKey) => new()
    {
        Header = _localization.Get(resourceKey),
        Height = 32,
        MinWidth = 0,
        Padding = new Thickness(10, 0, 10, 0),
        Margin = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Left,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center
    };

    private DockPanel BuildToolbar()
    {
        var toolbar = new DockPanel
        {
            Background = (Brush)Application.Current.FindResource("SurfaceBrush"),
            LastChildFill = true,
            Height = 38
        };
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 3, 5, 3)
        };
        var newButton = CreateToolbarButton("＋", "toolbar.new", NewUntitled);
        newButton.FontSize = 24;
        left.Children.Add(newButton);
        left.Children.Add(CreateToolbarButton(CreateToolbarIcon("OpenFile"), "toolbar.open", OpenFiles));
        left.Children.Add(CreateToolbarButton(CreateToolbarIcon("SplitLeftRight"), "toolbar.splitHorizontal", () => SplitActivePane(SplitOrientation.Horizontal)));
        left.Children.Add(CreateToolbarButton(CreateToolbarIcon("SplitTopBottom"), "toolbar.splitVertical", () => SplitActivePane(SplitOrientation.Vertical)));
        left.Children.Add(CreateToolbarButton(CreateToolbarIcon("ClosePane"), "toolbar.closePane", CloseActivePane));
        left.Children.Add(CreateToolbarButton(CreateToolbarIcon("SinglePane"), "toolbar.resetLayout", CollapseToSinglePane));
        toolbar.Children.Add(left);

        return toolbar;
    }

    private StatusBar BuildStatusBar()
    {
        var status = new StatusBar
        {
            Background = (Brush)Application.Current.FindResource("SurfaceBrush"),
            Foreground = (Brush)Application.Current.FindResource("SecondaryTextBrush"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        _statusText = new TextBlock
        {
            Margin = new Thickness(8, 0, 20, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _documentInfoText = new TextBlock { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        _positionText = new TextBlock { Margin = new Thickness(8, 0, 8, 0) };
        _characterCountText = new TextBlock
        {
            Margin = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _characterCountText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");

        _zoomSlider = new Slider
        {
            Minimum = 50,
            Maximum = 200,
            TickFrequency = 10,
            IsSnapToTickEnabled = true,
            SmallChange = 10,
            LargeChange = 10,
            Width = 110,
            VerticalAlignment = VerticalAlignment.Center,
            Value = _editorZoom * 100,
            ToolTip = _localization.Get("status.zoom")
        };
        _zoomSlider.SetResourceReference(FrameworkElement.StyleProperty, "StatusBarSliderStyle");
        _zoomSlider.ValueChanged += (_, e) => SetEditorZoom(e.NewValue / 100.0);
        _zoomPercentText = new TextBlock
        {
            Text = $"{Math.Round(_editorZoom * 100)}%",
            Width = 44,
            TextAlignment = TextAlignment.Right,
            Margin = new Thickness(6, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = _localization.Get("status.zoom")
        };
        _zoomPercentText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        _zoomPercentText.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                SetEditorZoom(1.0);
            }
        };

        // The folder path fills whatever the right-hand group leaves, trimming with an ellipsis when narrow.
        var content = new DockPanel { LastChildFill = true };
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        right.Children.Add(_documentInfoText);
        right.Children.Add(new Separator());
        right.Children.Add(_characterCountText);
        right.Children.Add(new Separator());
        right.Children.Add(_positionText);
        right.Children.Add(new Separator());
        right.Children.Add(_zoomSlider);
        right.Children.Add(_zoomPercentText);
        DockPanel.SetDock(right, Dock.Right);
        content.Children.Add(right);
        content.Children.Add(_statusText);
        status.Items.Add(new StatusBarItem
        {
            Content = content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0)
        });
        return status;
    }

    private void SetEditorZoom(double zoom)
    {
        zoom = Math.Clamp(zoom, 0.5, 2.0);
        _editorZoom = zoom;
        if (_zoomSlider is not null)
        {
            _zoomSlider.Value = zoom * 100;
        }
        if (_zoomPercentText is not null)
        {
            _zoomPercentText.Text = $"{Math.Round(zoom * 100)}%";
        }
        foreach (var pane in AllPanes)
        {
            pane.SetZoom(zoom);
        }
    }

    private Border BuildSidebar()
    {
        var panel = new DockPanel();
        var header = new Grid { Margin = new Thickness(12, 10, 10, 8) };
        var headerBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Margin = new Thickness(0, 0, 0, 6),
            Child = header
        };
        headerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _sidebarTitle = new TextBlock
        {
            Text = _localization.Get("sidebar.groups"),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.FindResource("PrimaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_sidebarTitle, 0);
        header.Children.Add(_sidebarTitle);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(CreateSmallButton("＋", _localization.Get("group.new"), NewGroup));
        Grid.SetColumn(buttons, 1);
        header.Children.Add(buttons);
        DockPanel.SetDock(headerBorder, Dock.Top);
        panel.Children.Add(headerBorder);

        _allTabsFilter = new Button
        {
            Content = _localization.Get("sidebar.allDocuments"),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Height = 30,
            Margin = new Thickness(8, 0, 8, 6),
            Padding = new Thickness(10, 4, 10, 4),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = (Brush)Application.Current.FindResource("PrimaryTextBrush"),
            Focusable = false
        };
        _allTabsFilter.Click += (_, _) => SelectAllTabs();
        DockPanel.SetDock(_allTabsFilter, Dock.Top);
        panel.Children.Add(_allTabsFilter);

        _groupTree = new TreeView
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = (Brush)Application.Current.FindResource("PrimaryTextBrush")
        };
        _groupTree.SelectedItemChanged += GroupTree_SelectedItemChanged;
        panel.Children.Add(_groupTree);
        return new Border
        {
            Background = (Brush)Application.Current.FindResource("SidebarBrush"),
            BorderBrush = (Brush)Application.Current.FindResource("BorderBrush"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = panel
        };
    }

    /// <summary>
    /// A separator carrying the menu separator style explicitly. Left to itself, WPF re-styles menu
    /// separators through <see cref="MenuItem.SeparatorStyleKey"/> when the submenu is realised, which
    /// pulled in the Windows default look — inset and a different weight from every other line here.
    /// Setting the style locally settles it before that can happen.
    /// </summary>
    private static Separator CreateMenuSeparator() =>
        new() { Style = (Style)Application.Current.FindResource(MenuItem.SeparatorStyleKey) };

    private MenuItem CreateRecentFilesMenu()
    {
        var recent = new MenuItem { Header = _localization.Get("file.recent") };

        // Seeded with a placeholder because a childless MenuItem draws no submenu arrow and never
        // raises SubmenuOpened — there would be nothing to hover and nothing to rebuild from.
        recent.Items.Add(new MenuItem { Header = _localization.Get("file.recent.empty"), IsEnabled = false });
        recent.SubmenuOpened += (_, _) => RebuildRecentFilesMenu(recent);
        return recent;
    }

    private void RebuildRecentFilesMenu(MenuItem recent)
    {
        recent.Items.Clear();
        if (_recent.Files.Count == 0)
        {
            recent.Items.Add(new MenuItem { Header = _localization.Get("file.recent.empty"), IsEnabled = false });
            return;
        }

        foreach (var entry in _recent.Files)
        {
            var path = entry.Path;
            var item = new MenuItem
            {
                // Doubled so a file called "my_notes.md" shows its underscore instead of turning it
                // into an Alt mnemonic and losing the character.
                Header = Path.GetFileName(path).Replace("_", "__"),
                ToolTip = path,
                IsEnabled = File.Exists(path)
            };
            item.Click += (_, _) => OpenPath(path, GetSelectedGroup()?.Id);
            recent.Items.Add(item);
        }

        recent.Items.Add(CreateMenuSeparator());
        var clear = new MenuItem { Header = _localization.Get("file.recent.clear") };
        clear.Click += (_, _) =>
        {
            _recent.Clear();
            ScheduleSessionSave();
        };
        recent.Items.Add(clear);
    }

    private MenuItem CreateMenuItem(AppCommandId id)
    {
        var command = AppCommands.All.First(candidate => candidate.Id == id);
        var item = new MenuItem
        {
            Header = _localization.Get(command.LocalizationKey!),
            InputGestureText = _shortcuts.GetGestureText(id)
        };
        item.Click += (_, _) => _commandActions[id]();
        return item;
    }

    private static Rectangle CreateToolbarIcon(string name) =>
        IconFactory.Create($"Toolbar/{name}.png", 18, "PrimaryTextBrush");

    private Button CreateToolbarButton(object content, string tooltipKey, Action action)
    {
        var button = new Button
        {
            Content = content,
            ToolTip = _localization.Get(tooltipKey),
            FontSize = 16,
            Width = 34,
            Height = 30,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 2, 0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = (Brush)Application.Current.FindResource("PrimaryTextBrush")
        };
        button.Click += (_, _) => action();
        return button;
    }

    private Button CreateSmallButton(string content, string tooltip, Action action)
    {
        var button = new Button
        {
            Content = content,
            ToolTip = tooltip,
            FontSize = 14,
            Width = 25,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 0, 0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = (Brush)Application.Current.FindResource("SecondaryTextBrush")
        };
        button.Click += (_, _) => action();
        return button;
    }

    private void RebuildGroupsTree()
    {
        if (_groupTree is null)
        {
            return;
        }

        _suppressGroupSelection = true;
        try
        {
            _groupTree.Items.Clear();
            _groupNodes.Clear();

            TreeViewItem? selectedNode = null;
            if (_selectedGroupId is { } selectedGroupId && !_groups.Groups.Any(group => group.Id == selectedGroupId))
            {
                _selectedGroupId = null;
            }
            RefreshAllTabsFilter();

            foreach (var group in _groups.Groups)
            {
                var groupHeader = new StackPanel { Orientation = Orientation.Horizontal };
                var colorBar = new Border
                {
                    Width = 3,
                    Height = 15,
                    CornerRadius = new CornerRadius(1.5),
                    Margin = new Thickness(1, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = GroupColors.TryCreateBar(group.Color)
                };
                // Kept in the layout even with no colour so the group names stay aligned.
                colorBar.Visibility = colorBar.Background is null ? Visibility.Hidden : Visibility.Visible;
                groupHeader.Children.Add(colorBar);
                var groupLabel = new TextBlock
                {
                    Text = group.Name,
                    VerticalAlignment = VerticalAlignment.Center
                };
                groupLabel.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
                groupHeader.Children.Add(groupLabel);

                // Inset top rule: separates each group from the row above it (All tabs or the previous group).
                var groupNode = new TreeViewItem
                {
                    Header = groupHeader,
                    Tag = group,
                    IsExpanded = true,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)Application.Current.FindResource("PrimaryTextBrush"),
                    Margin = new Thickness(8, 0, 8, 0),
                    BorderThickness = new Thickness(0, 1, 0, 0)
                };
                groupNode.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "PrimaryTextBrush");
                groupNode.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "BorderBrush");
                groupNode.ContextMenu = CreateGroupContextMenu(group);
                AttachGroupDragDrop(groupNode, group);
                _groupNodes[group.Id] = groupNode;
                _groupTree.Items.Add(groupNode);
                if (_selectedGroupId == group.Id)
                {
                    selectedNode = groupNode;
                }
            }

            if (selectedNode is not null)
            {
                selectedNode.IsSelected = true;
            }
            RefreshGroupSelection();
        }
        finally
        {
            _suppressGroupSelection = false;
        }
    }

    private void SelectAllTabs()
    {
        _selectedGroupId = null;
        RebuildGroupsTree();
        RebuildPaneLayout();
        UpdateStatus();
    }

    private void RefreshAllTabsFilter()
    {
        if (_allTabsFilter is null)
        {
            return;
        }

        _allTabsFilter.Content = _localization.Get("sidebar.allDocuments");
        _allTabsFilter.Foreground = (Brush)Application.Current.FindResource("PrimaryTextBrush");
        _allTabsFilter.Background = _selectedGroupId is null
            ? (Brush)Application.Current.FindResource("TabActiveBrush")
            : Brushes.Transparent;
    }

    /// <summary>Paints the selected group's row with its own colour, tinted into the sidebar
    /// background. The TreeViewItem style leaves the selected background alone precisely so this can
    /// set a different colour per group.</summary>
    private void RefreshGroupSelection()
    {
        foreach (var (groupId, node) in _groupNodes)
        {
            if (groupId != _selectedGroupId)
            {
                node.Background = Brushes.Transparent;
                continue;
            }

            // A group with no colour of its own falls back to the same highlight "所有文件" uses.
            node.Background = GroupColors.TryCreateSelectionBackground(_groups.Find(groupId)?.Color, _settings.GroupSelectionTint)
                ?? (Brush)Application.Current.FindResource("TabActiveBrush");
        }
    }

    private const string GroupDragFormat = "GlystrataGroupId";

    private void AttachGroupDragDrop(TreeViewItem groupNode, Group group)
    {
        // Wired on the TreeViewItem itself, not just its header content, so the whole visible row is
        // draggable (the header's own StackPanel only covers its label's tight bounds, not the full row).
        Point? dragStart = null;
        groupNode.PreviewMouseLeftButtonDown += (_, e) => dragStart = e.GetPosition(null);
        groupNode.PreviewMouseMove += (_, e) =>
        {
            if (dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }
            var current = e.GetPosition(null);
            if (Math.Abs(current.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(current.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }
            dragStart = null;
            DropIndicator.RunDrag(groupNode, new DataObject(GroupDragFormat, group.Id.ToString()), WpfDragDropEffects.Move);
        };

        groupNode.AllowDrop = true;
        groupNode.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(GroupDragFormat) || e.Data.GetDataPresent(TabHeaderControl.TabDragFormat)
                ? WpfDragDropEffects.Move
                : WpfDragDropEffects.None;
            e.Handled = true;
            ShowGroupDropIndicator(groupNode, group, e);
        };
        groupNode.DragLeave += (_, _) => DropIndicator.HideSoon(groupNode);
        groupNode.Drop += (_, e) =>
        {
            DropIndicator.Hide();
            e.Handled = true;
            if (e.Data.GetData(TabHeaderControl.TabDragFormat) is string viewIdText && Guid.TryParse(viewIdText, out var viewId))
            {
                if (_documents.FindView(viewId) is { } droppedView && droppedView.SourceGroupId != group.Id)
                {
                    AssignViewToGroup(droppedView, group);
                }
                return;
            }

            if (e.Data.GetData(GroupDragFormat) is string groupIdText &&
                Guid.TryParse(groupIdText, out var draggedGroupId) &&
                draggedGroupId != group.Id &&
                _groups.Find(draggedGroupId) is { } draggedGroup)
            {
                _groups.MoveGroup(_groups.Groups.IndexOf(draggedGroup), _groups.Groups.IndexOf(group));
                RebuildGroupsTree();
                ScheduleSessionSave();
            }
        };
    }

    // A tab dropped on a group goes into it (outline); a group dropped on another group takes its place in
    // the list, so the bar sits on the side it will end up on (MoveGroup puts it at the target's index).
    private void ShowGroupDropIndicator(TreeViewItem groupNode, Group group, WpfDragEventArgs e)
    {
        if (e.Data.GetData(TabHeaderControl.TabDragFormat) is string viewIdText && Guid.TryParse(viewIdText, out var viewId))
        {
            if (_documents.FindView(viewId) is { } view && view.SourceGroupId != group.Id)
            {
                DropIndicator.Show(groupNode, DropEdge.Outline);
            }
            else
            {
                DropIndicator.Hide();
            }
            return;
        }

        if (e.Data.GetData(GroupDragFormat) is string groupIdText &&
            Guid.TryParse(groupIdText, out var draggedGroupId) &&
            draggedGroupId != group.Id &&
            _groups.Find(draggedGroupId) is { } draggedGroup)
        {
            DropIndicator.Show(groupNode, _groups.Groups.IndexOf(draggedGroup) < _groups.Groups.IndexOf(group) ? DropEdge.Bottom : DropEdge.Top);
            return;
        }

        DropIndicator.Hide();
    }

    private ContextMenu CreateGroupContextMenu(Group group)
    {
        var menu = new ContextMenu();
        var openFile = new MenuItem { Header = _localization.Get("group.openFile") };
        openFile.Click += (_, _) => OpenFilesIntoGroup(group);
        var rename = new MenuItem { Header = _localization.Get("group.rename") };
        rename.Click += (_, _) => RenameGroup(group);
        var delete = new MenuItem { Header = _localization.Get("group.delete") };
        delete.Click += (_, _) => DeleteGroup(group);
        menu.Items.Add(openFile);
        menu.Items.Add(CreateGroupColorMenu(group));
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        return menu;
    }

    private MenuItem CreateGroupColorMenu(Group group)
    {
        var colors = new MenuItem { Header = _localization.Get("group.color") };
        foreach (var color in _settings.GroupColors)
        {
            // The swatches have no names, so the value itself is the label — nothing to keep in sync.
            var item = new MenuItem
            {
                Header = color,
                Icon = new Border
                {
                    Width = 12,
                    Height = 12,
                    CornerRadius = new CornerRadius(2),
                    Background = GroupColors.TryCreateBar(color)
                },
                IsCheckable = true,
                IsChecked = string.Equals(group.Color, color, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => ApplyGroupColor(group, color);
            colors.Items.Add(item);
        }

        colors.Items.Add(CreateMenuSeparator());
        var none = new MenuItem
        {
            Header = _localization.Get("group.color.none"),
            IsCheckable = true,
            IsChecked = group.Color is null
        };
        none.Click += (_, _) => ApplyGroupColor(group, null);
        colors.Items.Add(none);

        var manage = new MenuItem { Header = _localization.Get("group.color.manage") };
        manage.Click += (_, _) => OpenSettings();
        colors.Items.Add(manage);
        return colors;
    }

    private void ApplyGroupColor(Group group, string? color)
    {
        if (!_groups.SetGroupColor(group.Id, color))
        {
            return;
        }

        RebuildGroupsTree();
        RefreshPaneGroupColors();
        ScheduleSessionSave();
    }

    private void RefreshPaneGroupColors()
    {
        foreach (var pane in AllPanes)
        {
            pane.RefreshGroupColors();
        }
    }

    private Brush? ResolveGroupColor(DocumentViewState view) =>
        view.SourceGroupId is { } groupId ? GroupColors.TryCreateBar(_groups.Find(groupId)?.Color) : null;

    private void GroupTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressGroupSelection || e.NewValue is not TreeViewItem node)
        {
            return;
        }

        switch (node.Tag)
        {
            case Group group:
                _selectedGroupId = group.Id;
                RefreshAllTabsFilter();
                RefreshGroupSelection();
                RebuildPaneLayout();
                UpdateStatus();
                break;
        }
    }

    private void RebuildPaneLayout()
    {
        if (_paneHost is null)
        {
            return;
        }

        NormalizeActiveViewForFilter();
        // While a floating window is active the main window's own selection is not the active view;
        // keep it rather than letting the rebuild fall back to each pane's first tab.
        _mainSelectionForRebuild = MainActiveView?.ViewId;
        _paneHost.Children.Clear();
        _paneControls.Clear();
        _paneHost.Children.Add(CreateLayoutVisual(_layoutRoot));
        if (!_paneControls.ContainsKey(_activePaneId))
        {
            _activePaneId = PaneLayoutOperations.GetFirstPaneId(_layoutRoot);
        }
        SyncPreviewStates();
        RefreshFloatingPanes();
    }

    private Guid? _mainSelectionForRebuild;

    private void SyncPreviewStates()
    {
        foreach (var pane in AllPanes)
        {
            foreach (var view in _documents.Views.Where(candidate => candidate.PaneId == pane.PaneId))
            {
                pane.SetPreviewState(view.ViewId, _previewWindows.IsOpen(view));
            }
        }
    }

    private bool IsViewVisible(DocumentViewState view) =>
        _selectedGroupId is not { } groupId || view.SourceGroupId == groupId;

    private void NormalizeActiveViewForFilter()
    {
        var active = ActiveView;
        // A floating window is not filtered by the selected group, so its view stays active.
        if (active is not null &&
            (_floatingWindows.ContainsKey(active.PaneId) || (IsViewVisible(active) && IsInMainLayout(active))))
        {
            return;
        }

        var replacement = MainLayoutViews.FirstOrDefault(IsViewVisible);
        _activeViewId = replacement?.ViewId;
        _activePaneId = replacement?.PaneId ?? PaneLayoutOperations.GetFirstPaneId(_layoutRoot);
    }

    /// <summary>Builds an editor pane wired to this window. Used for the main layout's panes and for the
    /// pane inside each floating window alike, so both behave the same.</summary>
    private EditorPaneControl CreatePaneControl(Guid paneId, bool isFloating)
    {
        var pane = new EditorPaneControl(
            paneId,
            _localization,
            _syntax,
            GetActivePalette(),
            _settings.ShowFormattingToolbar,
            isFloating);
        pane.SetEditorColors(
            (Brush)Application.Current.FindResource("EditorBackgroundBrush"),
            (Brush)Application.Current.FindResource("EditorForegroundBrush"),
            GetActivePalette());
        pane.SetZoom(_editorZoom);
        pane.SetGroupColorResolver(ResolveGroupColor);
        pane.ViewSelected += Pane_ViewSelected;
        pane.ViewChanged += Pane_ViewChanged;
        pane.ViewSelectionChanged += Pane_ViewSelectionChanged;
        pane.FormattingRequested += Pane_FormattingRequested;
        pane.PreviewRequested += Pane_PreviewRequested;
        pane.CloseRequested += Pane_CloseRequested;
        pane.MoveRequested += Pane_MoveRequested;
        pane.SnapshotRequested += Pane_SnapshotRequested;
        pane.CreateSnapshotRequested += (_, view) => CreateSnapshotNow(view);
        pane.RenameRequested += Pane_RenameRequested;
        pane.OpenInNewPaneRequested += (_, request) => OpenViewInNewPane(request.View, request.Orientation);
        pane.OpenInWindowRequested += (_, view) => OpenViewInFloatingWindow(view);
        pane.MoveToMainWindowRequested += (_, view) => MoveViewToMainWindow(view);
        pane.ZoomRequested += (_, zoom) => SetEditorZoom(zoom);
        pane.TabsReordered += Pane_TabsReordered;
        return pane;
    }

    private UIElement CreateLayoutVisual(PaneLayoutNode node)
    {
        if (node is PaneLayoutNode.EditorPane editorPane)
        {
            var pane = CreatePaneControl(editorPane.PaneId, isFloating: false);
            pane.SetViews(
                _documents.Views.Where(view => view.PaneId == editorPane.PaneId && IsViewVisible(view)).OrderBy(view => view.TabOrder),
                _mainSelectionForRebuild);
            _paneControls[editorPane.PaneId] = pane;
            return pane;
        }

        var split = (PaneLayoutNode.Split)node;
        var grid = new Grid();
        var ratio = Math.Clamp(split.Ratio, 0.1, 0.9);
        if (split.Orientation == SplitOrientation.Horizontal)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
        }
        else
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ratio, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1 - ratio, GridUnitType.Star) });
        }

        var first = CreateLayoutVisual(split.First);
        var second = CreateLayoutVisual(split.Second);
        var splitter = new GridSplitter
        {
            Background = (Brush)Application.Current.FindResource("BorderBrush"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ResizeDirection = split.Orientation == SplitOrientation.Horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows,
            ShowsPreview = false
        };
        if (split.Orientation == SplitOrientation.Horizontal)
        {
            Grid.SetColumn(first, 0);
            Grid.SetColumn(splitter, 1);
            Grid.SetColumn(second, 2);
        }
        else
        {
            Grid.SetRow(first, 0);
            Grid.SetRow(splitter, 1);
            Grid.SetRow(second, 2);
        }
        grid.Children.Add(first);
        grid.Children.Add(splitter);
        grid.Children.Add(second);
        splitter.DragCompleted += (_, _) =>
        {
            var actual = split.Orientation == SplitOrientation.Horizontal ? grid.ActualWidth : grid.ActualHeight;
            var firstSize = split.Orientation == SplitOrientation.Horizontal ? grid.ColumnDefinitions[0].ActualWidth : grid.RowDefinitions[0].ActualHeight;
            if (actual > 0)
            {
                _layoutRoot = UpdateSplitRatio(_layoutRoot, split.SplitId, Math.Clamp(firstSize / actual, 0.1, 0.9));
                PruneEmptyPanes();
                ScheduleSessionSave();
            }
        };
        return grid;
    }

    private void Pane_ViewSelected(object? sender, DocumentViewState view)
    {
        NoteActiveView(view);
        UpdateStatus();
    }

    private void Pane_ViewChanged(object? sender, DocumentViewState view)
    {
        if (sender is EditorPaneControl pane && pane.SelectedView?.ViewId == view.ViewId)
        {
            NoteActiveView(view);
        }
        RefreshPaneHeaders();
        ScheduleSessionSave();
        UpdateStatus();
    }

    private void Pane_ViewSelectionChanged(object? sender, DocumentViewState view)
    {
        if (sender is EditorPaneControl pane && pane.SelectedView?.ViewId == view.ViewId)
        {
            NoteActiveView(view);
        }
        UpdateStatus();
    }

    /// <summary>
    /// Records that the user is working in <paramref name="view"/>. Panes also report selection when
    /// they are merely rebuilt, and a view that shares its document with another window reports caret
    /// moves caused by typing over there, so a report only counts from the window the user is in:
    /// otherwise a shortcut pressed in one window could act on the other window's document.
    /// </summary>
    private void NoteActiveView(DocumentViewState view)
    {
        if (_floatingWindows.TryGetValue(view.PaneId, out var floating))
        {
            if (floating.IsActive)
            {
                _activeViewId = view.ViewId;
            }
            return;
        }

        if (!IsInMainLayout(view))
        {
            return;
        }

        _activePaneId = view.PaneId;
        if (!_floatingWindows.Values.Any(window => window.IsActive))
        {
            _activeViewId = view.ViewId;
        }
    }

    private void Pane_FormattingRequested(object? sender, MarkdownFormatCommand command)
    {
        if (sender is not EditorPaneControl pane || pane.SelectedView is null)
        {
            return;
        }

        if (command == MarkdownFormatCommand.Link)
        {
            var urlResult = InputDialogs.Prompt(
                DialogOwner,
                _localization.Get("format.link"),
                _localization.Get("format.linkUrl"),
                "https://",
                _localization);
            if (!urlResult.Ok)
            {
                return;
            }
            pane.ApplyFormatting(command, urlResult.Value);
            return;
        }

        pane.ApplyFormatting(command);
    }

    private void Pane_PreviewRequested(object? sender, DocumentViewState view)
    {
        var extension = Path.GetExtension(view.Document.FilePath ?? string.Empty);
        if (extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) || extension.Equals(".yml", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _previewWindows.Toggle(view, OwnerFor(view));
        RefreshPanePreviewState(view);
    }

    /// <summary>Takes <paramref name="view"/> out of the main layout into a window of its own.</summary>
    private void OpenViewInFloatingWindow(DocumentViewState view)
    {
        if (!IsInMainLayout(view))
        {
            return;
        }

        var oldPaneId = view.PaneId;
        var paneId = Guid.NewGuid();
        view.PaneId = paneId;
        view.TabOrder = 0;
        var window = CreateFloatingWindow(paneId);
        WindowPlacement.PlaceBeside(window, this);

        if (_activeViewId == view.ViewId)
        {
            var replacement = MainLayoutViews.FirstOrDefault(candidate => candidate.PaneId == oldPaneId && IsViewVisible(candidate))
                ?? MainLayoutViews.FirstOrDefault(IsViewVisible);
            _activeViewId = replacement?.ViewId;
            if (replacement is not null)
            {
                _activePaneId = replacement.PaneId;
            }
        }

        var paneRemoved = !_documents.Views.Any(candidate => candidate.PaneId == oldPaneId) && RemovePaneAndMerge(oldPaneId);
        if (!paneRemoved)
        {
            RebuildPaneLayout();
        }

        window.Show();
        _activeViewId = view.ViewId;
        FocusView(view);
        UpdateStatus();
        ScheduleSessionSave();
    }

    /// <summary>Puts a floating window's document back into the main window, as a tab of its active pane.</summary>
    private void MoveViewToMainWindow(DocumentViewState view)
    {
        var floatingPaneId = view.PaneId;
        if (!_floatingWindows.TryGetValue(floatingPaneId, out var window))
        {
            return;
        }

        var target = PaneLayoutOperations.ContainsPane(_layoutRoot, _activePaneId)
            ? _activePaneId
            : PaneLayoutOperations.GetFirstPaneId(_layoutRoot);
        view.PaneId = target;
        view.TabOrder = _documents.Views
            .Where(candidate => candidate.PaneId == target && candidate.ViewId != view.ViewId)
            .Select(candidate => candidate.TabOrder)
            .DefaultIfEmpty(-1)
            .Max() + 1;
        if (!IsViewVisible(view))
        {
            // The tab must be visible where it lands, so a group filter that would hide it is lifted.
            _selectedGroupId = null;
            RebuildGroupsTree();
        }

        if (!_documents.Views.Any(candidate => candidate.PaneId == floatingPaneId))
        {
            window.CloseWithoutPrompt();
        }

        _activePaneId = target;
        _activeViewId = view.ViewId;
        RebuildPaneLayout();
        BringToFront();
        FocusActiveView();
        UpdateStatus();
        ScheduleSessionSave();
    }

    private FloatingEditorWindow CreateFloatingWindow(Guid paneId)
    {
        var window = new FloatingEditorWindow(paneId, _localization);
        _floatingWindows[paneId] = window;
        window.SetPane(CreatePaneControl(paneId, isFloating: true));
        RefreshFloatingPane(window);
        window.Activated += (_, _) =>
        {
            if (window.Pane?.SelectedView is { } selected)
            {
                _activeViewId = selected.ViewId;
                UpdateStatus();
            }
        };
        window.PreviewKeyDown += (_, e) =>
        {
            if (window.Pane?.SelectedView is { } selected)
            {
                _activeViewId = selected.ViewId;
            }
            RunShortcut(e);
        };
        window.AllowDrop = true;
        window.PreviewDragOver += Window_PreviewDragOver;
        window.PreviewDrop += Window_PreviewDrop;
        window.CloseRequested += (_, _) => CloseFloatingWindow(window);
        window.LocationChanged += (_, _) => ScheduleSessionSave();
        window.SizeChanged += (_, _) => ScheduleSessionSave();
        window.Closed += (_, _) =>
        {
            _floatingWindows.Remove(paneId);
            if (_isClosing)
            {
                return;
            }
            if (ActiveView is { } active && active.PaneId == paneId)
            {
                FollowMainWindow();
            }
            ScheduleSessionSave();
        };
        return window;
    }

    /// <summary>Closing a floating window closes the documents in it, asking about unsaved changes the
    /// same way closing a tab does. Cancelling that keeps the window open.</summary>
    private void CloseFloatingWindow(FloatingEditorWindow window)
    {
        foreach (var view in _documents.Views.Where(candidate => candidate.PaneId == window.PaneId).ToArray())
        {
            CloseView(view);
            if (_documents.FindView(view.ViewId) is not null)
            {
                return;
            }
        }

        if (_floatingWindows.ContainsKey(window.PaneId))
        {
            window.CloseWithoutPrompt();
        }
    }

    /// <summary>Re-reads a floating window's tabs, title and colours after something changed.</summary>
    private void RefreshFloatingPane(FloatingEditorWindow window)
    {
        if (window.Pane is not { } pane)
        {
            return;
        }

        var views = _documents.Views.Where(view => view.PaneId == window.PaneId).OrderBy(view => view.TabOrder).ToArray();
        var selected = pane.SelectedView?.ViewId ?? views.FirstOrDefault()?.ViewId;
        pane.SetViews(views, selected);
        foreach (var view in views)
        {
            pane.SetPreviewState(view.ViewId, _previewWindows.IsOpen(view));
        }
        UpdateFloatingStatus(window);
    }

    private void RefreshFloatingPanes()
    {
        foreach (var window in _floatingWindows.Values)
        {
            window.Pane?.RefreshHeaders();
            window.Pane?.RefreshGroupColors();
            UpdateFloatingStatus(window);
        }
    }

    /// <summary>Rebuilds every floating window's pane, for a change of language or settings that the
    /// main window answers by rebuilding its whole shell.</summary>
    private void RebuildFloatingPanes()
    {
        foreach (var window in _floatingWindows.Values)
        {
            var selected = window.Pane?.SelectedView?.ViewId;
            var pane = CreatePaneControl(window.PaneId, isFloating: true);
            window.SetPane(pane);
            pane.SetViews(_documents.Views.Where(view => view.PaneId == window.PaneId).OrderBy(view => view.TabOrder), selected);
            foreach (var view in pane.Views)
            {
                pane.SetPreviewState(view.ViewId, _previewWindows.IsOpen(view));
            }
            window.RefreshLanguage();
            UpdateFloatingStatus(window);
        }
    }

    private void RestoreFloatingWindow(FloatingWindowState state, Guid paneId)
    {
        if (!_documents.Views.Any(view => view.PaneId == paneId))
        {
            return;
        }

        var window = CreateFloatingWindow(paneId);
        if (double.IsFinite(state.Width) && double.IsFinite(state.Height) && state.Width >= window.MinWidth && state.Height >= window.MinHeight)
        {
            window.Width = state.Width;
            window.Height = state.Height;
        }
        if (double.IsFinite(state.X) && double.IsFinite(state.Y) && WindowPlacement.IsReachable(state.X, state.Y, window.Width))
        {
            window.Left = state.X;
            window.Top = state.Y;
        }
        else
        {
            WindowPlacement.PlaceBeside(window, this);
        }

        // The main window opens in front; restored floating windows come up behind it.
        window.ShowActivated = false;
        window.Show();
    }
    private void Pane_CloseRequested(object? sender, DocumentViewState view) => CloseView(view);

    private void Pane_MoveRequested(object? sender, DocumentViewState view) => MoveViewToGroup(view);

    private void Pane_SnapshotRequested(object? sender, DocumentViewState view) => OpenSnapshotHistory(view);

    private void Pane_RenameRequested(object? sender, DocumentViewState view) => RenameDocument(view);

    private void Pane_TabsReordered(object? sender, IReadOnlyList<Guid> orderedViewIds)
    {
        if (sender is not EditorPaneControl pane)
        {
            return;
        }

        _documents.ReorderViews(pane.PaneId, orderedViewIds);
        ScheduleSessionSave();
    }

    private void RefreshPaneHeaders()
    {
        foreach (var pane in AllPanes)
        {
            pane.RefreshHeaders();
        }
    }

    private void RefreshPanePreviewState(DocumentViewState view)
    {
        foreach (var pane in AllPanes)
        {
            pane.SetPreviewState(view.ViewId, _previewWindows.IsOpen(view));
        }
    }

    private void SplitActivePane(SplitOrientation orientation)
    {
        var oldPaneId = _activePaneId;
        if (!TryFindPane(_layoutRoot, oldPaneId, out _))
        {
            oldPaneId = PaneLayoutOperations.GetFirstPaneId(_layoutRoot);
        }

        var paneViews = _documents.Views
            .Where(view => view.PaneId == oldPaneId && IsViewVisible(view))
            .ToArray();
        if (paneViews.Length == 0)
        {
            return;
        }

        // A lone tab has nothing to hand over, so the new pane gets a second view of the same file instead.
        if (paneViews.Length == 1)
        {
            OpenViewInNewPane(paneViews[0], orientation);
            return;
        }

        var newPaneId = Guid.NewGuid();
        var moved = paneViews[^1];
        moved.PaneId = newPaneId;
        _layoutRoot = ReplacePaneWithSplit(_layoutRoot, oldPaneId, orientation, newPaneId);
        _activePaneId = newPaneId;
        _activeViewId = moved.ViewId;
        RebuildPaneLayout();
        ScheduleSessionSave();
        FocusActiveView();
    }

    private void OpenViewInNewPane(DocumentViewState view, SplitOrientation orientation)
    {
        if (!TryFindPane(_layoutRoot, view.PaneId, out _))
        {
            return;
        }

        var newPaneId = Guid.NewGuid();
        var duplicate = _documents.CreateView(view.Document, view.SourceGroupId, newPaneId);
        AttachDocument(view.Document);
        _layoutRoot = ReplacePaneWithSplit(_layoutRoot, view.PaneId, orientation, newPaneId);
        _activePaneId = newPaneId;
        _activeViewId = duplicate.ViewId;
        RebuildPaneLayout();
        ScheduleSessionSave();
        FocusActiveView();
    }

    private void CloseActivePane()
    {
        if (RemovePaneAndMerge(_activePaneId))
        {
            ScheduleSessionSave();
            FocusActiveView();
        }
    }

    private void CollapseToSinglePane()
    {
        var paneId = PaneLayoutOperations.GetFirstPaneId(_layoutRoot);
        if (_layoutRoot is PaneLayoutNode.EditorPane)
        {
            return;
        }

        // Floating windows are not part of the layout and stay where they are.
        foreach (var view in MainLayoutViews.ToArray())
        {
            view.PaneId = paneId;
        }

        _layoutRoot = PaneLayoutOperations.CollapseToSinglePane(_layoutRoot);
        _activePaneId = paneId;
        RebuildPaneLayout();
        ScheduleSessionSave();
        FocusActiveView();
    }

    private bool RemovePaneAndMerge(Guid paneId)
    {
        var paneIds = PaneLayoutOperations.EnumeratePaneIds(_layoutRoot).ToArray();
        if (paneIds.Length <= 1 || !paneIds.Contains(paneId))
        {
            return false;
        }

        var replacement = paneIds.First(id => id != paneId);
        foreach (var view in _documents.Views.Where(view => view.PaneId == paneId).ToArray())
        {
            view.PaneId = replacement;
        }

        var nextRoot = PaneLayoutOperations.RemovePane(_layoutRoot, paneId, out var removed);
        if (!removed || nextRoot is null)
        {
            return false;
        }

        _layoutRoot = nextRoot;
        _activePaneId = ActiveView is { } active && IsInMainLayout(active) ? active.PaneId : replacement;
        RebuildPaneLayout();
        return true;
    }

    private void PruneEmptyPanes()
    {
        while (PaneLayoutOperations.EnumeratePaneIds(_layoutRoot).Count() > 1)
        {
            var emptyPaneId = PaneLayoutOperations.EnumeratePaneIds(_layoutRoot)
                .FirstOrDefault(paneId => !_documents.Views.Any(view => view.PaneId == paneId));
            if (emptyPaneId == Guid.Empty || !RemovePaneAndMerge(emptyPaneId))
            {
                return;
            }
        }
    }

    private void NewUntitled()
    {
        var view = _documents.CreateUntitled(_activePaneId, _selectedGroupId);
        AttachDocument(view.Document);
        _activeViewId = view.ViewId;
        RebuildPaneLayout();
        FocusActiveView();
        ScheduleSessionSave();
    }

    private void OpenFiles()
    {
        var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Filter = _localization.OpenDocumentFilter,
            CheckFileExists = true,
            Title = _localization.Get("file.open")
        };
        if (dialog.ShowDialog(DialogOwner) != true)
        {
            return;
        }

        foreach (var path in dialog.FileNames)
        {
            OpenPath(path, GetSelectedGroup()?.Id);
        }
    }

    private void OpenPath(string path, Guid? sourceGroupId = null, bool newView = false, bool selectGroup = true)
    {
        try
        {
            if (selectGroup && sourceGroupId is { } groupId)
            {
                _selectedGroupId = groupId;
                RefreshAllTabsFilter();
            }
            var view = _documents.OpenView(path, _activePaneId, sourceGroupId, newView);
            AttachDocument(view.Document);
            _activeViewId = view.ViewId;
            if (IsInMainLayout(view))
            {
                _activePaneId = view.PaneId;
                RebuildPaneLayout();
                FocusActiveView();
            }
            else
            {
                // Already open in a floating window: bring that window forward instead of opening it twice.
                RebuildPaneLayout();
                FocusView(view);
            }
            UpdateStatus();
            _recent.Add(path);
            ScheduleSessionSave();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or UnsupportedTextEncodingException)
        {
            // A path that will not open is not worth offering again; this is also what drops a file
            // the user picked from the recent list after deleting it from disk.
            _recent.Remove(path);
            ScheduleSessionSave();
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("error.open"), exception.Message);
        }
    }

    private void OpenNewView()
    {
        var active = ActiveView;
        if (active is null)
        {
            NewUntitled();
            return;
        }

        // A floating window holds one document, so a new view of its document opens in the main window.
        var paneId = IsInMainLayout(active) ? active.PaneId : _activePaneId;
        var view = _documents.CreateView(active.Document, active.SourceGroupId, paneId);
        AttachDocument(view.Document);
        if (!IsViewVisible(view))
        {
            _selectedGroupId = null;
            RebuildGroupsTree();
        }
        _activeViewId = view.ViewId;
        _activePaneId = view.PaneId;
        RebuildPaneLayout();
        FocusActiveView();
    }

    private async Task SaveActiveAsync()
    {
        try
        {
            if (ActiveView is not { } view)
            {
                return;
            }

            if (view.Document.FilePath is null)
            {
                await SaveActiveAsAsync();
                return;
            }
            await SaveDocumentAsync(view.Document, automatic: false);
        }
        catch (Exception exception)
        {
            ShowSaveError(exception);
        }
    }

    private async Task SaveActiveAsAsync()
    {
        try
        {
            if (ActiveView is not { } view)
            {
                return;
            }

            var dialog = new SaveFileDialog
            {
                Filter = _localization.SaveDocumentFilter,
                FileName = view.Document.IsUntitled ? "untitled.md" : Path.GetFileName(view.Document.FilePath),
                // Where the document already is, as on the Mac; Windows would open its last-used folder.
                InitialDirectory = view.Document.IsUntitled ? null : Path.GetDirectoryName(view.Document.FilePath),
                Title = _localization.Get("file.saveAs"),
                OverwritePrompt = true
            };
            if (dialog.ShowDialog(DialogOwner) != true)
            {
                return;
            }

            var result = await _documents.SaveAsAsync(view.Document, dialog.FileName!);
            if (!result.Success)
            {
                ShowSaveError(DescribeSaveFailure(result));
                return;
            }

            ClearExternalState(view.Document);
            if (IsOpen(view.Document))
            {
                // Its tab may have closed while the file was written; a closed document gets no watcher.
                AttachDocument(view.Document);
            }
            RebuildGroupsTree();
            RefreshPaneHeaders();
            _recent.Add(dialog.FileName!);
            ScheduleSessionSave();
            UpdateStatus();
        }
        catch (Exception exception)
        {
            ShowSaveError(exception);
        }
    }

    private async Task SaveDocumentAsync(DocumentSession document, bool automatic)
    {
        try
        {
            // A manual save over an undecided external change asks again; only "keep local" writes.
            if (!automatic && !CheckExternalChange(document, askingAgain: true))
            {
                return;
            }

            // An auto-save may wait behind a slow save; if the user lets the edits go meanwhile, it must
            // not write them when its turn comes.
            var sessionId = document.SessionId;
            Func<bool>? stillWanted = automatic ? () => !_withdrawnSaves.ContainsKey(sessionId) : null;
            var result = await _documents.SaveAsync(document, stillWanted);
            if (result.Failure == SaveFailureKind.Withdrawn)
            {
                return;
            }
            if (result.IsExternalConflict)
            {
                // The file changed again right before the write. Nothing was written. An automatic save
                // leaves the question to the next external-change check; a manual one asks now.
                if (automatic || !CheckExternalChange(document, askingAgain: true))
                {
                    return;
                }
                result = await _documents.SaveAsync(document);
                if (result.IsExternalConflict)
                {
                    SetExternalPending(document, true);
                    return;
                }
            }
            if (!result.Success)
            {
                // An automatic save is retried after every pause in typing. Report a file that cannot
                // be written once, not once a second; the tab keeps its unsaved mark meanwhile.
                var firstFailure = _saveErrorsShown.Add(document.SessionId);
                if (!automatic || firstFailure)
                {
                    ShowSaveError(result.ErrorMessage);
                }
                return;
            }
            _saveErrorsShown.Remove(document.SessionId);
            _missingFiles.Remove(document.SessionId);
            ClearExternalState(document);
            RefreshPaneHeaders();
            UpdateStatus(_localization.Get(automatic ? "status.autoSaved" : "status.saved"));
            ScheduleSessionSave();
        }
        catch (Exception exception)
        {
            ShowSaveError(exception);
        }
    }

    private string? DescribeSaveFailure(SaveResult result) =>
        result.Failure == SaveFailureKind.TargetOpenElsewhere ? _localization.Get("error.saveTargetOpenElsewhere") : result.ErrorMessage;

    private void ShowSaveError(Exception? exception)
    {
        var message = exception?.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            message = _localization.Get("error.save");
        }
        ShowSaveError(message);
    }

    private void ShowSaveError(string? message)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted)
        {
            return;
        }
        MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("error.save"), message ?? _localization.Get("error.save"));
    }

    private void CloseView(DocumentViewState view)
    {
        var closedPaneId = view.PaneId;
        // Another tab still showing this document keeps the unsaved text alive; only closing the
        // last one can lose it.
        var isLastView = !_documents.Views.Any(other => other.ViewId != view.ViewId && ReferenceEquals(other.Document, view.Document));
        // Asked again until the document is saved with nothing newer in it, or the user lets it go.
        while (isLastView && view.Document.IsModified)
        {
            var choice = MessageDialogs.Show(
                OwnerFor(view),
                _localization,
                _localization.Get("dialog.unsavedTitle"),
                _localization.AboutDocument(view.Document, _localization.Get("dialog.unsavedMessage")),
                _localization.Get("file.save"),
                _localization.Get("dialog.dontSave"),
                _localization.Get("dialog.cancel"));
            if (choice != 0 && choice != 1)
            {
                // Cancel button, Esc, or dismissing the dialog (-1) must never be treated as a confirmation.
                return;
            }
            if (choice == 1)
            {
                _withdrawnSaves[view.Document.SessionId] = 0;
                break;
            }
            if (!SaveDocumentSynchronously(view.Document))
            {
                return;
            }
        }

        _previewWindows.Close(view);
        _documents.CloseView(view.ViewId);
        DetachDocumentIfUnused(view.Document);
        if (_activeViewId == view.ViewId)
        {
            var replacement = MainLayoutViews.FirstOrDefault(candidate => candidate.PaneId == view.PaneId) ?? MainLayoutViews.FirstOrDefault();
            _activeViewId = replacement?.ViewId;
            if (replacement is not null)
            {
                _activePaneId = replacement.PaneId;
            }
        }

        // The last document of a floating window takes the window with it.
        if (_floatingWindows.TryGetValue(closedPaneId, out var floating) &&
            !_documents.Views.Any(candidate => candidate.PaneId == closedPaneId))
        {
            floating.CloseWithoutPrompt();
        }

        var paneRemoved = !_documents.Views.Any(candidate => candidate.PaneId == closedPaneId) &&
                          RemovePaneAndMerge(closedPaneId);
        if (!paneRemoved)
        {
            RebuildPaneLayout();
        }
        ScheduleSessionSave();
        UpdateStatus();
    }

    private void DetachDocumentIfUnused(DocumentSession document)
    {
        if (_documents.Views.Any(candidate => candidate.Document.SessionId == document.SessionId))
        {
            return;
        }

        if (_autoSaveTimers.Remove(document.SessionId, out var autoSaveTimer))
        {
            autoSaveTimer.Stop();
        }
        if (_externalCheckTimers.Remove(document.SessionId, out var externalCheckTimer))
        {
            externalCheckTimer.Stop();
        }
        if (_watchers.Remove(document.SessionId, out var watcher))
        {
            watcher.Dispose();
        }
        _promptedExternalFingerprints.Remove(document.SessionId);
        _pendingExternalChanges.Remove(document.SessionId);
        _saveErrorsShown.Remove(document.SessionId);
        _missingFiles.Remove(document.SessionId);
        _lastChangedUtc.Remove(document.SessionId);
        if (_attachedDocuments.Remove(document.SessionId))
        {
            document.TextChanged -= Document_TextChanged;
            document.PropertyChanged -= Document_PropertyChanged;
        }
    }

    private void MoveViewToGroup(DocumentViewState view)
    {
        var target = InputDialogs.SelectGroup(DialogOwner, _localization.Get("group.moveTo"), _groups.Groups, view.SourceGroupId, _localization);
        if (target is null || target.Id == view.SourceGroupId)
        {
            return;
        }

        AssignViewToGroup(view, target);
    }

    private void AssignViewToGroup(DocumentViewState view, Group target)
    {
        var sourceGroupId = view.SourceGroupId;
        view.SourceGroupId = target.Id;
        if (view.Document.FilePath is { } path)
        {
            if (sourceGroupId is { } sourceId && sourceId != target.Id)
            {
                _groups.RemovePath(sourceId, path);
            }
            _groups.AddPath(target.Id, path, GroupItemKind.File);
        }
        RebuildGroupsTree();
        RebuildPaneLayout();
        ScheduleSessionSave();
    }

    private void OpenSnapshotHistory(DocumentViewState? requestedView = null)
    {
        if (requestedView is null && ActiveView is null)
        {
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("snapshot.title"), _localization.Get("dialog.noFile"));
            return;
        }

        var view = requestedView ?? ActiveView!;
        if (view.Document.FilePath is null)
        {
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("snapshot.title"), _localization.Get("dialog.noFile"));
            return;
        }

        var window = new SnapshotHistoryWindow(view, _snapshots, _localization, _settings.MaxSnapshotsPerFile) { Owner = DialogOwner };
        // The history list and the compare window stay on the same snapshot, whichever one the user clicks.
        DiffWindow? compareWindow = null;
        window.CompareRequested += async (_, snapshot) =>
        {
            if (compareWindow is not null)
            {
                // A snapshot taken after the window opened is not in its list, so rebuild the window.
                if (compareWindow.SelectSnapshot(snapshot.Id))
                {
                    compareWindow.Activate();
                    return;
                }
                compareWindow.Close();
                compareWindow = null;
            }

            try
            {
                var snapshots = await _snapshots.ListAsync(view.Document.FilePath!);
                var diffWindow = new DiffWindow(snapshots, snapshot, () => view.Document.Text, _diff, _localization) { Owner = DialogOwner };
                diffWindow.SnapshotSelected += (_, selected) => window.SelectSnapshot(selected.Id);
                diffWindow.Closed += (_, _) => compareWindow = null;
                compareWindow = diffWindow;
                diffWindow.Show();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("snapshot.title"), _localization.Describe(exception));
            }
        };
        window.SelectedSnapshotChanged += (_, snapshot) => compareWindow?.SelectSnapshot(snapshot.Id);
        window.RestoreRequested += (_, request) => RestoreSnapshot(view, request.Snapshot, request.Mode);
        window.Show();
    }

    private async void CreateSnapshotNow(DocumentViewState? requestedView = null)
    {
        if ((requestedView ?? ActiveView) is not { } view || view.Document.FilePath is null)
        {
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("snapshot.title"), _localization.Get("dialog.noFile"));
            return;
        }

        try
        {
            var snapshot = await _snapshots.CreateAsync(view.Document, _settings.MaxSnapshotsPerFile);
            UpdateStatus(_localization.Get(snapshot is null ? "snapshot.unchanged" : "snapshot.created"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("snapshot.title"), _localization.Describe(exception));
        }
    }

    private void RenameDocument(DocumentViewState view)
    {
        if (view.Document.FilePath is not { } oldPath)
        {
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("tab.rename"), _localization.Get("dialog.noFile"));
            return;
        }

        var directory = Path.GetDirectoryName(oldPath);
        if (directory is null)
        {
            return;
        }

        var nameResult = InputDialogs.Prompt(DialogOwner, _localization.Get("tab.rename"), _localization.Get("tab.renameLabel"), Path.GetFileName(oldPath), _localization);
        if (!nameResult.Ok)
        {
            return;
        }

        var newName = nameResult.Value.Trim();
        if (string.IsNullOrEmpty(newName) || string.Equals(newName, Path.GetFileName(oldPath), StringComparison.Ordinal))
        {
            return;
        }

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("tab.rename"), _localization.Get("tab.renameInvalid"));
            return;
        }

        var newPath = Path.Combine(directory, newName);
        var samePathDifferentCase = string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase);
        if (!samePathDifferentCase && File.Exists(newPath))
        {
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("tab.rename"), _localization.Get("tab.renameConflict"));
            return;
        }

        try
        {
            File.Move(oldPath, newPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("tab.rename"), exception.Message);
            return;
        }

        SnapshotSidecarStore.RenameSidecar(oldPath, newPath);
        _documents.RenamePath(view.Document, newPath);
        _groups.RenamePath(oldPath, newPath);
        _recent.Rename(oldPath, newPath);
        AttachDocument(view.Document);
        RebuildGroupsTree();
        RefreshPaneHeaders();
        ScheduleSessionSave();
        UpdateStatus();
    }

    private async void RestoreSnapshot(DocumentViewState view, SnapshotInfo snapshot, RestoreMode mode)
    {
        if (mode == RestoreMode.ReplaceCurrent)
        {
            view.Document.ApplyRestoredContent(snapshot.Text, snapshot.Encoding, snapshot.LineEnding);
            _lastChangedUtc[view.Document.SessionId] = DateTime.UtcNow;
            RefreshPaneHeaders();
            RebuildPaneLayout();
            ScheduleSessionSave();
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = _localization.SaveDocumentFilter,
            FileName = "restored.md",
            Title = _localization.Get("snapshot.saveAsNew"),
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(DialogOwner) != true)
        {
            return;
        }

        var newView = _documents.CreateUntitled(_activePaneId, _selectedGroupId);
        newView.Document.ApplyRestoredContent(snapshot.Text, snapshot.Encoding, snapshot.LineEnding);
        var result = await _documents.SaveAsAsync(newView.Document, dialog.FileName);
        if (!result.Success)
        {
            _documents.CloseView(newView.ViewId);
            MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("error.save"), DescribeSaveFailure(result) ?? _localization.Get("error.save"));
            return;
        }
        AttachDocument(newView.Document);
        _activeViewId = newView.ViewId;
        RebuildPaneLayout();
        FocusActiveView();
    }

    private void Undo()
    {
        if (ActiveEditor?.CanUndo == true)
        {
            ActiveEditor.Undo();
        }
    }

    private void Redo()
    {
        if (ActiveEditor?.CanRedo == true)
        {
            ActiveEditor.Redo();
        }
    }

    private FindReplaceWindow? _findReplaceWindow;

    private void OpenFindReplace(bool focusReplace)
    {
        if (ActiveView is null)
        {
            return;
        }

        if (_findReplaceWindow is null)
        {
            _findReplaceWindow = new FindReplaceWindow(DialogOwner, _localization, () => ActiveView, () => ActiveEditor);
            _findReplaceWindow.Closed += (_, _) => _findReplaceWindow = null;
            _findReplaceWindow.Show();
        }
        else
        {
            // It searches whichever window the user was last in; follow that window so it is not
            // hidden with a minimized one.
            if (!ReferenceEquals(_findReplaceWindow.Owner, DialogOwner))
            {
                _findReplaceWindow.Owner = DialogOwner;
            }
            _findReplaceWindow.Activate();
        }

        var selection = ActiveEditor is { SelectionLength: > 0 } editor ? editor.SelectedText : null;
        _findReplaceWindow.Seed(selection, focusReplace);
    }

    private void OpenSettings()
    {
        var window = new SettingsWindow(_settings, _localization) { Owner = DialogOwner };
        window.SettingsApplied += (_, settings) => ApplySettings(settings);
        window.ShowDialog();
    }

    private void ApplySettings(AppSettings settings)
    {
        settings.Normalize();
        var hideSnapshotFilesChanged = settings.HideSnapshotFiles != _settings.HideSnapshotFiles;
        // BuildShell below redraws the sidebar and every tab, so the remapped colours show at once.
        _groups.RemapColors(_settings.GroupColors, settings.GroupColors);
        _settings = settings;
        _snapshots.HideSidecarFiles = _settings.HideSnapshotFiles;
        if (hideSnapshotFilesChanged)
        {
            SweepSnapshotVisibility(_settings.HideSnapshotFiles);
        }
        _isApplyingSettings = true;
        try
        {
            _localization.Apply(settings.Language);
            _theme.Apply(settings.Theme);
        }
        finally
        {
            _isApplyingSettings = false;
        }
        BuildShell();
        _previewWindows.UpdateSettings(_settings);
        _previewWindows.ApplyTheme();
        ScheduleSessionSave();
        _ = _stateStore.SaveSettingsAsync(_settings);
    }

    private void ShowMarkdownGuide()
    {
        var window = new MarkdownHelpWindow(DialogOwner, _renderer, _localization, _settings);
        window.Show();
    }

    private void ShowAbout()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? string.Empty;
        var message = $"Glystrata {version}\n{_localization.Get("about.message")}";
        MessageDialogs.Inform(DialogOwner, _localization, _localization.Get("help.about"), message);
    }

    private void NewGroup()
    {
        var nameResult = InputDialogs.Prompt(DialogOwner, _localization.Get("group.new"), _localization.Get("group.new"), localization: _localization);
        if (!nameResult.Ok || string.IsNullOrWhiteSpace(nameResult.Value))
        {
            return;
        }
        _groups.CreateGroup(nameResult.Value);
        RebuildGroupsTree();
        ScheduleSessionSave();
    }

    private void RenameGroup(Group? group = null)
    {
        group ??= GetSelectedGroup();
        if (group is null)
        {
            return;
        }
        var nameResult = InputDialogs.Prompt(this, _localization.Get("group.rename"), _localization.Get("group.rename"), group.Name, _localization);
        if (nameResult.Ok && !string.IsNullOrWhiteSpace(nameResult.Value) && _groups.RenameGroup(group.Id, nameResult.Value))
        {
            RebuildGroupsTree();
            ScheduleSessionSave();
        }
    }

    private void DeleteGroup(Group? group = null)
    {
        group ??= GetSelectedGroup();
        if (group is null)
        {
            return;
        }
        if (!MessageDialogs.Confirm(this, _localization, _localization.Get("group.delete"), group.Name, _localization.Get("dialog.delete")))
        {
            return;
        }
        foreach (var view in _documents.Views.Where(view => view.SourceGroupId == group.Id))
        {
            view.SourceGroupId = null;
        }
        _groups.DeleteGroup(group.Id);
        if (_selectedGroupId == group.Id)
        {
            _selectedGroupId = null;
        }
        if (_groups.Groups.Count == 0)
        {
            _groups.CreateGroup(_localization.Get("sidebar.groups"));
        }
        RebuildGroupsTree();
        RebuildPaneLayout();
        ScheduleSessionSave();
    }

    private void OpenFilesIntoGroup(Group? group = null)
    {
        group ??= GetSelectedGroup() ?? EnsureDefaultGroup();
        var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Filter = _localization.OpenDocumentFilter,
            Title = _localization.Get("group.openFile")
        };
        if (dialog.ShowDialog(DialogOwner) != true)
        {
            return;
        }
        foreach (var path in dialog.FileNames)
        {
            _groups.AddPath(group.Id, path, GroupItemKind.File);
            OpenPath(path, group.Id, selectGroup: false);
        }
        RebuildGroupsTree();
        ScheduleSessionSave();
    }

    private Group EnsureDefaultGroup() => _groups.Groups.FirstOrDefault() ?? _groups.CreateGroup(_localization.Get("sidebar.groups"));

    private Group? GetSelectedGroup()
    {
        return _groupTree.SelectedItem switch
        {
            TreeViewItem { Tag: Group group } => group,
            _ => null
        };
    }

    private void RefreshUiLanguage()
    {
        Title = _localization.Get("app.title");
        if (_sidebarTitle is not null)
        {
            _sidebarTitle.Text = _localization.Get("sidebar.groups");
        }
    }

    private void Localization_LanguageChanged(object? sender, EventArgs e)
    {
        _titleBar.RefreshLanguage();
        if (_loaded && !_isApplyingSettings)
        {
            BuildShell();
        }
        RefreshUiLanguage();
        _previewWindows.RefreshLanguage();
    }

    private void Theme_ThemeChanged(object? sender, EventArgs e)
    {
        if (!_loaded)
        {
            return;
        }
        _titleBar.RefreshCompositionBackground();
        foreach (var window in _floatingWindows.Values)
        {
            window.RefreshCompositionBackground();
        }
        foreach (var pane in AllPanes)
        {
            pane.SetEditorColors(
                (Brush)Application.Current.FindResource("EditorBackgroundBrush"),
                (Brush)Application.Current.FindResource("EditorForegroundBrush"),
                GetActivePalette());
        }
        _previewWindows.ApplyTheme();
        RefreshAllTabsFilter();
        RefreshGroupSelection();
        RefreshUiLanguage();
    }

    private EditorColorPalette GetActivePalette() => _theme.CurrentTheme == ThemeKind.Dark ? _settings.DarkEditorPalette : _settings.LightEditorPalette;

    private void StartTimers()
    {
        _snapshotTimer ??= new DispatcherTimer();
        _snapshotTimer.Interval = TimeSpan.FromSeconds(30);
        _snapshotTimer.Tick -= SnapshotTimer_Tick;
        _snapshotTimer.Tick += SnapshotTimer_Tick;
        _snapshotTimer.Start();

        // The file watcher reports most changes at once, but it can miss some (network shares, a full
        // buffer, a watcher that failed to start); this sweep, and one when the app comes back to the
        // front, catch the rest.
        if (_externalSweepTimer is null)
        {
            _externalSweepTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _externalSweepTimer.Tick += (_, _) => CheckAllExternalChanges();
            System.Windows.Application.Current.Activated += (_, _) => CheckAllExternalChanges();
        }
        _externalSweepTimer.Start();
    }

    private DispatcherTimer? _snapshotTimer;
    private DispatcherTimer? _externalSweepTimer;
    // Documents whose unsaved edits the user chose to discard (closing the last tab, or quitting). An
    // auto-save already queued behind another save reads this when its turn comes, on a pool thread.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _withdrawnSaves = new();

    private void CheckAllExternalChanges()
    {
        foreach (var document in _documents.Views.Select(view => view.Document).Distinct().ToArray())
        {
            if (BackgroundWorkBlocked)
            {
                return;
            }
            if (document.FilePath is not null && IsOpen(document))
            {
                CheckExternalChange(document);
            }
        }
    }

    /// <summary>
    /// True while nothing may run on its own: the app is closing, or a question is on screen. A modal
    /// dialog (an external-change prompt, "save before closing?", a save dialog, an error) keeps the
    /// dispatcher running and so every timer, and an auto-save or a second prompt then would act behind
    /// the user's back, e.g. writing the edits they are about to discard. Every background entry (the
    /// sweep, the watcher's check, auto-save) waits for this to clear.
    /// </summary>
    private bool BackgroundWorkBlocked => _isClosing || _externalPromptsOpen.Count > 0 || ComponentDispatcher.IsThreadModal;

    /// <summary>Whether a tab still shows <paramref name="document"/>; a closed one gets no prompt, watcher or save.</summary>
    private bool IsOpen(DocumentSession document) => _documents.Views.Any(view => ReferenceEquals(view.Document, document));

    private async void SnapshotTimer_Tick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        foreach (var document in _documents.Documents.ToArray())
        {
            if (document.FilePath is null || !_lastChangedUtc.TryGetValue(document.SessionId, out var changedAt))
            {
                continue;
            }
            if (now - changedAt < TimeSpan.FromMinutes(_settings.SnapshotIntervalMinutes) ||
                string.Equals(document.Text, document.LastSnapshotText, StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                await _snapshots.CreateAsync(document, _settings.MaxSnapshotsPerFile);
                document.LastSnapshotText = document.Text;
                document.LastSnapshotUtc = now;
            }
            catch (SnapshotSidecarException)
            {
                // The .gss beside the document is damaged, newer, or not a snapshot file, and it was left
                // alone. Retrying every tick cannot help; try again once the text changes.
                document.LastSnapshotText = document.Text;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 快照失敗不應中斷編輯器。
            }
        }
    }

    private void AttachDocument(DocumentSession document)
    {
        if (_attachedDocuments.Add(document.SessionId))
        {
            document.TextChanged += Document_TextChanged;
            document.PropertyChanged += Document_PropertyChanged;
        }
        if (document.FilePath is { } path)
        {
            SnapshotSidecarStore.ApplyVisibility(path, _settings.HideSnapshotFiles);
        }
        ConfigureWatcher(document);
    }

    private void Document_TextChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(() => Document_TextChanged(sender, e)));
                }
                catch (InvalidOperationException)
                {
                    // Dispatcher 正在關閉時，略過晚到的文件事件。
                }
            }
            return;
        }

        if (sender is not DocumentSession document || _isClosing)
        {
            return;
        }
        _lastChangedUtc[document.SessionId] = DateTime.UtcNow;
        RefreshPaneHeaders();
        UpdateStatus();
        ScheduleAutoSave(document);
        ScheduleSessionSave();
    }

    private void Document_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(() => Document_PropertyChanged(sender, e)));
                }
                catch (InvalidOperationException)
                {
                    // Dispatcher 正在關閉時，略過晚到的文件事件。
                }
            }
            return;
        }

        if (sender is DocumentSession document && e.PropertyName == nameof(DocumentSession.FilePath))
        {
            ConfigureWatcher(document);
            RefreshPaneHeaders();
        }
    }

    private void ScheduleAutoSave(DocumentSession document)
    {
        if (document.FilePath is null)
        {
            return;
        }

        if (!_autoSaveTimers.TryGetValue(document.SessionId, out var timer))
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += async (_, _) =>
            {
                if (BackgroundWorkBlocked && IsOpen(document))
                {
                    return; // keeps ticking; saves once the question on screen is answered
                }
                timer.Stop();
                _autoSaveTimers.Remove(document.SessionId);
                if (!IsOpen(document))
                {
                    return;
                }
                if (document.IsModified && document.FilePath is not null)
                {
                    // The file on disk is no longer the one we read or wrote: ask (once per version)
                    // before writing over the other program's change. Until the user keeps the local
                    // text, auto-save stays paused; keeping it re-arms this timer.
                    if (!CheckExternalChange(document))
                    {
                        return;
                    }
                    await SaveDocumentAsync(document, automatic: true);
                }
            };
            _autoSaveTimers[document.SessionId] = timer;
        }
        timer.Stop();
        timer.Start();
    }

    private void ConfigureWatcher(DocumentSession document)
    {
        if (_watchers.TryGetValue(document.SessionId, out var oldWatcher))
        {
            oldWatcher.Dispose();
            _watchers.Remove(document.SessionId);
        }
        // A FilePath change queued before the last tab closed (a Save As finishing) can arrive after
        // the document was detached; a closed document gets no new watcher.
        if (_isClosing || !IsOpen(document))
        {
            return;
        }
        if (document.FilePath is not { } path || !File.Exists(path))
        {
            return;
        }

        var directory = Path.GetDirectoryName(path);
        var fileName = Path.GetFileName(path);
        if (directory is null)
        {
            return;
        }
        try
        {
            var watcher = new FileSystemWatcher(directory, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
                IncludeSubdirectories = false
            };
            watcher.Changed += (_, _) => ScheduleExternalCheck(document);
            watcher.Created += (_, _) => ScheduleExternalCheck(document);
            watcher.Renamed += (_, _) => ScheduleExternalCheck(document);
            watcher.Deleted += (_, _) => ScheduleExternalCheck(document);
            _watchers[document.SessionId] = watcher;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 無法監看時仍可正常編輯與儲存。
        }
    }

    private void ScheduleExternalCheck(DocumentSession document)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted)
        {
            return;
        }
        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() => ScheduleExternalCheck(document)));
            }
            catch (InvalidOperationException)
            {
                // Dispatcher 正在關閉時，略過晚到的檔案監看事件。
            }
            return;
        }
        if (!IsOpen(document))
        {
            // A watcher event queued just before the last tab closed.
            return;
        }
        if (!_externalCheckTimers.TryGetValue(document.SessionId, out var timer))
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            timer.Tick += (_, _) =>
            {
                if (!IsOpen(document))
                {
                    timer.Stop();
                    return;
                }
                if (BackgroundWorkBlocked)
                {
                    return; // keeps ticking; checks once the question on screen is answered
                }
                timer.Stop();
                CheckExternalChange(document);
            };
            _externalCheckTimers[document.SessionId] = timer;
        }
        timer.Stop();
        timer.Start();
    }

    private void SetExternalPending(DocumentSession document, bool pending)
    {
        if (pending ? _pendingExternalChanges.Add(document.SessionId) : _pendingExternalChanges.Remove(document.SessionId))
        {
            RefreshPaneHeaders();
            UpdateStatus();
        }
    }

    /// <summary>After a reload or a successful save the buffer and the file agree again.</summary>
    private void ClearExternalState(DocumentSession document)
    {
        _promptedExternalFingerprints.Remove(document.SessionId);
        SetExternalPending(document, false);
    }

    /// <summary>
    /// Looks for a change another program made to the file, and asks the user about it: once per
    /// version of the file, or again when <paramref name="askingAgain"/> (a manual save). Only "keep
    /// local" lets the buffer replace that version; reload replaces the buffer instead; compare, Esc,
    /// the title bar's close button, or declining to discard local edits leave it undecided, which
    /// pauses auto-save. Returns whether the buffer may now be written over the file.
    /// </summary>
    private bool CheckExternalChange(DocumentSession document, bool askingAgain = false)
    {
        if (!IsOpen(document))
        {
            return false;
        }
        // A manual save over an undecided change still asks again, as the plan requires, even with
        // another save under way.
        if (_documents.IsSaving(document) && !(askingAgain && _pendingExternalChanges.Contains(document.SessionId)))
        {
            // Our own write (or a Save As switching the path) is under way: what is on disk now (a
            // half-switched path, a file not yet replaced) says nothing about other programs. The
            // save checks the file itself right before writing.
            return !_pendingExternalChanges.Contains(document.SessionId);
        }
        // Runs after the watcher's debounce, so a program that saves by deleting and recreating the
        // file has put it back by now. A file that is still gone is reported in the status bar only.
        if (document.FilePath is { } watchedPath &&
            (File.Exists(watchedPath) ? _missingFiles.Remove(document.SessionId) : _missingFiles.Add(document.SessionId)))
        {
            UpdateStatus();
        }
        if (_externalPromptsOpen.Contains(document.SessionId))
        {
            // The dialog pumps messages, so a timer can get here while it is up: nothing may be
            // written before the question is answered.
            return false;
        }
        if (document.FilePath is not { } path || !File.Exists(path))
        {
            // Nothing to overwrite: a save puts the file back.
            SetExternalPending(document, false);
            return true;
        }
        FileFingerprint current;
        try
        {
            current = FileFingerprint.Read(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Unreadable right now; the save itself checks again and reports its own failure.
            return true;
        }
        if (document.MayOverwrite(current))
        {
            SetExternalPending(document, false);
            return true;
        }
        if (!askingAgain && _promptedExternalFingerprints.TryGetValue(document.SessionId, out var prompted) && Equals(prompted, current))
        {
            SetExternalPending(document, true);
            return false;
        }

        _promptedExternalFingerprints[document.SessionId] = current;
        _externalPromptsOpen.Add(document.SessionId);
        int choice;
        try
        {
            // Esc and the close button must not pick "keep local", the last button.
            choice = MessageDialogs.ShowWithoutCancelButton(
                OwnerFor(document),
                _localization,
                _localization.Get("dialog.externalChangeTitle"),
                // Named, as on the Mac: the sweep can ask about a tab that is not the one in front.
                _localization.AboutDocument(document, _localization.Get("dialog.externalChangeMessage")),
                _localization.Get("dialog.reload"),
                _localization.Get("dialog.compare"),
                _localization.Get("dialog.keepLocal"));
            if (choice == 0 && document.IsModified)
            {
                // Reloading throws the local edits away; that needs its own yes.
                var confirm = MessageDialogs.Show(
                    OwnerFor(document),
                    _localization,
                    _localization.Get("dialog.externalChangeTitle"),
                    _localization.AboutDocument(document, _localization.Get("dialog.reloadDiscardMessage")),
                    _localization.Get("dialog.reload"),
                    _localization.Get("dialog.cancel"));
                if (confirm != 0)
                {
                    // Not a "keep local": the question stays open, and no compare window either.
                    choice = -1;
                }
            }
        }
        catch
        {
            _externalPromptsOpen.Remove(document.SessionId);
            throw;
        }

        // Still marked as asking while the answer is applied: a reload or compare can show an error
        // dialog, and a check for this document from inside it would ask a second question.
        try
        {
            return ApplyExternalChoice(document, choice, current);
        }
        finally
        {
            _externalPromptsOpen.Remove(document.SessionId);
        }
    }

    private bool ApplyExternalChoice(DocumentSession document, int choice, FileFingerprint current)
    {
        switch (choice)
        {
            case 0:
                // A failed reload leaves the buffer as it was and the change undecided.
                SetExternalPending(document, !ReloadDocument(document));
                return false;
            case 1:
                SetExternalPending(document, true);
                CompareExternalDocument(document);
                return false;
            case 2:
                document.AcceptDiskVersion(current);
                SetExternalPending(document, false);
                if (document.IsModified)
                {
                    ScheduleAutoSave(document);
                }
                return true;
            default:
                SetExternalPending(document, true);
                return false;
        }
    }

    private bool ReloadDocument(DocumentSession document)
    {
        if (document.FilePath is not { } path)
        {
            return false;
        }
        try
        {
            var decoded = _codec.Read(path);
            document.ApplyLoadedContent(decoded.Text, decoded.Encoding, decoded.LineEnding, decoded.Fingerprint);
            _lastChangedUtc.Remove(document.SessionId);
            _promptedExternalFingerprints.Remove(document.SessionId);
            RefreshPaneHeaders();
            RebuildPaneLayout();
            return true;
        }
        catch (Exception exception) when (IsUnreadableFile(exception))
        {
            MessageDialogs.Inform(OwnerFor(document), _localization, _localization.Get("error.open"), exception.Message);
            return false;
        }
    }

    /// <summary>A file that is gone, locked, not ours to read, or not in an encoding the editor supports.</summary>
    private static bool IsUnreadableFile(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or UnsupportedTextEncodingException;

    private void CompareExternalDocument(DocumentSession document)
    {
        if (document.FilePath is not { } path)
        {
            return;
        }
        try
        {
            var decoded = _codec.Read(path);
            var window = new DiffWindow(document.Text, decoded.Text, DateTime.UtcNow, _diff, _localization) { Owner = OwnerFor(document) };
            window.Show();
        }
        catch (Exception exception) when (IsUnreadableFile(exception))
        {
            MessageDialogs.Inform(OwnerFor(document), _localization, _localization.Get("error.open"), exception.Message);
        }
    }

    private void FocusActiveView()
    {
        if (ActiveView is { } view)
        {
            FocusView(view);
        }
    }

    /// <summary>Selects and focuses <paramref name="view"/> in whichever window holds it, bringing that
    /// window forward when the user was working in another one.</summary>
    private void FocusView(DocumentViewState view)
    {
        EditorPaneControl? pane;
        Window window;
        if (_floatingWindows.TryGetValue(view.PaneId, out var floating))
        {
            pane = floating.Pane;
            window = floating;
        }
        else
        {
            pane = _paneControls.GetValueOrDefault(view.PaneId);
            window = this;
        }
        if (pane is null)
        {
            return;
        }

        pane.SelectView(view.ViewId);
        if (!window.IsActive && (IsActive || _floatingWindows.Values.Any(candidate => candidate.IsActive)))
        {
            // Natively, so a window minimized from maximized comes back maximized.
            var handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero)
            {
                WindowActivation.RestoreAndRaise(handle);
            }
            window.Activate();
        }
        var viewId = view.ViewId;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => pane.GetEditor(viewId)?.Focus()));
    }

    private void UpdateStatus(string? overrideText = null)
    {
        // A message such as "Saved" belongs to the window the user is working in.
        var activeFloating = ActiveView is { } activeView ? _floatingWindows.GetValueOrDefault(activeView.PaneId) : null;
        foreach (var window in _floatingWindows.Values)
        {
            UpdateFloatingStatus(window, ReferenceEquals(window, activeFloating) ? overrideText : null);
        }
        if (activeFloating is not null)
        {
            overrideText = null;
        }

        if (_statusText is null || _documentInfoText is null || _positionText is null || _characterCountText is null)
        {
            return;
        }
        if (MainActiveView is not { } view)
        {
            _statusText.Text = string.Empty;
            _statusText.ToolTip = null;
            _documentInfoText.Text = overrideText ?? _localization.Get("status.noFile");
            _positionText.Text = string.Empty;
            _characterCountText.Text = $"{_localization.Get("status.characters")} —";
            _characterCountText.ToolTip = GetCharacterCountModeLabel();
            return;
        }
        var filePath = view.Document.IsUntitled ? null : view.Document.FilePath;
        _statusText.Text = filePath is null ? string.Empty : Path.GetDirectoryName(filePath) ?? string.Empty;
        _statusText.ToolTip = filePath;
        _documentInfoText.Text = DescribeDocumentState(view, overrideText);
        _positionText.Text = DescribePosition(view);
        _characterCountText.Text = DescribeCharacterCount(view, _paneControls.GetValueOrDefault(view.PaneId)?.GetEditor(view.ViewId));
        _characterCountText.ToolTip = GetCharacterCountModeLabel();
    }

    private void UpdateFloatingStatus(FloatingEditorWindow window, string? overrideText = null)
    {
        if (window.Pane?.SelectedView is not { } view)
        {
            return;
        }

        var fileName = view.Document.IsUntitled ? _localization.Get("document.untitled") : Path.GetFileName(view.Document.FilePath);
        window.Title = $"{(view.Document.IsModified ? "● " : string.Empty)}{fileName} — {_localization.Get("app.title")}";
        var filePath = view.Document.IsUntitled ? null : view.Document.FilePath;
        window.SetStatus(
            filePath is null ? string.Empty : Path.GetDirectoryName(filePath) ?? string.Empty,
            DescribeDocumentState(view, overrideText),
            DescribeCharacterCount(view, window.Pane.GetEditor(view.ViewId)),
            DescribePosition(view));
    }

    private string DescribeDocumentState(DocumentViewState view, string? overrideText)
    {
        var state = _missingFiles.Contains(view.Document.SessionId)
            ? _localization.Get("status.fileMissing")
            : _pendingExternalChanges.Contains(view.Document.SessionId)
            ? _localization.Get("status.externalPending")
            : view.Document.IsModified ? _localization.Get("status.modified") : (overrideText ?? _localization.Get("status.saved"));
        return $"{state} · {view.Document.Encoding} · {view.Document.LineEnding}";
    }

    private string DescribePosition(DocumentViewState view)
    {
        var offset = Math.Clamp(view.CaretOffset, 0, view.Document.TextDocument.TextLength);
        var line = view.Document.TextDocument.GetLineByOffset(offset).LineNumber;
        var column = offset - view.Document.TextDocument.GetLineByNumber(line).Offset + 1;
        return string.Format(CultureInfo.CurrentCulture, _localization.Get("status.position"), line, column);
    }

    private string DescribeCharacterCount(DocumentViewState view, ICSharpCode.AvalonEdit.TextEditor? editor)
    {
        var total = TextMetrics.CountCharacters(view.Document.Text, _settings.CharacterCountMode);
        var selected = editor is { SelectionLength: > 0 }
            ? TextMetrics.CountCharacters(editor.SelectedText, _settings.CharacterCountMode)
            : (int?)null;
        return selected is { } selectedCount
            ? $"{_localization.Get("status.characters")} {total} · {_localization.Get("status.selectedCharacters")} {selectedCount}"
            : $"{_localization.Get("status.characters")} {total}";
    }

    private string GetCharacterCountModeLabel() => _settings.CharacterCountMode switch
    {
        CharacterCountMode.ExcludeWhitespace => _localization.Get("status.countMode.excludeWhitespace"),
        CharacterCountMode.ExcludeLineBreaks => _localization.Get("status.countMode.excludeLineBreaks"),
        _ => _localization.Get("status.countMode.includeWhitespace")
    };

    private void ScheduleSessionSave()
    {
        if (!_loaded || _isClosing)
        {
            return;
        }
        _sessionSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _sessionSaveTimer.Stop();
        _sessionSaveTimer.Tick -= SessionSaveTimer_Tick;
        _sessionSaveTimer.Tick += SessionSaveTimer_Tick;
        _sessionSaveTimer.Start();
    }

    private DispatcherTimer? _sessionSaveTimer;

    private async void SessionSaveTimer_Tick(object? sender, EventArgs e)
    {
        _sessionSaveTimer?.Stop();
        await SaveWorkspaceAsync();
    }

    private Task SaveWorkspaceAsync() => PersistWorkspaceAsync(CaptureWorkspace());

    private sealed record WorkspaceState(AppSettings Settings, GroupsState Groups, SessionState Session, RecentFilesState Recent);

    // Everything read from the window and its collections happens here, on the UI thread.
    private WorkspaceState CaptureWorkspace() =>
        new(_settings, GroupsState.FromGroups(_groups.Groups), CreateSessionState(), _recent.ToState());

    private async Task PersistWorkspaceAsync(WorkspaceState workspace)
    {
        try
        {
            await _stateStore.SaveSettingsAsync(workspace.Settings).ConfigureAwait(false);
            await _stateStore.SaveGroupsAsync(workspace.Groups).ConfigureAwait(false);
            await _stateStore.SaveSessionAsync(workspace.Session).ConfigureAwait(false);
            await _stateStore.SaveRecentFilesAsync(workspace.Recent).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 工作階段狀態儲存失敗不應讓程式退出。
        }
    }

    private SessionState CreateSessionState()
    {
        var state = new SessionState { RootNodeId = _layoutRoot.Id, ActiveViewId = _activeViewId };
        AppendPaneState(_layoutRoot, state.Nodes);
        foreach (var view in _documents.Views.Where(view => view.Document.FilePath is not null))
        {
            state.Views.Add(new SessionViewState
            {
                ViewId = view.ViewId,
                Path = view.Document.FilePath!,
                SourceGroupId = view.SourceGroupId,
                PaneId = view.PaneId,
                CaretOffset = view.CaretOffset,
                HorizontalOffset = view.HorizontalOffset,
                VerticalOffset = view.VerticalOffset
            });
        }
        foreach (var window in _floatingWindows.Values)
        {
            // Only saved documents are restored, so a window holding nothing else is not worth recording.
            var viewIds = state.Views.Where(view => view.PaneId == window.PaneId).Select(view => view.ViewId).ToList();
            if (viewIds.Count == 0)
            {
                continue;
            }
            var bounds = window.WindowState == WindowState.Normal || window.RestoreBounds.IsEmpty
                ? new Rect(window.Left, window.Top, window.Width, window.Height)
                : window.RestoreBounds;
            state.FloatingWindows.Add(new FloatingWindowState
            {
                X = bounds.X,
                Y = bounds.Y,
                Width = bounds.Width,
                Height = bounds.Height,
                ViewIds = viewIds
            });
        }
        return state;
    }

    /// <returns>The floating windows to reopen, each with the pane id its restored views were given.</returns>
    private List<(FloatingWindowState Window, Guid PaneId)> RestoreViews(SessionState state)
    {
        var paneIds = PaneLayoutOperations.EnumeratePaneIds(_layoutRoot).ToHashSet();
        var pathCounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var idMap = new Dictionary<Guid, Guid>();

        // The session file records floating windows by the views they hold, not by pane, so each one
        // gets a fresh pane id here and its views are steered into it.
        var floating = new List<(FloatingWindowState Window, Guid PaneId)>();
        var floatingPaneByView = new Dictionary<Guid, Guid>();
        foreach (var window in state.FloatingWindows ?? new List<FloatingWindowState>())
        {
            if (window?.ViewIds is not { Count: > 0 } viewIds)
            {
                continue;
            }
            var paneId = Guid.NewGuid();
            floating.Add((window, paneId));
            foreach (var viewId in viewIds)
            {
                floatingPaneByView.TryAdd(viewId, paneId);
            }
        }

        foreach (var saved in state.Views ?? new List<SessionViewState>())
        {
            if (saved is null || string.IsNullOrWhiteSpace(saved.Path) || !File.Exists(saved.Path))
            {
                continue;
            }
            var paneId = floatingPaneByView.TryGetValue(saved.ViewId, out var floatingPaneId)
                ? floatingPaneId
                : paneIds.Contains(saved.PaneId) ? saved.PaneId : PaneLayoutOperations.GetFirstPaneId(_layoutRoot);
            var canonical = DocumentManager.CanonicalizePath(saved.Path);
            var newView = !pathCounts.Add(canonical);
            try
            {
                var view = _documents.OpenView(saved.Path, paneId, saved.SourceGroupId, newView);
                view.CaretOffset = saved.CaretOffset;
                view.HorizontalOffset = saved.HorizontalOffset;
                view.VerticalOffset = saved.VerticalOffset;
                AttachDocument(view.Document);
                idMap[saved.ViewId] = view.ViewId;

                // A restored document never goes through OpenPath, so without this the files you
                // actually have open would be the ones missing from the recent list.
                _recent.AddIfMissing(saved.Path, DateTime.UtcNow);
            }
            catch (IOException)
            {
                // 工作階段中已不存在的檔案略過，其他檔案照常還原。
            }
        }

        // The main window comes up in front, so the active view has to be one of its own.
        if (state.ActiveViewId is { } activeId && idMap.TryGetValue(activeId, out var restoredId) &&
            _documents.FindView(restoredId) is { } activeView && paneIds.Contains(activeView.PaneId))
        {
            _activeViewId = restoredId;
            _activePaneId = activeView.PaneId;
        }

        return floating;
    }

    private static void AppendPaneState(PaneLayoutNode node, ICollection<PaneNodeState> states)
    {
        if (node is PaneLayoutNode.EditorPane pane)
        {
            states.Add(new PaneNodeState { Id = pane.PaneId, IsSplit = false });
            return;
        }
        var split = (PaneLayoutNode.Split)node;
        states.Add(new PaneNodeState
        {
            Id = split.SplitId,
            IsSplit = true,
            Orientation = split.Orientation,
            Ratio = split.Ratio,
            FirstNodeId = split.First.Id,
            SecondNodeId = split.Second.Id
        });
        AppendPaneState(split.First, states);
        AppendPaneState(split.Second, states);
    }

    private static PaneLayoutNode? BuildLayoutFromState(SessionState state)
    {
        if (state.RootNodeId == Guid.Empty || state.Nodes.Count == 0)
        {
            return null;
        }
        var nodes = state.Nodes.ToDictionary(node => node.Id);
        return Build(state.RootNodeId, nodes, new HashSet<Guid>());

        static PaneLayoutNode? Build(Guid id, IReadOnlyDictionary<Guid, PaneNodeState> nodes, ISet<Guid> visiting)
        {
            if (!nodes.TryGetValue(id, out var state) || !visiting.Add(id))
            {
                return null;
            }
            if (!state.IsSplit)
            {
                return new PaneLayoutNode.EditorPane(state.Id);
            }
            if (state.FirstNodeId is not { } firstId || state.SecondNodeId is not { } secondId)
            {
                return null;
            }
            var first = Build(firstId, nodes, visiting);
            var second = Build(secondId, nodes, visiting);
            return first is null || second is null
                ? null
                : new PaneLayoutNode.Split(state.Id, state.Orientation, Math.Clamp(state.Ratio, 0.1, 0.9), first, second);
        }
    }

    private static bool TryFindPane(PaneLayoutNode node, Guid paneId, out PaneLayoutNode.EditorPane? pane)
    {
        if (node is PaneLayoutNode.EditorPane editor && editor.PaneId == paneId)
        {
            pane = editor;
            return true;
        }
        if (node is PaneLayoutNode.Split split && TryFindPane(split.First, paneId, out pane))
        {
            return true;
        }
        if (node is PaneLayoutNode.Split secondSplit && TryFindPane(secondSplit.Second, paneId, out pane))
        {
            return true;
        }
        pane = null;
        return false;
    }

    private static PaneLayoutNode ReplacePaneWithSplit(PaneLayoutNode node, Guid paneId, SplitOrientation orientation, Guid newPaneId)
    {
        if (node is PaneLayoutNode.EditorPane pane)
        {
            return pane.PaneId == paneId
                ? new PaneLayoutNode.Split(Guid.NewGuid(), orientation, 0.5, pane, new PaneLayoutNode.EditorPane(newPaneId))
                : pane;
        }
        var split = (PaneLayoutNode.Split)node;
        return new PaneLayoutNode.Split(
            split.SplitId,
            split.Orientation,
            split.Ratio,
            ReplacePaneWithSplit(split.First, paneId, orientation, newPaneId),
            ReplacePaneWithSplit(split.Second, paneId, orientation, newPaneId));
    }

    private static PaneLayoutNode UpdateSplitRatio(PaneLayoutNode node, Guid splitId, double ratio)
    {
        if (node is PaneLayoutNode.EditorPane)
        {
            return node;
        }
        var split = (PaneLayoutNode.Split)node;
        if (split.SplitId == splitId)
        {
            return split with { Ratio = Math.Clamp(ratio, 0.1, 0.9) };
        }
        return split with
        {
            First = UpdateSplitRatio(split.First, splitId, ratio),
            Second = UpdateSplitRatio(split.Second, splitId, ratio)
        };
    }

    private bool SaveDocumentSynchronously(DocumentSession document)
    {
        try
        {
            // A document that was never saved needs a path first, otherwise "Save" would do nothing.
            if (document.FilePath is null)
            {
                return SaveDocumentAsSynchronously(document);
            }

            // Closing with "Save" over an undecided external change asks again; only "keep local" writes,
            // and any other answer keeps the tab (or the app) open.
            if (!CheckExternalChange(document, askingAgain: true))
            {
                return false;
            }

            var result = WaitOffUiThread(() => _documents.SaveAsync(document));
            if (result.IsExternalConflict)
            {
                if (!CheckExternalChange(document, askingAgain: true))
                {
                    return false;
                }
                result = WaitOffUiThread(() => _documents.SaveAsync(document));
                if (result.IsExternalConflict)
                {
                    SetExternalPending(document, true);
                    return false;
                }
            }
            if (!result.Success)
            {
                ShowSaveError(result.ErrorMessage);
                return false;
            }
            ClearExternalState(document);
            return true;
        }
        catch (Exception exception)
        {
            ShowSaveError(exception);
            return false;
        }
    }

    private bool SaveDocumentAsSynchronously(DocumentSession document)
    {
        var dialog = new SaveFileDialog
        {
            Filter = _localization.SaveDocumentFilter,
            FileName = document.IsUntitled ? "untitled.md" : Path.GetFileName(document.FilePath),
            // Where the document already is, as on the Mac; Windows would open its last-used folder.
            InitialDirectory = document.IsUntitled ? null : Path.GetDirectoryName(document.FilePath),
            Title = _localization.Get("file.saveAs"),
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(DialogOwner) != true)
        {
            return false;
        }

        var path = dialog.FileName!;
        var result = WaitOffUiThread(() => _documents.SaveAsAsync(document, path));
        if (!result.Success)
        {
            ShowSaveError(DescribeSaveFailure(result));
            return false;
        }

        ClearExternalState(document);
        AttachDocument(document);
        RebuildGroupsTree();
        RefreshPaneHeaders();
        ScheduleSessionSave();
        UpdateStatus();
        return true;
    }

    /// <summary>Quitting called off: documents let go during it are back to normal, auto-save included.</summary>
    private void CancelQuit(CancelEventArgs e, IEnumerable<DocumentSession> discarded)
    {
        e.Cancel = true;
        foreach (var document in discarded)
        {
            _withdrawnSaves.TryRemove(document.SessionId, out _);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }
        // Scanned again after every answer, until no document is modified without the user letting it go:
        // one saved earlier may have changed again while another was being saved.
        var discarded = new HashSet<DocumentSession>();
        while (_documents.Documents.FirstOrDefault(candidate => candidate.IsModified && !discarded.Contains(candidate)) is { } document)
        {
            // Bring the document asked about to the front (its tab, and its floating window if it has
            // one), as on the Mac; the message names it as well.
            // A tab in the main window first, as OwnerFor picks; the same view decides focus and owner.
            var view = MainLayoutViews.FirstOrDefault(candidate => ReferenceEquals(candidate.Document, document))
                ?? _documents.Views.FirstOrDefault(candidate => ReferenceEquals(candidate.Document, document));
            var owner = view is null ? this : OwnerFor(view);
            if (view is not null)
            {
                FocusView(view);
            }
            if (owner.WindowState == WindowState.Minimized)
            {
                // Closed from the taskbar while minimized: the question must be on screen. Natively,
                // so a window minimized from maximized comes back maximized.
                WindowActivation.RestoreAndRaise(new WindowInteropHelper(owner).Handle);
                owner.Activate();
            }
            var choice = MessageDialogs.Show(
                owner,
                _localization,
                _localization.Get("dialog.unsavedTitle"),
                _localization.AboutDocument(document, _localization.Get("dialog.unsavedMessage")),
                _localization.Get("file.save"),
                _localization.Get("dialog.dontSave"),
                _localization.Get("dialog.cancel"));
            if (choice != 0 && choice != 1)
            {
                // Cancel button, Esc, or dismissing the dialog (-1) must never be treated as a confirmation.
                CancelQuit(e, discarded);
                return;
            }
            if (choice == 1)
            {
                discarded.Add(document);
                _withdrawnSaves[document.SessionId] = 0;
                continue;
            }
            if (!SaveDocumentSynchronously(document))
            {
                CancelQuit(e, discarded);
                return;
            }
        }

        _isClosing = true;
        _snapshotTimer?.Stop();
        _sessionSaveTimer?.Stop();
        foreach (var timer in _autoSaveTimers.Values)
        {
            timer.Stop();
        }
        foreach (var timer in _externalCheckTimers.Values)
        {
            timer.Stop();
        }
        _externalSweepTimer?.Stop();
        foreach (var watcher in _watchers.Values)
        {
            watcher.Dispose();
        }
        _previewWindows.CloseAll();
        // Read the workspace here on the UI thread; only the writing goes to the pool. Floating windows
        // are recorded before they close, so the next start brings them back.
        var workspace = CaptureWorkspace();
        foreach (var window in _floatingWindows.Values.ToArray())
        {
            window.CloseWithoutPrompt();
        }
        WaitOffUiThread(async () =>
        {
            await PersistWorkspaceAsync(workspace).ConfigureAwait(false);
            // A save already started (an auto-save, a Save As) finishes its write before teardown.
            await _documents.WaitForWritesAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            return true;
        });
        _documents.Dispose();
    }

    /// <summary>
    /// Runs an async save on the thread pool and blocks until it finishes. Blocking the UI thread on a task
    /// started from the UI thread hangs for good the moment any await in its chain resumes on the UI thread
    /// (DocumentManager.SaveAsAsync's own await does: closing a never-saved document with "Save" froze the
    /// app). A task started on the pool has no UI thread to come back to, so this wait always returns. The
    /// work must not touch UI objects; document events it raises are already marshalled by their handlers.
    /// </summary>
    private static T WaitOffUiThread<T>(Func<Task<T>> work) => Task.Run(work).GetAwaiter().GetResult();

}
