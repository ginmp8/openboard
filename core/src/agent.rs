//! What agents use: the `openboard` command and its MCP server (`openboard mcp`) both call `call`
//! with a tool name and JSON arguments, and get JSON back. Everything goes through `ProjectStore`, so
//! agents follow the same rules as the app and every edit lands in the task's history.
//!
//! Agents name things the way people see them: projects by key (`WEB`), tasks by id (`WEB-12`), lanes
//! by name or status ("In Progress", "doing"), labels and modules by name.

use std::sync::Arc;

use serde_json::{Map, Value, json};

use crate::error::CoreError;
use crate::model::{
    AgentSession, Lane, Module, Priority, Project, TaskItem, TaskKind, TaskLabel, TaskStatus, normalize_agent,
};
use crate::store::ProjectStore;

const AGENTS_MD: &str = include_str!("../../AGENTS.md");
/// Where the guide ends in `AGENTS.md`; what follows is for people and agents changing OpenBoard's code.
const GUIDE_END: &str = "<!-- The app's built-in guide";

/// The guide for agents, shown by `openboard help` and sent to MCP clients when they connect: the
/// first part of `AGENTS.md`, up to its marker line.
pub fn guide() -> &'static str {
    AGENTS_MD.split(GUIDE_END).next().unwrap_or(AGENTS_MD).trim_end()
}

/// One tool: its name, what it does, and its JSON Schema, for `tools/list`.
pub struct Tool {
    pub name: &'static str,
    pub description: &'static str,
    pub schema: fn() -> Value,
}

/// The tools MCP clients see. Deleting is left out on purpose: agents archive, which the user can undo
/// in the app. The command has `delete` with `--yes`.
pub const TOOLS: &[Tool] = &[
    Tool {
        name: "set_project_repository",
        description: "Link a project's local Git working tree. Empty path unlinks; resolved task commits remain intact. Paths are local and not exported.",
        schema: || json!({"type":"object", "properties":{"project":{"type":"string"}, "path":{"type":"string"}}, "required":["project","path"]}),
    },
    Tool {
        name: "list_projects",
        description: "List the projects with their keys (WEB in WEB-12), task counts, lanes, labels, and modules.",
        schema: || json!({ "type": "object", "properties": {} }),
    },
    Tool {
        name: "list_tasks",
        description: "List a project's work items, optionally only one status or lane, label, module, agent, or agent session. Done items are left out unless include_done is true.",
        schema: || {
            json!({
                "type": "object",
                "properties": {
                    "project": { "type": "string", "description": "Project key, like WEB" },
                    "status": { "type": "string", "description": "Lane name or status: backlog, todo, doing, done" },
                    "label": { "type": "string" },
                    "module": { "type": "string" },
                    "agent": { "type": "string", "description": "Only items this agent holds or held last, like claude" },
                    "session": { "type": "string", "enum": ["working", "blocked", "idle"], "description": "Only items in this agent session (agent_session works too)" },
                    "include_done": { "type": "boolean" },
                    "archived": { "type": "boolean", "description": "List the archived work items instead" }
                },
                "required": ["project"]
            })
        },
    },
    Tool {
        name: "get_task",
        description: "Get one work item by id (WEB-12), with its notes and its change history.",
        schema: || json!({ "type": "object", "properties": { "id": { "type": "string" } }, "required": ["id"] }),
    },
    Tool {
        name: "search_tasks",
        description: "Search work items in every project. Every word must match the title, notes, id, labels, module, or project.",
        schema: || {
            json!({
                "type": "object",
                "properties": { "query": { "type": "string" }, "limit": { "type": "integer" } },
                "required": ["query"]
            })
        },
    },
    Tool {
        name: "create_task",
        description: "Create a work item. Lands in the first To Do lane unless status names another lane.",
        schema: || {
            json!({
                "type": "object",
                "properties": {
                    "project": { "type": "string", "description": "Project key, like WEB" },
                    "title": { "type": "string" },
                    "notes": { "type": "string" },
                    "status": { "type": "string", "description": "Lane name or status: backlog, todo, doing, done" },
                    "priority": { "type": "string", "enum": ["none", "low", "medium", "high", "urgent"] },
                    "type": { "type": "string", "enum": ["task", "bug", "feature", "improvement"] },
                    "due": { "type": "string", "description": "YYYY-MM-DD" },
                    "commit_id": { "type": "string", "description": "Abbreviated/full hexadecimal Git object ID; empty clears" },
                    "labels": { "type": "array", "items": { "type": "string" } },
                    "module": { "type": "string" },
                    "top": { "type": "boolean", "description": "Put it at the top of the lane" }
                },
                "required": ["project", "title"]
            })
        },
    },
    Tool {
        name: "update_task",
        description: "Change a work item. Only the fields given change. due or module set to an empty string clears them. labels replaces all labels; add_labels and remove_labels change some. append_notes adds a paragraph to the notes.",
        schema: || {
            json!({
                "type": "object",
                "properties": {
                    "id": { "type": "string", "description": "Task id, like WEB-12" },
                    "title": { "type": "string" },
                    "notes": { "type": "string" },
                    "append_notes": { "type": "string" },
                    "status": { "type": "string", "description": "Lane name or status: backlog, todo, doing, done" },
                    "priority": { "type": "string", "enum": ["none", "low", "medium", "high", "urgent"] },
                    "type": { "type": "string", "enum": ["task", "bug", "feature", "improvement"] },
                    "due": { "type": "string", "description": "YYYY-MM-DD, or empty to clear" },
                    "commit_id": { "type": "string", "description": "Abbreviated/full hexadecimal Git object ID; empty clears" },
                    "labels": { "type": "array", "items": { "type": "string" } },
                    "add_labels": { "type": "array", "items": { "type": "string" } },
                    "remove_labels": { "type": "array", "items": { "type": "string" } },
                    "module": { "type": "string", "description": "Module name, or empty to clear" },
                    "agent_session": { "type": "string", "enum": ["working", "blocked"], "description": "For an item you hold: blocked when you're stuck, working when you go on. Needs agent" },
                    "agent": { "type": "string", "description": "Your agent name, with agent_session" },
                    "claim": { "type": "string", "description": "The claim key claim_task gave you, with agent_session: refused for another agent's claim or another session's" }
                },
                "required": ["id"]
            })
        },
    },
    Tool {
        name: "claim_task",
        description: "Claim a work item before working on it, so no other agent takes it: it moves to In Progress and holds your agent name. Refused while another agent holds it (working or blocked), unless force is true for a claim an agent left behind. Two sessions with the same name are kept apart: the answer's claim is a key for this session only. Keep it and pass it to release_task and to update_task with agent_session; passing it here again resumes your claim (back to working in In Progress), while a claim without it is refused like another agent's.",
        schema: || {
            json!({
                "type": "object",
                "properties": {
                    "id": { "type": "string", "description": "Task id, like WEB-12" },
                    "agent": { "type": "string", "description": "Your agent name, like claude or codex" },
                    "claim": { "type": "string", "description": "Your claim key from an earlier claim_task, to resume it; leave out for a new claim" },
                    "force": { "type": "boolean", "description": "Take it over from another agent" }
                },
                "required": ["id", "agent"]
            })
        },
    },
    Tool {
        name: "release_task",
        description: "Hand a work item back without finishing it, so another agent can claim it. It stays in its lane. Moving an item to done releases it too.",
        schema: || {
            json!({
                "type": "object",
                "properties": {
                    "id": { "type": "string", "description": "Task id, like WEB-12" },
                    "agent": { "type": "string", "description": "Your agent name: refused if another agent holds the item" },
                    "claim": { "type": "string", "description": "The claim key claim_task gave you: refused for another session's claim" }
                },
                "required": ["id", "agent", "claim"]
            })
        },
    },
    Tool {
        name: "archive_task",
        description: "Archive a work item: it leaves the board, lists, and search but is kept, with its history, until restored. Use this instead of deleting duplicates or dropped work.",
        schema: || json!({ "type": "object", "properties": { "id": { "type": "string" } }, "required": ["id"] }),
    },
    Tool {
        name: "restore_task",
        description: "Bring an archived work item back to the board, in the lane it left.",
        schema: || json!({ "type": "object", "properties": { "id": { "type": "string" } }, "required": ["id"] }),
    },
];

