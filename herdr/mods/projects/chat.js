// A tab with the conversation with a task's agent: what it says as it says it, the comments on the pull requests, and a field to write to it.
import { div } from "gpui-kit";
import { h_flex, v_flex, ScrollHandle, Textarea, TextareaState, TextView } from "gpui-base";
import { notify, panes, props, run, setShared, shared, spaces, terminals, theme } from "herdr";
import { diffTab, reportTab, stepsOf, tabOf, targetOf } from "./board.js";
import { readComments } from "./comments.js";
import { cards, chat, comments, post } from "./master.js";
import { clockOf, hintOf, isOpen, isPicked, keyOf, lastOf, merged, pickedAll, questionOf, rowsOf, stateOf } from "./talk.js";
import { action, ask, decide, openTab } from "./ui.js";

/** How often the master is asked: Herdr gives a mod only whole answers, so what the agent is writing comes in pieces of that length. */
const LIVE = 500;
const IDLE = 3000;

/** The forges are asked for the comments every time, and GitHub counts that. */
const COMMENTS = 30000;

/** Every row shown is laid out anew with every piece of text. */
const ROWS = 150;

/** One tick: the master has the message and will not lose it. Two: the agent has taken it up. */
const SENT = "Sent, the agent has not read it yet";
const READ = "Read by the agent";

const KEYS = { enter: "swarmchat.send", "shift-enter": "swarmchat.newline", escape: "swarmchat.cancel" };

export class Chat {
  init(p, cx) {
    this.p = p;
    this.view = null;
    this.items = [];
    this.comments = [];
    this.picks = new Map();
    // Messages the chat does not show yet, or that did not get through.
    this.outgoing = [];
    this.open = new Set();
    this.limit = ROWS;
    this.asking = null;
    this.pinned = true;
    this.scroll = ScrollHandle.new();
    this.input = TextareaState.new({ placeholder: "Message the agent" });
    this.input.set_auto_grow(1, 8);
    cx.bind_keys(Object.entries(KEYS).map(([keystroke, action]) => ({ keystroke, action, context: "SwarmChat > Input" })));
    this.reload(cx);
    cx.timer.every(LIVE, (cx) => {
      // Again once it is laid out, since heights are not known before; from then on the person may scroll away.
      if (this.pinned && this.count && this.scroll.viewport_size().height > 0) {
        this.scroll.scroll_to_item(this.count);
        this.pinned = false;
      }
      if (Date.now() - (this.askedAt ?? 0) >= (this.view?.working && this.inSight() ? LIVE : IDLE)) this.reload(cx);
    });
  }

  /** Whether the tab is the one shown. */
  inSight() {
    const tab = panes().find((pane) => pane.pane === props()?.pane)?.tab;
    return !tab || spaces().some((space) => space.active && space.tabs.some((other) => other.active && other.id === tab));
  }

  reload(cx) {
    if (this.loading) return;
    this.loading = true;
    this.askedAt = Date.now();
    this.changed = shared("skipestro.changed");
    cx.spawn(async (cx) => {
      let changed = this.error !== null;
      try {
        changed = this.take(await chat(this.p.task, lastOf(this.items))) || changed;
        this.error = null;
      } catch (e) {
        this.error = String(e?.message ?? e);
        changed = true;
      }
      this.loading = false;
      if (changed) {
        this.toEnd();
        cx.notify();
      }
      this.reloadCard(cx);
      this.reloadComments(cx);
    });
  }

  /** Takes over what the master told; false if it is nothing new. */
  take(view) {
    const { items, ...rest } = view;
    const told = JSON.stringify(view);
    if (told === this.told) return false;
    this.told = told;
    if (rest.status !== this.view?.status) this.cardAt = this.commentsAt = 0;
    // A question asked before the task went back to work is none any more.
    if (rest.working || rest.closed) this.asking = null;
    this.view = rest;
    this.items = merged(this.items, items);
    const known = new Set(items.map((item) => item.messageId).filter(Boolean));
    // One without an answer may have got through all the same.
    this.outgoing = this.outgoing.filter((message) => !known.has(message.id));
    return true;
  }

  // The card has what the decisions need: the changes and their pull requests. A task that ended long ago has none.
  reloadCard(cx) {
    if (this.loadingCard || Date.now() - (this.cardAt ?? 0) < IDLE * 5) return;
    this.loadingCard = true;
    this.cardAt = Date.now();
    cx.spawn(async (cx) => {
      try { this.card = (await cards()).find((card) => card.id === this.p.task) ?? null; } catch { /* the conversation says what is wrong */ }
      this.loadingCard = false;
      cx.notify();
    });
  }

