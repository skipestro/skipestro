// A board of Skipestro's tasks.
import { div, image, svg } from "gpui-kit";
import { h_flex, v_flex } from "gpui-base";
import { appHome, notify, panes, readTextFile, run, setShared, shared, spaces, terminals, theme } from "herdr";
import { COLUMNS, ago, attentionOf, chatTab, columnOf, diffTab, iconOf, isOf, placeOf, reasonOf, reportTab, reviewsOf, spent, stateOf, stepsOf, tabOf, targetOf, timeOf, versionLine, waitOf } from "./board.js";
import { dropComments } from "./comments.js";
import { folderFor } from "./folders.js";
import { cards, lastProjects, post, projects, update } from "./master.js";
import { action, ask, openTab, orange } from "./ui.js";

/** A card has room for the beginning of a note; the task's log has the rest. */
const short = (note) => note?.length > 140 ? `${note.slice(0, 139)}…` : note ?? "";

export class Overview {
  init(_props, cx) {
    this.projects = lastProjects();
    this.cards = [];
    this.error = null;
    this.update = null;
    this.revision = null;
    this.busy = new Set();
    this.filter = localStorage.getItem("filter") || null;
    this.reload(cx);
    cx.timer.every(3000, (cx) => this.reload(cx));
  }

  reload(cx) {
    this.namePane();
    if (this.loading) return;
    this.loading = true;
    this.changed = shared("skipestro.changed");
    cx.spawn(async (cx) => {
      try { this.projects = await projects(); } catch { /* the cards say what is wrong */ }
      try { this.revision = (await readTextFile(`${appHome()}/mods/projects/revision.txt`))?.trim() ?? null; } catch { this.revision = null; }
      try {
        this.cards = await cards();
        this.update = await update();
        // Comments never sent have nobody to read them once their task has ended.
        for (const card of this.cards) if (card.status === "Done" || card.status === "Cancelled") dropComments(card.id);
        this.error = null;
      } catch (e) {
        this.error = `Tasks cannot be loaded: ${e?.message ?? e}`;
      }
      this.loading = false;
      cx.notify();
    });
  }

  // A pane without a name is headed by its mod's, "projects". Only the overview and the tabs of tasks are in panes: the
  // panel is a block of the layout, and the dialogs are overlays.
  namePane() {
    const tabs = new Map(spaces().flatMap((s) => s.tabs).map((tab) => [tab.id, tab.name ?? ""]));
    const names = { Diff: "Changes", Report: "Report", Chat: "Chat" };
    const nameOf = (tab) => names[tabs.get(tab)?.split(": ")[0]] ?? "Tasks";
    for (const { pane, tab } of panes().filter((p) => p.mod === "projects" && !p.name)) run("pane.rename", { pane, name: nameOf(tab) });
  }

  choose(name, cx) {
    this.filter = name;
    if (name) localStorage.setItem("filter", name); else localStorage.removeItem("filter");
    cx.notify();
  }

  /** The master's version at the right edge, and what to do about a newer one. */
  renderVersion(line) {
    const t = theme();
    return h_flex().flex_none().h(24).gap(8).items_center().text_size(11.5).text_color(t.dim)
      .when(Boolean(line.note), (el) => el.child(div().id("update-note").text_color(t.done).child(line.note ?? "")))
      .child(div().id("version").text_color(line.problem ? t.muted : t.dim).tooltip(line.problem ?? "The master's version")
        .child(line.problem ? `${line.version} (!)` : line.version));
  }

  // The tab is found by its name, as tab.new gives a mod no id.
  specTab(card) {
    const place = placeOf(this.projects, card);
    const space = place && spaces().find((s) => s.named && !s.machine && s.name === place.space);
    return { place, space, tab: space?.tabs.find((tab) => tab.name === card.title) };
  }

  writeSpec(card, cx) {
    const { place, tab } = this.specTab(card);
    if (tab) { run("tab.select", { id: tab.id }); return; }
    if (!place) {
      notify({ title: "The task cannot be opened", body: `The master has not told of "${targetOf(card)}" yet.`, level: "warning" });
      return;
    }
    cx.spawn(async () => {
      const folder = await folderFor(place);
      if (!folder) return;
      const { space } = this.specTab(card);
      const start = { folder, argv: ["claude"], task: `/orchestrate ${card.id}` };
      if (space) run("tab.new", { space: space.id, name: card.title, ...start });
      else run("space.new", { name: place.space, tab: card.title, ...start });
    });
  }

  open(card, cx) {
    const tab = tabOf(card.id, panes(), terminals());
    if (tab) { run("tab.select", { id: tab }); return; }
    const url = card.changes?.find((change) => change.pullRequestUrl)?.pullRequestUrl || card.issueUrl;
    if (url) cx.open_url(url); else if (card.status !== "Draft") this.openChat(card);
  }