/// Runs one tool. `delete_task` is here too, for the command; MCP clients don't see it.
pub fn call(store: &Arc<ProjectStore>, tool: &str, args: &Value) -> Result<Value, CoreError> {
    let args = Args(args.as_object().cloned().unwrap_or_default());
    match tool {
        "set_project_repository" => {
            let project = project_by_key(store, &args.required("project")?)?;
            let path = args.text("path").ok_or_else(|| CoreError::invalid("path is required (empty unlinks)"))?;
            store.set_project_repository(project.id.clone(), Some(path))?;
            Ok(json!({"project":project.key, "repository":store.project_repository(project.id)?}))
        }
        "list_projects" => list_projects(store),
        "list_tasks" => list_tasks(store, &args),
        "get_task" => get_task(store, &args),
        "search_tasks" => search_tasks(store, &args),
        "create_task" => create_task(store, &args),
        "update_task" => update_task(store, &args),
        "claim_task" => claim_task(store, &args),
        "release_task" => release_task(store, &args),
        "archive_task" => archive_task(store, &args),
        "restore_task" => restore_task(store, &args),
        "delete_task" => delete_task(store, &args),
        other => Err(CoreError::invalid(format!("Unknown tool '{other}'."))),
    }
}

struct Args(Map<String, Value>);

impl Args {
    fn text(&self, key: &str) -> Option<String> {
        match self.0.get(key)? {
            Value::String(text) => Some(text.clone()),
            Value::Null => Some(String::new()),
            other => Some(other.to_string()),
        }
    }

    fn required(&self, key: &str) -> Result<String, CoreError> {
        self.text(key)
            .filter(|text| !text.trim().is_empty())
            .ok_or_else(|| CoreError::invalid(format!("'{key}' is required.")))
    }

    /// A name given as a JSON string. Missing or null is `None`; any other type, or a blank string,
    /// is refused, so `agent: true` or `agent: ""` never stands for an agent.
    fn name(&self, key: &str) -> Result<Option<String>, CoreError> {
        match self.0.get(key) {
            None | Some(Value::Null) => Ok(None),
            Some(Value::String(text)) if !text.trim().is_empty() => Ok(Some(text.clone())),
            Some(_) => Err(CoreError::invalid(format!("'{key}' takes a name, like claude."))),
        }
    }

    fn flag(&self, key: &str) -> bool {
        self.0.get(key).and_then(Value::as_bool).unwrap_or(false)
    }

    fn list(&self, key: &str) -> Option<Vec<String>> {
        match self.0.get(key)? {
            Value::Array(items) => Some(items.iter().filter_map(|item| item.as_str().map(str::to_string)).collect()),
            Value::String(text) => {
                Some(text.split(',').map(|part| part.trim().to_string()).filter(|p| !p.is_empty()).collect())
            }
            _ => None,
        }
    }
}

/// A project with what's needed to read its tasks.
struct Context {
    project: Project,
    lanes: Vec<Lane>,
    labels: Vec<TaskLabel>,
    modules: Vec<Module>,
}

impl Context {
    fn load(store: &ProjectStore, project: Project) -> Result<Self, CoreError> {
        Ok(Context {
            lanes: store.lanes(project.id.clone())?,
            labels: store.labels(project.id.clone())?,
            modules: store.modules(project.id.clone())?,
            project,
        })
    }

    fn task_json(&self, task: &TaskItem, full: bool) -> Value {
        let lane = self.lanes.iter().find(|lane| lane.id == task.lane_id);
        let mut value = json!({
            "id": format!("{}-{}", self.project.key, task.number),
            "title": task.title,
            "status": lane.map(|lane| lane.status.as_str()).unwrap_or(task.status.as_str()),
            "lane": lane.map(|lane| lane.name.as_str()).unwrap_or(""),
            "type": task.kind.as_str(),
            "priority": task.priority.as_str(),
            "due": task.due_date,
            "commit_id": task.commit_id,
            "commit_date": task.commit_date,
            "labels": task.label_ids.iter()
                .filter_map(|id| self.labels.iter().find(|label| &label.id == id).map(|label| label.name.clone()))
                .collect::<Vec<_>>(),
            "module": task.module_id.as_ref()
                .and_then(|id| self.modules.iter().find(|module| &module.id == id).map(|module| module.name.clone())),
        });
        if task.archived_at.is_some() {
            value["archived"] = json!(true);
        }
        if !task.agent.is_empty() {
            value["agent"] = json!(task.agent);
        }
        if task.agent_session != AgentSession::None {
            value["agent_session"] = json!(task.agent_session.as_str());
        }
        if full {
            value["project"] = json!(self.project.name);
            value["notes"] = json!(task.notes);
            value["created_at"] = json!(task.created_at);
            value["completed_at"] = json!(task.completed_at);
        } else if !task.notes.is_empty() {
            value["has_notes"] = json!(true);
        }
        value
    }

    /// A lane by name ("In Progress") or status word ("doing", "to do", "done").
    fn lane(&self, wanted: &str) -> Result<&Lane, CoreError> {
        let wanted = wanted.trim().to_lowercase();
        if let Some(lane) = self.lanes.iter().find(|lane| lane.name.to_lowercase() == wanted) {
            return Ok(lane);
        }
        let status = match wanted.replace(['-', '_'], " ").as_str() {
            "backlog" => Some(TaskStatus::Backlog),
            "todo" | "to do" => Some(TaskStatus::Todo),
            "doing" | "in progress" | "started" => Some(TaskStatus::Doing),
            "done" | "complete" | "completed" | "closed" => Some(TaskStatus::Done),
            _ => None,
        };
        status.and_then(|status| self.lanes.iter().find(|lane| lane.status == status)).ok_or_else(|| {
            let names: Vec<&str> = self.lanes.iter().map(|lane| lane.name.as_str()).collect();
            CoreError::invalid(format!("No lane '{wanted}' in {}. Lanes: {}.", self.project.key, names.join(", ")))
        })
    }

    /// For filtering: the lane with this name, or every lane with this status ("doing" is In Progress
    /// and Review).
    fn lanes_matching(&self, wanted: &str) -> Result<Vec<String>, CoreError> {
        let lane = self.lane(wanted)?;
        if lane.name.eq_ignore_ascii_case(wanted.trim()) {
            return Ok(vec![lane.id.clone()]);
        }
        Ok(self.lanes.iter().filter(|other| other.status == lane.status).map(|other| other.id.clone()).collect())
    }

