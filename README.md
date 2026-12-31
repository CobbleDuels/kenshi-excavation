# Mod catalog, a test

What each mod in the org does, so an agent can find out without reading the repos. It is a two-week test on Excavation and Flesh and Fear, on a branch of its
own: it never merges into the mod, starts no workflow and uses no runner. To end it, delete this branch and `.claude/settings.json`, `ecosystem.json` and
the section "The other mods" from the two mods.

- `briefs/<repo>.md`: what a Claude Code session in that repo starts with. Only the mods close to it are described.
- `CATALOG.md`: one line for each public repo, made to be searched.
- A local hook asks for the card when a PR with code is opened or marked ready. It runs on the author's machine, not in CI.
- `cards/`: API, links with other mods and plans, from each mod's `ecosystem.json`.

Rebuild: clone the repos side by side, run `python3 catalog.py build --local <folder>`, commit and push here. Tests: `python3 -m unittest discover tests`.