  /** Takes a step with a task, after a dialog if it needs one. */
  take({ command, label, asks }, card, cx) {
    if (asks) { ask(command, { id: card.id, title: card.title }); return; }
    this.busy.add(card.id);
    cx.notify();
    cx.spawn(async (cx) => {
      try {
        await post(`/tasks/${card.id}/${command}`);
      } catch (e) {
        notify({ title: `"${label}" failed: ${card.title}`, body: String(e?.message ?? e), level: "warning" });
      }
      this.busy.delete(card.id);
      setShared("skipestro.changed", Date.now());
      cx.notify();
    });
  }

  /** The conversation with the task's agent, which a draft has none of, and what a person can do with the task. */
  renderSteps(card, steps) {
    return h_flex().flex_wrap().gap(5).child(action(`chat-${card.id}`, "Chat", () => this.openChat(card))).children(steps.map((step) =>
      action(`${step.command}-${card.id}`, step.label, this.busy.has(card.id) ? null : (cx) => this.take(step, card, cx))));
  }

  openDiff(card, change) {
    openTab(diffTab(change), { view: "diff", task: card.id, repository: change.repository });
  }

  openChat(card) {
    openTab(chatTab(card), { view: "chat", task: card.id });
  }

  /**
   * The repositories a task in review changed. The names are a column of their own, as wide as the longest, so that the
   * buttons are right beside them and in line. The decisions are made beside the changes, not blindly here.
   */
  renderChanges(card) {
    return h_flex().gap(10).items_start().text_size(11.5).text_color(theme().muted)
      .child(v_flex().min_w(0).gap(4).children(card.changes.map((change) => h_flex().h(22).items_center()
        .child(div().min_w(0).truncate().child(change.repository)))))
      .child(v_flex().flex_none().gap(4).children(card.changes.map((change) => this.changeButtons(card, change))));
  }

  changeButtons(card, change) {
    const id = `${card.id}-${change.repository}`;
    return h_flex().gap(5)
      // Always there, so that "View diff" is at the same place for every repository.
      .child(action(`pr-${id}`, "View PR", change.pullRequestUrl ? (cx) => cx.open_url(change.pullRequestUrl) : null).tooltip(change.pullRequestUrl ?? "No pull request"))
      .child(action(`diff-${id}`, "View diff", () => this.openDiff(card, change)));
  }

  agentIcon(card, place = "board") {
    const icon = iconOf(card.agent);
    return div().id(`agent-${place}-${card.id}`).flex_none().mt(4).tooltip(card.agent)
      .child(icon.tint ? svg(icon.path).size(14).text_color(theme().foreground) : image(icon.path).w(14).h(14));
  }

  /** The number of the task's issue, before the title. Not a part of the title, by which the tab with the spec is found. */
  issueNumber(card) {
    return div().flex_none().text_size(12.8).text_color(theme().dim).child(`#${card.issueNumber}`);
  }

  /** Red is for what went wrong alone, so that it stands out in the list and on the board. */
  stateColor(state) {
    const t = theme();
    return { waiting: t.foreground, failed: t.blocked, done: t.done }[state] ?? t.dim;
  }

  place(card) {
    return `${targetOf(card)}${card.workerId ? ` · ${card.workerId}` : ""}`;
  }

  /** The tasks that wait for a person, of all projects whatever the filter, each with the whole reason. */
  renderAttention(urgent, reviews) {
    const t = theme();
    const row = (card, index) => {
      const review = card.status === "InReview";
      const changed = review && card.changes?.length > 0;
      // The repositories a review changed are named beside their buttons.
      const steps = stepsOf(card);
      const about = [changed ? null : targetOf(card), reasonOf(card)].filter(Boolean);
      return v_flex().id(`a-${card.id}`).px(10).py(8).gap(3).when(index > 0, (el) => el.border_t_1().border_color(t.border))
        .hover((s) => s.bg(t.hover)).on_click((_e, cx) => this.open(card, cx))
        .child(h_flex().gap(6).items_start().when(Boolean(card.agent), (el) => el.child(this.agentIcon(card, "attention")))
          // The status follows the title, away from the numbers at the right edge.
          .child(h_flex().flex_1().min_w(0).gap(5).items_start()
            .when(Boolean(card.issueNumber), (el) => el.child(this.issueNumber(card)))
            .child(div().min_w(0).text_size(12.8).child(card.title))
            .when(review, (el) => el.children(["·", "In review"].map((text) => div().flex_none().mt(2).text_size(11).text_color(t.muted).child(text)))))
          .child(div().flex_none().mt(2).text_size(11).text_color(t.dim)
            .child([...(card.workerId ? [card.workerId] : []), ...spent(card), ago(card.updatedAt, Date.now())].join(" · "))))
        .when(about.length > 0, (el) => el.child(h_flex().items_start().text_size(11.5).text_color(t.dim)
          .when(about.length > 1, (el) => el.child(div().flex_none().child(`${about[0]} · `)))
          .child(div().flex_1().min_w(0).text_color(this.stateColor(waitOf(card))).child(about.at(-1) ?? ""))))
        .when(changed, (el) => el.child(this.renderChanges(card)))
        // Like changes, a report is decided on where it is read.
        .when(review && !changed, (el) => el.child(h_flex().child(action(`report-${card.id}`, "View report", () => openTab(reportTab(card), { view: "report", task: card.id })))))
        .child(this.renderSteps(card, steps));
    };
    const count = (title, list, color) => h_flex().gap(6).text_color(color).child(title).child(div().text_color(t.dim).child(String(list.length)));
    // A long list scrolls, so that the board keeps half of the panel.
    return v_flex().flex_none().max_h("50%").gap(8)
      // Each count has its own title, since reviews may be out of sight below the rest.
      .child(h_flex().h(24).gap(14).items_center().text_size(11.5).font_semibold()
        .when(urgent.length > 0, (el) => el.child(count("Needs your attention", urgent, orange())))
        .when(reviews.length > 0, (el) => el.child(count("In review", reviews, t.muted))))
      // The frame is around what scrolls, not on it, or its lower edge would scroll out of sight.
      .child(v_flex().min_h(0).rounded(8).overflow_hidden().bg(t.surface).border_1().border_color(t.border)
        .child(v_flex().id("attention").min_h(0).overflow_y_scrollbar().children([...urgent, ...reviews].map(row))));
  }