    fn label_ids(&self, names: &[String]) -> Result<Vec<String>, CoreError> {
        names
            .iter()
            .map(|name| {
                self.labels
                    .iter()
                    .find(|label| label.name.eq_ignore_ascii_case(name.trim()))
                    .map(|label| label.id.clone())
                    .ok_or_else(|| {
                        let known: Vec<&str> = self.labels.iter().map(|label| label.name.as_str()).collect();
                        CoreError::invalid(format!(
                            "No label '{name}' in {}. Labels: {}.",
                            self.project.key,
                            if known.is_empty() { "none yet".to_string() } else { known.join(", ") }
                        ))
                    })
            })
            .collect()
    }

    fn module_id(&self, name: &str) -> Result<Option<String>, CoreError> {
        if name.trim().is_empty() {
            return Ok(None);
        }
        self.modules
            .iter()
            .find(|module| module.name.eq_ignore_ascii_case(name.trim()))
            .map(|module| Some(module.id.clone()))
            .ok_or_else(|| {
                let known: Vec<&str> = self.modules.iter().map(|module| module.name.as_str()).collect();
                CoreError::invalid(format!(
                    "No module '{name}' in {}. Modules: {}.",
                    self.project.key,
                    if known.is_empty() { "none yet".to_string() } else { known.join(", ") }
                ))
            })
    }
}

fn project_by_key(store: &ProjectStore, key: &str) -> Result<Project, CoreError> {
    let projects = store.projects(true)?;
    projects
        .iter()
        .find(|project| project.key.eq_ignore_ascii_case(key.trim()))
        .or_else(|| projects.iter().find(|project| project.name.eq_ignore_ascii_case(key.trim())))
        .cloned()
        .ok_or_else(|| {
            let keys: Vec<String> =
                projects.iter().filter(|p| !p.archived).map(|p| format!("{} ({})", p.key, p.name)).collect();
            let known = if keys.is_empty() { "none yet; create one in the app".to_string() } else { keys.join(", ") };
            CoreError::invalid(format!("No project '{key}'. Projects: {known}."))
        })
}

/// `WEB-12` → the project's context and the task.
fn find_task(store: &ProjectStore, id: &str) -> Result<(Context, TaskItem), CoreError> {
    let id = id.trim();
    let (key, number) = id
        .rsplit_once('-')
        .and_then(|(key, number)| number.parse::<i64>().ok().map(|number| (key, number)))
        .ok_or_else(|| CoreError::invalid(format!("'{id}' is not a task id. Ids look like WEB-12.")))?;
    let context = Context::load(store, project_by_key(store, key)?)?;
    let task = store
        .tasks(context.project.id.clone())?
        .into_iter()
        .chain(store.archived_tasks(context.project.id.clone())?)
        .find(|task| task.number == number)
        .ok_or_else(|| CoreError::invalid(format!("No task {id}.")))?;
    Ok((context, task))
}

fn parse_priority(text: &str) -> Result<Priority, CoreError> {
    let text = text.trim().to_lowercase();
    let text = if text == "no priority" || text.is_empty() { "none".to_string() } else { text };
    Priority::parse(&text)
        .ok_or_else(|| CoreError::invalid(format!("Priority '{text}' is not one of none, low, medium, high, urgent.")))
}

fn parse_kind(text: &str) -> Result<TaskKind, CoreError> {
    let text = text.trim().to_lowercase();
    TaskKind::parse(&text)
        .ok_or_else(|| CoreError::invalid(format!("Type '{text}' is not one of task, bug, feature, improvement.")))
}

fn list_projects(store: &ProjectStore) -> Result<Value, CoreError> {
    let mut projects = Vec::new();
    for project in store.projects(false)? {
        let context = Context::load(store, project)?;
        let tasks = store.tasks(context.project.id.clone())?;
        let open = tasks.iter().filter(|task| task.status != TaskStatus::Done).count();
        projects.push(json!({
            "key": context.project.key,
            "name": context.project.name,
            "repository": store.project_repository(context.project.id.clone())?,
            "open_tasks": open,
            "done_tasks": tasks.len() - open,
            "lanes": context.lanes.iter().map(|lane| json!({ "name": lane.name, "status": lane.status.as_str() })).collect::<Vec<_>>(),
            "labels": context.labels.iter().map(|label| label.name.clone()).collect::<Vec<_>>(),
            "modules": context.modules.iter().map(|module| module.name.clone()).collect::<Vec<_>>(),
        }));
    }
    Ok(json!(projects))
}

fn list_tasks(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let context = Context::load(store, project_by_key(store, &args.required("project")?)?)?;
    let lanes = args.text("status").filter(|s| !s.is_empty()).map(|s| context.lanes_matching(&s)).transpose()?;
    // The command sends `labels` (from --label); MCP sends `label`.
    let label_names = args.text("label").filter(|s| !s.is_empty()).map(|s| vec![s]).or_else(|| args.list("labels"));
    let label = label_names.filter(|names| !names.is_empty()).map(|names| context.label_ids(&names)).transpose()?;
    let module = args.text("module").filter(|s| !s.is_empty()).map(|s| context.module_id(&s)).transpose()?.flatten();
    let agent = args.name("agent")?.map(|s| normalize_agent(&s)).transpose()?;
    let session = args
        .text("session")
        .or_else(|| args.text("agent_session"))
        .filter(|s| !s.is_empty())
        .map(|s| parse_session(&s))
        .transpose()?;
    let held = |task: &&TaskItem| {
        agent.as_ref().is_none_or(|agent| &task.agent == agent)
            && session.is_none_or(|session| task.agent_session == session)
    };
    let include_done = args.flag("include_done")
        || lanes.as_ref().is_some_and(|ids| {
            context.lanes.iter().any(|lane| ids.contains(&lane.id) && lane.status == TaskStatus::Done)
        });
    if args.flag("archived") {
        let archived = store.archived_tasks(context.project.id.clone())?;
        return Ok(json!(archived.iter().filter(held).map(|task| context.task_json(task, false)).collect::<Vec<_>>()));
    }
    // Board order: lane by lane, then each lane's order.
    let mut tasks = store.tasks(context.project.id.clone())?;
    tasks.sort_by_key(|task| {
        (context.lanes.iter().position(|lane| lane.id == task.lane_id).unwrap_or(usize::MAX), task.sort_order)
    });
    let listed: Vec<Value> = tasks
        .iter()
        .filter(|task| include_done || task.status != TaskStatus::Done)
        .filter(|task| lanes.as_ref().is_none_or(|ids| ids.contains(&task.lane_id)))
        .filter(|task| label.as_ref().is_none_or(|ids| ids.iter().all(|id| task.label_ids.contains(id))))
        .filter(|task| module.as_ref().is_none_or(|id| task.module_id.as_ref() == Some(id)))
        .filter(held)
        .map(|task| context.task_json(task, false))
        .collect();
    Ok(json!(listed))
}

fn get_task(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let (context, task) = find_task(store, &args.required("id")?)?;
    let mut value = context.task_json(&task, true);
    value["history"] = json!(
        store
            .task_history(task.id.clone())?
            .into_iter()
            .map(|change| json!({ "at": change.at, "field": change.field, "from": change.old_value, "to": change.new_value }))
            .collect::<Vec<_>>()
    );
    Ok(value)
}

