// What the overview and a task's changes both draw and do.
import { h_flex } from "gpui-base";
import { openOverlay, theme } from "herdr";

/** A small button; a click on it is not one on the card it is on. */
export function action(id, text, act) {
  const t = theme();
  return h_flex().id(id).h(22).flex_none().px(8).items_center().rounded(6).text_size(11.5).bg(t.raised).border_1().border_color(t.border)
    .hover((s) => s.bg(t.selected)).on_click((_e, cx) => { cx.stop_propagation(); act(cx); }).child(text);
}

/** Opens one of the dialogs. */
export function ask(form, props) {
  openOverlay({ mod: "projects", kind: "dialog", width: 460, props: { form, ...props } });
}

/** Asks for a decision on a task in review. */
export function decide(form, card) {
  ask(form, { id: card.id, title: card.title, merges: card.changes.some((change) => change.pullRequestUrl) });
}
