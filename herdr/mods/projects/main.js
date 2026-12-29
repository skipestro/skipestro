// One mod, since a mod cannot import from another: the panel, and by its props the workers, a menu,
// the dialogs of a project, the overview, its dialogs and a task's changes, report or conversation.
import { View } from "gpui-kit";
import { props } from "herdr";
import { Chat } from "./chat.js";
import { Form } from "./form.js";
import { Menu } from "./menu.js";
import { Overview } from "./overview.js";
import { Projects } from "./panel.js";
import { ProjectForm, ProjectRemoval } from "./project.js";
import { Report } from "./report.js";
import { Review } from "./review.js";
import { Workers } from "./workers.js";

/** What the mod shows by the view its props name. */
const VIEWS = { overview: Overview, diff: Review, report: Report, chat: Chat, workers: Workers, menu: Menu, project: ProjectForm, "project-removal": ProjectRemoval };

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
