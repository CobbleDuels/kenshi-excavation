import contextlib, io, json, sys, tempfile, types, unittest
from pathlib import Path
sys.path.insert(0, str(Path(__file__).parents[1]))
import catalog as c


class Source:
    def __init__(self, repos): self.all = repos
    def repos(self): return [(r, "") for r in self.all]
    def files(self, repo): return list(self.all[repo])
    def read(self, repo, path): return self.all[repo][path]


def card(**more): return {c.CARD: json.dumps({"does": "x", "touches": ["fear"], **more})}


class Tests(unittest.TestCase):
    def test_comments_and_trailing_commas(self):
        self.assertEqual(c.loads('{// hi\n"a": "http://x", "b": [1,],}'), {"a": "http://x", "b": [1]})

    def test_card_problems(self):
        self.assertEqual(c.problems({"does": "x", "touches": ["fear"]}), [])
        self.assertEqual(len(c.problems({"touches": ["nope"], "typo": 1})), 3)
        self.assertTrue(c.problems({"does": "x" * 241, "touches": ["fear"]}))

    def test_bad_card_does_not_stop_the_others(self):
        warnings = []
        mods = c.gather(Source({"A": {c.CARD: "{broken"}, "B": card()}), warnings.append)
        self.assertEqual([bool(m["card"]) for m in mods], [False, True]); self.assertEqual(len(warnings), 1)

    def test_text_stays_on_one_line(self):
        self.assertNotIn("\n## Fake", c.render(c.gather(Source({"A": card(does="x\n\n## Fake")}), print), "org"))

    def test_brief_describes_only_close_mods(self):
        mods = c.gather(Source({"Me": card(worksWith={"The Friend": "y"}), "TheFriend": {"README.md": "Friendly mod."}, "Same": card(does="same system"),
                                "Far": {"README.md": "Far away."}}), print)
        text = c.render_brief(next(m for m in mods if m["repo"] == "Me"), mods, "org", "today")
        self.assertIn("- TheFriend: Friendly mod.", text); self.assertIn("same system", text)
        self.assertNotIn("Far away", text); self.assertIn("Also in the org: Far.", text)

    def test_brief_stays_small(self):
        for repos in (40, 200, 1000):
            mods = c.gather(Source({f"SomeLongerModName{i}": card(does="d" * 240) for i in range(repos)}), print)
            self.assertLess(len(c.render_brief(mods[0], mods, "org", "today")), 5500)

    def test_init_keeps_and_repeats(self):
        with tempfile.TemporaryDirectory() as d, contextlib.redirect_stdout(io.StringIO()):
            root = Path(d); (root / ".claude").mkdir()
            (root / ".claude/settings.json").write_text('{"model":"x","hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"mine"}]}]}}')
            (root / "CLAUDE.md").write_text("# A\n\n## Docs\n\n- keep\n\n## This repo\n\nmine\n")
            args = types.SimpleNamespace(repo=d, force=True, name="Mod")
            c.init(args); once = {p: p.read_text() for p in root.rglob("*") if p.is_file()}
            c.init(args); self.assertEqual(once, {p: p.read_text() for p in root.rglob("*") if p.is_file()})
            text = (root / "CLAUDE.md").read_text()
            self.assertTrue(text.index("- keep") < text.index("## The other mods") < text.index("## This repo"))
            have = json.loads((root / ".claude/settings.json").read_text())
            self.assertEqual((have["model"], len(have["hooks"]["SessionStart"])), ("x", 2)); self.assertNotIn("@", json.dumps(have))


if __name__ == "__main__": unittest.main()
