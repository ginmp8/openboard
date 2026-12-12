using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using OpenBoard.Core;
using Windows.Foundation;
using Windows.System;

namespace OpenBoard.App;

public sealed class BoardView
{
    public const double LaneSpacing = 12;
    public const double MinLaneWidth = 240;
    public const double MaxLaneWidth = 380;
    private const double AddLaneWidth = 36;
    private const double EdgeZone = 64;
    private const double EdgeStep = 22;

    private readonly MainWindow shell;
    private readonly Grid root = new() { Background = Ui.Solid(Microsoft.UI.Colors.Transparent) };
    private readonly ScrollViewer scroll = new()
    {
        HorizontalScrollMode = ScrollMode.Enabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollMode = ScrollMode.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };
    private readonly StackPanel lanesPanel = new() { Orientation = Orientation.Horizontal, Spacing = LaneSpacing, Padding = new Thickness(16) };
    private readonly Dictionary<string, (Lane Lane, StackPanel Items, ScrollViewer Scroll, Border Column)> laneViews = new();
    private readonly Dictionary<string, double> laneOffsets = new();
    private bool addingLane;
    private Drag? drag;
    private readonly FrameAnimation landing = new();
    private bool rendering;

    public FrameworkElement Element => root;
    private AppModel Model => shell.Model;
    private AppSettings Settings => shell.Settings;

