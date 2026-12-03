"""
Deterministic synthetic receipts for the AI analyst eval: eval/analyst/fixture.db (gitignored, rebuilt on demand).

About 600 made-up receipts over the 18 months before PINNED_TODAY, in the app's real Receipts table
(receipts_table.sql). Merchants are common PH chains with several spellings each, so merchant grouping matters, plus
a few receipts that must NOT be counted (waiting for review, queued, failed, confirmed but undated).
Nothing here comes from real receipts.

Build it:  python -m eval.analyst.fixture   (from the repo root)
"""

import random
import sqlite3
import uuid
from dataclasses import dataclass
from datetime import date, timedelta
from pathlib import Path

HERE = Path(__file__).resolve().parent
DEFAULT_PATH = HERE / "fixture.db"
TABLE_SQL = HERE / "receipts_table.sql"

# "Today" for every eval run: "last month" is October 2026, "this week" is Mon 16 - Sun 22 November 2026.
PINNED_TODAY = date(2026, 11, 18)
SEED = 20261118
FIRST_DAY = date(2025, 5, 18)  # 18 months before PINNED_TODAY
LAST_DAY = PINNED_TODAY - timedelta(days=1)


@dataclass(frozen=True)
class Merchant:
    spellings: tuple[str, ...]
    category: str
    low: float
    high: float
    per_month: float  # random visits per month on top of any fixed schedule
    vat: bool = True
    service_charge: bool = False  # sit-down restaurant: 10% on top
    other_category: tuple[str, float] | None = None  # (category, chance) for the odd receipt


JOLLIBEE = Merchant(("JOLLIBEE FOODS CORP", "Jollibee", "Jollibee Foods Corporation"), "Food", 89, 650, 2)
GRAB = Merchant(("GrabCar", "Grab", "GRAB PHILIPPINES"), "Transport", 120, 650, 1.5)
MERALCO = Merchant(("Manila Electric Company", "MERALCO"), "Utilities", 2200, 5200, 0)
VECO = Merchant(("Visayan Electric Company", "VECO"), "Utilities", 1800, 4200, 0)
PLDT = Merchant(("PLDT Home", "PLDT"), "Utilities", 1699, 1699, 0)

MERCHANTS = (
    JOLLIBEE,
    GRAB,
    Merchant(("McDo", "Golden Arches Development Corp", "McDonald's"), "Food", 99, 550, 2),
    Merchant(("MANG INASAL", "Mang Inasal"), "Food", 120, 480, 1),
    Merchant(("Max's Restaurant", "MAX'S RESTAURANT"), "Food", 650, 2400, 0.5, service_charge=True),
    Merchant(("7-Eleven", "7 ELEVEN", "Philippine Seven Corporation"), "Groceries", 35, 320, 2,
             other_category=("Food", 0.3)),
    Merchant(("Mercury Drug Corp.", "MERCURY DRUG", "Mercury Drug Corporation"), "Health", 80, 1800, 1.5),
    Merchant(("Watsons", "WATSONS PERSONAL CARE STORES PHILS"), "Health", 150, 1200, 1),
    Merchant(("SM Supermarket", "SM SUPERMARKETS"), "Groceries", 800, 5500, 2),
    Merchant(("Puregold Price Club, Inc.", "PUREGOLD"), "Groceries", 500, 4200, 1.5),
    Merchant(("Tindahan ni Aling Nena", "TINDAHAN NI ALING NENA"), "Groceries", 40, 300, 1, vat=False),
    Merchant(("Angkas", "ANGKAS"), "Transport", 60, 250, 2, vat=False),
    Merchant(("Petron Corporation", "PETRON"), "Fuel", 1000, 3000, 1.5),
    Merchant(("Pilipinas Shell", "SHELL"), "Fuel", 1000, 3000, 1),
    Merchant(("Lazada E-Services Philippines", "LAZADA"), "Shopping", 200, 3500, 1),
    Merchant(("Shopee Philippines", "Shopee"), "Shopping", 150, 2500, 1.5),
    Merchant(("LBC Express", "LBC EXPRESS INC"), "Other", 150, 600, 0.5),
)

COLUMNS = ("Id", "Status", "OriginalFileName", "ImagePath", "ContentType", "UploadedAtUtc", "Merchant", "Date",
           "Total", "VatAmount", "VatableSales", "VatExemptSales", "Discount", "ServiceCharge", "Category", "Flags",
           "Confidence", "FieldConfidence", "ModelOutput", "Corrections", "LockedFields", "ExtractionSeconds",
           "Error", "ConfirmedAtUtc")


def _money(x: float) -> str:
    return f"{x:.2f}"