  reloadComments(cx) {
    if (this.loadingComments || !this.inSight() || Date.now() - (this.commentsAt ?? 0) < COMMENTS) return;
    this.loadingComments = true;
    this.commentsAt = Date.now();
    cx.spawn(async (cx) => {
      try {
        const { comments: found, error } = await comments(this.p.task);
        // Those of a forge that failed are kept as they were.
        this.comments = error ? [...new Map([...this.comments, ...found].map((c) => [keyOf(c), c])).values()].sort((a, b) => Date.parse(a.at) - Date.parse(b.at)) : found;
        this.commentsError = error ?? null;
      } catch (e) {
        this.commentsError = String(e?.message ?? e);
      }
      this.loadingComments = false;
      this.toEnd();
      cx.notify();
    });
  }

  /** Has what is drawn next shown to its end, if the person reads the end: new text must not take them away from what they read. */
  toEnd() {
    const { scroll } = this;
    if (scroll.offset().y + scroll.viewport_size().height >= scroll.content_size().height - 60) this.pinned = true;
  }

  /** The comments to choose from, without those on their way to the agent. */
  offered() {
    const underway = new Set(this.outgoing.flatMap((message) => message.comments).map(keyOf));
    return this.view?.closed ? [] : this.comments.filter((comment) => isOpen(comment) && !underway.has(keyOf(comment)));
  }

  picked() {
    return this.offered().filter((comment) => isPicked(this.picks, comment));
  }

  /** While the agent is at work Enter sends at once; a message that would start it again is asked about first. */
  send(cx) {
    if (!this.view || this.view.closed) return;
    if (this.asking) {
      const { message } = this.asking;
      this.asking = null;
      this.give(message ?? this.written(), true, cx);
      return;
    }
    if (!this.input.value().trim() && !this.picked().length) return;
    if (this.view.working) this.give(this.written(), false, cx);
    else this.asking = {};
    cx.notify();
  }

  /** What stands in the field and the comments picked, as a message of its own. */
  written() {
    const text = this.input.value().trim();
    const picked = this.picked();
    if (!text && !picked.length) return null;
    this.input.set_value("");
    return { id: `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`, text, comments: picked, at: new Date().toISOString() };
  }

  /** Gives the master a message. It keeps its id when tried again, so that the agent gets it once. */
  give(message, resume, cx) {
    if (!message) return;
    message.error = null;
    if (!this.outgoing.includes(message)) this.outgoing.push(message);
    this.pinned = true;
    cx.notify();
    cx.spawn(async (cx) => {
      try {
        await post(`/tasks/${this.p.task}/messages`, {
          id: message.id, text: message.text, resume, comments: message.comments.map(({ repository, id }) => ({ repository, id })),
        });
        const given = new Set(message.comments.map(keyOf));
        this.comments = this.comments.map((comment) => given.has(keyOf(comment)) ? { ...comment, sent: true } : comment);
        message.sent = true;
        setShared("skipestro.changed", Date.now());
      } catch (e) {
        message.error = String(e?.message ?? e);
        // It may be a comment that was edited meanwhile.
        this.commentsAt = 0;
      }
      this.reload(cx);
      cx.notify();
    });
  }

  retry(message, cx) {
    if (this.view.working) this.give(message, false, cx);
    else this.asking = { message };
  }

  /** Takes a message that did not get through back into the field. */
  takeBack(message) {
    this.outgoing = this.outgoing.filter((other) => other !== message);
    this.input.set_value([message.text, this.input.value().trim()].filter(Boolean).join("\n\n"));
    if (this.asking?.message === message) this.asking = null;
  }

  /** Takes a step with the task, after a dialog if it needs one. */
  step({ command, label, asks }, cx) {
    if (asks) { ask(command, { id: this.p.task, title: this.view.title }); return; }
    this.busy = true;
    cx.spawn(async (cx) => {
      try {
        await post(`/tasks/${this.p.task}/${command}`);
      } catch (e) {
        notify({ title: `"${label}" failed: ${this.view.title}`, body: String(e?.message ?? e), level: "warning" });
      }
      this.busy = false;
      setShared("skipestro.changed", Date.now());
      cx.notify();
    });
  }

  button(id, label, act) {
    return action(id, label, act && ((cx) => { act(cx); cx.notify(); }));
  }

