// The workers with the task each is on, and the menu that starts and stops them and tries a failed update again.
import { div, svg } from "gpui-kit";
import { h_flex, v_flex } from "gpui-base";
import { closeOverlay, layout, openOverlay, panes, run, setShared, shared, terminals, theme } from "herdr";
import { componentsOf, controlsOf, eventOf, stillFailed, tabOf, updateProblemOf, versionOf, workersOf } from "./board.js";
import { Icons } from "./icons.js";
import { post, workers } from "./master.js";

// The menu is gone once a choice is made, so the list sends it to the master and tells what came of it.
const CHOICE = "agentswarm.worker-choice";

/** What the list says while the master carries out a choice. */
const BUSY = { start: "Starting…", stop: "Stopping…", update: "Updating…" };

/** Narrower than this Herdr folds its side bar into a rail. */
const RAIL = 160;

export class Workers {
  init(_props, cx) {
    this.workers = null;
    this.error = null;
    this.busy = {};
    this.failed = {};
    this.icons = new Icons();
    // Shared values outlive a restart; a choice made before this list was there is not carried out.
    this.chosen = shared(CHOICE)?.at;
    this.reload(cx);
    cx.timer.every(3000, (cx) => this.reload(cx));
  }

  reload(cx) {
    if (this.loading) return;
    this.loading = true;
    cx.spawn(async (cx) => {
      try {
        this.workers = workersOf(...await workers());
        this.failed = stillFailed(this.failed, this.workers);
        this.error = null;
      } catch (e) {
        // The last list stays, as the master is away for a moment while it is replaced.
        this.error = `Workers cannot be loaded: ${e?.message ?? e}`;
      }
      cx.notify();
      await this.icons.load((this.workers ?? []).flatMap(componentsOf).map(({ icon }) => icon).filter(Boolean));
      this.loading = false;
      cx.notify();
    });
  }

  // A shared value renders every mod anew, which is how the list learns of a choice.
  takeChoice(cx) {
    const choice = shared(CHOICE);
    if (!choice || choice.at === this.chosen) return;
    this.chosen = choice.at;
    const { worker, command } = choice;
    if (this.busy[worker]) return;
    this.busy[worker] = BUSY[command];
    delete this.failed[worker];
    cx.spawn(async (cx) => {
      try {
        await post(`/workers/${encodeURIComponent(worker)}/${command}`);
      } catch (e) {
        const online = Boolean(this.workers?.find(({ id }) => id === worker)?.online);
        this.failed[worker] = { command, online, text: String(e?.message ?? e) };
      }
      delete this.busy[worker];
      cx.notify();
      this.reload(cx);
    });
  }

  openMenu(worker) {
    const items = controlsOf(worker);
    openOverlay({ mod: "projects", kind: "popup", width: 190, height: items.length * 31 + 12, props: { view: "worker-menu", worker: worker.id, items } });
  }

  openTask(task) {
    const tab = tabOf(task.id, panes(), terminals());
    if (tab) run("tab.select", { id: tab });
  }

  dot(worker) {
    const t = theme();
    return div().size(7).rounded(4).flex_none().bg(worker.online ? t.ansi2 : t.border);
  }

  // Of a worker that is off nobody knows whether they work.
  componentIcon(worker, { name, icon, otherIcon, problem, about }) {
    const t = theme();
    return div().id(`component-${worker.id}-${name}`).flex_none().tooltip(about)
      .child(svg(this.icons.path(icon) ?? otherIcon).size(14).text_color(!worker.online ? t.dim : problem ? t.blocked : t.muted));
  }

