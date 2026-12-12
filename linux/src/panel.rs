//! The selected work item beside the page: Details and History.

use gtk::prelude::*;
use gtk4 as gtk;
use openboard_core::{AgentSession, Lane, Module, TaskItem, TaskLabel};

use crate::A;
use crate::ui::{self, Glyph, Rgb};

/// Everything the panel shows except the two fields people type in.
#[derive(PartialEq)]
struct What {
    task: TaskItem,
    lanes: Vec<Lane>,
    labels: Vec<TaskLabel>,
    modules: Vec<Module>,
    key: String,
    history: bool,
}

pub struct Key {
    what: What,
    title: gtk::Entry,
    notes: gtk::TextView,
    /// Who holds the item, redrawn in place: a claim mustn't rebuild the panel under unsaved notes.
    agent: (String, AgentSession),
    agent_slot: gtk::Box,
}

/// The Agent row, or nothing when no agent ever held the item.
fn fill_agent(app: &A, slot: &gtk::Box, task: &TaskItem) {
    ui::clear(slot);
    slot.set_visible(!task.agent.is_empty());
    if task.agent.is_empty() {
        return;
    }
    let icon = match task.agent_session {
        AgentSession::Blocked => "alert",
        session if session.holds() => "spark",
        _ => "clock",
    };
    slot.append(&prop(icon, "Agent", &agent_value(app, task)));
}

fn notes_text(view: &gtk::TextView) -> String {
    let buffer = view.buffer();
    // Hidden characters too: the Markdown marks are in invisible tags and belong to the text.
    buffer.text(&buffer.start_iter(), &buffer.end_iter(), true).to_string()
}

fn prop(icon: &'static str, title: &str, value: &impl IsA<gtk::Widget>) -> gtk::Box {
    let row = ui::hbox(10);
    row.add_css_class("ob-sep");
    row.set_height_request(40);
    row.append(&ui::icon(icon));
    let label = ui::lbl(title, "");
    label.set_hexpand(true);
    row.append(&label);
    row.append(value);
    row
}

/// Who holds the item, and a button that hands it back. Agents claim; people only release.
fn agent_value(app: &A, task: &TaskItem) -> gtk::Box {
    let row = ui::hbox(8);
    let state = match task.agent_session {
        AgentSession::Working => " · Working",
        AgentSession::Blocked => " · Blocked",
        AgentSession::Idle => " · Idle",
        AgentSession::None => "",
    };
    row.append(&ui::lbl(&format!("{}{state}", task.agent), "dim"));
    if task.agent_session.holds() {
        let (a, id, agent) = (app.clone(), task.id.clone(), task.agent.clone());
        let tip = format!("Hand it back from {} so another agent can claim it", task.agent);
        row.append(&ui::button(&gtk::Label::new(Some("Release")), "pill", &tip, move || {
            a.act(a.store.release_task(id.clone(), Some(agent.clone()), None));
        }));
    }
    row
}

fn dropdown(options: &[&str], selected: usize, f: impl Fn(usize) + 'static) -> gtk::DropDown {
    let menu = gtk::DropDown::from_strings(options);
    menu.set_selected(selected as u32);
    menu.set_valign(gtk::Align::Center);
    menu.set_size_request(150, -1);
    menu.connect_selected_notify(move |menu| f(menu.selected() as usize));
    menu
}

