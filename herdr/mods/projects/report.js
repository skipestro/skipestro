// A tab with what the agent of a task that changed nothing reports, and the decisions on the task.
import { div } from "gpui-kit";
import { h_flex, v_flex, TextView } from "gpui-base";
import { shared, theme } from "herdr";
import { targetOf } from "./board.js";
import { cards, report } from "./master.js";
import { action, decide } from "./ui.js";

export class Report {
  init(p, cx) {
    this.p = p;
    this.card = null;
    this.text = null;
    this.reload(cx);
    cx.timer.every(3000, (cx) => this.reload(cx));
  }

  // The task goes on while the tab is open: it may be decided on elsewhere, or come back with another report.
  reload(cx) {
    if (this.loading) return;
    this.loading = true;
    this.changed = shared("agentswarm.changed");
    cx.spawn(async (cx) => {
      try {
        const card = (await cards()).find((c) => c.id === this.p.task) ?? null;
        this.gone = !card;
        // Read with the task's log, so only when the task has changed.
        if (card && card.updatedAt !== this.card?.updatedAt) this.text = await report(card.id);
        if (card) this.card = card;
        this.error = null;
      } catch (e) {
        this.error = String(e?.message ?? e);
      }
      this.loading = false;
      cx.notify();
    });
  }

  render(cx) {
    if (shared("agentswarm.changed") !== this.changed) this.reload(cx);
    const t = theme();
    const { card, text } = this;
    const review = card?.status === "InReview" && !this.gone;
    const state = !card || review ? null : this.gone ? "The task is no longer on the board." : "The task is not in review now; this is the report of its last finished run.";
    const button = (form, label) => action(form, label, (_cx) => decide(form, card));
    return v_flex().id("report").size_full().px(14).pb(14).pt(8).gap(10).bg(t.background).text_color(t.foreground).text_size(12.8)
      .child(h_flex().flex_none().gap(12).items_start()
        .child(v_flex().flex_1().min_w(0).gap(3)
          .child(div().text_size(15).font_semibold().child(card?.title ?? "Report"))
          .when(Boolean(card), (el) => el.child(div().text_size(11.5).text_color(t.dim).child(`${card && targetOf(card)} · nothing was changed`))))
        .when(review, (el) => el.child(h_flex().flex_none().gap(6)
          .child(button("accept", "Accept"))
          .child(button("send-back", "Send back"))
          .child(button("decline", "Decline")))))
      .when(Boolean(state), (el) => el.child(div().flex_none().text_color(t.muted).child(state ?? "")))
      .when(Boolean(this.error), (el) => el.child(div().flex_none().text_color(t.blocked).child(this.error ?? "")))
      .child(div().id("report-text").flex_1().min_h(0).p(14).rounded(8).bg(t.surface).border_1().border_color(t.border)
        .when(Boolean(text), (el) => el.child(TextView.markdown("report-markdown", text ?? "").raw_html(false).selectable(true).scrollable(true).size_full()))
        .when(!text, (el) => el.child(div().text_color(t.dim).child(this.error ? "" : card || this.gone ? "There is no report." : "Loading…"))));
  }
}
