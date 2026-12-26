// The dialogs of the overview: a new draft, the decisions on a task in review, and the steps with another task that need a word first.
import { div } from "gpui-kit";
import { h_flex, v_flex, Input, InputState, Textarea, TextareaState } from "gpui-base";
import { closeOverlay, notify, setShared, theme } from "herdr";
import { dropComments, linesOf, messageOf, readComments } from "./comments.js";
import { post } from "./master.js";
import { bindSendKeys, sendKeys } from "./ui.js";

/** What the decisions say on a task without pull requests. */
const WITHOUT = {
  accept: { title: "Finish the task", text: "Nothing is merged: the task ends as done, and its branch stays in the repository.", button: "Done, keep branch" },
  decline: { text: "The task is cancelled, and its branch stays in the repository." },
};

/** What each decision or step asks and sends. A step is not one on a review, so it leaves the comments on the diff alone. */
const DECISIONS = {
  accept: { title: "Accept the task", text: "Its pull requests are merged into their base branches.", button: "Accept" },
  "send-back": { title: "Send the task back", text: "The agent goes on in its session with your remarks.", button: "Send back", field: "What to change", long: true, required: true },
  decline: { title: "Decline the task", text: "Its pull requests are closed without merging and the task is cancelled.", button: "Decline", field: "Why (optional)" },
  requeue: { title: "Put the task back in the queue", text: "Its worker drops the working copy and the session, and commits that were not pushed are lost. A new session starts from the pushed branches.", button: "Back to the queue", step: true },
  cancel: { title: "Cancel the task", text: "Its worker drops the working copy, and commits that were not pushed are lost.", button: "Cancel the task", step: true },
  retry: { title: "Start the task again", text: "A new session starts from the pushed branches.", button: "Start again", field: "A note for the agent (optional)", long: true, step: true },
};

export class Form {
  init(p, cx) {
    this.p = p;
    this.repository = p.repositories?.[0];
    this.handle = cx.focus_handle();
    this.comments = p.id && !DECISIONS[p.form].step ? readComments(p.id) : [];
    this.long = Boolean(DECISIONS[p.form]?.long);
    if (this.long) {
      bindSendKeys(cx);
      this.input = TextareaState.new({ value: "", rows: 3 });
      this.input.set_auto_grow(3, 8);
      this.input.focus();
    } else if (p.form === "draft" || DECISIONS[p.form].field) {
      this.input = InputState.new({ value: "" });
      this.input.on("submit", (_e, cx) => this.send(cx));
      this.input.focus();
    } else {
      this.handle.focus();
    }
  }

  send(cx) {
    if (this.busy) return;
    const { form, id } = this.p;
    const typed = (this.input?.value() ?? "").trim();
    const text = form === "send-back" ? messageOf(this.comments, typed, this.p.commits ?? {}) : typed;
    if (!text && (form === "draft" || DECISIONS[form].required)) return;
    this.busy = true;
    this.error = null;
    cx.notify();
    cx.spawn(async (cx) => {
      try {
        if (form === "draft") await post("/tasks", { repository: this.repository, title: text, draft: true });
        else {
          await post(`/tasks/${id}/${form}`, text ? { message: text } : {});
          dropComments(id, this.comments.map((c) => c.id));
        }
        setShared("agentswarm.changed", Date.now());
        closeOverlay(this.p.overlay);
        if (form === "accept") notify({ title: "Task accepted", body: this.p.title, level: "success" });
      } catch (e) {
        this.error = String(e?.message ?? e);
      }
      this.busy = false;
      cx.notify();
    });
  }

  /** The comments that go with the remarks, or that a decision leaves unsent. */
  renderComments() {
    const t = theme();
    if (this.p.form !== "send-back") {
      const count = this.comments.length;
      return div().text_color(t.blocked).child(`${count} ${count === 1 ? "comment" : "comments"} on the diff will not be sent to the agent.`);
    }
    const several = Object.keys(this.p.commits ?? {}).length > 1;
    return v_flex().max_h(240).rounded(8).overflow_hidden().border_1().border_color(t.border)
      .child(v_flex().id("comments").min_h(0).overflow_y_scrollbar().children(this.comments.map((c, index) =>
        v_flex().px(10).py(6).gap(2).when(index > 0, (el) => el.border_t_1().border_color(t.border))
          .child(div().text_size(11.5).text_color(t.dim).truncate().child(`${several ? `${c.repository}: ` : ""}${c.path}, ${linesOf(c)}`))
          .child(div().child(c.text)))));
  }

  button(id, text, primary, action) {
    const t = theme();
    return h_flex().id(id).h(32).px(14).items_center().rounded(8).border_1()
      .border_color(primary ? t.solid : t.input).bg(primary ? t.solid : t.raised)
      .text_color(primary ? t.solid_foreground : t.foreground).text_size(12.5).font_medium()
      .hover((s) => s.opacity(0.88)).on_click(action).child(text);
  }

  render() {
    const t = theme();
    const { form, title, repositories, overlay } = this.p;
    const about = form === "draft"
      ? { title: "New draft", text: "Kept on the board until its spec is worked out.", button: "Create", field: "Title" }
      : { ...DECISIONS[form], ...(this.p.merges ? {} : WITHOUT[form]) };
    return v_flex().id("overview-form").track_focus(this.handle).w_full().p(18).gap(10).rounded(11).bg(t.popover).text_color(t.foreground).text_size(12.8)
      .on_key_down((e, cx) => { if (e.key === "enter" && !this.input) this.send(cx); })
      .when(this.long, (el) => sendKeys(el, (cx) => this.send(cx)))
      .child(div().text_size(15).font_semibold().child(about.title))
      .when(Boolean(title), (el) => el.child(div().font_medium().child(title ?? "")))
      .child(div().text_color(t.muted).child(about.text))
      .when(this.comments.length > 0, (el) => el.child(this.renderComments()))
      .when(form === "draft", (el) => el.child(h_flex().flex_wrap().gap(6).children((repositories ?? []).map((name) =>
        h_flex().id(`r-${name}`).h(24).px(9).items_center().rounded(12).text_size(11.5).border_1()
          .border_color(name === this.repository ? t.accent : t.border).text_color(name === this.repository ? t.foreground : t.muted)
          .on_click((_e, cx) => { this.repository = name; cx.notify(); }).child(name)))))
      .when(Boolean(this.input), (el) => el
        .child(div().text_size(11.5).text_color(t.dim).child(form === "send-back" && this.comments.length ? "Other remarks (optional)" : about.field ?? ""))
        .child((this.long ? Textarea.new(this.input).py(6) : Input.new(this.input).h(36)).px(10).rounded(9).border_1().border_color(t.input).bg(t.background).text_size(12.8).text_color(t.foreground)))
      .when(Boolean(this.error), (el) => el.child(div().text_color(t.blocked).child(this.error ?? "")))
      .child(h_flex().pt(6).gap(8).justify_end()
        .child(this.button("form-close", "Close", false, () => closeOverlay(overlay)))
        .child(this.button("form-send", this.busy ? "Wait…" : about.button, true, (_e, cx) => this.send(cx))));
  }
}
