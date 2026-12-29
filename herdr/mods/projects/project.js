// The dialogs of a project: what is in it, with repositories added to the catalog from the person's folders, and its removal.
import { div } from "gpui-kit";
import { h_flex, v_flex, Input, InputState, TextView } from "gpui-base";
import { closeOverlay, exec, pickFolder, setShared, theme } from "herdr";
import { baseOf, originOf } from "./clone.js";
import { setFolders } from "./folders.js";
import { catalog, lookup, remove, save, workers } from "./master.js";
import { action, dialogButton } from "./ui.js";

const byName = (names) => [...names].sort((a, b) => a.localeCompare(b));
const textOf = (input) => input.value().trim();

export class ProjectForm {
  init(p, cx) {
    this.p = p;
    this.catalog = null;
    this.chosen = new Set();
    /** The folders chosen here by the id of their place, kept once the project is saved. */
    this.folders = {};
    /** The repositories to be added to the catalog. */
    this.added = [];
    /** The names of those that were. */
    this.saved = [];
    this.checks = null;
    if (!p.project) {
      this.name = InputState.new({ value: "", placeholder: "Online shop" });
      this.name.focus();
    }
    cx.spawn((cx) => this.during(cx, "Loading…", async () => {
      const now = await catalog();
      if (p.project) {
        const project = now.projects?.[p.project];
        if (!project) throw new Error("There is no such project any more.");
        this.chosen = new Set([...project.workspaces.map((name) => `workspace:${name}`), ...project.repositories.map((name) => `repository:${name}`)]);
      }
      this.catalog = now;
    }));
  }

  /** Does something that takes a while, one at a time, and tells what went wrong. */
  async during(cx, busy, work) {
    if (this.busy) return;
    this.busy = busy;
    this.error = null;
    this.note = null;
    cx.notify();
    try {
      await work();
    } catch (e) {
      this.error = String(e?.message ?? e);
    }
    this.busy = null;
    cx.notify();
  }

  addFolder(cx) {
    if (this.busy || !this.catalog) return;
    // Herdr makes an input only in answer to an event, not after waiting for something.
    const row = { name: InputState.new({ value: "" }), url: InputState.new({ value: "" }), branch: InputState.new({ value: "" }), path: InputState.new({ value: "", placeholder: "team/app" }) };
    cx.spawn((cx) => this.during(cx, "Looking at the folder…", async () => {
      const folder = await pickFolder({ prompt: "Add" });
      if (!folder) return;
      const { name, suggestion } = await lookup(await originOf(folder));
      if (name) {
        this.chosen.add(`repository:${name}`);
        this.folders[`repository:${name}`] = folder;
        this.note = `${folder} is ${name}.`;
        return;
      }
      if (this.added.some((other) => other.found === suggestion.url)) throw new Error("This repository is listed already.");
      row.name.set_value(suggestion.name);
      row.url.set_value(suggestion.url);
      row.branch.set_value(suggestion.baseBranch ?? await baseOf(folder));
      row.path.set_value(suggestion.project ?? "");
      this.added.push({ ...row, folder, found: suggestion.url, forge: suggestion.forge ?? null, forgeUrl: suggestion.forgeUrl ?? null, problem: suggestion.problem ?? null });
    }));
  }

  send(cx) {
    if (!this.catalog) return;
    cx.spawn((cx) => this.during(cx, "Saving…", async () => {
      const name = this.p.project ?? textOf(this.name);
      if (!name) throw new Error("Give the project a name.");
      // Saving replaces what has the name, so it is looked at as it is now.
      this.catalog = await catalog();
      if (!this.p.project && this.catalog.projects?.[name]) throw new Error(`There is a project '${name}' already.`);
      const names = this.added.map((row) => textOf(row.name));
      const taken = names.find((own, index) => this.catalog.repositories[own] || names.indexOf(own) !== index);
      if (taken) throw new Error(`There is a repository '${taken}' already: give another name.`);
      if (names.includes("")) throw new Error("Give every repository a name.");
      while (this.added.length) {
        const row = this.added[0];
        const own = textOf(row.name);
        const project = row.forge ? textOf(row.path) : null;
        try {
          await save("repositories", own, { url: textOf(row.url), baseBranch: textOf(row.branch), forge: row.forge, project });
        } catch (e) {
          throw new Error(`${own}: ${e?.message ?? e}`);
        }
        // From here on it is one of the catalog's, should something after it fail.
        this.added.shift();
        this.catalog.repositories[own] = {};
        this.chosen.add(`repository:${own}`);
        this.folders[`repository:${own}`] = row.folder;
        this.saved.push(own);
        cx.notify();
      }
      const inIt = (kind, all) => Object.keys(all).filter((key) => this.chosen.has(`${kind}:${key}`));
      await save("projects", name, { repositories: inIt("repository", this.catalog.repositories), workspaces: inIt("workspace", this.catalog.workspaces) });
      setFolders(this.folders);
      setShared("skipestro.changed", Date.now());
      if (!this.saved.length) { closeOverlay(this.p.overlay); return; }
      this.checks = this.saved.map((own) => ({ name: own, told: null }));
    }).then(() => this.checks && this.check(cx)));
  }