fn search_tasks(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let limit = args.0.get("limit").and_then(Value::as_u64).unwrap_or(20).min(100) as u32;
    let found = store.search(args.required("query")?, limit)?;
    let projects = store.projects(false)?;
    let mut results = Vec::new();
    for task in found.tasks {
        if let Some(project) = projects.iter().find(|project| project.id == task.project_id) {
            results.push(Context::load(store, project.clone())?.task_json(&task, false));
        }
    }
    Ok(json!(results))
}

fn create_task(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let context = Context::load(store, project_by_key(store, &args.required("project")?)?)?;
    let lane = match args.text("status").filter(|s| !s.is_empty()) {
        Some(status) => context.lane(&status)?.clone(),
        None => context.lane("todo").or_else(|_| context.lane("backlog"))?.clone(),
    };
    // Check everything before creating, so a bad label leaves no half-made task behind.
    let labels = args.list("labels").map(|names| context.label_ids(&names)).transpose()?;
    let module = args.text("module").map(|name| context.module_id(&name)).transpose()?.flatten();
    let priority = args.text("priority").map(|p| parse_priority(&p)).transpose()?;
    let kind = args.text("type").map(|k| parse_kind(&k)).transpose()?;
    let due = args.text("due").filter(|d| !d.trim().is_empty());
    if let Some(due) = &due {
        crate::model::validate_date(due)?;
    }

    let commit_id = args.text("commit_id").map(|v| v.trim().to_string()).filter(|v| !v.is_empty());
    if args.0.contains_key("commit_date") {
        return Err(CoreError::invalid("Commit date is read-only and resolved from Git."));
    }
    let resolved = commit_id.map(|id| store.resolve_commit(context.project.id.clone(), id)).transpose()?;
    let commit_id = resolved.as_ref().map(|c| c.id.clone());
    let commit_date = resolved.map(|c| c.timestamp);
    let created = store.create_task(lane.id.clone(), args.required("title")?, args.flag("top"))?;
    let task = TaskItem {
        notes: args.text("notes").unwrap_or_default(),
        priority: priority.unwrap_or(created.priority),
        kind: kind.unwrap_or(created.kind),
        due_date: due,
        commit_id,
        commit_date,
        module_id: module,
        ..created.clone()
    };
    let mut task = if task != created { store.update_task(task)? } else { task };
    if let Some(labels) = labels.filter(|labels| !labels.is_empty()) {
        task = store.set_task_labels(task.id.clone(), labels)?;
    }
    Ok(context.task_json(&task, true))
}

fn update_task(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let (context, saved) = find_task(store, &args.required("id")?)?;
    let mut task = saved.clone();
    if let Some(title) = args.text("title") {
        task.title = title;
    }
    if let Some(notes) = args.text("notes") {
        task.notes = notes;
    }
    if let Some(more) = args.text("append_notes").filter(|text| !text.trim().is_empty()) {
        task.notes = if task.notes.trim().is_empty() { more } else { format!("{}\n\n{}", task.notes.trim_end(), more) };
    }
    if let Some(priority) = args.text("priority") {
        task.priority = parse_priority(&priority)?;
    }
    if let Some(kind) = args.text("type") {
        task.kind = parse_kind(&kind)?;
    }
    if let Some(due) = args.text("due") {
        task.due_date = if due.trim().is_empty() { None } else { Some(due.trim().to_string()) };
    }
    if let Some(value) = args.text("commit_id") {
        task.commit_id = Some(value.trim().to_string()).filter(|v| !v.is_empty());
    }
    if args.0.contains_key("commit_date") {
        return Err(CoreError::invalid("Commit date is read-only and resolved from Git."));
    }
    if let Some(module) = args.text("module") {
        task.module_id = context.module_id(&module)?;
    }
    let mut labels = task.label_ids.clone();
    if let Some(names) = args.list("labels") {
        labels = context.label_ids(&names)?;
    }
    for id in args.list("add_labels").map(|names| context.label_ids(&names)).transpose()?.unwrap_or_default() {
        if !labels.contains(&id) {
            labels.push(id);
        }
    }
    let removed = args.list("remove_labels").map(|names| context.label_ids(&names)).transpose()?.unwrap_or_default();
    labels.retain(|id| !removed.contains(id));
    let lane =
        args.text("status").filter(|s| !s.is_empty()).map(|status| context.lane(&status).cloned()).transpose()?;
    let session = args.text("agent_session").filter(|s| !s.is_empty()).map(|s| parse_session(&s)).transpose()?;
    if let Some(session) = session {
        if !session.holds() {
            return Err(CoreError::invalid(
                "agent_session takes working or blocked. Use release_task to hand an item back.",
            ));
        }
        if !saved.agent_session.holds() {
            return Err(CoreError::invalid("No agent holds this item. Claim it first with claim_task."));
        }
    }
    let agent = args.name("agent")?;
    let claim = args.name("claim")?;
    if session.is_some() && (agent.is_none() || claim.is_none()) {
        return Err(CoreError::invalid(
            "agent_session needs agent and claim: your agent name and the claim key claim_task gave you.",
        ));
    }

    if task != saved {
        task = store.update_task(task)?;
    }
    let mut sorted_old = saved.label_ids.clone();
    sorted_old.sort();
    let mut sorted_new = labels.clone();
    sorted_new.sort();
    if sorted_old != sorted_new {
        task = store.set_task_labels(task.id.clone(), labels)?;
    }
    if let Some(session) = session {
        task = store.set_agent_session(task.id.clone(), session, agent, claim)?;
    }
    if let Some(lane) = lane.filter(|lane| lane.id != task.lane_id) {
        task = store.move_task(task.id.clone(), lane.id, 0)?;
    }
    Ok(context.task_json(&task, true))
}

fn claim_task(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let (context, task) = find_task(store, &args.required("id")?)?;
    let agent = args.name("agent")?.ok_or_else(|| CoreError::invalid("'agent' is required."))?;
    let claimed = store.claim_task(task.id, agent, args.name("claim")?, args.flag("force"))?;
    // The key goes only to the session that claimed: lists and get_task never show it.
    let mut value = context.task_json(&claimed, true);
    value["claim"] = json!(claimed.agent_claim);
    Ok(value)
}

fn release_task(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let (context, task) = find_task(store, &args.required("id")?)?;
    let released = store.release_task(task.id, args.name("agent")?, args.name("claim")?)?;
    Ok(context.task_json(&released, true))
}

fn parse_session(text: &str) -> Result<AgentSession, CoreError> {
    match AgentSession::parse(&text.trim().to_lowercase()) {
        Some(session) if session != AgentSession::None => Ok(session),
        _ => Err(CoreError::invalid(format!("'{text}' is not an agent session. Use working, blocked, or idle."))),
    }
}

fn archive_task(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let (context, task) = find_task(store, &args.required("id")?)?;
    Ok(context.task_json(&store.archive_task(task.id)?, true))
}

fn restore_task(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let (context, task) = find_task(store, &args.required("id")?)?;
    Ok(context.task_json(&store.restore_task(task.id)?, true))
}

fn delete_task(store: &ProjectStore, args: &Args) -> Result<Value, CoreError> {
    let (context, task) = find_task(store, &args.required("id")?)?;
    let id = format!("{}-{}", context.project.key, task.number);
    store.delete_task(task.id)?;
    Ok(json!({ "deleted": id }))
}

// MARK: MCP

