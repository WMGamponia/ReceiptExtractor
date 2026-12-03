"""
Opens a receipts database the way the analyst sees it: read-only, with the app's own views (views.sql) over a
merchant map built by the Python port of MerchantNames. Used by the scorer to run gold and generated SQL.
Python can't re-run the app's SQL guard; this connection is only ever read-only.
"""

import sqlite3
from pathlib import Path

from .merchant_names import ROOT, canonicalize

VIEWS_SQL = ROOT / "src" / "ReceiptExtractor.Api" / "Analyst" / "views.sql"


def open_analyst(path: Path) -> sqlite3.Connection:
    conn = sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro", uri=True)
    try:
        names = [r[0] for r in conn.execute("SELECT Merchant FROM main.Receipts WHERE Merchant IS NOT NULL")]
        conn.execute("CREATE TEMP TABLE merchant_map (raw TEXT PRIMARY KEY, merchant TEXT NOT NULL)")
        conn.executemany("INSERT INTO temp.merchant_map (raw, merchant) VALUES (?, ?)",
                         canonicalize(names).items())
        conn.executescript(VIEWS_SQL.read_text(encoding="utf-8"))
        conn.execute("PRAGMA query_only = ON")
    except BaseException:
        conn.close()
        raise
    return conn
