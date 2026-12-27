// One mod, since a mod cannot import from another: the panel, and by its props the workers with their
// menu, the overview, its dialogs and a task's changes or report.
import { View } from "gpui-kit";
import { props } from "herdr";
import { Form } from "./form.js";
import { Overview } from "./overview.js";
import { Projects } from "./panel.js";
import { Report } from "./report.js";
import { Review } from "./review.js";
import { WorkerMenu, Workers } from "./workers.js";

/** What the mod shows by the view its props name. */
const VIEWS = { overview: Overview, diff: Review, report: Report, workers: Workers, "worker-menu": WorkerMenu };

export default class Main extends View {
  init(_props, cx) {
    const { form, view } = props() ?? {};
    this.shown = form ? new Form() : new (VIEWS[view] ?? Projects)();
    this.shown.init(props() ?? {}, cx);
  }

  render(cx) {
    return this.shown.render(cx);
  }
}