/// Answers one MCP (JSON-RPC 2.0) message. Notifications get no answer.
pub fn handle_mcp(store: &Arc<ProjectStore>, message: &Value) -> Option<Value> {
    let id = message.get("id").cloned();
    let method = message.get("method").and_then(Value::as_str).unwrap_or("");
    let params = message.get("params").cloned().unwrap_or(Value::Null);
    let result = match method {
        "initialize" => Ok(json!({
            "protocolVersion": params.get("protocolVersion").and_then(Value::as_str).unwrap_or("2025-06-18"),
            "capabilities": { "tools": {} },
            "serverInfo": { "name": "openboard", "version": env!("CARGO_PKG_VERSION") },
            "instructions": guide(),
        })),
        "ping" => Ok(json!({})),
        "tools/list" => Ok(json!({
            "tools": TOOLS.iter().map(|tool| json!({
                "name": tool.name,
                "description": tool.description,
                "inputSchema": (tool.schema)(),
            })).collect::<Vec<_>>()
        })),
        "tools/call" => {
            let name = params.get("name").and_then(Value::as_str).unwrap_or("");
            let args = params.get("arguments").cloned().unwrap_or_else(|| json!({}));
            // Tool errors are answers the agent can read and fix, not protocol errors.
            let (text, is_error) = if let Some(tool) = TOOLS.iter().find(|tool| tool.name == name) {
                match missing_argument(tool, &args).map_or_else(|| call(store, name, &args), Err) {
                    Ok(value) => (serde_json::to_string_pretty(&value).unwrap_or_default(), false),
                    Err(error) => (error.to_string(), true),
                }
            } else {
                (format!("Unknown tool '{name}'."), true)
            };
            Ok(json!({ "content": [{ "type": "text", "text": text }], "isError": is_error }))
        }
        _ if id.is_none() => return None,
        _ => Err(json!({ "code": -32601, "message": format!("Method not found: {method}") })),
    };
    let id = id?;
    Some(match result {
        Ok(result) => json!({ "jsonrpc": "2.0", "id": id, "result": result }),
        Err(error) => json!({ "jsonrpc": "2.0", "id": id, "error": error }),
    })
}

/// The first argument the tool's schema requires that the call leaves out, as an error. The command
/// line skips this check: there a person may release a claim without naming its agent.
fn missing_argument(tool: &Tool, args: &Value) -> Option<CoreError> {
    let schema = (tool.schema)();
    let required = schema.get("required").and_then(Value::as_array)?;
    required.iter().filter_map(Value::as_str).find_map(|key| {
        let given = args.get(key).is_some_and(|value| !value.is_null() && value.as_str() != Some(""));
        (!given).then(|| CoreError::invalid(format!("'{key}' is required.")))
    })
}

// MARK: Command line

/// What a command line asks for.
#[derive(Debug, PartialEq)]
pub enum Command {
    Help,
    Mcp,
    Tool(&'static str, Value),
    /// Delete needs `--yes`; without it the command explains instead.
    Refused(String),
}

/// An argument that is an option name (`--force`), not a value. Values like `--- notes` or `-1` pass.
fn looks_like_option(value: &str) -> bool {
    value.strip_prefix("--").is_some_and(|name| {
        name.starts_with(|c: char| c.is_ascii_lowercase()) && name.chars().all(|c| c.is_ascii_lowercase() || c == '-')
    })
}

/// Turns `openboard edit WEB-12 --title X --add-label Bug` into a tool and its arguments. `--store`
/// is taken out before this.
pub fn parse_command(args: &[String]) -> Result<Command, CoreError> {
    let Some((command, rest)) = args.split_first() else { return Ok(Command::Help) };
    let mut positional = Vec::new();
    let mut options = Map::new();
    let mut index = 0;
    while index < rest.len() {
        let arg = &rest[index];
        if let Some(name) = arg.strip_prefix("--") {
            let key = name.replace('-', "_");
            match key.as_str() {
                "all" | "top" | "yes" | "archived" | "force" => {
                    options.insert(key, json!(true));
                }
                "no_due" => {
                    options.insert("due".into(), json!(""));
                }
                "no_commit_id" => {
                    options.insert("commit_id".into(), json!(""));
                }
                "no_module" => {
                    options.insert("module".into(), json!(""));
                }
                _ => {
                    let value = rest
                        .get(index + 1)
                        .filter(|value| !looks_like_option(value))
                        .ok_or_else(|| CoreError::invalid(format!("--{name} needs a value.")))?;
                    index += 1;
                    let key = match key.as_str() {
                        "label" => "labels".to_string(),
                        "add_label" => "add_labels".to_string(),
                        "remove_label" => "remove_labels".to_string(),
                        _ => key,
                    };
                    if key.ends_with("labels") {
                        let list = options.entry(key).or_insert_with(|| json!([]));
                        if let Some(items) = list.as_array_mut() {
                            items.extend(value.split(',').map(|part| json!(part.trim())));
                        }
                    } else if key == "limit" {
                        options.insert(
                            key,
                            json!(value.parse::<u64>().map_err(|_| CoreError::invalid("--limit takes a number."))?),
                        );
                    } else {
                        options.insert(key, json!(value));
                    }
                }
            }
        } else {
            positional.push(arg.clone());
        }
        index += 1;
    }
    let need = |count: usize, usage: &str| -> Result<(), CoreError> {
        if positional.len() < count { Err(CoreError::invalid(format!("Usage: openboard {usage}"))) } else { Ok(()) }
    };
    // Commands on one item take exactly its id, so a stray word (`--force false`) is refused instead
    // of dropped.
    let exactly = |count: usize, usage: &str| -> Result<(), CoreError> {
        need(count, usage)?;
        match positional.get(count) {
            Some(extra) => Err(CoreError::invalid(format!("Unexpected '{extra}'. Usage: openboard {usage}"))),
            None => Ok(()),
        }
    };
    let tool = match command.as_str() {
        "help" | "--help" | "-h" => return Ok(Command::Help),
        "mcp" => return Ok(Command::Mcp),
        "projects" => "list_projects",
        "repository" => {
            need(2, "repository <PROJECT> <ABSOLUTE_PATH> (empty path unlinks)")?;
            options.insert("project".into(), json!(positional[0]));
            options.insert("path".into(), json!(positional[1]));
            "set_project_repository"
        }
        "tasks" => {
            need(1, "tasks <PROJECT> [--status S] [--label L] [--module M] [--agent A] [--session S] [--all]")?;
            options.insert("project".into(), json!(positional[0]));
            if options.remove("all").is_some() {
                options.insert("include_done".into(), json!(true));
            }
            "list_tasks"
        }
        "show" | "history" => {
            exactly(1, "show <ID>")?;
            options.insert("id".into(), json!(positional[0]));
            "get_task"
        }
        "search" => {
            need(1, "search <WORDS> [--limit N]")?;
            options.insert("query".into(), json!(positional.join(" ")));
            "search_tasks"
        }
        "add" => {
            need(
                2,
                "add <PROJECT> <TITLE> [--notes …] [--status …] [--priority …] [--type …] [--due …] [--label …] [--module …]",
            )?;
            options.insert("project".into(), json!(positional[0]));
            options.insert("title".into(), json!(positional[1..].join(" ")));
            "create_task"
        }
        "edit" => {
            need(1, "edit <ID> [--title …] [--notes …] [--append-notes …] [--status …] [--priority …] [--label …] …")?;
            options.insert("id".into(), json!(positional[0]));
            "update_task"
        }
        "move" => {
            need(2, "move <ID> <LANE OR STATUS>")?;
            options.insert("id".into(), json!(positional[0]));
            options.insert("status".into(), json!(positional[1..].join(" ")));
            "update_task"
        }
        "done" => {
            exactly(1, "done <ID>")?;
            options.insert("id".into(), json!(positional[0]));
            options.insert("status".into(), json!("done"));
            "update_task"
        }
        "claim" => {
            exactly(1, "claim <ID> --agent <NAME> [--claim <KEY>] [--force]")?;
            options.insert("id".into(), json!(positional[0]));
            "claim_task"
        }
        "release" => {
            exactly(1, "release <ID> [--agent <NAME> --claim <KEY>]")?;
            options.insert("id".into(), json!(positional[0]));
            "release_task"
        }
        "archive" | "restore" => {
            exactly(1, &format!("{command} <ID>"))?;
            options.insert("id".into(), json!(positional[0]));
            if command == "archive" { "archive_task" } else { "restore_task" }
        }
        "delete" => {
            exactly(1, "delete <ID> --yes")?;
            if options.remove("yes").is_none() {
                return Ok(Command::Refused(format!(
                    "Deleting {} can't be undone. Run `openboard delete {} --yes` to confirm.",
                    positional[0], positional[0]
                )));
            }
            options.insert("id".into(), json!(positional[0]));
            "delete_task"
        }
        other => return Err(CoreError::invalid(format!("Unknown command '{other}'. Run `openboard help`."))),
    };
    Ok(Command::Tool(tool, Value::Object(options)))
}

#[cfg(test)]
mod tests {
    #[test]
    fn the_built_in_guide_stops_before_the_notes_for_code_changes() {
        let guide = super::guide();
        assert!(guide.starts_with("# Working with OpenBoard tasks"));
        assert!(guide.contains("## Where the data is"));
        assert!(!guide.contains("Working on OpenBoard's code"));
        assert!(!guide.contains("<!--"));
    }

