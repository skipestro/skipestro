// A small menu at the pointer.
import { h_flex, v_flex } from "gpui-base";
import { closeOverlay, openOverlay, setShared, shared, theme } from "herdr";

/**
 * Opens a menu of `items` ({ command, label }). It is a copy of the mod that is gone once a choice is made, so it only leaves the choice, with
 * what it is about, under `key`; whoever opened it carries it out, see `Choices`.
 */
export function openMenu(key, about, items) {
  openOverlay({ mod: "projects", kind: "popup", width: 190, height: items.length * 31 + 12, props: { view: "menu", key, about, items } });
}

/** The choices made in the menus of one key. */
export class Choices {
  constructor(key) {
    this.key = key;
    // Shared values outlive a restart; a choice made before this was there is not carried out.
    this.seen = shared(key)?.at;
  }

  /** The choice made since the last call, or null. For `render`, as a shared value renders every mod anew. */
  take() {
    const choice = shared(this.key);
    if (!choice || choice.at === this.seen) return null;
    this.seen = choice.at;
    return choice;
  }
}

export class Menu {
  init(p, cx) {
    this.p = p;
    this.at = 0;
    this.handle = cx.focus_handle();
    this.handle.focus();
  }

  choose(command) {
    setShared(this.p.key, { about: this.p.about, command, at: Date.now() });
    closeOverlay(this.p.overlay);
  }

  render() {
    const t = theme();
    const items = this.p.items ?? [];
    return v_flex().id("menu").track_focus(this.handle).w_full().p(5).bg(t.popover).text_color(t.foreground).text_size(12.8)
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