  /** Has the workers' machines try the new repositories. The project is there whatever comes of it. */
  async check(cx) {
    let list = null;
    try { [list] = await workers(); } catch { /* the check says more */ }
    await Promise.all(this.checks.map(async (check) => {
      // A worker limited to nothing takes everything.
      const serves = ({ repositories = [], workspaces = [] }) => repositories.length + workspaces.length === 0 || repositories.includes(check.name);
      const unserved = list?.length && !list.some(serves);
      check.unserved = unserved ? `No worker takes tasks on it yet: skipestro worker edit ${list.length === 1 ? list[0].id : "<worker>"}` : null;
      try {
        const { code, stdout, stderr } = await exec("skipestro", ["repository", "check", check.name], { timeout: 180000 });
        // The first line only says that it is checking.
        check.told = code === 0 ? stdout.trim().split(/\r?\n/).slice(1).map((line) => line.trim()).join("\n") : (stderr.trim() || stdout.trim());
      } catch (e) {
        check.told = `It could not be tried from the workers: ${e?.message ?? e}`;
      }
      cx.notify();
    }));
  }

  field(label, input) {
    const t = theme();
    return h_flex().gap(8).items_center()
      .child(div().w(62).flex_none().text_size(11.5).text_color(t.dim).child(label))
      .child(div().flex_1().min_w(0).child(Input.new(input).h(30).px(8).rounded(7).border_1().border_color(t.input).bg(t.background).text_size(12.5).text_color(t.foreground)));
  }

  chip(id, text, on, act) {
    const t = theme();
    return h_flex().id(id).h(24).px(10).items_center().rounded(12).text_size(11.5).border_1().border_color(on ? t.solid : t.border)
      .bg(on ? t.selected : t.background).text_color(on ? t.foreground : t.muted).hover((s) => s.bg(t.hover))
      .on_click((_e, cx) => { act(); cx.notify(); }).child(on ? `✓ ${text}` : text);
  }

  heading(text) {
    return div().text_size(11.5).font_semibold().text_color(theme().dim).child(text);
  }

  renderChoices() {
    const { workspaces, repositories } = this.catalog;
    const toggle = (id) => { if (!this.chosen.delete(id)) this.chosen.add(id); };
    const chips = (kind, all) => byName(Object.keys(all)).map((name) => {
      const id = `${kind}:${name}`;
      return this.chip(id, kind === "workspace" ? `${name} (workspace)` : name, this.chosen.has(id), () => toggle(id));
    });
    const all = [...chips("workspace", workspaces), ...chips("repository", repositories)];
    return v_flex().gap(6).child(this.heading("In the catalog"))
      .child(all.length ? h_flex().flex_wrap().gap(5).children(all) : div().text_color(theme().dim).child("Nothing yet: add a folder."));
  }

  renderAdded(row, index) {
    const t = theme();
    const drop = () => { this.added = this.added.filter((other) => other !== row); };
    const forges = byName(Object.keys(this.catalog.forges));
    return v_flex().p(10).gap(6).rounded(8).border_1().border_color(t.border).bg(t.surface)
      .child(h_flex().gap(8).items_center()
        .child(div().flex_1().min_w(0).truncate().text_size(11.5).text_color(t.muted).child(row.folder))
        .child(action(`drop-${index}`, "Remove", (cx) => { drop(); cx.notify(); })))
      .child(this.field("Name", row.name))
      .child(this.field("Address", row.url))
      .when(Boolean(row.forgeUrl) && row.forgeUrl !== textOf(row.url), (el) => el.child(h_flex().id(`forge-url-${index}`).pl(70).text_size(11.5).text_color(t.done)
        .hover((s) => s.opacity(0.8)).on_click((_e, cx) => { row.url.set_value(row.forgeUrl); cx.notify(); })
        .child(div().min_w(0).child(`Use the forge's: ${row.forgeUrl}`))))
      .child(this.field("Branch", row.branch))
      .when(forges.length > 0, (el) => el.child(h_flex().gap(8).items_center()
        .child(div().w(62).flex_none().text_size(11.5).text_color(t.dim).child("Forge"))
        .child(h_flex().flex_1().min_w(0).flex_wrap().gap(5).children([...forges, null].map((forge) =>
          this.chip(`forge-${index}-${forge ?? ""}`, forge ?? "none", row.forge === forge, () => { row.forge = forge; }))))))
      .when(Boolean(row.forge), (el) => el.child(this.field("Path", row.path)))
      .when(Boolean(row.problem) && Boolean(row.forge), (el) => el.child(div().text_size(11.5).text_color(t.blocked).child(row.problem ?? "")));
  }