class _Builder:
    def __init__(self):
        self.rng = random.Random(SEED)
        self.rows: list[dict] = []

    def receipt(self, merchant: Merchant | None, day: date | None, status: str = "Confirmed",
                fields: bool = True) -> dict:
        rng = self.rng
        receipt_id = str(uuid.UUID(int=rng.getrandbits(128))).upper()
        uploaded = day or (FIRST_DAY + timedelta(days=rng.randrange((LAST_DAY - FIRST_DAY).days)))
        row = dict.fromkeys(COLUMNS)
        row.update(Id=receipt_id, Status=status, OriginalFileName=f"{receipt_id[:8].lower()}.jpg",
                   ImagePath=f"{receipt_id}.jpg", ContentType="image/jpeg",
                   UploadedAtUtc=f"{uploaded.isoformat()} 04:00:00", Flags="[]", FieldConfidence="{}",
                   Corrections="[]", LockedFields="[]")
        if status == "Confirmed":
            row["ConfirmedAtUtc"] = f"{uploaded.isoformat()} 05:00:00"
        if status == "Failed":
            row["Error"] = "The model didn't answer."
        if fields and merchant is not None:
            amount = round(rng.uniform(merchant.low, merchant.high), 2)
            category = merchant.category
            if merchant.other_category and rng.random() < merchant.other_category[1]:
                category = merchant.other_category[0]
            row.update(Merchant=rng.choice(merchant.spellings), Date=day.isoformat() if day else None,
                       Category=category)
            total = amount
            if merchant.service_charge:
                row["ServiceCharge"] = _money(round(amount * 0.10, 2))
                total = round(amount * 1.10, 2)
            if merchant.category == "Health" and rng.random() < 0.15:
                row["Discount"] = _money(round(total * 0.05, 2))
            row["Total"] = _money(total)
            if merchant.vat:
                vat = round(total * 12 / 112, 2)
                row["VatAmount"] = _money(vat)
                row["VatableSales"] = _money(round(total - vat, 2))
            row["Confidence"] = round(0.9 + rng.random() * 0.1, 3)
        self.rows.append(row)
        return row

    def build_rows(self) -> list[dict]:
        rng = self.rng
        day = FIRST_DAY
        while day <= LAST_DAY:
            # Fixed habits, so every week (and month) has Food and Transport receipts.
            if day.weekday() == 0:  # Monday: Grab to work
                self.receipt(GRAB, day)
            if day.weekday() == 4:  # Friday: Jollibee
                self.receipt(JOLLIBEE, day)
            # Bills: Meralco until the move to Cebu in May 2026, then VECO. PLDT every month.
            if day.day == 8:
                self.receipt(MERALCO if day < date(2026, 5, 1) else VECO, day)
            if day.day == 15:
                self.receipt(PLDT, day)
            for merchant in MERCHANTS:
                if rng.random() < merchant.per_month / 30.4:
                    self.receipt(merchant, day)
            day += timedelta(days=1)

        # Receipts the analyst must not count.
        recent = [PINNED_TODAY - timedelta(days=n) for n in range(1, 12)]
        for _ in range(5):
            self.receipt(rng.choice(MERCHANTS), rng.choice(recent), status="NeedsReview")
        for _ in range(2):
            self.receipt(rng.choice(MERCHANTS), rng.choice(recent), status="Extracted")
        for _ in range(2):
            self.receipt(None, None, status="Queued", fields=False)
        self.receipt(None, None, status="Failed", fields=False)
        for _ in range(4):
            self.receipt(rng.choice(MERCHANTS), None)  # confirmed, but no date was read

        # A confirmed receipt whose merchant couldn't be read: counted in totals, in no merchant.
        self.receipt(rng.choice(MERCHANTS), date(2026, 10, 12))["Merchant"] = None
        return self.rows


def build(path: Path = DEFAULT_PATH) -> Path:
    """Write the fixture to path, replacing any existing file. Same content every time."""
    path = Path(path)
    for suffix in ("", "-wal", "-shm", "-journal"):
        Path(str(path) + suffix).unlink(missing_ok=True)
    rows = _Builder().build_rows()
    conn = sqlite3.connect(path)
    try:
        conn.executescript(TABLE_SQL.read_text(encoding="utf-8"))
        placeholders = ", ".join("?" for _ in COLUMNS)
        quoted = ", ".join(f'"{c}"' for c in COLUMNS)
        conn.executemany(f'INSERT INTO "Receipts" ({quoted}) VALUES ({placeholders})',
                         [tuple(r[c] for c in COLUMNS) for r in rows])
        conn.commit()
    finally:
        conn.close()
    return path


def ensure(path: Path = DEFAULT_PATH) -> Path:
    """Build the fixture only if the file is missing."""
    return Path(path) if Path(path).exists() else build(path)


if __name__ == "__main__":
    built = build()
    with sqlite3.connect(built) as c:
        for status, n in c.execute("SELECT Status, count(*) FROM Receipts GROUP BY Status ORDER BY Status"):
            print(f"{status:12} {n}")
    print(f"Wrote {built}")
