// One mod, since a mod cannot import from another: the panel, and by its props the overview and its dialogs.
import { View } from "gpui-kit";
import { props } from "herdr";
import { Form } from "./form.js";
import { Overview } from "./overview.js";
import { Projects } from "./panel.js";

export default class Main extends View {
  init(_props, cx) {
    const { form, view } = props() ?? {};
    this.shown = form ? new Form() : view === "overview" ? new Overview() : new Projects();
    this.shown.init(props() ?? {}, cx);
  }

  render(cx) {
    return this.shown.render(cx);
  }
}
