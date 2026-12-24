// The sessions of every machine and a board of AgentSwarm's tasks.
import { div } from "gpui-kit";
import { h_flex, v_flex } from "gpui-base";
import { appHome, notify, openOverlay, panes, readTextFile, run, shared, spaces, terminals, theme } from "herdr";
import { parseProjects } from "./catalog.js";
import { COLUMNS, ago, columnOf, repositoriesOf, sessionIn, sessionsOf, workspaceFor } from "./board.js";
import { MASTER, cards } from "./master.js";

/** A card has room for the beginning of a note; the task's page has the rest. */
const short = (note) => note?.length > 140 ? `${note.slice(0, 139)}…` : note ?? "";

export class Overview {
  init(_props, cx) {
    this.projects = [];
    this.cards = [];
    this.error = null;
    this.filter = localStorage.getItem("filter") || null;
    this.reload(cx);
    cx.timer.every(3000, (cx) => this.reload(cx));
  }

  reload(cx) {
    if (this.loading) return;
    this.loading = true;
    this.changed = shared("agentswarm.changed");
    cx.spawn(async (cx) => {
      try { this.projects = parseProjects(await readTextFile(`${appHome()}/projects.json`) ?? ""); } catch { /* the panel says what is wrong */ }
      try {
        this.cards = await cards();
        this.error = null;
      } catch (e) {
        this.error = `Tasks cannot be loaded: ${e?.message ?? e}`;
      }
      this.loading = false;
      cx.notify();
    });
  }

  choose(name, cx) {
    this.filter = name;
    if (name) localStorage.setItem("filter", name); else localStorage.removeItem("filter");
    cx.notify();
  }

  ask(form, card) {
    openOverlay({ mod: "projects", kind: "dialog", width: 460, props: { form, id: card?.id, title: card?.title, repositories: form === "draft" ? this.repositories() : undefined } });
  }

  /** The repositories a new draft can be for, the filtered project's first. */
  repositories() {
    const chosen = this.projects.filter((p) => p.name === this.filter);
    return [...new Set([...chosen, ...this.projects].flatMap((p) => [...repositoriesOf(p)]))];
  }

  // The tab is found by its name, as tab.new gives a mod no id.
  specTab(card) {
    const workspace = workspaceFor(this.projects, card.repository);
    const space = workspace && spaces().find((s) => s.named && !s.machine && s.name === workspace.space);
    return { workspace, space, tab: space?.tabs.find((tab) => tab.name === card.title) };
  }

  writeSpec(card) {
    const { workspace, space, tab } = this.specTab(card);
    if (tab) { run("tab.select", { id: tab.id }); return; }
    if (!workspace) {
      notify({ title: "No folder for this task", body: `No workspace in projects.json has the repository "${card.repository}".`, level: "warning" });
      return;
    }
    const start = { folder: workspace.folder, argv: ["claude"], task: `/orchestrate ${card.id}` };
    if (space) run("tab.new", { space: space.id, name: card.title, ...start });
    else run("space.new", { name: workspace.space, tab: card.title, ...start });
  }

  open(card, cx) {
    const session = sessionsOf(panes(), spaces(), terminals()).find((s) => s.task === card.id);
    if (session) run("tab.select", { id: session.tab });
    else cx.open_url(card.pullRequests[0] || (card.status === "Draft" && card.issueUrl) || `${MASTER}/ui/task/${card.id}`);
  }

  action(id, text, act) {
    const t = theme();
    return h_flex().id(id).h(22).px(8).items_center().rounded(6).text_size(11.5).bg(t.raised).border_1().border_color(t.border)
      .hover((s) => s.bg(t.selected)).on_click((_e, cx) => { cx.stop_propagation(); act(cx); }).child(text);
  }