    use super::*;
    use crate::store::IN_MEMORY;

    fn store() -> Arc<ProjectStore> {
        let store = ProjectStore::open(IN_MEMORY.into()).unwrap();
        let project = store.create_project("Website".into()).unwrap();
        let project = store.update_project(Project { key: "WEB".into(), ..project }).unwrap();
        store.create_label(project.id.clone(), "Bug".into(), "red".into()).unwrap();
        store.create_label(project.id.clone(), "Design".into(), "pink".into()).unwrap();
        store.create_module(project.id.clone(), "Launch".into(), String::new()).unwrap();
        store
    }

    fn run(store: &Arc<ProjectStore>, tool: &str, args: Value) -> Result<Value, CoreError> {
        call(store, tool, &args)
    }

    #[test]
    fn commit_resolution_precedes_creation_and_date_is_read_only() {
        let store = store();
        let (path, id) = crate::git::test_repository();
        run(&store, "set_project_repository", json!({"project":"WEB", "path":path})).unwrap();
        assert!(run(&store, "create_task", json!({"project":"WEB", "title":"Bad", "commit_id":"deadbeef"})).is_err());
        let created =
            run(&store, "create_task", json!({"project":"WEB", "title":"Good", "commit_id":&id[..7]})).unwrap();
        assert_eq!(created["id"], "WEB-1");
        assert_eq!(created["commit_id"], id);
        assert_eq!(created["commit_date"], "2026-12-06T12:34:56+05:30");
        assert!(run(&store, "update_task", json!({"id":"WEB-1", "commit_date":"2026-12-01"})).is_err());
        let cleared = run(&store, "update_task", json!({"id":"WEB-1", "commit_id":""})).unwrap();
        assert!(cleared["commit_id"].is_null() && cleared["commit_date"].is_null());
        std::fs::remove_dir_all(path).unwrap();
    }

    #[test]
    fn agents_create_edit_and_move_tasks_by_names() {
        let store = store();
        let created = run(
            &store,
            "create_task",
            json!({
                "project": "web", "title": "Fix the header", "priority": "high", "type": "bug",
                "labels": ["bug"], "module": "launch", "due": "2026-12-01", "notes": "Repro on Safari."
            }),
        )
        .unwrap();
        assert_eq!(created["id"], "WEB-1");
        assert_eq!((created["status"].as_str(), created["lane"].as_str()), (Some("todo"), Some("To Do")));
        assert_eq!((created["priority"].as_str(), created["type"].as_str()), (Some("high"), Some("bug")));
        assert_eq!(created["labels"], json!(["Bug"]));
        assert_eq!(created["module"], "Launch");

        let updated = run(
            &store,
            "update_task",
            json!({
                "id": "web-1", "title": "Fix the sticky header", "append_notes": "Also on Chrome.",
                "add_labels": ["Design"], "remove_labels": ["Bug"], "status": "In Progress", "due": ""
            }),
        )
        .unwrap();
        assert_eq!(updated["title"], "Fix the sticky header");
        assert_eq!(updated["notes"], "Repro on Safari.\n\nAlso on Chrome.");
        assert_eq!(updated["labels"], json!(["Design"]));
        assert_eq!(updated["status"], "doing");
        assert_eq!(updated["due"], Value::Null);

        let task = run(&store, "get_task", json!({ "id": "WEB-1" })).unwrap();
        let fields: Vec<&str> =
            task["history"].as_array().unwrap().iter().filter_map(|c| c["field"].as_str()).collect();
        for field in ["created", "title", "notes", "labels", "status", "due date", "priority", "type", "module"] {
            assert!(fields.contains(&field), "history has no {field}: {fields:?}");
        }

        let web = store.projects(false).unwrap().remove(0);
        store.create_lane(web.id.clone(), "Review".into(), TaskStatus::Doing).unwrap();
        run(
            &store,
            "create_task",
            json!({ "project": "WEB", "title": "In review", "status": "Review", "labels": "Bug" }),
        )
        .unwrap();
        let doing = run(&store, "list_tasks", json!({ "project": "WEB", "status": "doing" })).unwrap();
        assert_eq!(doing.as_array().unwrap().len(), 2, "doing covers In Progress and Review: {doing}");
        assert_eq!(
            run(&store, "list_tasks", json!({ "project": "WEB", "status": "review" }))
                .unwrap()
                .as_array()
                .unwrap()
                .len(),
            1
        );
        assert_eq!(
            run(&store, "list_tasks", json!({ "project": "WEB", "labels": ["Bug"] })).unwrap()[0]["id"],
            "WEB-2"
        );
        assert!(run(&store, "list_tasks", json!({ "project": "WEB", "label": "Nope" })).is_err());
        run(&store, "delete_task", json!({ "id": "WEB-2" })).unwrap();

        run(&store, "update_task", json!({ "id": "WEB-1", "status": "done" })).unwrap();
        assert_eq!(run(&store, "list_tasks", json!({ "project": "WEB" })).unwrap(), json!([]));
        assert_eq!(
            run(&store, "list_tasks", json!({ "project": "WEB", "include_done": true }))
                .unwrap()
                .as_array()
                .unwrap()
                .len(),
            1
        );
        assert_eq!(
            run(&store, "list_tasks", json!({ "project": "WEB", "status": "done" })).unwrap().as_array().unwrap().len(),
            1
        );
        assert_eq!(run(&store, "search_tasks", json!({ "query": "sticky" })).unwrap()[0]["id"], "WEB-1");
        assert_eq!(run(&store, "list_projects", json!({})).unwrap()[0]["done_tasks"], 1);
    }

