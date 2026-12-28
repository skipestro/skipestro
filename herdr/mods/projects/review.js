// A tab with what a task changed in one repository, comments on its lines, and the decisions on the task.
import { div } from "gpui-kit";
import { h_flex, v_flex, Scrollbar, Textarea, TextareaState, VirtualListScrollHandle, v_virtual_list } from "gpui-base";
import { appHome, exec, readTextFile, settings, shared, theme } from "herdr";
import { parseProjects } from "./catalog.js";
import { folderOf, noFolderFor } from "./board.js";
import { anchorOf, arrange, dropComments, isLine, linesOf, placeOf, reach, readComments, saveComment, wrap } from "./comments.js";
import { loadChange, loadFile } from "./diff.js";
import { cards } from "./master.js";
import { action, bindSendKeys, decide, sendKeys } from "./ui.js";

/** How long after a failure git is tried again: every try goes to the remote. */
const RETRY = 30000;

const rowHeight = (size) => Math.ceil(size * 1.7);
const charWidth = (size) => size * 0.64;

/** How many characters a line of a comment holds, and how many lines of its own a loose one shows. */
const COLUMNS = 72;
const FRAGMENT = 8;

/** What a comment among the rows says, line by line. The list needs each item's height, so the text is broken here. */
function sayingOf({ comment, loose }) {
  const text = wrap(comment.text, COLUMNS).map((line) => ({ line }));
  if (!loose) return text;
  const lines = comment.lines.slice(0, FRAGMENT).map((line) => ({ line: line.slice(0, COLUMNS), code: true }));
  if (comment.lines.length > FRAGMENT) lines.push({ line: "…", code: true });
  return [{ line: `On ${linesOf(comment)} at ${comment.commit.slice(0, 10)}, an earlier version`, code: true }, ...lines, ...text];
}

export class Review {
  init(p, cx) {
    this.p = p;
    this.card = null;
    this.change = null;
    this.files = null;
    this.scroll = VirtualListScrollHandle.new();
    bindSendKeys(cx);
    this.show([]);
    this.reload(cx);
    cx.timer.every(3000, (cx) => this.reload(cx));
  }

  /** Shows a file's rows from their top. */
  show(rows) {
    this.rows = rows;
    this.selection = null;
    this.dragging = false;
    if (rows.length) this.scroll.scroll_to_item(0);
  }

  // The task goes on while the tab is open: it may be decided on elsewhere, or come back with another commit.
  reload(cx) {
    if (this.loading || Date.now() < (this.retryAt ?? 0)) return;
    this.loading = true;
    this.changed = shared("skipestro.changed");
    cx.spawn(async (cx) => {
      let change = null;
      try {
        const card = (await cards()).find((c) => c.id === this.p.task) ?? null;
        change = card?.changes?.find((c) => c.repository === this.p.repository) ?? null;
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
        // Without its files a task can still be decided on, and its pull request opened.
        if (!this.files && change) this.change = change;
      }
      this.loading = false;
      cx.notify();
    });
  }

  async load(card, change) {
    const folder = folderOf(parseProjects(await readTextFile(`${appHome()}/projects.json`) ?? "{}"), card, change.path);
    if (!folder) throw new Error(`${noFolderFor(card)}. Clone it and add the folder there to see them here.`);
    this.git = async (args) => {
      try { return await exec("git", args, { cwd: folder, timeout: 120000 }); } catch (e) { throw new Error(`git does not run in ${folder}: ${e?.message ?? e}`); }
    };
    const { range, files } = await loadChange(this.git, change);
    this.range = range;
    this.files = files;
    const kept = files.find((file) => file.path === this.path) ?? files[0];
    this.path = kept?.path ?? null;
    this.show(kept ? await loadFile(this.git, range, kept.path) : []);
  }

  pick(path, cx) {
    this.finish();
    this.path = path;
    this.show([]);
    cx.notify();
    cx.spawn(async (cx) => {
      let rows;
      try { rows = await loadFile(this.git, this.range, path); } catch (e) { rows = [{ kind: "", text: String(e?.message ?? e) }]; }
      if (this.path === path) this.show(rows);
      cx.notify();
    });
  }

