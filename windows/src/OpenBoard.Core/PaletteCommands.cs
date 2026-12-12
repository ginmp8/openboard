namespace OpenBoard.Core;

public sealed record PaletteCommand(string Id, string Title, string Glyph, string? Shortcut, string Keywords, Action<AppModel> Run)
{
    public bool Matches(IEnumerable<string> words)
    {
        var haystack = Split(Title + " " + Keywords);
        return words.All(word => haystack.Any(part => part.StartsWith(word, StringComparison.Ordinal)));
    }

    private static List<string> Split(string text)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) current.Append(c);
            else if (current.Length > 0)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) parts.Add(current.ToString());
        return parts;
    }

    public static string[] Words(string query) =>
        query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static List<PaletteCommand> Matching(AppModel model, string query)
    {
        var words = Words(query);
        return words.Length == 0 ? new List<PaletteCommand>() : Available(model).Where(command => command.Matches(words)).ToList();
    }

    public static List<PaletteCommand> Available(AppModel model)
    {
        PaletteCommand C(string id, string title, string glyph, string? shortcut, string keywords, Action<AppModel> run) =>
            new(id, title, glyph, shortcut, keywords, run);
        var commands = new List<PaletteCommand>
        {
            C("new-task", "New Work Item…", "", "Ctrl+N", "create add task issue", m => m.BeginNewTask()),
            C("new-project", "New Project…", "", "Ctrl+Shift+N", "create add space", m => m.BeginNewProject()),
            C("home", "Go to Home", "", "Ctrl+0", "", m => m.Destination = Destination.Home),
            C("all-projects", "All Projects…", "", "Ctrl+P", "list switch go projects", m => m.ShowProjectList()),
            C("manage", "Manage Projects…", "", "Ctrl+Alt+P", "archive restore reorder", m => m.IsManagingProjects = true),
            C("sidebar", model.IsSidebarVisible ? "Hide Sidebar" : "Show Sidebar", "", "Ctrl+S", "toggle", m => m.ToggleSidebar()),
            C("frame", model.ShowsPageFrame ? "Hide Page Frame" : "Show Page Frame", "", "Ctrl+Alt+F", "toggle border window",
                m => m.ShowsPageFrame = !m.ShowsPageFrame),
        };

        if (model.SpaceProject is { } project)
        {
            var name = project.Name;
            commands.AddRange(new[]
            {
                C("theme", $"Edit Theme of {name}…", "", "Ctrl+Shift+T", "color colour gradient grain", m => m.EditTheme(project)),
                C("icon", $"Change Icon of {name}…", "", "Ctrl+Alt+I", "emoji symbol", m => m.ChangeIcon(project)),
                C("rename-project", $"Rename {name}", "", "Ctrl+Alt+R", "project", m => m.BeginRename(project)),
                C("settings", $"Project Settings for {name}…", "", "Ctrl+Alt+,", "key labels", m => m.ProjectBeingEdited = project),
                C("module", $"New Module in {name}…", "", "Ctrl+Alt+M", "create", m => m.NewModule(project)),
                C("archived-items", $"Archived Work Items in {name}…", "", null, "restore", m => m.ArchiveProjectId = project.Id),
                C("archive", $"Archive {name}", "", "Ctrl+Alt+A", "", m => m.ArchiveProject(project)),
            });
            for (var index = 0; index < ProjectTabs.All.Length; index++)
            {
                var tab = ProjectTabs.All[index];
                commands.Add(C($"tab-{tab}", $"Go to {tab.Title()}", tab.Glyph(), $"Ctrl+{index + 1}", name, m =>
                {
                    m.Destination = Destination.Project(project.Id);
                    m.ProjectTab = tab;
                }));
            }
            foreach (var layout in new[] { WorkLayout.Kanban, WorkLayout.List })
            {
                commands.Add(C($"layout-{AppSettings.RawValue(layout)}", $"Show Work Items as {layout.Title()}", layout.Glyph(), null,
                    "board view layout", m =>
                    {
                        m.Settings.Set(SettingKey.WorkLayout, layout);
                        m.Destination = Destination.Project(project.Id);
                        m.ProjectTab = ProjectTab.WorkItems;
                    }));
            }
        }

        foreach (var other in model.Projects)
        {
            commands.Add(C($"switch-{other.Id}", $"Switch to {other.Name}", "", null, other.Key + " project space",
                m => m.Pager.Show(other.Id, m)));
        }

        if (model.SelectedTask is { } task)
        {
            var id = model.Identifier(task);
            var pinned = model.IsPinned(PinKind.Task, task.Id, task.ProjectId);
            commands.AddRange(new[]
            {
                C("task-rename", $"Rename {id}", "", "Ctrl+Shift+R", "title task", m => m.RenamingTaskId = task.Id),
                C("task-done", $"Mark {id} as Done", "", "Ctrl+Enter", "complete finish close", m => m.SetTaskStatus(TaskStatus.Done, task)),
                C("task-pin", pinned ? $"Unpin {id} from Sidebar" : $"Pin {id} to Sidebar", "", null, "task", m =>
                {
                    if (m.IsPinned(PinKind.Task, task.Id, task.ProjectId)) m.Unpin(PinKind.Task, task.Id);
                    else m.PinItem(PinKind.Task, task.Id);
                }),
                C("task-archive", $"Archive {id}", "", null, "hide remove task", m => m.ArchiveTask(task)),
                C("task-delete", $"Delete {id}…", "", null, "remove task", m => m.RequestDelete(task)),
            });
            if (task.AgentSession.Holds())
                commands.Add(C("task-release", $"Release {id} from {task.Agent}", "\uE945", "Ctrl+Alt+L", "agent claim unclaim",
                    m => m.ReleaseTask(task)));
            foreach (var lane in model.LanesFor(task.ProjectId).Where(lane => lane.Id != task.LaneId))
            {
                commands.Add(C($"task-lane-{lane.Id}", $"Move {id} to {lane.Name}", lane.Status.Glyph(), null, "status lane",
                    m => m.MoveTask(task.Id, lane, 0)));
            }
            foreach (var priority in Names.Priorities.Where(priority => priority != task.Priority))
            {
                commands.Add(C($"task-priority-{priority}", $"Set {id} Priority to {priority.Title()}", "", null,
                    "urgent important", m => m.SetPriority(priority, task)));
            }
        }
        return commands;
    }
}
