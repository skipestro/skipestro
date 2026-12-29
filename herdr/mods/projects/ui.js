// What the overview and the tabs of a task both draw and do.
import { h_flex } from "gpui-base";
import { openOverlay, run, spaces, theme } from "herdr";
import { readComments } from "./comments.js";

/** Orange, which themes have no color for, in the shade that reads well on the theme's background. */
export function orange() {
  const [r, g, b] = [1, 3, 5].map((at) => parseInt(theme().background.slice(at, at + 2), 16));
  return 0.299 * r + 0.587 * g + 0.114 * b > 128 ? "#bd5200" : "#ff9b4a";
}

/** A small button; a click on it is not one on the card it is on. Without anything to do it is disabled. */
export function action(id, text, act) {
  const t = theme();
  const button = h_flex().id(id).h(22).flex_none().px(8).items_center().rounded(6).text_size(11.5).bg(t.raised).border_1().border_color(t.border)
    .on_click((_e, cx) => { cx.stop_propagation(); act?.(cx); }).child(text);
  return act ? button.hover((s) => s.bg(t.selected)) : button.opacity(0.45);
}

/** A button at the foot of a dialog. */
export function dialogButton(id, text, primary, act) {
  const t = theme();
  return h_flex().id(id).h(32).px(14).items_center().rounded(8).border_1()
    .border_color(primary ? t.solid : t.input).bg(primary ? t.solid : t.raised)
    .text_color(primary ? t.solid_foreground : t.foreground).text_size(12.5).font_medium()
    .hover((s) => s.opacity(0.88)).on_click(act).child(text);
}

const SEND = "skipestro.send";

/**
 * Has Ctrl+Enter in a text of several lines call `act`. The text takes every Enter for a new line and tells nobody
 * above it, so the keys are bound for a text within this element, which comes before the text's own binding.
 */
export function sendKeys(el, act) {
  return el.key_context("SwarmText").on_action(SEND, (_e, cx) => act(cx));
}

/** Binds the keys of `sendKeys`; not to be called while rendering. */
export function bindSendKeys(cx) {
  cx.bind_keys(["ctrl-enter", "cmd-enter"].map((keystroke) => ({ keystroke, action: SEND, context: "SwarmText > Input" })));
}

/** Opens one of the dialogs. */
export function ask(form, props, width = 460) {
  openOverlay({ mod: "projects", kind: "dialog", width, props: { form, ...props } });
}

/** Shows a tab of a task, opened if there is none of its name. */
export function openTab(name, props) {
  const tab = spaces().flatMap((s) => s.tabs).find((tab) => tab.name === name);
  if (tab) run("tab.select", { id: tab.id });
  else run("tab.new", { name, mod: "projects", props });
}

/** Asks for a decision on a task in review. */
export function decide(form, card) {
  const commits = Object.fromEntries(card.changes.map((change) => [change.repository, change.commitSha]));
  const merges = card.changes.some((change) => change.pullRequestUrl);
  // The remarks are more than a line, and the comments to go with them are listed.
  ask(form, { id: card.id, title: card.title, merges, unchanged: card.changes.length === 0, commits }, form === "send-back" && readComments(card.id).length ? 620 : 460);
}