  /** The comments on this repository. */
  comments() {
    return readComments(this.p.task).filter((c) => c.repository === this.p.repository);
  }

  /** The changed files, and those that only a comment on an earlier commit is still tied to. */
  listed() {
    const files = this.files ?? [];
    const paths = new Set(files.map((file) => file.path));
    const others = [...new Set(this.comments().map((c) => c.path))].filter((path) => !paths.has(path));
    return [...files, ...others.map((path) => ({ path, status: "", added: 0, removed: 0 }))];
  }

  /** The row under the pointer, by its index. */
  rowAt(event) {
    let y = event.local_position.y / (settings().zoom ?? 1) + this.scroll.offset().y;
    for (let i = 0; i < this.items.length; i += 1) {
      y -= this.heights[i];
      if (y < 0) return this.items[i].index ?? null;
    }
    return this.rows.length - 1;
  }

  press(event, cx) {
    const zoom = settings().zoom ?? 1;
    // The right edge is the scrollbar's.
    if (this.card?.status !== "InReview" || !event.local_position || event.local_position.x > event.bounds.width - 14 * zoom) return;
    const row = this.rowAt(event);
    if (row === null || !isLine(this.rows[row])) return;
    if (event.modifiers.shift && this.selection) {
      this.selection = { ...this.selection, to: reach(this.rows, this.selection.from, row) };
    } else {
      this.finish();
      this.selection = { from: row, to: row };
    }
    this.dragging = true;
    cx.notify();
  }

  drag(event, cx) {
    if (!this.dragging) return;
    // A release outside the window is only told by the next move.
    if (event.pressed_button !== "left") { this.release(cx); return; }
    const row = this.rowAt(event);
    if (row === null) return;
    const to = reach(this.rows, this.selection.from, row);
    if (to === this.selection.to) return;
    this.selection = { ...this.selection, to };
    cx.notify();
  }

  release(cx) {
    if (!this.dragging) return;
    this.dragging = false;
    const { from, to } = this.selection;
    const anchor = { repository: this.p.repository, path: this.path, commit: this.commit, ...anchorOf(this.rows, from, to) };
    if (this.editing) this.editing.comment = { ...this.editing.comment, ...anchor };
    else this.edit({ ...anchor, text: "" });
    cx.notify();
  }

  edit(comment) {
    const input = TextareaState.new({ value: comment.text, placeholder: "What to change here", rows: 3 });
    input.set_auto_grow(3, 8);
    // At the end, to go on with what is there.
    input.set_selected_range({ start: comment.text.length, end: comment.text.length });
    input.focus();
    this.editing = { comment, input };
  }

  /** Closes the editor. What was typed is kept as a comment unless it is thrown away, also when another line is pressed. */
  finish(keep = true) {
    if (!this.editing) return;
    const { comment, input } = this.editing;
    const text = input.value().trim();
    if (keep && text) saveComment(this.p.task, { ...comment, text });
    input.release();
    this.editing = null;
    this.selection = null;
  }

  /** Opens the comment that was pressed. The list tells of its rows too, after the release that opened the editor. */
  openComment(id, cx) {
    const comment = this.comments().find((c) => c.id === id);
    if (!comment) return;
    if (this.editing?.comment.id === id) { this.editing.input.focus(); return; }
    this.finish();
    this.selection = comment.commit === this.commit ? placeOf(this.rows, comment) : null;
    this.edit(comment);
    cx.notify();
  }

  renderHead() {
    const t = theme();
    const { card, change } = this;
    const none = card && card.changes.every((c) => !c.pullRequestUrl);
    // Of the whole task: it goes back with the comments on all its repositories.
    const comments = readComments(this.p.task).length;
    // A comment still in the editor is one to decide with, so it is saved first.
    const ask = (form) => (cx) => { this.finish(); decide(form, card); cx.notify(); };
    return h_flex().flex_none().gap(12).items_start()
      .child(v_flex().flex_1().min_w(0).gap(3)
        .child(div().text_size(15).font_semibold().child(card?.title ?? "Changes"))
        .child(div().text_size(11.5).text_color(t.dim).child(change
          ? `${change.repository} · ${change.branch} → ${change.baseBranch} · ${change.commitSha.slice(0, 10)}`
          : this.p.repository)))
      .child(h_flex().flex_none().gap(6)
        .when(Boolean(change?.pullRequestUrl), (el) => el.child(action("open-pr", "View PR", (cx) => cx.open_url(change.pullRequestUrl))))
        .when(card?.status === "InReview" && Boolean(change) && !this.gone, (el) => el
          .child(action("accept", none ? "Done, keep branch" : "Accept", ask("accept")))
          .child(action("send-back", comments ? `Send back (${comments})` : "Send back", ask("send-back")))
          .child(action("decline", "Decline", ask("decline")))));
  }