  /** Leads to the agent's terminal, on whatever machine; there is one only while the agent is at work. */
  terminalButton(id, label) {
    const tab = tabOf(this.p.task, panes(), terminals());
    return tab ? this.button(id, label, () => run("tab.select", { id: tab })) : null;
  }

  text(id, markdown) {
    return TextView.markdown(id, markdown).raw_html(false).selectable(true).w_full();
  }

  author(name, about) {
    const t = theme();
    return h_flex().gap(7).items_center().text_size(11.5).text_color(t.dim)
      .child(div().font_semibold().text_color(t.foreground).child(name)).child(about);
  }

  renderComment(comment) {
    const t = theme();
    const key = keyOf(comment);
    const picked = isPicked(this.picks, comment);
    const offered = this.offered().includes(comment);
    return v_flex().w_full().px(12).py(10).gap(6).rounded(9).bg(t.surface).border_1().border_color(t.border)
      .child(this.author(comment.author || "A deleted account", `${clockOf(comment.at, Date.now())} · comment on pull request #${comment.pullNumber}${this.severalRepositories() ? ` in ${comment.repository}` : ""}`))
      .when(Boolean(comment.path), (el) => el.child(div().text_size(11.5).text_color(t.muted).child(`${comment.path}${comment.line ? `:${comment.line}` : ""}`)))
      .child(this.text(`comment-${key}`, comment.text))
      .child(h_flex().pt(2).gap(12).items_center().text_size(11.5)
        .when(offered, (el) => el.child(h_flex().id(`pick-${key}`).gap(7).items_center()
          .on_click((_e, cx) => { this.picks.set(key, !picked); if (!this.asking?.message) this.asking = null; cx.notify(); })
          .child(h_flex().size(15).justify_center().items_center().rounded(4).border_1().text_size(10.5)
            .border_color(picked ? t.solid : t.input).bg(picked ? t.solid : t.background).text_color(t.solid_foreground).child(picked ? "✓" : ""))
          .child(div().text_color(picked ? t.foreground : t.dim).child("Send with the next message"))))
        .when(comment.sent, (el) => el.child(div().text_color(t.dim).child("✓ Sent to the agent")))
        .when(comment.byItself && !comment.sent && !this.view.closed, (el) => el.child(div().text_color(t.dim).child("Asks for changes: goes to the agent by itself")))
        .when(comment.mayWrite === false, (el) => el.child(div().text_color(t.blocked).child("No write access to the repository"))));
  }

  severalRepositories() {
    return new Set(this.comments.map((comment) => comment.repository)).size > 1;
  }

  /** A person's message; one the master has not confirmed yet comes from `outgoing`. */
  renderPerson(item, status) {
    const t = theme();
    return v_flex().w_full().items_end().gap(3)
      .child(div().max_w(560).px(12).py(8).rounded(12).bg(t.selected)
        .when(Boolean(item.text), (el) => el.child(item.text ?? ""))
        .when(Boolean(item.comments?.length), (el) => el.child(v_flex().gap(2).text_size(11.5).text_color(t.muted)
          .children((item.comments ?? []).map((c) => div().truncate().child(`+ ${c.author || "A deleted account"}: ${c.text.replace(/\s+/g, " ")}`))))))
      .child(h_flex().gap(6).items_center().text_size(11).text_color(t.dim).children(status));
  }

  renderOutgoing(message) {
    const t = theme();
    if (!message.error) return this.renderPerson(message, [message.sent ? "Sent" : "Sending…"]);
    return this.renderPerson(message, [
      div().text_color(t.blocked).child(`Not sent: ${message.error}`),
      this.button(`retry-${message.id}`, "Try again", (cx) => this.retry(message, cx)),
      this.button(`edit-${message.id}`, "Edit", () => this.takeBack(message)),
    ]);
  }

  ticks(item) {
    const t = theme();
    const read = Boolean(item.readAt);
    return h_flex().id(`ticks-${item.id}`).text_size(12).text_color(read ? t.accent : t.dim).tooltip(read ? READ : SENT)
      .child("✓").when(read, (el) => el.child(div().ml(-5).child("✓")));
  }

