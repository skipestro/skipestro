// Projects, the workspaces and repositories in them and the sessions open on each.
import { div } from "gpui-kit";
import { h_flex, v_flex } from "gpui-base";
import { home, nextCommand, openOverlay, panes, run, spaces, terminals, theme } from "herdr";
import { updateNote, versionOf } from "./board.js";
import { namesForTasks, nameFromTitle, nextSessionName } from "./catalog.js";
import { chooseFolder, folderFor, folderOf } from "./folders.js";
import { lastProjects, projects, update } from "./master.js";
import { Choices, openMenu } from "./menu.js";

/** The space and the tab the overview has to itself. */
const OVERVIEW = "Skipestro Dashboard";

const CHOICE = "skipestro.panel-choice";

/** Opens a dialog on a project, or on a new one. A click beside it would lose what was typed. */
const openDialog = (view, project = null) => openOverlay({ mod: "projects", kind: "dialog", modal: true, width: view === "project" ? 560 : 460, props: { view, project } });

export class Projects {
  init(_props, cx) {
    this.projects = lastProjects();
    this.choices = new Choices(CHOICE);
    this.error = null;
    this.update = null;
    this.reload(cx);
    this.askVersion(cx);
    cx.timer.every(3000, (cx) => this.reload(cx));
    cx.timer.every(10000, (cx) => this.askVersion(cx));
    cx.spawn(async (cx) => { for (;;) if (await nextCommand() === "overview") this.openOverview(cx); });
    cx.timer.every(1000, () => {
      this.nameSessions();
      for (const [command, args] of namesForTasks(spaces(), terminals())) run(command, args);
    });
  }

  reload(cx) {
    if (this.loading) return;
    this.loading = true;
    cx.spawn(async (cx) => {
      // Without the master its last list stays, and sessions can be opened all the same.
      try {
        this.projects = await projects();
        this.error = null;
      } catch (e) {
        this.error = String(e?.message ?? e);
      }
      this.loading = false;
      cx.notify();
    });
  }

  askVersion(cx) {
    cx.spawn(async (cx) => {
      try { this.update = await update(); } catch { this.update = null; }
      cx.notify();
    });
  }

  // A space is found by its name, which is all space.new lets a mod know it by.
  spaceOf(place) {
    return spaces().find((s) => s.named && !s.machine && s.name === place.space);
  }

  openOverview(cx) {
    const space = () => spaces().find((s) => s.named && !s.machine && s.name === OVERVIEW);
    const board = (s) => s?.tabs.find((tab) => tab.name === OVERVIEW);
    const add = (s) => run("tab.new", { space: s.id, name: OVERVIEW, mod: "projects", props: { view: "overview" } });
    const there = space();
    if (board(there)) { run("tab.select", { id: board(there).id }); return; }
    if (there) { add(there); return; }
    if (this.opening) return;
    this.opening = true;
    // A new space always starts with a terminal, which goes once the overview is beside it.
    run("space.new", { name: OVERVIEW, tab: "shell", folder: home() });
    cx.spawn(async (cx) => {
      for (let i = 0; i < 50 && !space(); i += 1) await cx.sleep(100);
      if (space()) add(space());
      for (let i = 0; i < 50 && !board(space()); i += 1) await cx.sleep(100);
      const shell = board(space()) && space().tabs.find((tab) => tab.name === "shell");
      if (shell) run("tab.close", { id: shell.id, confirmed: true });
      this.opening = false;
    });
  }

  startSession(place, cx) {
    cx.spawn(async () => {
      const folder = await folderFor(place);
      if (!folder) return;
      const space = this.spaceOf(place);
      const start = { folder, argv: ["claude"] };
      const name = nextSessionName((space?.tabs ?? []).map((tab) => tab.name));
      if (space) run("tab.new", { space: space.id, name, ...start });
      else run("space.new", { name: place.space, tab: name, ...start });
    });
  }

  nameSessions() {
    const sessions = panes().filter((pane) => pane.app === "claude-code");
    for (const place of this.projects.flatMap((project) => project.places)) {
      for (const tab of this.spaceOf(place)?.tabs ?? []) {
        const name = nameFromTitle(tab.name, sessions.find((pane) => pane.tab === tab.id)?.title);
        if (name) run("tab.rename", { id: tab.id, name });
      }
    }
  }