  renderWorker(worker) {
    const t = theme();
    const { currentTask: task, id, tunnel } = worker;
    const line = (text) => div().min_w(0).truncate().text_size(11.5).text_color(t.muted).child(text);
    // The master knows better why a worker does not run, and whether that still holds.
    const problem = tunnel?.workerProblem ?? this.failed[id]?.text;
    const notUpdated = updateProblemOf(worker);
    const components = componentsOf(worker);
    return v_flex().pb(6)
      .child(h_flex().h(28).pl(8).pr(4).gap(7).items_center()
        .child(div().id(`online-${id}`).flex_none().tooltip(worker.online ? "Online" : "Offline").child(this.dot(worker)))
        .child(h_flex().flex_1().min_w(0).gap(5).items_center().child(div().min_w(0).truncate().child(id))
          .when(Boolean(this.busy[id]), (el) => el.children(["·", this.busy[id] ?? ""].map((text) => div().flex_none().text_size(11.5).text_color(t.muted).child(text)))))
        .when(Boolean(worker.version), (el) => el.child(div().id(`version-${id}`).flex_none().text_size(11)
          .text_color(notUpdated ? t.blocked : t.dim).tooltip(notUpdated ?? "The worker's version")
          .child(notUpdated ? `${versionOf(worker.version)} (!)` : versionOf(worker.version))))
        .when(Boolean(tunnel) && !this.busy[id], (el) => el.child(h_flex().id(`menu-${id}`).size(20).flex_none().items_center().justify_center().rounded(5)
          .text_color(t.muted).hover((s) => s.bg(t.selected).text_color(t.foreground)).tooltip("What to do with the worker")
          .on_click(() => this.openMenu(worker))
          .child(svg("mods/workspace-chrome/chevron-down.svg").size(13).flex_none()))))
      .when(components.length > 0, (el) => el.child(h_flex().flex_wrap().pl(22).pr(8).pb(3).gap(7).children(components.map((component) => this.componentIcon(worker, component)))))
      .when(Boolean(problem) && !this.busy[id], (el) => el.child(div().id(`problem-${id}`).pl(22).pr(8).tooltip(problem ?? "").child(line(problem ?? "").text_color(t.blocked))))
      .when(Boolean(task) || worker.online, (el) => el.child(task
        ? v_flex().id(`task-${id}`).ml(14).mr(4).px(8).py(3).gap(1).rounded(7).hover((s) => s.bg(t.hover)).tooltip(task.title)
          .on_click(() => this.openTask(task))
          .child(div().min_w(0).truncate().text_size(12).child(task.title))
          .when(Boolean(task.lastEvent), (el) => el.child(line(eventOf(task.lastEvent))))
        : div().pl(22).pr(8).child(line("Idle").text_color(t.dim))));
  }

  render(cx) {
    this.takeChoice(cx);
    const t = theme();
    const list = this.workers ?? [];
    const width = layout()?.children?.find((node) => node.id === "sidebar")?.size?.px;
    if (width < RAIL) {
      return v_flex().id("workers").size_full().bg(t.chrome).items_center().pt(10).gap(12)
        .children(list.map((worker) => div().id(`rail-${worker.id}`).tooltip(worker.id).child(this.dot(worker))));
    }
    return v_flex().size_full().min_h(0).bg(t.chrome).text_color(t.foreground).text_size(12.8)
      .child(h_flex().h(30).mt(6).flex_none().px(16).items_center().text_size(11.5).font_medium().text_color(t.dim).child("Workers"))
      .child(v_flex().id("workers").flex_1().min_h(0).px(8).overflow_y_scrollbar()
        .when(Boolean(this.error), (el) => el.child(div().px(8).pb(6).text_size(11.5).text_color(t.blocked).child(this.error ?? "")))
        .when(!this.error && this.workers?.length === 0, (el) => el.child(div().px(8).text_size(12).text_color(t.dim).child("No worker has registered yet.")))
        .children(list.map((worker) => this.renderWorker(worker))));
  }
}

/** What can be done with a worker, opened at the pointer. */
export class WorkerMenu {
  init(p, cx) {
    this.p = p;
    this.at = 0;
    this.handle = cx.focus_handle();
    this.handle.focus();
  }

  choose(command) {
    setShared(CHOICE, { worker: this.p.worker, command, at: Date.now() });
    closeOverlay(this.p.overlay);
  }

  render() {
    const t = theme();
    const items = this.p.items ?? [];
    return v_flex().id("worker-menu").track_focus(this.handle).w_full().p(5).bg(t.popover).text_color(t.foreground).text_size(12.8)
      .on_key_down((e, cx) => {
        if (e.key === "up" || e.key === "down") this.at = (this.at + (e.key === "down" ? 1 : items.length - 1)) % items.length;
        else if (e.key === "enter") this.choose(items[this.at].command);
        else if (e.key === "escape") closeOverlay(this.p.overlay);
        else return;
        cx.stop_propagation();
        cx.notify();
      })
      .children(items.map((item, i) => h_flex().id(`item-${item.command}`).h(31).px(8).items_center().rounded(7)
        .when(i === this.at, (el) => el.bg(t.selected)).hover((s) => s.bg(t.hover))
        .on_click(() => this.choose(item.command)).child(item.label)));
  }
}
