---
title: Web UI
---

## Stack and layout

Code in `Components/`. Blazor with interactive server rendering on Fluent UI Blazor v5
(`Microsoft.FluentUI.AspNetCore.Components`, and its `.Charts` package, MIT, listed in `THIRD-PARTY-NOTICES.md`),
pages under `/ui` (`/` redirects there) so they never shadow an API route. `MainLayout` is a `FluentLayout`: a
header with the swarm's counts (`SwarmSummary`) and the theme switch, a `FluentNav` menu, the page. Styling uses the
theme's tokens in `wwwroot/app.css`, so both themes apply. Fluent adopts its `reboot.css` into the document after
`app.css`, so a rule there must be more specific than reboot's (`.content h1`, not `h1`) or it silently loses.

Pages and live parts derive from `LivePage`, which reloads their data once a second after the first interactive
render.

`MasterApp` pins `ApplicationName` to the master assembly so that `MapStaticAssets` finds its manifest when a test
host builds the app.

## Dashboard

The dashboard (`/ui`) lists the tasks that wait for a person and the workers offline past `Master:WorkerLostAfter`
that hold tasks (`TaskAttention`) and shows a `WorkerCard` per worker from `WorkerRegistry.ListAsync` (online or
not, its `WorkerState`, current task, that task's latest event, the tasks it holds in review or stopped, the version
it registered with, in red when it is not the master's own, which the header shows).

## Tasks

The task list (`/ui/tasks`) filters by `TaskFilter` (kept in `?filter=`).

The task page offers the stop, continue, requeue, cancel and retry actions of `TaskControl` and `TaskStore`
([tasks.md](tasks.md)) and, for a task in review, those of `TaskReview` ([forge.md](forge.md)), shows a task
awaiting answers its open questions (`QuestionForm`: a radio group for a
question with one answer, checkboxes for one with several, the recommended options chosen at first; what the person
chose is kept in the component across the page's reloads until it is sent) and every round of them under Decisions
(`DecisionList`), and shows the task's events by run (`EventRuns`, the run kept in `?run=`, the latest followed
when none is chosen), each with its tokens and cost ([usage.md](usage.md)).

## Usage

The usage page (`/ui/usage`): [usage.md](usage.md).
