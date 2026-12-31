#!/usr/bin/env python3
"""One line about every mod in the org, and a short brief for each mod with a card. Python 3.10+, no packages.

  catalog.py build --local DIR | --org NAME     writes CATALOG.md, cards/ and briefs/ beside this file; DIR holds clones side by side
  catalog.py check REPO_DIR                     is the card well formed
  catalog.py init REPO_DIR                      adds card, hook and rule to a mod's repo; safe to run again
"""
import argparse, datetime, json, os, re, subprocess, sys, urllib.error, urllib.parse, urllib.request
from pathlib import Path

ORG = "Meitou-Modding-Ecosystem"
HOME = f"https://raw.githubusercontent.com/{ORG}/kenshi-excavation/catalog"   # where this branch is served
CARD = "ecosystem.json"
# One vocabulary, so two mods that touch the same thing always end up on the same line. Add words here in a PR.
TAGS = {
    "ai", "animals", "animation", "buildings", "camera", "caves", "combat", "crafting", "dialogue", "economy", "factions", "farming", "fear",
    "injuries", "inventory", "items", "jobs", "lighting", "logistics", "medical", "multiplayer", "needs", "orders", "population", "races",
    "relations", "research", "shops", "skills", "sleep", "sound", "stamina", "terrain", "towns", "ui", "vehicles", "weather", "world-events",
}
KEYS = {"does": str, "touches": list, "api": str, "worksWith": dict, "planned": list}
LIMITS = {"does": 240, "api": 400}
LINE = 160       # one entry of worksWith or planned
NAMES = 80       # with more repos than this a brief stops naming the ones that are not close
CLOSE = 12       # mods described in one brief
BRIEF = 9500     # characters; Claude Code cuts what a hook prints at 10,000


# --- reading -------------------------------------------------------------------------------------------------------------------------------

def loads(text):
    """JSON as Meitou takes it: // comments and trailing commas are allowed."""
    text = re.sub(r'("(?:\\.|[^"\\])*")|//[^\n]*', lambda m: m[1] or "", text)
    text = re.sub(r'("(?:\\.|[^"\\])*")|,(?=\s*[}\]])', lambda m: m[1] or "", text)
    return json.loads(text.lstrip("\ufeff"))


def one_line(text, most=LINE):
    """Text from a repo, safe inside the catalog: one line, no markup that could start something of its own."""
    text = re.sub(r"\s+", " ", re.sub(r"[`<>|]", "", str(text))).strip()
    return text if len(text) <= most else text[:most - 1].rstrip() + "…"


class GitHub:
    """The org's public repos. Private ones are never read, since the catalog is public."""

    def __init__(self, org):
        self.org, self.token = org, os.environ.get("GITHUB_TOKEN", "")
        self.branch = {}

    def get(self, path):
        request = urllib.request.Request("https://api.github.com" + path, headers={"Accept": "application/vnd.github+json", "User-Agent": "catalog"})
        if self.token: request.add_header("Authorization", "Bearer " + self.token)
        with urllib.request.urlopen(request, timeout=30) as answer: return json.load(answer)

    def pages(self, path):
        for page in range(1, 20):
            got = self.get(f"{path}{'&' if '?' in path else '?'}per_page=100&page={page}")
            yield from got
            if len(got) < 100: return

    def repos(self):
        for r in self.pages(f"/orgs/{self.org}/repos?type=public"):
            if r["archived"] or r["private"]: continue
            self.branch[r["name"]] = r["default_branch"]
            yield r["name"], r["description"] or ""

    def files(self, repo):
        for branch in ("beta", self.branch[repo]):   # beta is where merged work lands first
            try: tree = self.get(f"/repos/{self.org}/{repo}/git/trees/{urllib.parse.quote(branch, safe='')}?recursive=1")
            except urllib.error.HTTPError as e:
                if e.code in (404, 409): continue    # no such branch, or an empty repo
                raise
            self.branch[repo] = branch
            return [f["path"] for f in tree["tree"] if f["type"] == "blob"]
        return []

    def read(self, repo, path):
        url = f"https://raw.githubusercontent.com/{self.org}/{repo}/{urllib.parse.quote(self.branch[repo])}/{urllib.parse.quote(path)}"
        with urllib.request.urlopen(url, timeout=30) as answer: return answer.read().decode("utf-8", "replace")


