namespace OpenBoard.Core;

public static class SeedData
{
    private sealed record Seed(string Title)
    {
        public Priority Priority { get; init; }
        public int? Due { get; init; }
        public string Notes { get; init; } = "";
        public string[] Labels { get; init; } = Array.Empty<string>();
        public TaskKind Kind { get; init; } = TaskKind.Task;
        public string? Module { get; init; }
    }

    public const string AboutNotes =
        "Short bio, photo, and **links** to past work.\n\n- [x] Draft the bio\n- [ ] Pick a photo\n- Link the _portfolio_ and set `og:image`\n\n```yaml\nname: Release\non:\n  push:\n    tags: [\"v*\"]  # every version tag\n```";

    public static void FillIfEmpty(ProjectStore store)
    {
        if (store.Projects(true).Count > 0) return;

        var website = store.CreateProject("Personal Website");
        store.UpdateProject(website with { Key = "WEB", Icon = "globe", ThemeColors = new() { "#6E5BF0", "#C45BD8" }, ThemeGrain = 25 });
        store.CreateLane(website.Id, "Review", TaskStatus.Doing);
        var labels = new Dictionary<string, TaskLabel>
        {
            ["Design"] = store.CreateLabel(website.Id, "Design", "pink"),
            ["Bug"] = store.CreateLabel(website.Id, "Bug", "red"),
            ["Content"] = store.CreateLabel(website.Id, "Content", "teal"),
        };
        var modules = new Dictionary<string, Module>
        {
            ["Launch"] = store.CreateModule(website.Id, "Launch", "Everything the site needs before it goes public."),
            ["Portfolio"] = store.CreateModule(website.Id, "Portfolio", "Case studies and project pages."),
            ["Blog"] = store.CreateModule(website.Id, "Blog", "Posts, RSS, and the newsletter."),
        };
        Fill(store, website, labels, modules, new()
        {
            [TaskStatus.Backlog] = new[]
            {
                new Seed("Dark mode for the blog") { Labels = new[] { "Design" }, Kind = TaskKind.Feature, Module = "Blog" },
                new Seed("Newsletter sign-up form") { Priority = Priority.Low, Kind = TaskKind.Feature, Module = "Blog" },
                new Seed("Write a post about the move to Rust") { Due = 12, Labels = new[] { "Content" }, Module = "Blog" },
            },
            [TaskStatus.Todo] = new[]
            {
                new Seed("Fix the HTTPS redirect loop") { Priority = Priority.Urgent, Due = -2, Labels = new[] { "Bug" }, Kind = TaskKind.Bug, Module = "Launch" },
                new Seed("Draft three case studies for the portfolio") { Priority = Priority.Medium, Due = 5, Labels = new[] { "Content" }, Module = "Portfolio" },
                new Seed("Compress hero images") { Priority = Priority.Low, Kind = TaskKind.Improvement, Module = "Launch" },
            },
            [TaskStatus.Doing] = new[]
            {
                new Seed("Write the About page") { Priority = Priority.High, Due = 0, Notes = AboutNotes, Labels = new[] { "Content" }, Module = "Launch" },
            },
            [TaskStatus.Done] = new[]
            {
                new Seed("Pick a font pairing") { Labels = new[] { "Design" }, Module = "Launch" },
                new Seed("Sketch the homepage layout") { Labels = new[] { "Design", "Content" }, Kind = TaskKind.Feature, Module = "Launch" },
            },
        });
        if (store.Lanes(website.Id).FirstOrDefault(lane => lane.Name == "Review") is not { } review) return;
        var contact = store.CreateTask(review.Id, "Contact page copy", false);
        store.SetTaskLabels(contact.Id, new[] { labels["Content"].Id });
        store.PinItem(PinKind.Task, contact.Id);
        // An agent holds the In Progress card, so cards and the task panel show who has it.
        if (store.Tasks(website.Id).FirstOrDefault(task => task.Title == "Write the About page") is { } about)
            store.ClaimTask(about.Id, "claude");
        store.PinItem(PinKind.Module, modules["Launch"].Id);

        var reading = store.CreateProject("Reading List");
        store.UpdateProject(reading with { Key = "READ", Icon = "book", ThemeColors = new() { "#3D8BF2", "#5FD3C6" } });
        Fill(store, reading, new(), new(), new()
        {
            [TaskStatus.Backlog] = new[] { new Seed("“Thinking in Systems”"), new Seed("“The Mom Test”") },
            [TaskStatus.Todo] = new[] { new Seed("Notes on “Deep Work”") { Priority = Priority.Medium, Due = 1 } },
            [TaskStatus.Doing] = new[] { new Seed("Finish “Shape Up”") },
            [TaskStatus.Done] = new[] { new Seed("“The Pragmatic Programmer”") },
        });

        var move = store.CreateProject("Apartment Move");
        store.UpdateProject(move with { Key = "HOME", Icon = "house", ThemeColors = new() { "#F2A65A", "#E8736B" }, ThemeMode = ThemeMode.Dark });
        Fill(store, move, new(), new(), new()
        {
            [TaskStatus.Todo] = new[] { new Seed("Book the movers") { Priority = Priority.High, Due = 3 }, new Seed("Change mailing address") { Due = 14 } },
            [TaskStatus.Backlog] = new[] { new Seed("Return the old keys") },
        });
    }

    private static void Fill(ProjectStore store, Project project, Dictionary<string, TaskLabel> labels,
        Dictionary<string, Module> modules, Dictionary<TaskStatus, Seed[]> seeds)
    {
        var lanes = store.Lanes(project.Id);
        foreach (var status in new[] { TaskStatus.Backlog, TaskStatus.Todo, TaskStatus.Doing, TaskStatus.Done })
        {
            if (lanes.FirstOrDefault(lane => lane.Status == status) is not { } lane || !seeds.TryGetValue(status, out var list)) continue;
            foreach (var seed in list)
            {
                var task = store.CreateTask(lane.Id, seed.Title, false);
                store.UpdateTask(task with
                {
                    Priority = seed.Priority,
                    DueDate = seed.Due is { } due ? Day.DaysFromToday(due) : null,
                    Notes = seed.Notes,
                    Kind = seed.Kind,
                    ModuleId = seed.Module is { } name && modules.TryGetValue(name, out var module) ? module.Id : null,
                });
                var ids = seed.Labels.Where(labels.ContainsKey).Select(name => labels[name].Id).ToList();
                if (ids.Count > 0) store.SetTaskLabels(task.Id, ids);
            }
        }
    }
}
