// A tab with what a task changed in one repository, and the decisions on the task.
import { div } from "gpui-kit";
import { h_flex, v_flex, Scrollbar, v_virtual_list } from "gpui-base";
import { appHome, exec, readTextFile, settings, shared, theme } from "herdr";
import { parseProjects } from "./catalog.js";
import { folderOf } from "./board.js";
import { loadChange, loadFile } from "./diff.js";
import { cards } from "./master.js";
import { action, decide } from "./ui.js";

/** How long after a failure git is tried again: every try goes to the remote. */
const RETRY = 30000;

const rowHeight = (size) => Math.ceil(size * 1.7);
const charWidth = (size) => size * 0.64;

export class Review {
  init(p, cx) {
    this.p = p;
    this.card = null;
    this.change = null;
    this.files = null;
    this.rows = [];
    this.reload(cx);
    cx.timer.every(3000, (cx) => this.reload(cx));
  }

  // The task goes on while the tab is open: it may be decided on elsewhere, or come back with another commit.
  reload(cx) {
    if (this.loading || Date.now() < (this.retryAt ?? 0)) return;
    this.loading = true;
    this.changed = shared("agentswarm.changed");
    cx.spawn(async (cx) => {
      try {
        const card = (await cards()).find((c) => c.id === this.p.task) ?? null;
        const change = card?.changes?.find((c) => c.repository === this.p.repository) ?? null;
        this.gone = !change;
        if (change) {
          this.card = card;
          if (change.commitSha !== this.commit) {
            this.retryAt = Date.now() + RETRY;
            await this.load(card, change);
            this.retryAt = 0;
          }
          this.change = change;
          this.commit = change.commitSha;
        }
        this.error = null;
      } catch (e) {
        this.error = String(e?.message ?? e);
      }
      this.loading = false;
      cx.notify();
    });
  }

  async load(card, change) {
    const folder = folderOf(parseProjects(await readTextFile(`${appHome()}/projects.json`) ?? "{}"), card.repository, change.path);
    if (!folder) throw new Error(`No workspace in projects.json has the repository "${card.repository}", so there is no clone to read the changes from.`);
    this.git = async (args) => {
      try { return await exec("git", args, { cwd: folder, timeout: 120000 }); } catch (e) { throw new Error(`git does not run in ${folder}: ${e?.message ?? e}`); }
    };
    const { range, files } = await loadChange(this.git, change);
    this.range = range;
    this.files = files;
    const kept = files.find((file) => file.path === this.path) ?? files[0];
    this.path = kept?.path ?? null;
    this.rows = kept ? await loadFile(this.git, range, kept.path) : [];
  }

  pick(path, cx) {
    this.path = path;
    this.rows = [];
    cx.notify();
    cx.spawn(async (cx) => {
      let rows;
      try { rows = await loadFile(this.git, this.range, path); } catch (e) { rows = [{ kind: "", text: String(e?.message ?? e) }]; }
      if (this.path === path) this.rows = rows;
      cx.notify();
    });
  }

  renderHead() {
    const t = theme();
    const { card, change } = this;
    const none = card && card.changes.every((c) => !c.pullRequestUrl);
    return h_flex().flex_none().gap(12).items_start()
      .child(v_flex().flex_1().min_w(0).gap(3)
        .child(div().text_size(15).font_semibold().child(card?.title ?? "Changes"))
        .child(div().text_size(11.5).text_color(t.dim).child(change
          ? `${change.repository} · ${change.branch} → ${change.baseBranch} · ${change.commitSha.slice(0, 10)}`
          : this.p.repository)))
      .child(h_flex().flex_none().gap(6)
        .when(Boolean(change?.pullRequestUrl), (el) => el.child(action("open-pr", "Open PR", (cx) => cx.open_url(change.pullRequestUrl))))
        .when(card?.status === "InReview" && Boolean(change) && !this.gone, (el) => el
          .child(action("accept", none ? "Done, keep branch" : "Accept", () => decide("accept", card)))
          .child(action("send-back", "Send back", () => decide("send-back", card)))
          .child(action("decline", "Decline", () => decide("decline", card)))));
  }