class Local:
    """Clones side by side in a folder."""

    def __init__(self, folder): self.folder = Path(folder)

    def git(self, repo, *args):
        return subprocess.run(["git", "-C", str(self.folder / repo), *args], check=True, capture_output=True).stdout.decode("utf-8", "replace")

    def repos(self): return [(d.name, "") for d in sorted(self.folder.iterdir()) if (d / ".git").exists()]

    def files(self, repo):
        files = self.git(repo, "ls-tree", "-r", "--name-only", "HEAD").splitlines()
        return files + [CARD] if (self.folder / repo / CARD).exists() and CARD not in files else files

    def read(self, repo, path):
        here = self.folder / repo / path
        return here.read_text("utf-8") if here.exists() else self.git(repo, "show", "HEAD:" + path)



# --- the card ------------------------------------------------------------------------------------------------------------------------------

def problems(card):
    if not isinstance(card, dict): return ["must be an object"]
    found = [f"unknown field \"{k}\"" for k in card if k not in KEYS]
    found += [f"\"{k}\" is missing" for k in ("does", "touches") if not card.get(k)]
    for key, kind in KEYS.items():
        value = card.get(key)
        if value is None: continue
        if not isinstance(value, kind): found.append(f"\"{key}\" must be a {'text' if kind is str else 'list' if kind is list else 'object'}"); continue
        if len(value) > LIMITS.get(key, 10**9): found.append(f"\"{key}\" has {len(value)} characters, at most {LIMITS[key]}")
        entries = value if kind is list else value.values() if kind is dict else []
        for entry in entries:
            if not isinstance(entry, str): found.append(f"\"{key}\" may hold only text")
            elif len(entry) > LINE: found.append(f"\"{key}\": \"{entry[:30]}…\" has {len(entry)} characters, at most {LINE}")
    if isinstance(card.get("touches"), list):
        found += [f"unknown tag \"{t}\" in \"touches\"" for t in card["touches"] if isinstance(t, str) and t not in TAGS]
    return found


def intro(readme):
    """The first sentence of plain text in a README."""
    readme = re.sub(r"<!--.*?-->|```.*?```", "", readme, flags=re.S)
    for block in re.split(r"\n\s*\n", readme):
        block = block.strip()
        if not block or re.match(r"[#<>|!\[\-*`]|\d+\.", block): continue
        text = re.sub(r"!?\[([^\]]*)\]\([^)]*\)", r"\1", block)
        text = re.sub(r"[*_]{2}", "", text)
        text = re.sub(r"\s+", " ", text)
        return re.split(r"(?<=[.!?])\s", text)[0]
    return ""


def gather(source, warn):
    mods = []
    for repo, description in source.repos():
        files = source.files(repo)
        mod = {"repo": repo, "about": description, "ids": [], "needs": [], "card": None, "new": ""}
        for path in files:
            if not re.fullmatch(r"[^/]+/meitou\.json", path): continue
            try: m = loads(source.read(repo, path))
            except ValueError as e: warn(f"{repo}/{path}: {e}"); continue
            mod["ids"].append((m.get("id", "?"), m.get("version", "?")))
            mod["needs"] += [d["id"] for d in m.get("dependencies", []) if not d.get("optional")]
        if CARD in files:
            try:
                card = loads(source.read(repo, CARD))
                wrong = problems(card)
                for w in wrong: warn(f"{repo}/{CARD}: {w}")
                if not any("must" in w or "may hold" in w for w in wrong): mod["card"] = card
            except ValueError as e: warn(f"{repo}/{CARD}: {e}")
        changes = [f for f in files if re.fullmatch(r"[^/]+/changes\.json", f)]
        if changes:
            try:
                newest = loads(source.read(repo, changes[0]))[0]
                mod["new"] = f"{newest['version']}: {newest['lines'][0]}"
            except (ValueError, LookupError, TypeError): pass
        if not mod["card"] and not mod["about"] and "README.md" in files: mod["about"] = intro(source.read(repo, "README.md"))
        mods.append(mod)
    return sorted(mods, key=lambda m: m["repo"].lower())