  renderCard(card) {
    const t = theme();
    const actions = card.status === "Draft"
      ? [this.action(`spec-${card.id}`, this.specTab(card).tab ? "Open spec" : "Write spec", () => this.writeSpec(card))]
      : card.status === "InReview"
        ? [["accept", "Accept"], ["send-back", "Send back"], ["decline", "Decline"]].map(([form, text]) => this.action(`${form}-${card.id}`, text, () => this.ask(form, card)))
        : [];
    const ended = card.status === "Cancelled" || card.status === "Failed" || card.status === "Stopped" ? `${card.status} · ` : "";
    return v_flex().id(`c-${card.id}`).p(9).gap(5).rounded(8).bg(t.surface).border_1().border_color(t.border).hover((s) => s.border_color(t.input))
      .on_click((_e, cx) => this.open(card, cx))
      .child(div().text_size(12.8).child(card.title))
      .child(div().text_size(11).text_color(t.dim).truncate().child(`${ended}${card.repository}${card.workerId ? ` · ${card.workerId}` : ""} · ${ago(card.updatedAt, Date.now())}`))
      .when(Boolean(card.note), (el) => el.child(div().text_size(11.5).text_color(card.waiting ? t.blocked : t.muted).child(short(card.note))))
      .when(actions.length > 0, (el) => el.child(h_flex().flex_wrap().gap(5).children(actions)));
  }

  renderColumn(column, list) {
    const t = theme();
    // Empty columns leave their room to the others, so that all fit side by side.
    return v_flex().h_full().gap(8).when(list.length > 0, (el) => el.flex_1().min_w(0)).when(!list.length, (el) => el.w(78).flex_none())
      .child(h_flex().h(24).gap(6).items_center().text_size(11.5).font_semibold()
        .text_color(column.id === "waiting" && list.length ? t.blocked : t.muted)
        .child(column.title).child(div().text_color(t.dim).child(String(list.length)))
        .when(column.id === "drafts", (el) => el.child(div().flex_1()).child(
          h_flex().id("new-draft").size(20).items_center().justify_center().rounded(5).text_size(15).text_color(t.muted)
            .hover((s) => s.bg(t.selected).text_color(t.foreground)).on_click(() => this.ask("draft")).child("+"))))
      .child(v_flex().id(`col-${column.id}`).flex_1().min_h(0).gap(7).overflow_y_scrollbar().children(list.map((card) => this.renderCard(card))));
  }

  renderSession(session) {
    const t = theme();
    return h_flex().id(`s-${session.pane}`).px(8).py(5).gap(8).rounded(7).items_center().hover((s) => s.bg(t.hover))
      .on_click(() => run("tab.select", { id: session.tab }))
      .child(div().size(7).rounded(4).flex_none().bg(t[session.status] ?? t.unknown))
      .child(v_flex().flex_1().min_w(0)
        .child(div().truncate().child(session.name))
        .child(div().truncate().text_size(11).text_color(t.dim).child(session.machine ? `${session.space} · ${session.machine}` : session.space)));
  }

  render(cx) {
    if (shared("agentswarm.changed") !== this.changed) this.reload(cx);
    const t = theme();
    const project = this.projects.find((p) => p.name === this.filter);
    const repositories = project && repositoriesOf(project);
    const shown = repositories ? this.cards.filter((card) => repositories.has(card.repository)) : this.cards;
    const sessions = sessionsOf(panes(), spaces(), terminals()).filter((s) => !project || sessionIn(project, s, this.cards));
    const chip = (id, text, on, name) => h_flex().id(id).h(24).px(10).items_center().rounded(12).text_size(11.5)
      .bg(on ? t.selected : t.background).text_color(on ? t.foreground : t.muted).hover((s) => s.bg(t.hover))
      .on_click((_e, cx) => this.choose(name, cx)).child(text);
    return v_flex().id("overview").size_full().p(14).gap(10).bg(t.background).text_color(t.foreground).text_size(12.8)
      .child(h_flex().gap(5).flex_wrap().child(chip("f-all", "All projects", !project, null))
        .children(this.projects.map((p) => chip(`f-${p.name}`, p.name, p === project, p.name))))
      .when(Boolean(this.error), (el) => el.child(div().text_size(11.5).text_color(t.blocked).child(this.error ?? "")))
      .child(h_flex().flex_1().min_h(0).gap(14).items_start()
        .child(v_flex().w(220).flex_none().h_full().gap(8)
          .child(h_flex().h(24).gap(6).items_center().text_size(11.5).font_semibold().text_color(t.muted).child("Sessions").child(div().text_color(t.dim).child(String(sessions.length))))
          .child(v_flex().id("sessions").flex_1().min_h(0).gap(1).overflow_y_scrollbar().children(sessions.map((s) => this.renderSession(s)))))
        .child(h_flex().id("board").flex_1().min_w(0).h_full().gap(12).items_start()
          .children(COLUMNS.map((column) => this.renderColumn(column, shown.filter((card) => columnOf(card) === column.id))))));
  }
}