  open(place, cx) {
    const space = this.spaceOf(place);
    if (space) { run("space.select", { id: space.id }); return; }
    cx.spawn(async () => {
      const folder = await folderFor(place);
      if (folder) run("space.new", { name: place.space, folder });
    });
  }

  takeChoice(cx) {
    const choice = this.choices.take();
    if (!choice) return;
    // Not while rendering, which is when the choice is found.
    if (choice.command !== "folder") { cx.spawn(async () => { openDialog(choice.command, choice.about); }); return; }
    const place = this.projects.flatMap((project) => project.places).find(({ id }) => id === choice.about);
    if (place) cx.spawn(() => chooseFolder(place));
  }

  dot(status) {
    const t = theme();
    return div().size(7).rounded(4).flex_none().bg(status ? t[status] ?? t.unknown : t.border);
  }

  renderPlace(place) {
    const t = theme();
    const space = this.spaceOf(place);
    const folder = folderOf(place);
    return v_flex()
      .child(h_flex().id(`w-${place.space}`).h(28).px(8).gap(7).rounded(7).items_center()
        .when(Boolean(space?.active), (el) => el.bg(t.raised)).hover((s) => s.bg(t.hover))
        .tooltip(folder ?? "No folder yet: a click asks for it")
        .on_mouse_down("right", () => openMenu(CHOICE, place.id, [{ command: "folder", label: folder ? "Change folder…" : "Choose folder…" }]))
        .on_click((_e, cx) => this.open(place, cx))
        .child(this.dot(space?.status))
        .child(div().flex_1().min_w(0).truncate().child(place.name))
        .child(h_flex().id(`new-${place.space}`).size(20).flex_none().items_center().justify_center().rounded(5).text_size(15).text_color(t.muted)
          .hover((s) => s.bg(t.selected).text_color(t.foreground))
          .on_click((_e, cx) => { cx.stop_propagation(); this.startSession(place, cx); })
          .child("+")))
      .children((space?.tabs ?? []).map((tab) =>
        h_flex().id(`t-${tab.id}`).h(25).pl(24).pr(8).gap(7).rounded(7).items_center().text_size(12)
          .text_color(space.active && tab.active ? t.foreground : t.muted).hover((s) => s.bg(t.hover))
          .on_click(() => run("tab.select", { id: tab.id }))
          .child(this.dot(tab.status))
          .child(div().flex_1().min_w(0).truncate().child(tab.name))));
  }

  render(cx) {
    this.takeChoice(cx);
    const t = theme();
    const note = updateNote(this.update);
    return v_flex().id("projects").size_full().bg(t.chrome).text_color(t.foreground).text_size(12.8).p(8).gap(2).overflow_y_scrollbar()
      .child(h_flex().id("overview").h(28).px(8).mb(6).gap(7).rounded(7).items_center().font_medium()
        .when(spaces().some((s) => s.active && s.name === OVERVIEW), (el) => el.bg(t.raised)).hover((s) => s.bg(t.hover))
        .on_click((_e, cx) => this.openOverview(cx))
        .child(div().flex_1().min_w(0).truncate().child(OVERVIEW))
        .when(Boolean(note), (el) => el.child(div().id("update-note").flex_none().text_size(11.5).text_color(t.done)
          .tooltip(this.update?.available ? versionOf(this.update.available) : "").child(note ?? ""))))
      .when(Boolean(this.error), (el) => el.child(div().px(8).py(6).text_size(11.5).text_color(this.projects.length ? t.dim : t.blocked).child(this.error ?? "")))
      .children(this.projects.map((project) => v_flex().pb(8)
        .child(div().id(`p-${project.name}`).px(8).py(5).text_size(11).font_semibold().text_color(t.dim).truncate()
          .when(!project.rest, (el) => el.on_mouse_down("right", () => openMenu(CHOICE, project.name, [{ command: "project", label: "Edit…" }, { command: "project-removal", label: "Remove…" }])))
          .child(project.name))
        .children(project.places.map((place) => this.renderPlace(place)))))
      .child(h_flex().id("new-project").h(28).px(8).gap(7).rounded(7).items_center().text_size(12).text_color(t.muted).hover((s) => s.bg(t.hover).text_color(t.foreground))
        .on_click(() => openDialog("project")).child("+ New project"));
  }
}