  renderTools(row) {
    const t = theme();
    const open = this.open.has(row.id);
    const line = ([name, about]) => [name, about].filter(Boolean).join("  ");
    return v_flex().w_full().gap(4).text_size(11.5).text_color(t.muted)
      .child(h_flex().id(`tools-${row.id}`).gap(6).px(8).py(4).rounded(6).hover((s) => s.bg(t.surface))
        .on_click((_e, cx) => { if (open) this.open.delete(row.id); else this.open.add(row.id); cx.notify(); })
        .child(`${open ? "▾" : "▸"} ${row.calls.length} tool ${row.calls.length === 1 ? "call" : "calls"}`)
        .child(div().flex_1().min_w(0).truncate().text_color(t.dim).child(open ? "" : line(row.calls.at(-1)))))
      .when(open, (el) => el.child(v_flex().ml(12).pl(10).gap(3).border_l_1().border_color(t.border)
        .children(row.calls.map(([name, about]) => h_flex().gap(8).child(div().flex_none().child(name ?? "")).child(div().min_w(0).truncate().text_color(t.dim).child(about ?? ""))))));
  }

  renderQuestion(row, live) {
    const t = theme();
    const text = (row.text ?? "").replace(/^Waiting in the herdr terminal: /, "");
    if (!live) return div().w_full().text_size(11.5).text_color(t.dim).child(`Asked in its terminal: ${text}`);
    const terminal = this.terminalButton("question-terminal", "Open terminal");
    return v_flex().w_full().px(12).py(10).gap(6).rounded(9).bg(t.surface).border_1().border_color(t.blocked)
      .child(this.author("The agent waits for an answer in its terminal", clockOf(row.at, Date.now())))
      .child(div().child(text))
      .when(Boolean(terminal), (el) => el.child(h_flex().child(terminal ?? "")));
  }

  renderRow(row, question) {
    const t = theme();
    switch (row.kind) {
      case "event":
        return h_flex().w_full().justify_center().text_size(11.5).text_color(t.dim).child(div().max_w(640).child(row.text ?? ""));
      case "task":
        return v_flex().w_full().px(12).py(10).gap(6).rounded(9).bg(t.surface).border_1().border_color(t.border)
          .child(this.author("Task", this.card?.issueNumber ? `issue #${this.card.issueNumber}` : "")).child(this.text("task", row.text ?? ""));
      case "agent":
        return v_flex().w_full().gap(4).child(this.author(this.view.agent ?? "Agent", clockOf(row.at, Date.now()))).child(this.text(`agent-${row.id}`, row.text ?? ""));
      case "tools": return this.renderTools(row);
      case "person": return this.renderPerson(row, [clockOf(row.at, Date.now()), this.ticks(row)]);
      case "comment": return this.renderComment(row.comment);
      default: return this.renderQuestion(row, row === question);
    }
  }

  renderHead() {
    const t = theme();
    const { view, card } = this;
    const state = view && stateOf(view);
    const review = view?.status === "InReview" && card?.status === "InReview";
    const terminal = this.terminalButton("terminal", "Terminal");
    const pulls = (card?.changes ?? []).filter((change) => change.pullRequestUrl);
    // By the conversation's own state, which is newer than the card's. A stopped task is closed until its worker has confirmed the stop.
    const steps = view ? stepsOf({ status: view.status, stopping: Boolean(view.closed) }) : [];
    return h_flex().flex_none().px(14).py(9).gap(10).items_center().border_b_1().border_color(t.border)
      .child(v_flex().flex_1().min_w(0).gap(2)
        .child(div().text_size(14.5).font_semibold().truncate().child(view?.title ?? "Chat"))
        .when(Boolean(view), (el) => el.child(h_flex().gap(6).text_size(11.5).text_color(t.dim)
          .child(div().text_color(t[state?.color] ?? t.dim).child(`● ${state?.text}`))
          .child([card && targetOf(card), view?.workerId, view?.agent].filter(Boolean).join(" · ")))))
      .child(h_flex().flex_none().gap(6)
        .when(Boolean(card?.issueUrl), (el) => el.child(this.button("issue", "View issue", (cx) => cx.open_url(card.issueUrl))))
        .children(pulls.map((change) => this.button(`pull-${change.repository}`, pulls.length > 1 ? `View PR: ${change.repository}` : "View PR", (cx) => cx.open_url(change.pullRequestUrl))))
        .when(review, (el) => el
          .children((card?.changes ?? []).map((change) => this.button(`changes-${change.repository}`, card.changes.length > 1 ? `View diff: ${change.repository}` : "View diff",
            () => openTab(diffTab(change), { view: "diff", task: card.id, repository: change.repository }))))
          .when(!card?.changes?.length, (el) => el.child(this.button("report", "View report", () => openTab(reportTab(card), { view: "report", task: card.id }))))
          .child(this.button("accept", "Accept", () => decide("accept", card))))
        .when(Boolean(terminal), (el) => el.child(terminal ?? ""))
        .children(steps.map((step) => this.button(`step-${step.command}`, step.label, this.busy ? null : (cx) => this.step(step, cx)))));
  }

