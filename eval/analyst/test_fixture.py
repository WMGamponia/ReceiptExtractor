"""The analyst eval's synthetic fixture.db and the read-only connection the scorer uses."""

import sqlite3
import tempfile
import unittest
from datetime import date, timedelta
from pathlib import Path

from . import fixture
from .db import open_analyst


def _months_back(d: date, months: int) -> date:
    y, m = divmod(d.year * 12 + d.month - 1 - months, 12)
    return date(y, m + 1, d.day)


class FixtureTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.path = fixture.build(Path(cls.tmp.name) / "fixture.db")
        cls.raw = sqlite3.connect(cls.path)

    @classmethod
    def tearDownClass(cls):
        cls.raw.close()
        cls.tmp.cleanup()

    def q(self, sql):
        return self.raw.execute(sql).fetchall()

    def test_pinned_today(self):
        self.assertEqual(date(2026, 11, 18), fixture.PINNED_TODAY)

    def test_fixture_is_deterministic(self):
        with tempfile.TemporaryDirectory() as other:
            second = sqlite3.connect(fixture.build(Path(other) / "fixture.db"))
            try:
                self.assertEqual(self.q("SELECT * FROM Receipts ORDER BY Id"),
                                 second.execute("SELECT * FROM Receipts ORDER BY Id").fetchall())
            finally:
                second.close()

    def test_build_replaces_an_existing_file(self):
        with tempfile.TemporaryDirectory() as other:
            path = Path(other) / "fixture.db"
            path.write_bytes(b"not a database")
            fixture.build(path)
            conn = sqlite3.connect(path)
            try:
                self.assertEqual(self.q("SELECT count(*) FROM Receipts"),
                                 conn.execute("SELECT count(*) FROM Receipts").fetchall())
            finally:
                conn.close()

    def test_size_and_span(self):
        count = self.q("SELECT count(*) FROM Receipts")[0][0]
        self.assertTrue(550 <= count <= 650, count)
        first, last = self.q("SELECT min(Date), max(Date) FROM Receipts WHERE Status = 'Confirmed'")[0]
        self.assertGreaterEqual(first, _months_back(fixture.PINNED_TODAY, 18).isoformat())
        self.assertLessEqual(last, (fixture.PINNED_TODAY - timedelta(days=1)).isoformat())

    def test_filtering_receipts_exist(self):
        self.assertGreaterEqual(self.q("SELECT count(*) FROM Receipts WHERE Status = 'NeedsReview'")[0][0], 3)
        self.assertGreaterEqual(
            self.q("SELECT count(*) FROM Receipts WHERE Status = 'Confirmed' AND Date IS NULL")[0][0], 3)
        self.assertGreaterEqual(
            self.q("SELECT count(*) FROM Receipts WHERE Status = 'Queued' AND Total IS NULL")[0][0], 1)
        expected = self.q("SELECT count(*) FROM Receipts WHERE Status = 'Confirmed' AND Date IS NOT NULL")[0][0]
        conn = open_analyst(self.path)
        try:
            self.assertEqual(expected, conn.execute("SELECT count(*) FROM v_receipts").fetchone()[0])
        finally:
            conn.close()

    def test_spellings_group(self):
        conn = open_analyst(self.path)
        try:
            def spellings(merchant):
                return conn.execute("SELECT count(DISTINCT merchant_as_printed) FROM v_receipts WHERE merchant = ?",
                                    (merchant,)).fetchone()[0]
            self.assertGreaterEqual(spellings("Jollibee"), 3)
            self.assertGreaterEqual(spellings("Grab"), 2)
        finally:
            conn.close()

    def test_every_month_has_food_and_transport(self):
        months = {(d.year, d.month) for d in
                  (_months_back(fixture.PINNED_TODAY, n) for n in range(0, 18))}
        for category in ("Food", "Transport"):
            found = {tuple(map(int, r[0].split("-"))) for r in self.q(
                f"SELECT DISTINCT substr(Date, 1, 7) FROM Receipts WHERE Status = 'Confirmed' "
                f"AND Category = '{category}' AND Date IS NOT NULL")}
            self.assertEqual(set(), months - found, category)

    def test_categories_are_the_apps(self):
        app = {"Food", "Groceries", "Transport", "Fuel", "Health", "Utilities", "Shopping", "Other"}
        used = {r[0] for r in self.q("SELECT DISTINCT Category FROM Receipts WHERE Category IS NOT NULL")}
        self.assertLessEqual(used, app)

    def test_connection_is_read_only(self):
        conn = open_analyst(self.path)
        try:
            with self.assertRaises(sqlite3.DatabaseError):  # the authorizer refuses before query_only would
                conn.execute("INSERT INTO Receipts (Id) VALUES ('x')")
        finally:
            conn.close()


if __name__ == "__main__":
    unittest.main()