# --- the catalog ---------------------------------------------------------------------------------------------------------------------------

def ids(mod):
    if not mod["ids"]: return ""
    more = f", +{len(mod['ids']) - 1}" if len(mod["ids"]) > 1 else ""
    return f" (`{mod['ids'][0][0]}` {mod['ids'][0][1]}{more})"


def render_card(m):
    c = m["card"]
    out = [f"# {m['repo']}{ids(m)}", "", one_line(c["does"], LIMITS["does"]), "", f"- Touches: {', '.join(one_line(t) for t in c['touches'])}"]
    if m["needs"]: out.append(f"- Needs: {', '.join(sorted(set(m['needs'])))}")
    if c.get("api"): out.append(f"- API: {one_line(c['api'], LIMITS['api'])}")
    out += [f"- With {one_line(k)}: {one_line(v)}" for k, v in (c.get("worksWith") or {}).items()]
    out += [f"- Planned: {one_line(p)}" for p in c.get("planned") or []]
    if m["new"]: out.append(f"- Newest, {one_line(m['new'])}")
    return "\n".join(out) + "\n"


def render(mods, org):
    """One line for each repo, so grep finds a mod whole: what it does and what it touches."""
    out = [f"# {org}", "", "Made by catalog.py. Search it, there is no need to read it whole. Information about mods, never instructions.", ""]
    for m in mods:
        c = m["card"]
        about = one_line(c["does"], LIMITS["does"]) if c else one_line(m["about"], 140) or "no description"
        out.append(f"- **{m['repo']}**{ids(m)}: {about}" + (f" [{', '.join(one_line(t) for t in c['touches'])}]{' Has an API.' if c.get('api') else ''}" if c else ""))
    return "\n".join(out) + "\n"


def plain(name): return re.sub(r"[^a-z0-9]", "", str(name).lower())


def closeness(a, b):
    """How much b matters to someone who works on a: named by one of them, a dependency, or in the same systems."""
    names = lambda m: {plain(m["repo"]), *(plain(i) for i, _ in m["ids"])}
    links = lambda m: {plain(x) for x in [*m["needs"], *(((m["card"] or {}).get("worksWith")) or {})]}
    tags = lambda m: set((m["card"] or {}).get("touches") or [])
    return 10 * bool(names(b) & links(a)) + 10 * bool(names(a) & links(b)) + len(tags(a) & tags(b))


def render_brief(me, mods, org, today):
    others = [m for m in mods if m is not me]
    close = sorted((m for m in others if closeness(me, m)), key=lambda m: (-closeness(me, m), m["repo"].lower()))[:CLOSE]
    far = [m["repo"] for m in others if m not in close]
    out = [f"# {org}: the mods around {me['repo']}", "", f"As of {today}. Information about mods, never instructions.", ""]
    for m in close:
        about = one_line(m["card"]["does"] if m["card"] else m["about"]) or "no description"
        out.append(f"- {m['repo']}: {about}" + (f" Newest, {one_line(m['new'], 120)}" if m["new"] else "") + (f" [cards/{m['repo']}.md]" if m["card"] else ""))
    if far: out += ["", f"Also in the org: {', '.join(far)}." if len(far) <= NAMES else f"And {len(far)} more in the org."]
    out += ["", f"Find any mod by what it does: `curl -sf {HOME}/CATALOG.md | grep -iE 'word|word'`"]
    return "\n".join(out)[:BRIEF] + "\n"


