# Security

## Reporting a vulnerability

Please do not open an issue. Use GitHub's private form instead: the **Security** tab of this repository, then
**Report a vulnerability**. Say which version it is (`skipestro versions`), how to reproduce it, and what somebody could do with it.
There is no bounty.

Only the latest version gets fixes.

## What Skipestro protects, and what it does not

It is made for machines of people who trust each other. Before you give it repositories others can write to, know that:

- **An agent is not isolated.** It runs as the worker's user, without asking before it runs commands, and gets at everything this user
  does: files, the worker's NATS key, the network. Give a worker a user or a machine of its own that holds nothing else of value.
- **The text of issues is not trusted.** An issue only becomes a draft, and the draft is queued only with a title and a description
  somebody gives. Read the issue critically before you or your agent make a spec of it.
- **The import label is only as good as who can set it.** Forges let only people with rights in the repository label an issue, but an issue
  template that sets the label sets it for everybody. Do not put it into a template.
- **Repository hooks run code from the repository** on the worker, as the worker's user.
- The API and NATS listen on localhost only and take only callers with a key. Workers on other machines come through SSH.

A way around any of this is a vulnerability; so is one to run code on the master, to pass one worker off as another without
its key, or to have an unsigned release installed. An agent doing what its user may do is not.