  renderCard(card) {
    const t = theme();
    const wait = waitOf(card);
    const state = stateOf(card);
    // Those of a task that waits are in the list above the board, beside the reason.
    const steps = wait ? [] : stepsOf(card);
    return v_flex().id(`c-${card.id}`).p(9).gap(5).rounded(8).bg(t.surface).border_1().border_color(t.border).hover((s) => s.border_color(t.input))
      .on_click((_e, cx) => this.open(card, cx))
      .child(h_flex().gap(6).items_start().when(Boolean(card.agent), (el) => el.child(this.agentIcon(card)))
        .when(Boolean(card.issueNumber), (el) => el.child(this.issueNumber(card)))
        .child(div().flex_1().min_w(0).text_size(12.8).child(card.title))
        .when(Boolean(state), (el) => el.child(div().flex_none().mt(2).text_size(11).text_color(this.stateColor(state)).child(state ?? ""))))
      .child(h_flex().gap(8).text_size(11).text_color(t.dim)
        .child(div().flex_1().min_w(0).truncate().child(this.place(card)))
        .child(div().flex_none().child([...spent(card), timeOf(card, Date.now())].join(" · "))))
      // Why a task waits is said once, in the list above the board.
      .when(Boolean(card.note) && !wait, (el) => el.child(div().text_size(11.5).text_color(t.muted).child(short(card.note))))
      .when(!wait && card.status !== "Draft", (el) => el.child(this.renderSteps(card, steps)))
      .when(card.status === "Draft", (el) => el.child(h_flex()
        .child(action(`spec-${card.id}`, this.specTab(card).tab ? "Open spec" : "Write spec", (cx) => this.writeSpec(card, cx)))));
  }

  renderColumn(column, list) {
    const t = theme();
    // All are as wide, empty ones too, so that cards keep their size when a column fills or empties.
    return v_flex().h_full().gap(8).flex_1().min_w(0)
      .child(h_flex().h(24).gap(6).items_center().text_size(11.5).font_semibold()
        .text_color(t.muted)
        .child(column.title).child(div().text_color(t.dim).child(String(list.length))))
      .child(v_flex().id(`col-${column.id}`).flex_1().min_h(0).gap(7).overflow_y_scrollbar().children(list.map((card) => this.renderCard(card))));
  }

  render(cx) {
    if (shared("skipestro.changed") !== this.changed) this.reload(cx);
    const t = theme();
    const project = this.projects.find((p) => p.name === this.filter);
    const attention = attentionOf(this.cards);
    const reviews = reviewsOf(this.cards);
    const shown = project ? this.cards.filter((card) => isOf(project, card, this.projects)) : this.cards;
    const line = versionLine(this.update, this.revision);
    const chip = (id, text, on, name) => h_flex().id(id).h(24).px(10).items_center().rounded(12).text_size(11.5)
      .bg(on ? t.selected : t.background).text_color(on ? t.foreground : t.muted).hover((s) => s.bg(t.hover))
      .on_click((_e, cx) => this.choose(name, cx)).child(text);
    return v_flex().id("overview").size_full().px(14).pb(14).pt(2).gap(10).bg(t.background).text_color(t.foreground).text_size(12.8)
      .when(attention.length + reviews.length > 0, (el) => el.child(this.renderAttention(attention, reviews)))
      .child(h_flex().gap(10).items_start()
        .child(h_flex().flex_1().min_w(0).gap(5).flex_wrap().child(chip("f-all", "All projects", !project, null))
          .children(this.projects.map((p) => chip(`f-${p.name}`, p.name, p === project, p.name))))
        .when(Boolean(line), (el) => el.child(this.renderVersion(line))))
      .when(Boolean(this.error), (el) => el.child(div().text_size(11.5).text_color(t.blocked).child(this.error ?? "")))
      .child(h_flex().id("board").flex_1().min_h(0).gap(12).items_start()
        .children(COLUMNS.map((column) => this.renderColumn(column, shown.filter((card) => columnOf(card) === column.id)))));
  }
}