  renderFile(file, comments) {
    const t = theme();
    const cut = file.path.lastIndexOf("/") + 1;
    return h_flex().id(`file-${file.path}`).h(26).flex_none().px(8).gap(8).items_center().rounded(6).text_size(12)
      .when(file.path === this.path, (el) => el.bg(t.selected)).hover((s) => s.bg(t.hover)).tooltip(file.path)
      .on_click((_e, cx) => this.pick(file.path, cx))
      .child(div().w(10).flex_none().text_size(11).text_color({ A: t.ansi2, D: t.ansi1 }[file.status] ?? t.dim).child(file.status))
      // The name says most, so the folder gives way first.
      .child(h_flex().flex_1().min_w(0).child(div().flex_none().max_w("100%").truncate().child(file.path.slice(cut)))
        .child(div().flex_1().min_w(0).pl(6).truncate().text_size(11).text_color(t.dim).child(file.path.slice(0, Math.max(0, cut - 1)))))
      .when(comments > 0, (el) => el.child(div().flex_none().px(5).rounded(8).border_1().border_color(t.accent).text_size(10.5).text_color(t.accent).child(String(comments))))
      .when(file.added > 0, (el) => el.child(div().flex_none().text_size(11).text_color(t.ansi2).child(`+${file.added}`)))
      .when(file.removed > 0, (el) => el.child(div().flex_none().text_size(11).text_color(t.ansi1).child(`−${file.removed}`)));
  }

  renderItem(item, size, gutter) {
    if (!item.comment) return this.renderRow(item.row, size, gutter, this.isSelected(item.index));
    const t = theme();
    const saying = sayingOf(item);
    return v_flex().w_full().h(this.heightOf(item, size)).flex_none().py(4).pl(gutter + 28).cursor_pointer()
      .child(v_flex().w(Math.ceil(COLUMNS * charWidth(size)) + 24).flex_1().justify_center().px(10).rounded(6).border_1()
        .border_color(item.comment.id === this.editing?.comment.id ? t.accent : t.input).bg(t.raised)
        .children(saying.map(({ line, code }) => div().h(rowHeight(size)).flex_none().truncate().text_color(code ? t.dim : t.foreground).child(line || " "))));
  }

  heightOf(item, size) {
    return item.comment ? sayingOf(item).length * rowHeight(size) + 18 : rowHeight(size);
  }

  isSelected(index) {
    if (!this.selection) return false;
    const { from, to } = this.selection;
    return index >= Math.min(from, to) && index <= Math.max(from, to);
  }