  /** What the workers said. Selectable, as a key to be let in on the forge may be in it. */
  renderCheck({ name, told, unserved }, index) {
    const t = theme();
    return v_flex().gap(4)
      .child(div().font_medium().child(name))
      .when(Boolean(unserved), (el) => el.child(TextView.markdown(`unserved-${index}`, `\`\`\`\n${unserved}\n\`\`\``).raw_html(false).selectable(true)))
      .child(told === null ? div().text_color(t.dim).child("Trying it from the workers…")
        : TextView.markdown(`told-${index}`, `\`\`\`\n${told || "There are no workers yet."}\n\`\`\``).raw_html(false).selectable(true));
  }

  render() {
    const t = theme();
    const close = () => closeOverlay(this.p.overlay);
    const { project } = this.p;
    const frame = (title) => v_flex().id("project-form").w_full().p(18).gap(12).rounded(11).bg(t.popover).text_color(t.foreground).text_size(12.8)
      .child(div().text_size(15).font_semibold().child(title));
    const body = () => v_flex().id("project-body").max_h(520).gap(12).overflow_y_scrollbar();
    if (this.checks) {
      return frame("The project is saved").child(body().children(this.checks.map((check, index) => this.renderCheck(check, index))))
        .child(h_flex().justify_end().child(dialogButton("project-close", "Close", true, close)));
    }
    return frame(project ?? "New project")
      .child(body()
        .when(!project, (el) => el.child(this.field("Name", this.name)))
        .when(Boolean(this.catalog), (el) => el.child(this.renderChoices())
          .child(v_flex().gap(8).child(this.heading("From your folders"))
            .children(this.added.map((row, index) => this.renderAdded(row, index)))
            .child(h_flex().child(action("add-folder", "Add folder…", this.busy ? null : (cx) => this.addFolder(cx)))))))
      .when(Boolean(this.note), (el) => el.child(div().text_color(t.muted).child(this.note ?? "")))
      .when(Boolean(this.error), (el) => el.child(div().text_color(t.blocked).child(this.error ?? "")))
      .child(h_flex().gap(8).justify_end().items_center()
        .when(Boolean(this.busy), (el) => el.child(div().flex_1().text_color(t.dim).child(this.busy ?? "")))
        .child(dialogButton("project-cancel", "Close", false, close))
        .child(dialogButton("project-save", project ? "Save" : "Create", true, (_e, cx) => this.send(cx))));
  }
}

export class ProjectRemoval {
  init(p, cx) {
    this.p = p;
    this.handle = cx.focus_handle();
    this.handle.focus();
  }

  send(cx) {
    if (this.busy) return;
    this.busy = true;
    cx.spawn(async (cx) => {
      try {
        await remove("projects", this.p.project);
        closeOverlay(this.p.overlay);
      } catch (e) {
        this.error = String(e?.message ?? e);
      }
      this.busy = false;
      cx.notify();
    });
  }

  render() {
    const t = theme();
    return v_flex().id("project-removal").track_focus(this.handle).w_full().p(18).gap(10).rounded(11).bg(t.popover).text_color(t.foreground).text_size(12.8)
      .child(div().text_size(15).font_semibold().child(`Remove the project ${this.p.project}`))
      .child(div().text_color(t.muted).child("What is in it stays in the catalog. Its open sessions go on, but are no longer listed here."))
      .when(Boolean(this.error), (el) => el.child(div().text_color(t.blocked).child(this.error ?? "")))
      .child(h_flex().pt(6).gap(8).justify_end()
        .child(dialogButton("removal-close", "Close", false, () => closeOverlay(this.p.overlay)))
        .child(dialogButton("removal-send", "Remove", true, (_e, cx) => this.send(cx))));
  }
}
