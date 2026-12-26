// Projects, their workspaces and the sessions open in each.
import { div } from "gpui-kit";
import { h_flex, v_flex } from "gpui-base";
import { appHome, home, nextCommand, panes, readTextFile, run, spaces, terminals, theme } from "herdr";
import { updateNote, versionOf } from "./board.js";
import { namesForTasks, nameFromTitle, nextSessionName, parseProjects } from "./catalog.js";
import { update } from "./master.js";

/** The space and the tab the overview has to itself. */
const OVERVIEW = "AgentSwarm Dashboard";

export class Projects {
  init(_props, cx) {
    this.projects = [];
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
    cx.spawn(async (cx) => {
      let text = null;
      try { text = await readTextFile(`${appHome()}/projects.json`); } catch { /* shown as missing */ }
      if (text === this.text) return;
      this.text = text;
      // A file that cannot be read leaves the last good list in place.
      try {
        this.error = null;
        if (text === null) throw new Error("projects.json is missing");
        this.projects = parseProjects(text);
      } catch (e) {
        this.error = String(e?.message ?? e);
      }
      cx.notify();
    });
  }

  askVersion(cx) {
    cx.spawn(async (cx) => {
      // The master is away while it is replaced, so an update under way stays on show.
      try { this.update = await update(); } catch { if (!this.update?.updating) this.update = null; }
      cx.notify();
    });
  }

  // A space is found by its name, which is all space.new lets a mod know it by.
  spaceOf(workspace) {
    return spaces().find((s) => s.named && !s.machine && s.name === workspace.space);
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

  startSession(workspace) {
    const space = this.spaceOf(workspace);
    const start = { folder: workspace.folder, argv: ["claude"] };
    const name = nextSessionName((space?.tabs ?? []).map((tab) => tab.name));
    if (space) run("tab.new", { space: space.id, name, ...start });
    else run("space.new", { name: workspace.space, tab: name, ...start });
  }

  nameSessions() {
    const sessions = panes().filter((pane) => pane.app === "claude-code");
    for (const workspace of this.projects.flatMap((project) => project.workspaces)) {
      for (const tab of this.spaceOf(workspace)?.tabs ?? []) {
        const name = nameFromTitle(tab.name, sessions.find((pane) => pane.tab === tab.id)?.title);
        if (name) run("tab.rename", { id: tab.id, name });
      }
    }
  }

  open(workspace) {
    const space = this.spaceOf(workspace);
    if (space) run("space.select", { id: space.id });
    else run("space.new", { name: workspace.space, folder: workspace.folder });
  }

  dot(status) {
    const t = theme();
    return div().size(7).rounded(4).flex_none().bg(status ? t[status] ?? t.unknown : t.border);
  }

  renderWorkspace(workspace) {
    const t = theme();
    const space = this.spaceOf(workspace);
    return v_flex()
      .child(h_flex().id(`w-${workspace.space}`).h(28).px(8).gap(7).rounded(7).items_center()
        .when(Boolean(space?.active), (el) => el.bg(t.raised)).hover((s) => s.bg(t.hover))
        .on_click(() => this.open(workspace))
        .child(this.dot(space?.status))
        .child(div().flex_1().min_w(0).truncate().child(workspace.name))
        .child(h_flex().id(`new-${workspace.space}`).size(20).flex_none().items_center().justify_center().rounded(5).text_size(15).text_color(t.muted)
          .hover((s) => s.bg(t.selected).text_color(t.foreground))
          .on_click((_e, cx) => { cx.stop_propagation(); this.startSession(workspace); })
          .child("+")))
      .children((space?.tabs ?? []).map((tab) =>
        h_flex().id(`t-${tab.id}`).h(25).pl(24).pr(8).gap(7).rounded(7).items_center().text_size(12)
          .text_color(space.active && tab.active ? t.foreground : t.muted).hover((s) => s.bg(t.hover))
          .on_click(() => run("tab.select", { id: tab.id }))
          .child(this.dot(tab.status))
          .child(div().flex_1().min_w(0).truncate().child(tab.name))));
  }

  render() {
    const t = theme();
    const note = updateNote(this.update);
    return v_flex().id("projects").size_full().bg(t.chrome).text_color(t.foreground).text_size(12.8).p(8).gap(2).overflow_y_scrollbar()
      .child(h_flex().id("overview").h(28).px(8).mb(6).gap(7).rounded(7).items_center().font_medium()
        .when(spaces().some((s) => s.active && s.name === OVERVIEW), (el) => el.bg(t.raised)).hover((s) => s.bg(t.hover))
        .on_click((_e, cx) => this.openOverview(cx))
        .child(div().flex_1().min_w(0).truncate().child(OVERVIEW))
        .when(Boolean(note), (el) => el.child(div().id("update-note").flex_none().text_size(11.5).text_color(t.done)
          .tooltip(this.update?.available ? versionOf(this.update.available) : "").child(note ?? ""))))
      .when(Boolean(this.error), (el) => el.child(div().px(8).py(6).text_size(11.5).text_color(t.blocked).child(this.error)))
      .children(this.projects.map((project) => v_flex().pb(8)
        .child(div().px(8).py(5).text_size(11).font_semibold().text_color(t.dim).truncate().child(project.name))
        .children(project.workspaces.map((workspace) => this.renderWorkspace(workspace)))));
  }
}