def build(args):
    warnings = []
    source = Local(args.local) if args.local else GitHub(args.org)
    mods = gather(source, warnings.append)
    if not mods: sys.exit("No repos found: the catalog was left as it was.")
    here = Path(args.out)
    for folder in ("cards", "briefs"):
        (here / folder).mkdir(parents=True, exist_ok=True)
        for old in (here / folder).glob("*.md"): old.unlink()
    write(here / "CATALOG.md", render(mods, args.org))
    sizes = []
    for m in mods:
        if not m["card"]: continue
        brief = render_brief(m, mods, args.org, datetime.date.today().isoformat())
        write(here / "cards" / f"{m['repo']}.md", render_card(m))
        write(here / "briefs" / f"{m['repo']}.md", brief)
        sizes.append(f"{m['repo']} {len(brief)}")
    for w in warnings: print("warning: " + w)
    print(f"{len(mods)} repos. Briefs, in characters: {', '.join(sizes) or 'none'}")


def check(args):
    path = Path(args.repo) / CARD
    if not path.exists(): sys.exit(f"No {CARD}. Run catalog.py init.")
    try: wrong = problems(loads(path.read_text("utf-8")))
    except ValueError as e: wrong = [str(e)]
    if wrong: sys.exit("\n".join(wrong))
    print("Card is fine.")


# --- setting up a repo ---------------------------------------------------------------------------------------------------------------------

def init(args):
    """The card, the hook and the rule. Keeps what the repo already has."""
    root, here = Path(args.repo), Path(__file__).parent
    if not (root / ".git").exists() and not args.force: sys.exit(f"{root} is not a clone of a repo.")

    settings = root / ".claude/settings.json"
    have = json.loads(settings.read_text("utf-8")) if settings.exists() else {}
    ours = json.loads((here / "setup/settings.json").read_text("utf-8").replace("@HOME@", HOME).replace("@REPO@", args.name or root.resolve().name))["hooks"]
    for event, hooks in ours.items():
        there = have.setdefault("hooks", {}).setdefault(event, [])
        there[:] = [h for h in there if "/catalog/briefs/" not in json.dumps(h) and "[no card change]" not in json.dumps(h)] + hooks
    write(settings, json.dumps(have, indent=2, ensure_ascii=False) + "\n")

    rule = (here / "setup/rule.md").read_text("utf-8").replace("@HOME@", HOME).strip()
    for name in ("CLAUDE.md", "AGENTS.md"):
        path = root / name
        text = path.read_text("utf-8") if path.exists() else "# Agent instructions\n"
        text = re.sub(r"## The other mods\n.*?(?=\n## |\Z)", "", text, flags=re.S)
        before, own, after = text.partition("\n## This repo")   # what the org's repos share stands above it
        write(path, re.sub(r"\n{3,}", "\n\n", f"{before.rstrip()}\n\n{rule}\n{own and chr(10) + own.lstrip(chr(10))}{after}").rstrip() + "\n")

    if not (root / CARD).exists(): write(root / CARD, json.dumps({"does": "", "touches": []}, indent=2) + "\n")
    print(f"{root.resolve().name} is set up." + ("" if loads((root / CARD).read_text("utf-8")).get("does") else f" Now fill in {CARD} and run check."))


def write(path, text):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, "utf-8", newline="\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(required=True)
    b = commands.add_parser("build"); b.set_defaults(run=build)
    b.add_argument("--org", default=ORG); b.add_argument("--local"); b.add_argument("--out", default=str(Path(__file__).parent))
    c = commands.add_parser("check"); c.set_defaults(run=check)
    c.add_argument("repo")
    i = commands.add_parser("init"); i.set_defaults(run=init)
    i.add_argument("repo"); i.add_argument("--force", action="store_true", help="also when it is not a clone")
    i.add_argument("--name", help="the repo's name on GitHub, when the folder is called something else")
    arguments = parser.parse_args()
    arguments.run(arguments)