  renderFile(file) {
    const t = theme();
    const cut = file.path.lastIndexOf("/") + 1;
    return h_flex().id(`file-${file.path}`).h(26).flex_none().px(8).gap(8).items_center().rounded(6).text_size(12)
      .when(file.path === this.path, (el) => el.bg(t.selected)).hover((s) => s.bg(t.hover)).tooltip(file.path)
      .on_click((_e, cx) => this.pick(file.path, cx))
      .child(div().w(10).flex_none().text_size(11).text_color({ A: t.ansi2, D: t.ansi1 }[file.status] ?? t.dim).child(file.status))
      // The name says most, so the folder gives way first.
      .child(h_flex().flex_1().min_w(0).child(div().flex_none().max_w("100%").truncate().child(file.path.slice(cut)))
        .child(div().flex_1().min_w(0).pl(6).truncate().text_size(11).text_color(t.dim).child(file.path.slice(0, Math.max(0, cut - 1)))))
      .when(file.added > 0, (el) => el.child(div().flex_none().text_size(11).text_color(t.ansi2).child(`+${file.added}`)))
      .when(file.removed > 0, (el) => el.child(div().flex_none().text_size(11).text_color(t.ansi1).child(`−${file.removed}`)));
  }

  renderRow(row, size, gutter) {
    const t = theme();
    const line = h_flex().w_full().h(rowHeight(size)).flex_none().items_center();
    if (row.kind === "@" || row.kind === "") return line.px(10).text_color(t.dim).when(row.kind === "@", (el) => el.bg(t.raised)).child(row.text);
    return line.gap(10).when(row.kind === "+", (el) => el.bg(`${t.ansi2}18`)).when(row.kind === "-", (el) => el.bg(`${t.ansi1}18`))
      .child(div().w(gutter).flex_none().text_right().text_color(t.dim).child(String(row.number)))
      .child(div().w(8).flex_none().text_color(t.dim).child(row.kind === " " ? "" : row.kind))
      .child(div().flex_1().min_w(0).truncate().child(row.text));
  }

  renderDiff() {
    const t = theme();
    const size = settings().font_size;
    const gutter = Math.ceil(5 * charWidth(size)) + 6;
    const longest = this.rows.reduce((most, row) => Math.max(most, row.text.length), 0);
    // A list of its own for each file, so that each starts at its top.
    const id = `diff-${this.commit}-${this.path}`;
    return div().flex_1().min_w(0).h_full().relative().rounded(8).overflow_hidden().border_1().border_color(t.border).bg(t.surface)
      .font_family(settings().font_family ?? "JetBrains Mono").text_size(size)
      .child(div().id(`${id}-x`).size_full().overflow_x_scrollbar()
        .child(div().w_full().min_w(Math.ceil(longest * charWidth(size)) + gutter + 50).h_full()
          .child(v_virtual_list(id, this.rows.length, rowHeight(size), (index) => String(index),
            (range) => this.rows.slice(range.start, range.end).map((row) => this.renderRow(row, size, gutter))).size_full())))
      .child(Scrollbar.vertical(id).viewport_from_layout().absolute().inset_0());
  }

  render(cx) {
    if (shared("agentswarm.changed") !== this.changed) this.reload(cx);
    const t = theme();
    const files = this.files ?? [];
    const sum = (field) => files.reduce((total, file) => total + file[field], 0);
    const note = this.error ? `The changes cannot be loaded: ${this.error}`
      : this.gone ? "The task is no longer on the board."
      : !this.files ? "Loading the changes…"
      : !files.length ? "Nothing is left to show: the base branch has these changes already."
      : this.card?.status !== "InReview" ? `The task is not in review now (${this.card?.status}).` : null;
    return v_flex().id("review").size_full().px(14).pb(14).pt(4).gap(10).bg(t.background).text_color(t.foreground).text_size(12.8)
      .child(this.renderHead())
      .when(Boolean(note), (el) => el.child(div().flex_none().text_size(11.5).text_color(this.error ? t.blocked : t.muted).child(note ?? "")))
      .when(files.length > 0, (el) => el.child(h_flex().flex_1().min_h(0).gap(12).items_start()
        .child(v_flex().w(300).flex_none().h_full().gap(6)
          .child(h_flex().flex_none().gap(6).text_size(11.5).text_color(t.muted).child(`${files.length} ${files.length === 1 ? "file" : "files"}`)
            .child(div().text_color(t.ansi2).child(`+${sum("added")}`)).child(div().text_color(t.ansi1).child(`−${sum("removed")}`)))
          .child(v_flex().id("files").flex_1().min_h(0).gap(1).overflow_y_scrollbar().children(files.map((file) => this.renderFile(file)))))
        .child(this.renderDiff())));
  }
}