    public BoardView(MainWindow shell)
    {
        this.shell = shell;
        scroll.Content = lanesPanel;
        root.Children.Add(scroll);
        root.Id("board", "Kanban board");
        root.SizeChanged += (_, _) => FitLanes();
        root.Unloaded += (_, _) => CancelDrag();
        root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) => MoveDrag(e)), true);
        root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) => Release(e)), true);
        root.PointerCaptureLost += (_, e) => CaptureLost(e);
        root.Tapped += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, root) || ReferenceEquals(e.OriginalSource, lanesPanel) || ReferenceEquals(e.OriginalSource, scroll)) Model.SelectedTaskId = null;
        };
        root.IsTabStop = true;
        root.KeyDown += (_, e) =>
        {
            if (e.OriginalSource is TextBox) return;
            if (e.Key == VirtualKey.Delete && Model.SelectedTask is { } task)
            {
                Model.RequestDelete(task);
                e.Handled = true;
            }
            if (e.Key == VirtualKey.Escape)
            {
                Model.SelectedTaskId = null;
                e.Handled = true;
            }
        };
    }

    private List<Lane> Columns => Settings.Bool(SettingKey.ShowBacklogColumn) ? Model.Lanes.ToList() : Model.BoardLanes;

    private double LaneWidth(int count)
    {
        var room = root.ActualWidth - lanesPanel.Padding.Left - lanesPanel.Padding.Right
            - LaneSpacing * count - AddLaneWidth;
        return Math.Clamp(room / Math.Max(1, count), MinLaneWidth, MaxLaneWidth);
    }

    private void FitLanes()
    {
        if (drag is not null) return;
        var width = LaneWidth(laneViews.Count);
        foreach (var view in laneViews.Values) view.Column.Width = width;
        if (lanesPanel.Children.LastOrDefault() is TextBox entry) entry.Width = width;
    }

    public void Render()
    {
        if (drag is not null) return;
        rendering = true;
        try
        {
            foreach (var (id, view) in laneViews) laneOffsets[id] = view.Scroll.VerticalOffset;
            var horizontal = scroll.HorizontalOffset;
            laneViews.Clear();
            lanesPanel.Children.Clear();
            var columns = Columns;
            var width = LaneWidth(columns.Count);
            foreach (var lane in columns) lanesPanel.Children.Add(LaneColumn(lane, width));
            lanesPanel.Children.Add(AddLaneColumn(width));
            if (horizontal > 0) scroll.ChangeView(horizontal, null, null, true);
        }
        finally
        {
            rendering = false;
        }
    }


    private FrameworkElement LaneColumn(Lane lane, double width)
    {
        var cutoff = Settings.Choice(SettingKey.DoneWindow, DoneWindow.Month).CutoffMillis();
        var tasks = Model.VisibleTasks(lane, cutoff);
        var hidden = lane.Status == TaskStatus.Done ? Model.TasksIn(lane).Count(Model.MatchesFilters) - tasks.Count : 0;
        var density = Settings.Choice(SettingKey.Density, CardDensity.Comfortable);
        var spacing = density.Spacing();
        var adding = Model.AddingTaskInLaneId == lane.Id;
        var onTop = Settings.Choice(SettingKey.NewTaskPosition, NewTaskPosition.Bottom) == NewTaskPosition.Top;

        var items = new StackPanel { Spacing = spacing, Padding = new Thickness(8, 0, 8, 8) };
        if (adding && onTop) items.Children.Add(NewTaskField(lane));
        foreach (var task in tasks) items.Children.Add(Card(task));
        if (adding && !onTop) items.Children.Add(NewTaskField(lane));
        if (tasks.Count == 0 && !adding)
        {
            items.Children.Add(new Border
            {
                MinHeight = 64,
                CornerRadius = new CornerRadius(6),
                BorderBrush = Ui.Divider,
                BorderThickness = new Thickness(1),
                Child = Ui.Text(Model.HasActiveFilters ? "No matching tasks" : "Drop tasks here", 13, null, Ui.TextTertiary).Center(),
                Tag = "empty",
            });
        }
        if (!adding)
        {
            var add = new Button
            {
                Content = Ui.Row(8, Ui.Icon("", 12, Ui.TextSecondary), Ui.Text("New task", 12, FontWeights.Medium, Ui.TextSecondary)),
                Background = Ui.Transparent,
                BorderBrush = Ui.Transparent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(6, 4, 6, 4),
                Tag = "add",
            }.Id($"lane-new-task-{lane.Name}", $"New task in {lane.Name}");
            add.Click += (_, _) => Model.AddingTaskInLaneId = lane.Id;
            items.Children.Add(add);
        }
        if (hidden > 0)
        {
            var window = Settings.Choice(SettingKey.DoneWindow, DoneWindow.Month);
            items.Children.Add(Ui.Caption($"{hidden} older hidden · {window.Title().ToLowerInvariant()} shown", Ui.TextTertiary).Margin(4, 0, 4, 0));
        }

        var laneScroll = new ScrollViewer
        {
            Content = items,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollMode = ScrollMode.Disabled,
        };
        if (laneOffsets.TryGetValue(lane.Id, out var offset) && offset > 0) laneScroll.Loaded += (_, _) => laneScroll.ChangeView(null, offset, null, true);
        var column = new Border
        {
            Width = width,
            CornerRadius = new CornerRadius(8),
            Background = Ui.SubtleSecondary,
            BorderBrush = Ui.CardStroke,
            BorderThickness = new Thickness(1),
            Child = Ui.Rows("auto,*", LaneHeader(lane, tasks.Count), laneScroll),
            VerticalAlignment = VerticalAlignment.Stretch,
        }.Id($"lane-{lane.Name}", lane.Name);
        column.ContextFlyout = LaneMenu(lane);
        laneViews[lane.Id] = (lane, items, laneScroll, column);
        return column;
    }

    private FrameworkElement LaneHeader(Lane lane, int count)
    {
        var badge = new Border
        {
            MinWidth = 20,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = Ui.SubtleSecondary,
            Padding = new Thickness(6, 0, 6, 0),
            Child = Ui.Text(count.ToString(CultureInfo.InvariantCulture), 11, FontWeights.SemiBold, Ui.TextSecondary).Center(),
        };
        var add = Ui.IconButton("", $"Add a task to {lane.Name}", () => Model.AddingTaskInLaneId = lane.Id, 12).Id($"lane-add-{lane.Name}");
        var more = Ui.IconButton("", "Lane options", () => { }, 12).Id($"lane-menu-{lane.Name}");
        more.Flyout = LaneMenu(lane);
        var header = Ui.Columns("auto,auto,auto,*,auto,auto",
            Parts.StatusIcon(lane.Status).Margin(0, 0, 8, 0),
            Ui.Text(lane.Name, 14, FontWeights.SemiBold).Margin(0, 0, 8, 0),
            badge, null, add, more);
        header.Margin = new Thickness(12, 8, 6, 6);
        return header;
    }

    private MenuFlyout LaneMenu(Lane lane)
    {
        var menu = Ui.Menu();
        menu.Items.Add(Ui.Item("Rename…", () => Model.LaneBeingRenamed = lane, "", "lane-rename"));
        if (lane.Status == TaskStatus.Backlog) return menu;
        var countsAs = Ui.Submenu("Counts As", "", Names.BoardKinds.Select(status =>
            (MenuFlyoutItemBase)Ui.Radio(status.Title(), $"counts-{lane.Id}", lane.Status == status, () => Model.SetLaneStatus(status, lane))).ToArray());
        countsAs.Items.Add(Ui.Separator());
        countsAs.Items.Add(Ui.Header("Tasks in this lane count as this status in"));
        countsAs.Items.Add(Ui.Header("progress, Home, and completion dates."));
        menu.Items.Add(countsAs);
        menu.Items.Add(Ui.Separator());
        menu.Items.Add(Ui.Item("Move Left", () => Model.MoveLane(lane, -1), "", "lane-move-left", Model.CanMoveLane(lane, -1)));
        menu.Items.Add(Ui.Item("Move Right", () => Model.MoveLane(lane, 1), "", "lane-move-right", Model.CanMoveLane(lane, 1)));
        menu.Items.Add(Ui.Separator());
        menu.Items.Add(Ui.Item("Delete Lane…", () => Model.LanePendingDeletion = lane, "", "lane-delete"));
        return menu;
    }

    private FrameworkElement AddLaneColumn(double width)
    {
        if (addingLane)
        {
            var box = new TextBox { PlaceholderText = "Lane name", Width = width }.Id("add-lane-name");
            var done = false;
            void Finish(bool save)
            {
                if (done) return;
                done = true;
                addingLane = false;
                if (save && box.Text.Trim().Length > 0) Model.CreateLane(box.Text.Trim());
                shell.Invalidate();
            }
            box.KeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter) { Finish(true); e.Handled = true; }
                if (e.Key == VirtualKey.Escape) { Finish(false); e.Handled = true; }
            };
            box.LostFocus += (_, _) =>
            {
                if (!rendering) Finish(true);
            };
            box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
            return box.Align(vertical: VerticalAlignment.Top);
        }
        var button = new Button
        {
            Content = Ui.Icon("", 14),
            Width = AddLaneWidth,
            Height = AddLaneWidth,
            VerticalAlignment = VerticalAlignment.Top,
            Padding = new Thickness(0),
        }.Tip("Add Lane").Id("add-lane");
        button.Click += (_, _) =>
        {
            addingLane = true;
            shell.Invalidate();
        };
        return button;
    }

    private FrameworkElement NewTaskField(Lane lane)
    {
        var box = new TextBox { PlaceholderText = "Task title", AcceptsReturn = false }.Id($"new-task-field-{lane.Name}");
        var finished = false;
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                var title = box.Text.Trim();
                if (title.Length == 0)
                {
                    finished = true;
                    Model.AddingTaskInLaneId = null;
                    return;
                }
                finished = true;
                Model.AddTask(title, lane);
            }
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                finished = true;
                Model.AddingTaskInLaneId = null;
            }
        };
        box.LostFocus += (_, _) =>
        {
            if (finished || rendering || box.XamlRoot is null) return;
            finished = true;
            var title = box.Text.Trim();
            if (title.Length > 0) Model.AddTask(title, lane);
            Model.AddingTaskInLaneId = null;
        };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        return box;
    }


    public FrameworkElement Card(TaskItem task, bool isGhost = false)
    {
        var density = Settings.Choice(SettingKey.Density, CardDensity.Comfortable);
        var selected = !isGhost && Model.SelectedTaskId == task.Id;
        var labels = Model.LabelsOf(task);
        var module = Model.ModuleOf(task);
        var showsPriority = Settings.Bool(SettingKey.ShowPriority) && task.Priority != Priority.None;
        var showsDue = Settings.Bool(SettingKey.ShowDueDate) && task.DueDate is not null;
        var showsLabels = Settings.Bool(SettingKey.ShowLabels) && labels.Count > 0;
        var showsModule = Settings.Bool(SettingKey.ShowModule) && module is not null;
        var isDone = task.Status == TaskStatus.Done;

        var column = new StackPanel { Spacing = density.Spacing() };
        if (Settings.Bool(SettingKey.ShowTaskId))
        {
            column.Children.Add(Ui.Row(6, Parts.KindIcon(task.Kind, 12), Ui.Text(Model.Identifier(task), 11, FontWeights.Medium, Ui.TextSecondary)));
        }
        if (!isGhost && Model.RenamingTaskId == task.Id)
        {
            column.Children.Add(TitleField(task));
        }
        else
        {
            var title = new TextBlock
            {
                Text = task.Title,
                FontSize = 14,
                FontWeight = FontWeights.Medium,
                Foreground = isDone ? Ui.TextSecondary : Ui.TextPrimary,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (!isGhost)
            {
                title.Tapped += (_, e) =>
                {
                    if (drag is not null) return;
                    Model.ClickTitle(task);
                    e.Handled = true;
                };
            }
            column.Children.Add(title);
        }
        if (showsPriority || showsDue || showsLabels || showsModule || task.AgentSession.Holds())
        {
            var chips = new FlowPanel { Spacing = 4 };
            if (showsPriority) chips.Children.Add(Parts.Chip(Parts.PriorityIcon(task.Priority, 11), task.Priority.Title()));
            if (showsLabels)
            {
                if (labels.Count > 2)
                {
                    chips.Children.Add(Parts.Chip(Ui.Dot(Ui.Token(labels[0].Color), 7), $"{labels.Count} labels", tip: string.Join(", ", labels.Select(label => label.Name))));
                }
                else
                {
                    foreach (var label in labels) chips.Children.Add(Parts.LabelChip(label));
                }
            }
            if (showsModule && module is not null) chips.Children.Add(Parts.Chip(Ui.Icon("", 11, Ui.TextSecondary), module.Name, tip: $"Module: {module.Name}"));
            if (showsDue && task.DueDate is { } due) chips.Children.Add(Parts.DueChip(due, isDone));
            if (task.AgentSession.Holds()) chips.Children.Add(Parts.AgentChip(task));
            column.Children.Add(chips);
        }

        var style = Settings.Choice(SettingKey.CardStyle, CardStyle.Glass);
        var card = new WorkItemCard
        {
            Children = { column },
            Padding = new Thickness(density.Padding()),
            CornerRadius = new CornerRadius(6),
            Background = style == CardStyle.Solid ? Ui.SolidLayer : Ui.CardBackground,
            BorderBrush = selected ? Ui.Accent : Ui.CardStroke,
            BorderThickness = new Thickness(selected ? 2 : 1),
            Tag = task.Id,
        };
        if (isGhost)
        {
            var baseColor = ((SolidColorBrush)Ui.SolidLayer).Color;
            var theme = shell.Backdrop.CurrentTheme();
            card.Background = Ui.HexBrush(Hsb.Mix(Ui.ToHex(baseColor), theme.Base, theme.Intensity * 0.25));
            card.BorderBrush = Ui.SurfaceStroke;
            card.Shadow = new ThemeShadow();
            card.Translation = new System.Numerics.Vector3(0, 0, 24);
            return card;
        }
        card.Id($"card-{Model.Identifier(task)}", task.Title);
        card.Activate = () =>
        {
            if (drag is not null) return;
            Model.SelectedTaskId = task.Id;
            root.Focus(FocusState.Programmatic);
        };
        card.PointerEntered += (_, _) =>
        {
            if (!selected && drag is null) card.BorderBrush = Ui.SurfaceStroke;
        };
        card.PointerExited += (_, _) =>
        {
            if (!selected) card.BorderBrush = Ui.CardStroke;
        };
        card.Tapped += (_, _) => card.Activate?.Invoke();
        card.DoubleTapped += (_, _) => Model.OpenInSheet(task);
        card.ContextFlyout = Parts.TaskMenu(shell, task);
        card.PointerPressed += (_, e) => Press(card, task, e);
        return card;
    }

    private sealed class WorkItemCard : Grid
    {
        public Action? Activate { get; set; }

        protected override AutomationPeer OnCreateAutomationPeer() =>
            Activate is null ? base.OnCreateAutomationPeer() : new CardPeer(this);

        private sealed class CardPeer(WorkItemCard card) : FrameworkElementAutomationPeer(card), IInvokeProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

            protected override object GetPatternCore(PatternInterface patternInterface) =>
                patternInterface == PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);

            public void Invoke() => card.DispatcherQueue.TryEnqueue(() => card.Activate?.Invoke());
        }
    }

    private FrameworkElement TitleField(TaskItem task)
    {
        var box = new TextBox { Text = task.Title, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.Medium }.Id("card-rename");
        var done = false;
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                done = true;
                e.Handled = true;
                Model.RenameTask(task, box.Text);
            }
            if (e.Key == VirtualKey.Escape)
            {
                done = true;
                e.Handled = true;
                Model.RenamingTaskId = null;
            }
        };
        box.LostFocus += (_, _) =>
        {
            if (done || rendering) return;
            done = true;
            Model.RenameTask(task, box.Text);
        };
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };
        return box;
    }


    private sealed class Drag
    {
        public required TaskItem Task;
        public required WorkItemCard Card;
        public required Point Start;
        public required Point Grab;
        public required Pointer Pointer;
        public required UIElement CaptureOwner;
        public FrameworkElement? Ghost;
        public Border? Placeholder;
        public string? TargetLane;
        public int Slot;
        public bool Lifted;
        public bool Landing;
    }

    private void Press(WorkItemCard card, TaskItem task, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(card);
        if (!point.Properties.IsLeftButtonPressed || drag is not null || Model.RenamingTaskId == task.Id) return;
        drag = new Drag
        {
            Task = task,
            Card = card,
            Start = e.GetCurrentPoint(shell.Overlay).Position,
            Grab = point.Position,
            Pointer = e.Pointer,
            CaptureOwner = card,
        };
        if (!card.CapturePointer(e.Pointer)) drag = null;
    }

    private void MoveDrag(PointerRoutedEventArgs e)
    {
        if (drag is not { Landing: false } current || current.Pointer.PointerId != e.Pointer.PointerId) return;
        var position = e.GetCurrentPoint(shell.Overlay).Position;
        if (!current.Lifted)
        {
            if (Math.Abs(position.X - current.Start.X) < 4 && Math.Abs(position.Y - current.Start.Y) < 4) return;
            current.CaptureOwner = root;
            current.Card.ReleasePointerCapture(e.Pointer);
            if (!root.CapturePointer(e.Pointer))
            {
                drag = null;
                return;
            }
            Lift();
        }
        if (current.Ghost is { } ghost)
        {
            Canvas.SetLeft(ghost, position.X - current.Grab.X);
            Canvas.SetTop(ghost, position.Y - current.Grab.Y);
        }
        AutoScroll(position);
        UpdateTarget(position);
    }

    private void Lift()
    {
        if (drag is null) return;
        drag.Lifted = true;
        Model.IsDragging = true;
        if (Motion.Enabled)
        {
            foreach (var lane in laneViews.Values)
                lane.Items.ChildrenTransitions = new TransitionCollection { new RepositionThemeTransition { IsStaggeringEnabled = false } };
        }
        var ghost = Card(drag.Task, isGhost: true);
        ghost.Width = drag.Card.ActualWidth;
        ghost.IsHitTestVisible = false;
        ghost.Id("drag-ghost");
        shell.Overlay.Children.Add(ghost);
        drag.Ghost = ghost;
        drag.Card.Opacity = 0;
        drag.Placeholder = new Border
        {
            Height = Math.Max(drag.Card.ActualHeight, 44),
            CornerRadius = new CornerRadius(6),
            BorderBrush = Ui.Accent,
            BorderThickness = new Thickness(1.5),
            Background = Ui.Solid(Ui.AccentColor with { A = 0x16 }),
            Tag = "placeholder",
        }.Id("drop-placeholder");
    }

    private void UpdateTarget(Point position)
    {
        if (drag?.Placeholder is not { } placeholder) return;
        var viewport = scroll.TransformToVisual(shell.Overlay).TransformBounds(new Rect(0, 0, scroll.ActualWidth, scroll.ActualHeight));
        if (!viewport.Contains(position))
        {
            ResetDropSlot(drag);
            return;
        }
        string? laneId = null;
        var bestDistance = double.MaxValue;
        foreach (var (id, view) in laneViews)
        {
            var bounds = view.Column.TransformToVisual(shell.Overlay).TransformBounds(new Rect(0, 0, view.Column.ActualWidth, view.Column.ActualHeight));
            if (position.X >= bounds.Left - LaneSpacing / 2 && position.X <= bounds.Right + LaneSpacing / 2)
            {
                laneId = id;
                break;
            }
            var centerX = bounds.Left + bounds.Width / 2;
            var distance = Math.Abs(position.X - centerX);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                laneId = id;
            }
        }
        if (laneId is null)
        {
            ResetDropSlot(drag);
            return;
        }
        var items = laneViews[laneId].Items;
        var slot = 0;
        foreach (var child in items.Children.OfType<WorkItemCard>())
        {
            if (child.Tag is not string id || id == drag.Task.Id) continue;
            var bounds = child.TransformToVisual(shell.Overlay).TransformBounds(new Rect(0, 0, child.ActualWidth, child.ActualHeight));
            if (position.Y > bounds.Top + bounds.Height / 2) slot++;
        }
        if (laneId == drag.TargetLane && slot == drag.Slot && placeholder.Parent is not null) return;
        drag.TargetLane = laneId;
        drag.Slot = slot;
        (placeholder.Parent as Panel)?.Children.Remove(placeholder);
        var index = items.Children.Count;
        var seen = 0;
        for (var i = 0; i < items.Children.Count; i++)
        {
            var child = items.Children[i];
            if (child is TextBox) continue;
            if (child is WorkItemCard { Tag: string id })
            {
                if (id == drag.Task.Id) continue;
                if (seen == slot)
                {
                    index = i;
                    break;
                }
                seen++;
                continue;
            }
            index = i;
            break;
        }
        items.Children.Insert(Math.Min(index, items.Children.Count), placeholder);
        drag.Card.Visibility = Visibility.Collapsed;
    }

    private static void ResetDropSlot(Drag current)
    {
        current.TargetLane = null;
        if (current.Placeholder?.Parent is Panel panel) panel.Children.Remove(current.Placeholder);
        current.Card.Visibility = Visibility.Visible;
    }

    private void CancelDrag()
    {
        if (drag is not { } current) return;
        drag = null;
        landing.Stop();
        current.CaptureOwner.ReleasePointerCapture(current.Pointer);
        ResetDropSlot(current);
        current.Card.Opacity = 1;
        if (current.Ghost is { } ghost) shell.Overlay.Children.Remove(ghost);
        Model.IsDragging = false;
    }

    private void AutoScroll(Point position)
    {
        var bounds = scroll.TransformToVisual(shell.Overlay).TransformBounds(new Rect(0, 0, scroll.ActualWidth, scroll.ActualHeight));
        if (!bounds.Contains(position)) return;
        if (position.X < bounds.Left + EdgeZone)
        {
            var ratio = Math.Clamp((bounds.Left + EdgeZone - position.X) / EdgeZone, 0.25, 1.5);
            scroll.ChangeView(Math.Max(0, scroll.HorizontalOffset - EdgeStep * ratio), null, null, true);
        }
        else if (position.X > bounds.Right - EdgeZone)
        {
            var ratio = Math.Clamp((position.X - (bounds.Right - EdgeZone)) / EdgeZone, 0.25, 1.5);
            scroll.ChangeView(scroll.HorizontalOffset + EdgeStep * ratio, null, null, true);
        }
        if (drag?.TargetLane is { } laneId && laneViews.TryGetValue(laneId, out var laneView))
        {
            var laneBounds = laneView.Scroll.TransformToVisual(shell.Overlay).TransformBounds(new Rect(0, 0, laneView.Scroll.ActualWidth, laneView.Scroll.ActualHeight));
            if (position.Y < laneBounds.Top + EdgeZone)
            {
                laneView.Scroll.ChangeView(null, Math.Max(0, laneView.Scroll.VerticalOffset - EdgeStep), null, true);
            }
            else if (position.Y > laneBounds.Bottom - EdgeZone)
            {
                laneView.Scroll.ChangeView(null, laneView.Scroll.VerticalOffset + EdgeStep, null, true);
            }
        }
    }

    private void Release(PointerRoutedEventArgs e)
    {
        if (drag is not { } current || current.Pointer.PointerId != e.Pointer.PointerId) return;
        if (current.Lifted)
        {
            UpdateTarget(e.GetCurrentPoint(shell.Overlay).Position);
            Land();
        }
        else drag = null;
        current.CaptureOwner.ReleasePointerCapture(e.Pointer);
    }

    private void CaptureLost(PointerRoutedEventArgs e)
    {
        if (drag is not { Landing: false } current || !ReferenceEquals(e.OriginalSource, current.CaptureOwner) ||
            current.Pointer.PointerId != e.Pointer.PointerId) return;
        if (!current.Lifted)
        {
            drag = null;
            return;
        }
        ResetDropSlot(current);
        Land();
    }

    private void Land()
    {
        if (drag is not { Landing: false, Ghost: { } ghost } current) return;
        current.Landing = true;
        root.UpdateLayout();
        var target = current.Placeholder is { Parent: not null } slot
            ? slot.TransformToVisual(shell.Overlay).TransformPoint(new Point(0, 0))
            : current.Card.TransformToVisual(shell.Overlay).TransformPoint(new Point(0, 0));
        var from = new Point(Canvas.GetLeft(ghost), Canvas.GetTop(ghost));
        landing.Start(185, progress =>
        {
            Canvas.SetLeft(ghost, from.X + (target.X - from.X) * progress);
            Canvas.SetTop(ghost, from.Y + (target.Y - from.Y) * progress);
        }, () => Finish(current));
    }

    private void Finish(Drag finished)
    {
        drag = null;
        Model.IsDragging = false;
        if (finished.TargetLane is { } laneId && laneViews.TryGetValue(laneId, out var view))
        {
            var lane = view.Lane;
            var others = Model.TasksIn(lane).Where(task => task.Id != finished.Task.Id).ToList();
            var visible = Model.VisibleTasks(lane, Settings.Choice(SettingKey.DoneWindow, DoneWindow.Month).CutoffMillis())
                .Where(task => task.Id != finished.Task.Id).ToList();
            var index = finished.Slot >= visible.Count ? others.Count : others.FindIndex(task => task.Id == visible[finished.Slot].Id);
            var unchanged = lane.Id == finished.Task.LaneId && Model.TasksIn(lane).ToList().FindIndex(task => task.Id == finished.Task.Id) == index;
            if (!unchanged) Model.MoveTask(finished.Task.Id, lane, index);
        }
        shell.RenderNow();
        if (finished.Ghost is { } ghost) shell.Overlay.Children.Remove(ghost);
    }
}

public sealed class FlowPanel : Panel
{
    public double Spacing { get; set; } = 4;

    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > availableSize.Width)
            {
                y += line + Spacing;
                x = 0;
                line = 0;
            }
            x += size.Width + Spacing;
            line = Math.Max(line, size.Height);
            widest = Math.Max(widest, x - Spacing);
        }
        return new Size(double.IsInfinity(availableSize.Width) ? widest : Math.Min(widest, availableSize.Width), y + line);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, line = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > finalSize.Width)
            {
                y += line + Spacing;
                x = 0;
                line = 0;
            }
            child.Arrange(new Rect(x, y, Math.Min(size.Width, finalSize.Width), size.Height));
            x += size.Width + Spacing;
            line = Math.Max(line, size.Height);
        }
        return finalSize;
    }
}