    #[test]
    fn bad_names_explain_what_exists_and_change_nothing() {
        let store = store();
        let error =
            run(&store, "create_task", json!({ "project": "WEB", "title": "X", "labels": ["Nope"] })).unwrap_err();
        assert!(error.to_string().contains("Labels: Bug, Design"), "{error}");
        assert!(
            run(&store, "list_tasks", json!({ "project": "WEB", "include_done": true }))
                .unwrap()
                .as_array()
                .unwrap()
                .is_empty()
        );

        assert!(
            run(&store, "create_task", json!({ "project": "NOPE", "title": "X" }))
                .unwrap_err()
                .to_string()
                .contains("WEB (Website)")
        );
        assert!(run(&store, "get_task", json!({ "id": "WEB" })).unwrap_err().to_string().contains("look like WEB-12"));
        assert!(run(&store, "update_task", json!({ "id": "WEB-9" })).is_err());
        assert!(
            run(&store, "create_task", json!({ "project": "WEB", "title": "X", "status": "later" }))
                .unwrap_err()
                .to_string()
                .contains("Lanes:")
        );
        assert!(run(&store, "create_task", json!({ "project": "WEB", "title": "X", "priority": "huge" })).is_err());
        assert!(run(&store, "create_task", json!({ "project": "WEB", "title": "X", "due": "2026-13-01" })).is_err());
        assert!(run(&store, "create_task", json!({ "project": "WEB", "title": "  " })).is_err());
        assert!(
            run(&store, "list_tasks", json!({ "project": "WEB", "include_done": true }))
                .unwrap()
                .as_array()
                .unwrap()
                .is_empty()
        );

        run(&store, "create_task", json!({ "project": "WEB", "title": "Keep" })).unwrap();
        // Archive hides it, get_task still finds it, restore brings it back.
        assert_eq!(run(&store, "archive_task", json!({ "id": "WEB-1" })).unwrap()["archived"], true);
        assert!(run(&store, "list_tasks", json!({ "project": "WEB" })).unwrap().as_array().unwrap().is_empty());
        assert_eq!(run(&store, "list_tasks", json!({ "project": "WEB", "archived": true })).unwrap()[0]["id"], "WEB-1");
        assert_eq!(run(&store, "get_task", json!({ "id": "WEB-1" })).unwrap()["archived"], true);
        assert!(run(&store, "restore_task", json!({ "id": "WEB-1" })).unwrap().get("archived").is_none());
        assert_eq!(run(&store, "list_tasks", json!({ "project": "WEB" })).unwrap().as_array().unwrap().len(), 1);
        assert_eq!(run(&store, "delete_task", json!({ "id": "WEB-1" })).unwrap()["deleted"], "WEB-1");
        assert!(!TOOLS.iter().any(|tool| tool.name == "delete_task"));
    }

    fn argv(line: &str) -> Vec<String> {
        line.split('|').map(str::to_string).collect()
    }

    #[test]
    fn agents_claim_filter_block_and_release_by_names() {
        let store = store();
        run(&store, "create_task", json!({ "project": "WEB", "title": "Fix header" })).unwrap();
        run(&store, "create_task", json!({ "project": "WEB", "title": "Write copy" })).unwrap();

        let claimed = run(&store, "claim_task", json!({ "id": "WEB-1", "agent": "claude" })).unwrap();
        let key = claimed["claim"].as_str().unwrap().to_string();
        assert_eq!((claimed["status"].as_str(), claimed["lane"].as_str()), (Some("doing"), Some("In Progress")));
        // Only the claiming session gets the key.
        assert!(run(&store, "get_task", json!({ "id": "WEB-1" })).unwrap().get("claim").is_none());
        assert_eq!((claimed["agent"].as_str(), claimed["agent_session"].as_str()), (Some("claude"), Some("working")));

        let error = run(&store, "claim_task", json!({ "id": "WEB-1", "agent": "codex" })).unwrap_err().to_string();
        assert!(error.contains("held by claude (working)"), "{error}");

        let mine =
            run(&store, "list_tasks", json!({ "project": "WEB", "agent": "claude", "session": "working" })).unwrap();
        assert_eq!(mine.as_array().unwrap().len(), 1);
        assert_eq!(mine[0]["id"], "WEB-1");
        assert!(run(&store, "list_tasks", json!({ "project": "WEB", "session": "busy" })).is_err());

        // The filter also answers to the field's own name.
        let held = run(&store, "list_tasks", json!({ "project": "WEB", "agent_session": "blocked" })).unwrap();
        assert_eq!(held.as_array().unwrap().len(), 0);

        let blocked = run(
            &store,
            "update_task",
            json!({ "id": "WEB-1", "agent_session": "blocked", "agent": "claude", "claim": key }),
        )
        .unwrap();
        assert_eq!(blocked["agent_session"], "blocked");
        let error =
            run(&store, "update_task", json!({ "id": "WEB-1", "agent_session": "working" })).unwrap_err().to_string();
        assert!(error.contains("needs agent"), "{error}");
        let error = run(
            &store,
            "update_task",
            json!({ "id": "WEB-1", "agent_session": "working", "agent": "codex", "claim": key }),
        )
        .unwrap_err()
        .to_string();
        assert!(error.contains("held by claude, not codex"), "{error}");
        assert!(
            run(
                &store,
                "update_task",
                json!({ "id": "WEB-2", "agent_session": "blocked", "agent": "claude", "claim": key })
            )
            .is_err()
        );
        assert!(
            run(&store, "update_task", json!({ "id": "WEB-1", "agent_session": "idle", "agent": "claude" })).is_err()
        );
        // Names come as strings only, and a blank one is refused rather than read as "anyone".
        assert!(run(&store, "claim_task", json!({ "id": "WEB-2", "agent": true })).is_err());
        assert!(run(&store, "release_task", json!({ "id": "WEB-1", "agent": "" })).is_err());

        let error = run(&store, "release_task", json!({ "id": "WEB-1", "agent": "codex" })).unwrap_err().to_string();
        assert!(error.contains("held by claude, not codex"), "{error}");
        let released = run(&store, "release_task", json!({ "id": "WEB-1", "agent": "claude", "claim": key })).unwrap();
        assert_eq!(released["agent_session"], "idle");
        let taken = run(&store, "claim_task", json!({ "id": "WEB-1", "agent": "codex" })).unwrap();
        assert_eq!(taken["agent"], "codex");

        let done = run(&store, "update_task", json!({ "id": "WEB-1", "status": "done" })).unwrap();
        assert_eq!(done["agent"], "codex");
        assert!(done.get("agent_session").is_none(), "{done}");

        // The archived list takes the same filters.
        run(&store, "claim_task", json!({ "id": "WEB-2", "agent": "claude" })).unwrap();
        run(&store, "archive_task", json!({ "id": "WEB-1" })).unwrap();
        run(&store, "archive_task", json!({ "id": "WEB-2" })).unwrap();
        let archived =
            run(&store, "list_tasks", json!({ "project": "WEB", "archived": true, "agent": "codex" })).unwrap();
        assert_eq!(archived.as_array().unwrap().iter().map(|t| t["id"].clone()).collect::<Vec<_>>(), ["WEB-1"]);
    }

