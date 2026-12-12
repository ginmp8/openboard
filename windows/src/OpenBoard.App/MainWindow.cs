using System.ComponentModel;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenBoard.Core;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;

namespace OpenBoard.App;

public sealed class MainWindow : Window
{
    public AppModel Model { get; }
    public AppSettings Settings => Model.Settings;
    public Launch Launch { get; }

    public Grid Root { get; } = new();
    public Canvas Overlay { get; } = new() { IsHitTestVisible = true };
    public SidebarView Sidebar { get; }
    public ThemeBackdrop Backdrop { get; }

    private readonly MenuBar menuBar = new();
    private readonly Grid titleBar = new() { Height = 48 };
    private readonly TextBlock titleBarName = Ui.Caption("OpenBoard");
    private readonly Grid body = new();
    private readonly ColumnDefinition sidebarColumn = new();
    private readonly Canvas sidebarHost = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly RectangleGeometry sidebarClip = new();
    private readonly FrameAnimation sidebarMotion = new();
    private readonly TranslateTransform sidebarPosition = new();
    private readonly Border pageCard = new();
    private readonly Grid pageGrid = new();
    private readonly ContentControl pageHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ColumnDefinition inspectorColumn = new() { Width = new GridLength(0) };
    private readonly TaskPanel taskPanel;
    private readonly HomeView home;
    private readonly ProjectView projectView;
    private readonly Presenter presenter;
    private readonly SearchPalette palette;
    private readonly Border edgePeek = new() { Width = 8, Background = Ui.Solid(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Left };
    private const double ScrollOrigin = 1800;
    private readonly ScrollViewer projectScrollSurface = new()
    {
        Background = Ui.Transparent,
        Opacity = 0,
        IsHitTestVisible = false,
        HorizontalScrollMode = ScrollMode.Enabled,
        VerticalScrollMode = ScrollMode.Enabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        IsTabStop = false,
        Content = new Border { Width = 6000, Height = 6000, Background = Ui.Transparent },
    };
    private bool resettingProjectScroll;
    private readonly ResizeGrip sidebarGrip = new();
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer backups = new() { Interval = TimeSpan.FromHours(1) };
    private bool renderQueued;
    private bool isPeeking;
    private bool hadDraft;
    private bool sidebarOpen;
    private double peekWidth;
    private double pageInset;
    private string? shownProjectId;
    private bool shownInspector;
    private SettingsWindow? settingsWindow;

    public MainWindow(AppModel model, Launch launch)
    {
        Model = model;
        Launch = launch;
        Title = "OpenBoard";
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base };
        AppIcon.Apply(this, Settings);
        RestoreBounds();
        Ui.IsDark = Settings.Choice(SettingKey.Appearance, AppAppearance.System) switch
        {
            AppAppearance.Light => false,
            AppAppearance.Dark => true,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
        };

        Backdrop = new ThemeBackdrop(this);
        Sidebar = new SidebarView(this);
        model.Pager = Sidebar.Pager;
        taskPanel = new TaskPanel(this);
        home = new HomeView(this);
        projectView = new ProjectView(this);
        presenter = new Presenter(this);
        palette = new SearchPalette(this);

        BuildLayout();
        ApplyAppearance();
        Content = Root;

        model.PropertyChanged += OnModelChanged;
        model.Reloaded += Invalidate;
        Settings.Changed += OnSettingChanged;
        Root.ActualThemeChanged += (_, _) =>
        {
            Ui.IsDark = Root.ActualTheme == ElementTheme.Dark;
            UpdateChromeTheme();
            RenderNow();
        };
        Root.Loaded += (_, _) =>
        {
            Ui.IsDark = Root.ActualTheme == ElementTheme.Dark;
            UpdateChromeTheme();
            RenderNow();
        };
        poll.Tick += (_, _) => model.PollOutsideChanges();
        poll.Start();
        backups.Tick += (_, _) => Backups.RunIfDue(model);
        backups.Start();
        if (!launch.IsTest) Backups.RunIfDue(model);
        Closed += (_, _) =>
        {
            SaveBounds();
            poll.Stop();
            backups.Stop();
            sidebarMotion.Stop();
            settingsWindow?.Close();
        };
        Activated += (_, e) =>
        {
            UpdateProjectScrollSurface(e.WindowActivationState != WindowActivationState.Deactivated && ShiftIsDown());
        };
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange) KeepMinimumSize();
            if (e.DidSizeChange || e.DidPositionChange) SaveBoundsSoon();
            if (e.DidPresenterChange) Invalidate();
        };
    }


    private void BuildLayout()
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Root.Children.Add(Backdrop.Element);
        Grid.SetRowSpan(Backdrop.Element, 2);

        var icon = new Image { Width = 16, Height = 16, Source = AppIcon.Source(Settings), Margin = new Thickness(16, 0, 10, 0) };
        menuBar.Margin = new Thickness(6, 0, 0, 0);
        menuBar.VerticalAlignment = VerticalAlignment.Center;
        menuBar.Id("menu-bar");
        var search = palette.TitleBarButton();
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        titleBar.Background = Ui.Solid(Colors.Transparent);
        titleBar.Children.Add(icon);
        Grid.SetColumn(titleBarName, 1);
        titleBar.Children.Add(titleBarName);
        Grid.SetColumn(menuBar, 2);
        titleBar.Children.Add(menuBar);
        Grid.SetColumn(search, 3);
        search.HorizontalAlignment = HorizontalAlignment.Center;
        titleBar.Children.Add(search);
        Root.Children.Add(titleBar);
        SetTitleBar(titleBar);
        titleBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        menuBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        search.SizeChanged += (_, _) => UpdateTitleBarRegions();

        sidebarOpen = Model.IsSidebarVisible;
        sidebarColumn.Width = new GridLength(sidebarOpen ? SidebarWidth : 0);
        body.ColumnDefinitions.Add(sidebarColumn);
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sidebarHost.Clip = sidebarClip;
        sidebarHost.SizeChanged += (_, e) =>
            sidebarClip.Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        body.SizeChanged += (_, e) => Sidebar.Element.Height = e.NewSize.Height;
        Sidebar.Element.Width = SidebarWidth;
        Sidebar.Element.RenderTransform = sidebarPosition;
        sidebarHost.Children.Add(Sidebar.Element);
        Grid.SetColumnSpan(sidebarHost, 2);
        Canvas.SetZIndex(sidebarHost, 4);
        body.Children.Add(sidebarHost);
        sidebarGrip.HorizontalAlignment = HorizontalAlignment.Right;
        sidebarGrip.Margin = new Thickness(0, 0, -4, 0);
        sidebarGrip.Resized += width =>
        {
            sidebarColumn.Width = new GridLength(Math.Clamp(width, OpenBoard.Core.Sidebar.MinWidth, OpenBoard.Core.Sidebar.MaxWidth));
            LayoutSidebar(sidebarColumn.Width.Value, sidebarColumn.Width.Value);
            if (Settings.Choice(SettingKey.ThemeTint, ThemeTint.Window) == ThemeTint.Sidebar) Backdrop.Render();
        };
        sidebarGrip.Finished += () => Settings.Set(SettingKey.SidebarWidth, sidebarColumn.Width.Value);
        sidebarGrip.CurrentWidth = () => sidebarColumn.Width.Value;
        body.Children.Add(sidebarGrip);
        Canvas.SetZIndex(sidebarGrip, 5);

        pageGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pageGrid.ColumnDefinitions.Add(inspectorColumn);
        pageGrid.Children.Add(pageHost);
        Grid.SetColumn(taskPanel.Element, 1);
        pageGrid.Children.Add(taskPanel.Element);
        pageCard.Child = pageGrid;
        pageCard.BorderThickness = new Thickness(1);
        Grid.SetColumn(pageCard, 1);
        body.Children.Add(pageCard);

        edgePeek.PointerEntered += (_, _) => Peek(true);
        Grid.SetColumnSpan(edgePeek, 2);
        body.Children.Add(edgePeek);
        Canvas.SetZIndex(edgePeek, 6);
        Grid.SetColumnSpan(projectScrollSurface, 2);
        Canvas.SetZIndex(projectScrollSurface, 7);
        body.Children.Add(projectScrollSurface);
        projectScrollSurface.Loaded += (_, _) => ResetProjectScroll();
        projectScrollSurface.SizeChanged += (_, _) =>
        {
            if (!projectScrollSurface.IsHitTestVisible) ResetProjectScroll();
        };
        projectScrollSurface.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            if (CanScrollProjects() && (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift) || ShiftIsDown()))
            {
                Sidebar.Pager.OnWheel(e, Root);
                e.Handled = true;
            }
        }), true);
        projectScrollSurface.ViewChanged += (_, e) =>
        {
            if (!projectScrollSurface.IsHitTestVisible) return;
            var x = projectScrollSurface.HorizontalOffset - ScrollOrigin;
            var y = projectScrollSurface.VerticalOffset - ScrollOrigin;
            if (resettingProjectScroll)
            {
                if (!e.IsIntermediate && Math.Abs(x) < 1 && Math.Abs(y) < 1) resettingProjectScroll = false;
                return;
            }
            var delta = Math.Abs(x) >= Math.Abs(y) ? x : y;
            if (Math.Abs(delta) >= 24) Sidebar.Pager.CommitShiftScroll(Math.Sign(delta));
            if (!e.IsIntermediate)
            {
                Sidebar.Pager.EndShiftScroll();
                ResetProjectScroll();
            }
        };

        Grid.SetRow(body, 1);
        Root.Children.Add(body);
        Grid.SetRowSpan(Overlay, 2);
        Root.Children.Add(Overlay);
        Commands.RegisterShortcuts(Root, this);
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, _) => UpdateProjectScrollSurface(ShiftIsDown())), true);
        Root.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, _) => UpdateProjectScrollSurface(ShiftIsDown())), true);
        Root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            if (!e.Handled && CanScrollProjects() && (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift) ||
                projectScrollSurface.IsHitTestVisible && ShiftIsDown()))
                Sidebar.Pager.OnWheel(e, Root);
        }), true);
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (Model.OpenPresentation is not null || Model.IsDragging || presenter.IsOpen || projectView.IsFilterOpen) return;
            var properties = e.GetCurrentPoint(Root).Properties;
            if (properties.IsXButton1Pressed)
            {
                Sidebar.ShowAdjacent(-1);
                e.Handled = true;
            }
            else if (properties.IsXButton2Pressed)
            {
                Sidebar.ShowAdjacent(1);
                e.Handled = true;
            }
        }), true);
    }

    private static bool ShiftIsDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down) ||
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftShift).HasFlag(CoreVirtualKeyStates.Down) ||
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightShift).HasFlag(CoreVirtualKeyStates.Down);

    private bool CanScrollProjects() => Settings.Bool(SettingKey.SwipeBetweenProjects) &&
        Model.OpenPresentation is null && !Model.IsDragging && !presenter.IsOpen && !projectView.IsFilterOpen &&
        (Root.XamlRoot is not { } xamlRoot || FocusManager.GetFocusedElement(xamlRoot) is not (TextBox or RichEditBox));

    private void UpdateProjectScrollSurface(bool shifted)
    {
        var active = shifted && CanScrollProjects();
        if (projectScrollSurface.IsHitTestVisible == active) return;
        projectScrollSurface.IsHitTestVisible = active;
        if (active)
        {
            ResetProjectScroll();
        }
        else
        {
            Sidebar.Pager.EndShiftScroll();
            ResetProjectScroll();
        }
    }

    private void ResetProjectScroll()
    {
        if (projectScrollSurface.ScrollableWidth <= 0 && projectScrollSurface.ScrollableHeight <= 0)
        {
            resettingProjectScroll = false;
            return;
        }
        var needsReset = Math.Abs(projectScrollSurface.HorizontalOffset - ScrollOrigin) >= 1 ||
            Math.Abs(projectScrollSurface.VerticalOffset - ScrollOrigin) >= 1;
        if (!needsReset)
        {
            resettingProjectScroll = false;
            return;
        }
        resettingProjectScroll = projectScrollSurface.ChangeView(ScrollOrigin, ScrollOrigin, null, true);
    }

    private double SidebarWidth => Math.Clamp(Settings.Double(SettingKey.SidebarWidth), OpenBoard.Core.Sidebar.MinWidth, OpenBoard.Core.Sidebar.MaxWidth);

    private void UpdateTitleBarRegions()
    {
        if (Content?.XamlRoot is not { } xamlRoot) return;
        var scale = xamlRoot.RasterizationScale;
        RectInt32 Rect(FrameworkElement element)
        {
            var bounds = element.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return new RectInt32((int)(bounds.X * scale), (int)(bounds.Y * scale), (int)(bounds.Width * scale), (int)(bounds.Height * scale));
        }
        var source = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        source.SetRegionRects(NonClientRegionKind.Passthrough, new[] { Rect(menuBar), Rect(palette.TitleBarButton()) });
    }

    public void UpdateChromeTheme()
    {
        var titleDark = Backdrop.TitleBarIsDark();
        titleBar.RequestedTheme = titleDark ? ElementTheme.Dark : ElementTheme.Light;
        var saved = Ui.IsDark;
        Ui.IsDark = titleDark;
        try
        {
            titleBarName.Foreground = Ui.TextPrimary;
            palette.UpdateTitleBarAppearance();
            var bar = AppWindow.TitleBar;
            bar.ButtonBackgroundColor = Colors.Transparent;
            bar.ButtonInactiveBackgroundColor = Colors.Transparent;
            bar.ButtonForegroundColor = Ui.TextPrimaryColor;
            bar.ButtonHoverBackgroundColor = Ui.IsDark ? Ui.Argb(0x15, 0xFF, 0xFF, 0xFF) : Ui.Argb(0x0F, 0, 0, 0);
            bar.ButtonHoverForegroundColor = Ui.TextPrimaryColor;
            bar.ButtonPressedBackgroundColor = Ui.IsDark ? Ui.Argb(0x0B, 0xFF, 0xFF, 0xFF) : Ui.Argb(0x0A, 0, 0, 0);
            bar.ButtonInactiveForegroundColor = Ui.IsDark ? Ui.Argb(0x5D, 0xFF, 0xFF, 0xFF) : Ui.Argb(0x5C, 0, 0, 0);
        }
        finally
        {
            Ui.IsDark = saved;
        }
    }


    public void Invalidate()
    {
        if (renderQueued) return;
        renderQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RenderNow);
    }

    public void RenderNow()
    {
        renderQueued = false;
        if (Model.OpenPresentation is not null) projectView.DismissFilters();
        Ui.OverlayTint = Settings.Bool(SettingKey.TintedOverlays) ? Backdrop.CurrentTheme().Base : null;
        if (!projectView.IsFilterOpen)
        {
            Commands.Fill(menuBar, this);
            Commands.RegisterShortcuts(Root, this);
        }
        var showsFrame = Settings.Bool(SettingKey.PageFrame)
            && !(AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
                 && Settings.Choice(SettingKey.PageFrameInFullScreen, FullScreenFrame.Keep) == FullScreenFrame.Hide);
        var frame = showsFrame ? Settings.Double(SettingKey.PageFrameWidth) : 0;
        var corner = showsFrame ? Settings.Double(SettingKey.PageCornerRadius) : 0;
        pageInset = frame;
        UpdateSidebarLayout();
        pageCard.CornerRadius = new CornerRadius(corner);
        pageCard.Background = Ui.Layer;
        pageCard.BorderBrush = showsFrame ? Ui.CardStroke : Ui.Transparent;
        pageCard.BorderThickness = new Thickness(showsFrame ? 1 : 0);

        Backdrop.Render();
        Sidebar.Render();
        if (Model.Destination.IsHome || Model.SelectedProject is null)
        {
            if (!ReferenceEquals(pageHost.Content, home.Element)) pageHost.Content = home.Element;
            home.Render();
        }
        else
        {
            if (!ReferenceEquals(pageHost.Content, projectView.Element)) pageHost.Content = projectView.Element;
            projectView.Render();
        }
        var projectId = Model.SelectedProject?.Id;
        if (projectId != shownProjectId)
        {
            shownProjectId = projectId;
            Motion.Reveal(pageHost, x: Sidebar.Pager.Direction * 16, y: 0, milliseconds: 210);
        }
        inspectorColumn.Width = new GridLength(Model.ShowsInspector ? 330 : 0);
        taskPanel.Render();
        if (Model.ShowsInspector && !shownInspector) Motion.Reveal(taskPanel.Element, x: 18, y: 0);
        shownInspector = Model.ShowsInspector;
        presenter.Sync();
        palette.Sync();
        UpdateProjectScrollSurface(ShiftIsDown());
    }

    private void UpdateSidebarLayout()
    {
        var open = Model.IsSidebarVisible;
        var width = SidebarWidth;
        if (sidebarOpen == open)
        {
            LayoutSidebar(sidebarMotion.IsRunning ? sidebarColumn.Width.Value : open ? width : 0, width);
            return;
        }

        sidebarOpen = open;
        if (isPeeking) Sidebar.Element.PointerExited -= EndPeek;
        var from = sidebarColumn.Width.Value;
        isPeeking = false;
        peekWidth = 0;
        var target = open ? width : 0;
        sidebarMotion.Start(240, progress =>
        {
            LayoutSidebar(from + (target - from) * progress, width);
            if (Settings.Choice(SettingKey.ThemeTint, ThemeTint.Window) == ThemeTint.Sidebar) Backdrop.Render();
        }, () => LayoutSidebar(target, width));
        LayoutSidebar(sidebarColumn.Width.Value, width);
    }

    private void LayoutSidebar(double pinnedWidth, double width)
    {
        var visible = Math.Max(pinnedWidth, peekWidth);
        sidebarColumn.Width = new GridLength(pinnedWidth);
        sidebarHost.Width = visible;
        sidebarHost.Visibility = visible > 0 ? Visibility.Visible : Visibility.Collapsed;
        sidebarPosition.X = visible - width;
        Sidebar.Element.Width = width;
        sidebarGrip.Visibility = sidebarOpen && !sidebarMotion.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        edgePeek.Visibility = !sidebarOpen && !sidebarMotion.IsRunning && !isPeeking &&
            Settings.Bool(SettingKey.SidebarAutoHides) ? Visibility.Visible : Visibility.Collapsed;
        pageCard.Margin = new Thickness(pageInset * (1 - pinnedWidth / width), 0, pageInset, pageInset);
    }

    internal double SidebarVisibleWidth => Math.Max(peekWidth, sidebarColumn.Width.Value);

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppModel.ErrorMessage):
                if (Model.ErrorMessage is { } message)
                {
                    Model.ErrorMessage = null;
                    LastError = message;
                    ShowError(message);
                }
                return;
            case nameof(AppModel.SearchQuery):
                return;
            case nameof(AppModel.IsSidebarVisible):
                UpdateSidebarLayout();
                if (!projectView.IsFilterOpen) Commands.Fill(menuBar, this);
                return;
            case nameof(AppModel.PreviewTheme):
                Backdrop.Render();
                Sidebar.ApplyTheme();
                return;
            case nameof(AppModel.ProjectDraft):
                var hasDraft = Model.ProjectDraft is not null;
                if (hasDraft == hadDraft)
                {
                    Backdrop.Render();
                    Sidebar.ApplyTheme();
                    NewProjectPage.Update(this);
                    return;
                }
                hadDraft = hasDraft;
                Invalidate();
                return;
            case nameof(AppModel.RenamingTaskId):
            case nameof(AppModel.RenamingProjectId):
                Invalidate();
                return;
            default:
                Invalidate();
                return;
        }
    }

    private void OnSettingChanged(string key)
    {
        if (key == SettingKey.Appearance)
        {
            ApplyAppearance();
            return;
        }
        if (key == SettingKey.Accent)
        {
            Accent.Apply(Application.Current.Resources, Settings);
            RebuildForTheme();
            return;
        }
        if (key is SettingKey.AppIcon or SettingKey.AppIconLook)
        {
            AppIcon.Apply(this, Settings);
            return;
        }
        if (key is SettingKey.LastProjectId or SettingKey.LastBackupAt or SettingKey.WindowBounds or SettingKey.SidebarWidth) return;
        Invalidate();
    }

    private void ApplyAppearance()
    {
        Root.RequestedTheme = Settings.Choice(SettingKey.Appearance, AppAppearance.System) switch
        {
            AppAppearance.Light => ElementTheme.Light,
            AppAppearance.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        if (settingsWindow?.Content is FrameworkElement settingsRoot) settingsRoot.RequestedTheme = Root.RequestedTheme;
    }

    private void RebuildForTheme()
    {
        var theme = Root.RequestedTheme;
        Root.RequestedTheme = theme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        Root.RequestedTheme = theme;
        RenderNow();
    }


    private void Peek(bool show)
    {
        if (Model.IsSidebarVisible || isPeeking == show) return;
        isPeeking = show;
        if (show)
        {
            Sidebar.Element.PointerExited += EndPeek;
        }
        var from = peekWidth;
        var width = SidebarWidth;
        var target = show ? width : 0;
        sidebarMotion.Start(190, progress =>
        {
            peekWidth = from + (target - from) * progress;
            LayoutSidebar(0, width);
            if (Settings.Choice(SettingKey.ThemeTint, ThemeTint.Window) == ThemeTint.Sidebar) Backdrop.Render();
        }, () => LayoutSidebar(0, width));
        LayoutSidebar(0, width);
    }

    private void EndPeek(object sender, PointerRoutedEventArgs e)
    {
        Sidebar.Element.PointerExited -= EndPeek;
        Peek(false);
    }


    public string? LastError { get; set; }

    public void ShowError(string message) => presenter.ShowError(message);

    public void OpenSettings()
    {
        if (settingsWindow is null)
        {
            settingsWindow = new SettingsWindow(this);
            settingsWindow.Closed += (_, _) => settingsWindow = null;
        }
        settingsWindow.Activate();
    }

    public void OpenSettings(SettingsTab tab, string? settingId = null)
    {
        OpenSettings();
        settingsWindow?.Reveal(tab, settingId);
    }

    public void ShowAbout() => _ = presenter.Alert("About OpenBoard",
        $"Version {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}\n\nA local project manager. Your data stays in\n{Model.StorePath}");

    public void ShowAgentGuide() => _ = presenter.Alert("Agents and the openboard command",
        "OpenBoard ships an openboard command next to the app. Agents read and change work items with it, or with its MCP server:\n\n" +
        "claude mcp add openboard -- openboard mcp\n\nTurn on Settings › General › “Add openboard to PATH” to use it from any terminal. " +
        "Every change shows in the app within a second, and each edit is kept in the work item's History.");

    public Task<bool> Confirm(string title, string message, string confirm, bool destructive = true) =>
        presenter.Confirm(title, message, confirm, destructive);

    public Task<ContentDialogResult> ShowDialog(ContentDialog dialog) => presenter.ShowDialog(dialog);

    public nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);


    private void KeepMinimumSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored }) return;
        var scale = Content?.XamlRoot?.RasterizationScale ?? 1;
        var size = AppWindow.Size;
        var width = Math.Max(size.Width, (int)(800 * scale));
        var height = Math.Max(size.Height, (int)(560 * scale));
        if (width != size.Width || height != size.Height) AppWindow.Resize(new SizeInt32(width, height));
    }

    private DispatcherTimer? boundsTimer;

    private void SaveBoundsSoon()
    {
        boundsTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        boundsTimer.Stop();
        boundsTimer.Tick -= OnBoundsTimer;
        boundsTimer.Tick += OnBoundsTimer;
        boundsTimer.Start();
    }

    private void OnBoundsTimer(object? sender, object e)
    {
        boundsTimer?.Stop();
        SaveBounds();
    }

    private void SaveBounds()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        Settings.Set(SettingKey.WindowBounds, string.Create(CultureInfo.InvariantCulture, $"{position.X},{position.Y},{size.Width},{size.Height},{(maximized ? 1 : 0)}"));
    }

    private void RestoreBounds()
    {
        var parts = Settings.String(SettingKey.WindowBounds).Split(',');
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        if (parts.Length >= 4 && parts.Take(4).All(part => int.TryParse(part, out _)))
        {
            var values = parts.Take(4).Select(int.Parse).ToArray();
            var width = Math.Clamp(values[2], 800, Math.Max(800, display.Width));
            var height = Math.Clamp(values[3], 560, Math.Max(560, display.Height));
            var x = Math.Clamp(values[0], display.X - width + 100, display.X + display.Width - 100);
            var y = Math.Clamp(values[1], display.Y, display.Y + display.Height - 100);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            if (parts.Length >= 5 && parts[4] == "1" && AppWindow.Presenter is OverlappedPresenter overlapped) overlapped.Maximize();
        }
        else
        {
            var scale = (double)display.Height / 1000;
            var width = Math.Min(display.Width - 80, (int)(1320 * Math.Max(1, scale)));
            var height = Math.Min(display.Height - 80, (int)(840 * Math.Max(1, scale)));
            AppWindow.MoveAndResize(new RectInt32(display.X + (display.Width - width) / 2, display.Y + (display.Height - height) / 2, width, height));
        }
    }
}

public sealed class ResizeGrip : Grid
{
    public event Action<double>? Resized;
    public event Action? Finished;
    public Func<double> CurrentWidth { get; set; } = () => 0;
    private double startX;
    private double startWidth;
    private bool dragging;

    public ResizeGrip()
    {
        Width = 8;
        Background = new SolidColorBrush(Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        this.Id("sidebar-resize");
        PointerPressed += (_, e) =>
        {
            dragging = CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(null).Position.X;
            startWidth = CurrentWidth();
            e.Handled = true;
        };
        PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            Resized?.Invoke(startWidth + e.GetCurrentPoint(null).Position.X - startX);
        };
        PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            ReleasePointerCapture(e.Pointer);
            Finished?.Invoke();
        };
    }
}