  renderQuestionBar() {
    const t = theme();
    const { message } = this.asking;
    const cancel = () => { this.asking = null; };
    return h_flex().px(12).py(8).gap(8).items_center().rounded(9).border_1().border_color(t.border).bg(t.surface)
      .child(div().flex_1().min_w(0).child(questionOf(this.view, (message?.comments ?? this.picked()).length, readComments(this.p.task).length)))
      .child(this.button("cancel", "Cancel (Esc)", cancel))
      .child(this.button("confirm", `${this.view.status === "InReview" ? "Send back" : "Continue"} (Enter)`, (cx) => this.send(cx)));
  }

  renderFoot() {
    const t = theme();
    const { view } = this;
    if (!view) return div();
    if (view.closed) return div().text_color(t.dim).child(view.closed);
    const offered = this.offered();
    const set = (value) => () => { this.picks = pickedAll(offered, value); };
    const label = view.status === "InReview" ? "Send back" : view.working ? "Send" : "Continue";
    return v_flex().w_full().gap(6)
      .when(offered.length > 0 && !this.asking, (el) => el.child(h_flex().px(6).gap(8).items_center().text_size(11.5).text_color(t.muted)
        .child(div().flex_1().child(`${this.picked().length} of ${offered.length} comments go along`))
        .child(this.button("pick-all", "All", set(true))).child(this.button("pick-none", "None", set(false)))))
      .when(Boolean(this.asking), (el) => el.child(this.asking ? this.renderQuestionBar() : ""))
      .child(h_flex().w_full().gap(8).items_end().p(6).rounded(11).border_1().border_color(t.input).bg(t.surface)
        .child(div().flex_1().min_w(0).key_context("SwarmChat")
          .on_action(KEYS.enter, (_e, cx) => this.send(cx))
          .on_action(KEYS.escape, (_e, cx) => { this.asking = null; cx.notify(); })
          .on_action(KEYS["shift-enter"], (_e, cx) => { this.input.replace("\n"); cx.notify(); })
          .child(Textarea.new(this.input).px(6).py(4).text_size(13).text_color(t.foreground)))
        .child(h_flex().id("send").h(28).px(12).items_center().rounded(8).bg(t.solid).text_color(t.solid_foreground).font_medium()
          .hover((s) => s.opacity(0.88)).on_click((_e, cx) => this.send(cx)).child(label)))
      .child(div().px(6).text_size(11).text_color(t.dim).child(`${hintOf(view)} · Enter sends, Shift+Enter starts a new line`));
  }

  /** The rows to draw, with what the agent is writing and the messages on their way at the end. */
  renderFeed() {
    const all = rowsOf(this.items, this.comments);
    const question = this.view?.waiting ? all.findLast((row) => row.kind === "question") : null;
    const shown = all.slice(-this.limit).map((row) => this.renderRow(row, question));
    if (all.length > this.limit) shown.unshift(h_flex().w_full().justify_center().child(this.button("earlier", "Show earlier", () => { this.limit += ROWS; })));
    if (this.view?.draft) shown.push(v_flex().w_full().gap(4).child(this.author(this.view.agent ?? "Agent", "writing…")).child(this.text("draft", `${this.view.draft} ▍`)));
    shown.push(...this.outgoing.map((message) => this.renderOutgoing(message)));
    this.count = shown.length;
    // The item after the rows is an empty one.
    if (this.pinned) this.scroll.scroll_to_item(this.count);
    return shown;
  }

  render(cx) {
    if (shared("skipestro.changed") !== this.changed) this.reload(cx);
    const t = theme();
    const column = (el) => h_flex().w_full().justify_center().child(div().w_full().max_w(780).child(el));
    const problem = this.error ?? this.commentsError;
    return v_flex().id("chat").size_full().bg(t.background).text_color(t.foreground).text_size(13)
      .child(this.renderHead())
      .child(v_flex().id("feed").flex_1().min_h(0).px(16).py(14).gap(14).overflow_y_scrollbar().track_scroll(this.scroll)
        .children(this.renderFeed().map((row) => div().w_full().flex_none().child(column(row))))
        .child(div().h(1).flex_none()))
      .child(div().flex_none().px(16).pb(14).pt(6).child(column(v_flex().w_full().gap(6)
        .when(Boolean(problem), (el) => el.child(div().px(6).text_size(11.5).text_color(t.blocked).child(problem ?? "")))
        .child(this.renderFoot()))));
  }
}
