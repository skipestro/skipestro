// One mod, since a mod cannot import from another: the panel, and by its props the overview, its dialogs and a task's changes.
import { View } from "gpui-kit";
import { props } from "herdr";
import { Form } from "./form.js";
import { Overview } from "./overview.js";
import { Projects } from "./panel.js";
import { Review } from "./review.js";

export default class Main extends View {
  init(_props, cx) {
    const { form, view } = props() ?? {};
    this.shown = form ? new Form() : view === "overview" ? new Overview() : view === "diff" ? new Review() : new Projects();
    this.shown.init(props() ?? {}, cx);
  }

  render(cx) {
    return this.shown.render(cx);
  }
}
