"""
Opens a receipts database the way the analyst sees it: read-only, with the app's own views (views.sql) over a
merchant map built by the Python port of MerchantNames. Used by the scorer to run gold and generated SQL.
Python can't re-run the app's SQL guard (SqlGuard.cs), but the scorer runs model SQL from committed outputs, so
after setup an authorizer allows only reading: no PRAGMA (query_only can't be turned off), ATTACH, or writes.
"""

import sqlite3
from pathlib import Path

from .merchant_names import ROOT, canonicalize

VIEWS_SQL = ROOT / "src" / "ReceiptExtractor.Api" / "Analyst" / "views.sql"


_ALLOWED = {sqlite3.SQLITE_SELECT, sqlite3.SQLITE_READ, sqlite3.SQLITE_FUNCTION, sqlite3.SQLITE_RECURSIVE}
_BLOCKED_FUNCTIONS = {"load_extension", "readfile", "writefile", "edit"}


def _only_reading(action, arg1, arg2, db_name, trigger):
    if action == sqlite3.SQLITE_FUNCTION and (arg2 or "").lower() in _BLOCKED_FUNCTIONS:
        return sqlite3.SQLITE_DENY
    return sqlite3.SQLITE_OK if action in _ALLOWED else sqlite3.SQLITE_DENY


def open_analyst(path: Path) -> sqlite3.Connection:
    conn = sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro", uri=True)
    try:
        names = [r[0] for r in conn.execute("SELECT Merchant FROM main.Receipts WHERE Merchant IS NOT NULL")]
        conn.execute("CREATE TEMP TABLE merchant_map (raw TEXT PRIMARY KEY, merchant TEXT NOT NULL)")
        conn.executemany("INSERT INTO temp.merchant_map (raw, merchant) VALUES (?, ?)",
                         canonicalize(names).items())
        conn.executescript(VIEWS_SQL.read_text(encoding="utf-8"))
        conn.execute("PRAGMA query_only = ON")
        conn.set_authorizer(_only_reading)
    except BaseException:
        conn.close()
        raise
    return conn