  renderRow(row, size, gutter, selected) {
    const t = theme();
    const line = h_flex().w_full().h(rowHeight(size)).flex_none().items_center();
    if (row.kind === "@" || row.kind === "") return line.px(10).text_color(t.dim).when(row.kind === "@", (el) => el.bg(t.raised)).child(row.text);
    return line.gap(10).when(row.kind === "+", (el) => el.bg(`${t.ansi2}18`)).when(row.kind === "-", (el) => el.bg(`${t.ansi1}18`))
      .when(selected, (el) => el.bg(`${t.accent}40`))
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
    this.items = arrange(this.rows, this.comments().filter((c) => c.path === this.path), this.commit);
    this.heights = this.items.map((item) => this.heightOf(item, size));
    const width = Math.max(Math.ceil(longest * charWidth(size)) + gutter + 50, this.items.length > this.rows.length ? Math.ceil(COLUMNS * charWidth(size)) + gutter + 60 : 0);
    // A list takes no handlers on its rows, so the pointer is followed on what is around it and the row worked out.
    return div().id("diff").w_full().flex_1().min_h(0).relative().rounded(8).overflow_hidden().border_1().border_color(t.border).bg(t.surface)
      .font_family(settings().font_family ?? "JetBrains Mono").text_size(size)
      .on_mouse_down("left", (e, cx) => this.press(e, cx))
      .on_window_mouse_move((e, cx) => this.drag(e, cx))
      .on_window_mouse_up("left", (_e, cx) => this.release(cx))
      .child(div().id(`${id}-x`).size_full().overflow_x_scrollbar()
        .child(div().w_full().min_w(width).h_full()
          .child(v_virtual_list(id, this.items.length, this.heights, (index) => this.items[index].comment?.id ?? String(this.items[index].index),
            (range) => this.items.slice(range.start, range.end).map((item) => this.renderItem(item, size, gutter)))
            .track_scroll(this.scroll).on_item_click((key, cx) => { this.openComment(key, cx); }).size_full())))
      .child(Scrollbar.vertical(id).viewport_from_layout().absolute().inset_0());
  }

  renderEditor() {
    const t = theme();
    const { comment, input } = this.editing;
    const close = (cx, keep) => { this.finish(keep); cx.notify(); };
    return sendKeys(v_flex().id("comment"), (cx) => close(cx, true)).flex_none().gap(8).p(10).rounded(8).border_1().border_color(t.accent).bg(t.surface)
      .on_key_down((e, cx) => { if (e.key === "escape") close(cx, false); })
      .child(div().text_size(11.5).text_color(t.muted).truncate().child(`${comment.path}, ${linesOf(comment)}`))
      .child(Textarea.new(input).px(10).py(6).rounded(8).border_1().border_color(t.input).bg(t.background).text_size(12.8).text_color(t.foreground))
      .child(h_flex().gap(6)
        .child(action("comment-save", "Save", (cx) => close(cx, true)))
        .child(action("comment-cancel", "Cancel", (cx) => close(cx, false)))
        .when(Boolean(comment.id), (el) => el.child(action("comment-delete", "Delete", (cx) => { dropComments(this.p.task, [comment.id]); close(cx, false); })))
        .child(div().flex_1()).child(div().text_size(11).text_color(t.dim).child("Ctrl+Enter saves, Esc cancels")));
  }

  render(cx) {
    if (shared("skipestro.changed") !== this.changed) this.reload(cx);
    const t = theme();
    const files = this.files ?? [];
    const listed = this.listed();
    const comments = this.comments();
    const sum = (field) => files.reduce((total, file) => total + file[field], 0);
    const note = this.error ? `The changes cannot be loaded: ${this.error}`
      : this.gone ? "The task is no longer on the board."
      : !this.files ? "Loading the changes…"
      : !files.length ? "Nothing is left to show: the base branch has these changes already."
      : this.card?.status !== "InReview" ? `The task is not in review now (${this.card?.status}).` : null;
    return v_flex().id("review").size_full().px(14).pb(14).pt(4).gap(10).bg(t.background).text_color(t.foreground).text_size(12.8)
      .child(this.renderHead())
      .when(Boolean(note), (el) => el.child(div().flex_none().text_size(11.5).text_color(this.error ? t.blocked : t.muted).child(note ?? "")))
      .when(listed.length > 0, (el) => el.child(h_flex().flex_1().min_h(0).gap(12).items_start()
        .child(v_flex().w(300).flex_none().h_full().gap(6)
          .child(h_flex().flex_none().gap(6).text_size(11.5).text_color(t.muted).child(`${files.length} ${files.length === 1 ? "file" : "files"}`)
            .child(div().text_color(t.ansi2).child(`+${sum("added")}`)).child(div().text_color(t.ansi1).child(`−${sum("removed")}`)))
          .child(v_flex().id("files").flex_1().min_h(0).gap(1).overflow_y_scrollbar().children(listed.map((file) => this.renderFile(file, comments.filter((c) => c.path === file.path).length)))))
        .child(v_flex().flex_1().min_w(0).h_full().gap(8).child(this.renderDiff())
          .when(Boolean(this.editing), (el) => el.child(this.renderEditor())))));
  }
}
