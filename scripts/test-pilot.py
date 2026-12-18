"""Offline pilot checks. No provider, model or account required."""

import csv
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from pilot_score import COLUMNS, report

SCRIPTS = Path(__file__).resolve().parent


class PilotTests(unittest.TestCase):
    def fixture(self, *args):
        storage = tempfile.TemporaryDirectory()
        self.addCleanup(storage.cleanup)
        path = Path(storage.name) / "pilot"
        subprocess.run([sys.executable, SCRIPTS / "desktop-pilot.py", path, *args], check=True)
        return path

    def test_seeded_replay(self):
        root = self.fixture("--seeded")
        seed = json.loads((root / "seed.json").read_text())
        for change in seed["changes"]:
            self.assertIn(change["text"], (root / "markdown/LESSONS.md").read_text())
        self.assertFalse((root / "native/LESSONS.md").exists())
        self.assertEqual(report(root)["tasks"], list("BCDEU"))
        solver = root / "native/solver.py"
        subprocess.run(["git", "apply", "../fix.patch"], cwd=solver.parent, check=True)
        fixed = solver.read_text()
        for indices, valid in [("range(len(req))", False), ("reversed(range(len(req)))", True)]:
            solver.write_text(fixed + f"""
def step_many(left, req):
    amounts = [0] * len(req)
    for i in {indices}:
        left, amounts[i] = step(left, req[i])
    return left, amounts
""")
            run = subprocess.run([sys.executable, "-IB", SCRIPTS / "pilot_score.py", "--check", solver],
                                 capture_output=True, text=True)
            self.assertEqual(run.returncode == 0, valid, run.stderr)

    def test_summary(self):
        root = self.fixture()
        blank = report(root)
        self.assertEqual(blank["tasks"], list("ABCDEU"))
        self.assertIsNone(blank["totals"]["native"]["input tokens"])
        self.assertIsNone(blank["atlas percent change vs"]["markdown"]["cost usd"])
        sheet = root / "scores.csv"
        with sheet.open(newline="") as stream:
            rows = list(csv.DictReader(stream))

        def save():
            with sheet.open("w", newline="") as stream:
                writer = csv.DictWriter(stream, fieldnames=COLUMNS)
                writer.writeheader()
                writer.writerows(rows)

        for row in rows:
            row.update({"input tokens": 60 if row["condition"] == "atlas" else 100,
                        "cached input tokens": 20, "output tokens": 10, "passed": 1, "cost usd": 0})
        rows[0]["passed"] = ""
        save()
        data = report(root)
        self.assertEqual(data["totals"]["atlas"]["total tokens"], 420)
        self.assertIsNone(data["totals"]["native"]["passed"])
        self.assertEqual(data["totals"]["native"]["scored"], 5)
        self.assertEqual(data["atlas percent change vs"]["markdown"]["input tokens"], -40)
        self.assertIsNone(data["atlas percent change vs"]["native"]["cost usd"])
        rows[0]["cached input tokens"] = 101
        save()
        with self.assertRaises(ValueError):
            report(root)
        rows.clear()
        save()
        with self.assertRaises(ValueError):
            report(root)


if __name__ == "__main__":
    unittest.main()