pub fn build(app: &A) {
    let (what, title, notes, agent) = {
        let s = app.st.borrow();
        let task = s.selected.as_ref().and_then(|id| s.tasks.iter().find(|t| &t.id == id));
        let Some(task) = task else {
            drop(s);
            // Removing a field that has focus saves it, which reads the state: nothing borrowed here.
            app.panel_key.replace(None);
            ui::clear(&app.panel);
            app.panel.set_visible(false);
            return;
        };
        let (title, notes) = (task.title.clone(), task.notes.clone());
        let agent = (task.agent.clone(), task.agent_session);
        let what = What {
            task: TaskItem {
                title: String::new(),
                notes: String::new(),
                agent: String::new(),
                agent_session: AgentSession::None,
                ..task.clone()
            },
            lanes: s.lanes.clone(),
            labels: s.labels.clone(),
            modules: s.modules.clone(),
            key: s.projects.iter().find(|p| p.id == s.pid).map(|p| p.key.clone()).unwrap_or_default(),
            history: s.history_tab,
        };
        (what, title, notes, agent)
    };

    // The same item with nothing else changed: keep the widgets, so typing and focus survive, and
    // only take in a title or notes that changed elsewhere (an agent) while the field is idle.
    // `Some(slot)` when the same item stays and only who holds it changed; `Some(None)` when nothing did.
    let same = match app.panel_key.borrow().as_ref() {
        Some(shown) if shown.what == what => {
            if !shown.title.has_focus() && shown.title.text() != title {
                shown.title.set_text(&title);
            }
            if !shown.notes.has_focus() && notes_text(&shown.notes) != notes {
                shown.notes.buffer().set_text(&notes);
            }
            Some((shown.agent != agent).then(|| shown.agent_slot.clone()))
        }
        _ => None,
    };
    if let Some(changed) = same {
        if let Some(slot) = changed {
            if let Some(shown) = app.panel_key.borrow_mut().as_mut() {
                shown.agent = agent.clone();
            }
            let task = TaskItem { agent: agent.0.clone(), agent_session: agent.1, ..what.task.clone() };
            fill_agent(app, &slot, &task);
        }
        return;
    }
    app.panel_key.replace(None);
    ui::clear(&app.panel);
    app.panel.set_visible(true);
    let task = TaskItem {
        title: title.clone(),
        notes: notes.clone(),
        agent: agent.0.clone(),
        agent_session: agent.1,
        ..what.task.clone()
    };
    let id = task.id.clone();

    let body = ui::vbox(10);
    let agent_slot = ui::vbox(0);
    body.set_size_request(360, -1);
    body.set_margin_top(12);
    body.set_margin_bottom(12);
    body.set_margin_start(8);
    body.set_margin_end(16);

    let tabs = ui::hbox(6);
    for (history, name) in [(false, "Details"), (true, "History")] {
        let a = app.clone();
        let class = if what.history == history { "pill on" } else { "pill" };
        let tab = ui::text_button(name, class, move || {
            a.st.borrow_mut().history_tab = history;
            a.refresh();
        });
        tab.set_hexpand(true);
        tabs.append(&tab);
    }
    let a = app.clone();
    tabs.append(&ui::button(&ui::icon("close"), "bare", "Close (Esc)", move || a.select(None)));
    body.append(&tabs);

    let crumb = ui::hbox(6);
    if let Some(project) = app.project() {
        crumb.append(&ui::project_tile(&project, 16));
        crumb.append(&ui::lbl(&project.name, "small strong"));
    }
    crumb.append(&ui::glyph(Glyph::Icon("chevron"), 10));
    crumb.append(&ui::lbl(&format!("{}-{}", what.key, task.number), "small strong"));
    body.append(&crumb);

    let title_field = gtk::Entry::new();
    title_field.set_text(&title);
    title_field.add_css_class("ob-plain");
    title_field.add_css_class("ob-title");
    let save_title = {
        let (a, id) = (app.clone(), id.clone());
        move |field: &gtk::Entry| {
            let text = field.text().trim().to_string();
            match a.task(&id) {
                // An empty title is refused by the core; put the saved one back instead of an alert.
                Some(saved) if text.is_empty() => field.set_text(&saved.title),
                Some(_) => a.edit_task(&id, |t| t.title = text),
                None => {}
            }
        }
    };
    let save = save_title.clone();
    title_field.connect_activate(move |field| save(field));
    let focus = gtk::EventControllerFocus::new();
    let field = title_field.clone();
    focus.connect_leave(move |_| save_title(&field));
    title_field.add_controller(focus);
    body.append(&title_field);

    let notes_view = gtk::TextView::new();
    notes_view.buffer().set_text(&notes);
    crate::markdown::attach(&notes_view);

    if what.history {
        let list = ui::vbox(10);
        for change in app.store.task_history(id.clone()).unwrap_or_default() {
            let entry = ui::vbox(2);
            let mut field = change.field.clone();
            if let Some(first) = field.get_mut(..1) {
                first.make_ascii_uppercase();
            }
            entry.append(&ui::lbl(&field, "strong"));
            let text = match (change.old_value.is_empty(), change.new_value.is_empty()) {
                (true, _) => change.new_value.clone(),
                (false, true) => format!("{} removed", change.old_value),
                (false, false) => format!("{} → {}", change.old_value, change.new_value),
            };
            if !text.is_empty() {
                entry.append(&ui::wrapped(&text, "", 44));
            }
            entry.append(&ui::lbl(&ui::stamp(change.at), "dim small"));
            list.append(&entry);
        }
        let scroller =
            gtk::ScrolledWindow::builder().hscrollbar_policy(gtk::PolicyType::Never).vexpand(true).child(&list).build();
        body.append(&scroller);
    } else {
        let lane_names: Vec<&str> = what.lanes.iter().map(|l| l.name.as_str()).collect();
        let lane_at = what.lanes.iter().position(|l| l.id == task.lane_id).unwrap_or(0);
        let (a, tid, lanes) = (app.clone(), id.clone(), what.lanes.clone());
        body.append(&prop(
            "half",
            "Status",
            &dropdown(&lane_names, lane_at, move |index| {
                let Some(lane) = lanes.get(index) else { return };
                let end = a.st.borrow().tasks.iter().filter(|t| t.lane_id == lane.id).count() as u32;
                a.act(a.store.move_task(tid.clone(), lane.id.clone(), end));
            }),
        ));

        let kinds: Vec<&str> = ui::KINDS.iter().map(|k| ui::kind_title(*k)).collect();
        let (a, tid) = (app.clone(), id.clone());
        let kind_at = ui::KINDS.iter().position(|k| *k == task.kind).unwrap_or(0);
        body.append(&prop(
            "grid",
            "Type",
            &dropdown(&kinds, kind_at, move |i| a.edit_task(&tid, |t| t.kind = ui::KINDS[i.min(3)])),
        ));

        let prios: Vec<&str> = ui::PRIOS.iter().map(|p| ui::prio_title(*p)).collect();
        let (a, tid) = (app.clone(), id.clone());
        let prio_at = ui::PRIOS.iter().position(|p| *p == task.priority).unwrap_or(0);
        body.append(&prop(
            "alert",
            "Priority",
            &dropdown(&prios, prio_at, move |i| a.edit_task(&tid, |t| t.priority = ui::PRIOS[i.min(4)])),
        ));

        // Labels: the ones set as chips, and a "+" that lists them all with checkboxes.
        let labels = ui::hbox(5);
        let mut shown = Vec::new();
        for label in what.labels.iter().filter(|l| task.label_ids.contains(&l.id)) {
            shown.push(ui::chip(Some(ui::glyph(Glyph::Dot(Rgb::token(&label.color)), 10)), &label.name, ""));
        }
        labels.append(&ui::flow(shown, 200));
        let choices = ui::vbox(4);
        if what.labels.is_empty() {
            choices.append(&ui::lbl("No labels yet. Add them on the Labels page.", "dim"));
        }
        let mut checks = Vec::new();
        for label in &what.labels {
            let check = gtk::CheckButton::with_label(&label.name);
            check.set_active(task.label_ids.contains(&label.id));
            choices.append(&check);
            checks.push((label.id.clone(), check));
        }
        let pop = gtk::Popover::new();
        pop.set_child(Some(&choices));
        // Saved when the list closes, so ticking several labels is one change and one redraw.
        let (a, tid) = (app.clone(), id.clone());
        pop.connect_closed(move |_| {
            let mut ids: Vec<String> =
                checks.iter().filter(|(_, check)| check.is_active()).map(|(id, _)| id.clone()).collect();
            ids.sort();
            let Some(mut saved) = a.task(&tid).map(|t| t.label_ids) else { return };
            saved.sort();
            if saved != ids {
                a.act(a.store.set_task_labels(tid.clone(), ids));
            }
        });
        let add = gtk::MenuButton::new();
        add.set_child(Some(&ui::icon("plus")));
        add.add_css_class("ob-bare");
        add.set_valign(gtk::Align::Center);
        add.set_popover(Some(&pop));
        labels.append(&add);
        body.append(&prop("tag", "Labels", &labels));

        let due = gtk::Entry::new();
        due.set_text(task.due_date.as_deref().unwrap_or(""));
        due.set_placeholder_text(Some("YYYY-MM-DD"));
        due.set_max_width_chars(11);
        due.set_width_chars(11);
        due.set_valign(gtk::Align::Center);
        let save_due = {
            let (a, tid) = (app.clone(), id.clone());
            move |field: &gtk::Entry| {
                let text = field.text().trim().to_string();
                a.edit_task(&tid, |t| t.due_date = (!text.is_empty()).then_some(text));
            }
        };
        let save = save_due.clone();
        due.connect_activate(move |field| save(field));
        let focus = gtk::EventControllerFocus::new();
        let field = due.clone();
        focus.connect_leave(move |_| save_due(&field));
        due.add_controller(focus);
        body.append(&prop("calendar", "Due date", &due));

        let mut module_names = vec!["None"];
        module_names.extend(what.modules.iter().map(|m| m.name.as_str()));
        let module_at =
            what.modules.iter().position(|m| Some(&m.id) == task.module_id.as_ref()).map(|i| i + 1).unwrap_or(0);
        let (a, tid, modules) = (app.clone(), id.clone(), what.modules.clone());
        body.append(&prop(
            "cube",
            "Module",
            &dropdown(&module_names, module_at, move |i| {
                let module = i.checked_sub(1).and_then(|i| modules.get(i)).map(|m| m.id.clone());
                a.edit_task(&tid, |t| t.module_id = module);
            }),
        ));
        fill_agent(app, &agent_slot, &task);
        body.append(&agent_slot);

        let notes_title = ui::lbl("Notes", "strong small");
        notes_title.set_margin_top(8);
        body.append(&notes_title);
        notes_view.set_wrap_mode(gtk::WrapMode::WordChar);
        notes_view.add_css_class("ob-plain");
        notes_view.add_css_class("ob-notes");
        let focus = gtk::EventControllerFocus::new();
        let (a, tid, view) = (app.clone(), id.clone(), notes_view.clone());
        focus.connect_leave(move |_| {
            let text = notes_text(&view);
            a.edit_task(&tid, |t| t.notes = text);
        });
        notes_view.add_controller(focus);
        let scroller = gtk::ScrolledWindow::builder()
            .hscrollbar_policy(gtk::PolicyType::Never)
            .vexpand(true)
            .child(&notes_view)
            .build();
        body.append(&scroller);
        body.append(&ui::lbl(&format!("Created  {}", ui::stamp(task.created_at)), "dim small"));
    }

    app.panel.append(&body);
    app.panel_key.replace(Some(Key { what, title: title_field, notes: notes_view, agent, agent_slot }));
}