    #[test]
    fn mcp_requires_the_agent_to_release() {
        let store = store();
        run(&store, "create_task", json!({ "project": "WEB", "title": "Fix header" })).unwrap();
        let claimed = run(&store, "claim_task", json!({ "id": "WEB-1", "agent": "claude" })).unwrap();
        let call = |args: Value| {
            let message = json!({ "jsonrpc": "2.0", "id": 1, "method": "tools/call",
                "params": { "name": "release_task", "arguments": args } });
            handle_mcp(&store, &message).unwrap()["result"].clone()
        };
        let refused = call(json!({ "id": "WEB-1" }));
        assert_eq!(refused["isError"], true);
        assert!(refused["content"][0]["text"].as_str().unwrap().contains("'agent' is required"), "{refused}");
        let refused = call(json!({ "id": "WEB-1", "agent": "claude" }));
        assert!(refused["content"][0]["text"].as_str().unwrap().contains("'claim' is required"), "{refused}");
        assert_eq!(call(json!({ "id": "WEB-1", "agent": "claude", "claim": claimed["claim"] }))["isError"], false);
    }

    #[test]
    fn claim_and_release_command_lines() {
        assert_eq!(
            parse_command(&argv("claim|WEB-3|--agent|claude|--force")).unwrap(),
            Command::Tool("claim_task", json!({ "id": "WEB-3", "agent": "claude", "force": true }))
        );
        assert_eq!(
            parse_command(&argv("release|WEB-3")).unwrap(),
            Command::Tool("release_task", json!({ "id": "WEB-3" }))
        );
        assert_eq!(
            parse_command(&argv("tasks|WEB|--agent|codex|--session|blocked")).unwrap(),
            Command::Tool("list_tasks", json!({ "project": "WEB", "agent": "codex", "session": "blocked" }))
        );
        assert_eq!(
            parse_command(&argv("edit|WEB-3|--agent-session|blocked|--agent|claude")).unwrap(),
            Command::Tool("update_task", json!({ "id": "WEB-3", "agent_session": "blocked", "agent": "claude" }))
        );
        assert!(parse_command(&argv("claim")).is_err());
        // A stray word or a missing value is refused instead of read some other way.
        assert!(parse_command(&argv("claim|WEB-3|--agent|claude|--force|false")).is_err());
        assert!(parse_command(&argv("claim|WEB-3|--agent|--force")).is_err());
        assert!(parse_command(&argv("release|WEB-3|WEB-4")).is_err());
        // Values that only start with dashes still pass.
        assert_eq!(
            parse_command(&argv("edit|WEB-3|--notes|--- draft")).unwrap(),
            Command::Tool("update_task", json!({ "id": "WEB-3", "notes": "--- draft" }))
        );
    }

    #[test]
    fn command_lines_become_tool_calls() {
        assert_eq!(parse_command(&[]).unwrap(), Command::Help);
        assert_eq!(
            parse_command(&argv("add|WEB|Fix the header|--label|Bug,Design|--priority|high|--top")).unwrap(),
            Command::Tool(
                "create_task",
                json!({
                    "project": "WEB", "title": "Fix the header", "labels": ["Bug", "Design"], "priority": "high", "top": true
                })
            )
        );
        assert_eq!(
            parse_command(&argv("edit|WEB-1|--add-label|Bug|--add-label|Docs|--no-due|--append-notes|Done.")).unwrap(),
            Command::Tool(
                "update_task",
                json!({ "id": "WEB-1", "add_labels": ["Bug", "Docs"], "due": "", "append_notes": "Done." })
            )
        );
        assert_eq!(
            parse_command(&argv("move|WEB-1|In|Progress")).unwrap(),
            Command::Tool("update_task", json!({ "id": "WEB-1", "status": "In Progress" }))
        );
        assert_eq!(
            parse_command(&argv("tasks|WEB|--all")).unwrap(),
            Command::Tool("list_tasks", json!({ "project": "WEB", "include_done": true }))
        );
        assert!(matches!(parse_command(&argv("delete|WEB-1")).unwrap(), Command::Refused(_)));
        assert_eq!(
            parse_command(&argv("archive|WEB-1")).unwrap(),
            Command::Tool("archive_task", json!({ "id": "WEB-1" }))
        );
        assert_eq!(
            parse_command(&argv("restore|WEB-1")).unwrap(),
            Command::Tool("restore_task", json!({ "id": "WEB-1" }))
        );
        assert_eq!(
            parse_command(&argv("tasks|WEB|--archived")).unwrap(),
            Command::Tool("list_tasks", json!({ "project": "WEB", "archived": true }))
        );
        assert_eq!(
            parse_command(&argv("delete|WEB-1|--yes")).unwrap(),
            Command::Tool("delete_task", json!({ "id": "WEB-1" }))
        );
        assert!(parse_command(&argv("add|WEB")).is_err());
        assert!(parse_command(&argv("edit|WEB-1|--title")).is_err());
        assert!(parse_command(&argv("frobnicate")).is_err());
    }

    #[test]
    fn mcp_lists_tools_and_answers_calls() {
        let store = store();
        let init = handle_mcp(&store, &json!({ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": { "protocolVersion": "2025-06-18" } })).unwrap();
        assert_eq!(init["result"]["serverInfo"]["name"], "openboard");
        assert!(init["result"]["instructions"].as_str().unwrap().contains("WEB-12"));
        assert!(handle_mcp(&store, &json!({ "jsonrpc": "2.0", "method": "notifications/initialized" })).is_none());

        let list = handle_mcp(&store, &json!({ "jsonrpc": "2.0", "id": 2, "method": "tools/list" })).unwrap();
        let names: Vec<&str> =
            list["result"]["tools"].as_array().unwrap().iter().filter_map(|t| t["name"].as_str()).collect();
        assert_eq!(
            names,
            [
                "set_project_repository",
                "list_projects",
                "list_tasks",
                "get_task",
                "search_tasks",
                "create_task",
                "update_task",
                "claim_task",
                "release_task",
                "archive_task",
                "restore_task"
            ]
        );

        let created = handle_mcp(
            &store,
            &json!({ "jsonrpc": "2.0", "id": 3, "method": "tools/call",
            "params": { "name": "create_task", "arguments": { "project": "WEB", "title": "From MCP" } } }),
        )
        .unwrap();
        assert_eq!(created["result"]["isError"], false);
        assert!(created["result"]["content"][0]["text"].as_str().unwrap().contains("WEB-1"));

        let refused = handle_mcp(
            &store,
            &json!({ "jsonrpc": "2.0", "id": 4, "method": "tools/call",
            "params": { "name": "delete_task", "arguments": { "id": "WEB-1" } } }),
        )
        .unwrap();
        assert_eq!(refused["result"]["isError"], true);
        let bad = handle_mcp(
            &store,
            &json!({ "jsonrpc": "2.0", "id": 5, "method": "tools/call",
            "params": { "name": "update_task", "arguments": { "id": "WEB-1", "priority": "huge" } } }),
        )
        .unwrap();
        assert_eq!(bad["result"]["isError"], true);
        let unknown = handle_mcp(&store, &json!({ "jsonrpc": "2.0", "id": 6, "method": "resources/list" })).unwrap();
        assert_eq!(unknown["error"]["code"], -32601);
    }
}
