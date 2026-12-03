# Receipt data you can query

SQLite. Two tables, read-only. Money is in Philippine pesos (PHP). Dates are text `YYYY-MM-DD`, so compare them as
text (`receipt_date >= '2026-11-01'`) or use `strftime`. Only confirmed receipts with a date are included.
Example values below are made up; they show the format, not the user's data.

## v_receipts

One row per receipt.

- `receipt_id` (TEXT): unique id of the receipt.
- `receipt_date` (TEXT): date on the receipt, `YYYY-MM-DD`. Examples: "2026-11-03", "2026-10-28".
- `merchant` (TEXT): store or company, with different spellings of the same merchant grouped under one name. Use this to filter or group by merchant. Can be NULL. Examples: "Jollibee", "Mercury Drug", "Grab".
- `merchant_as_printed` (TEXT): the merchant name exactly as read from the receipt. Examples: "JOLLIBEE FOODS CORP", "Mercury Drug Corp.".
- `category` (TEXT): one of Food, Groceries, Transport, Fuel, Health, Utilities, Shopping, Other. Can be NULL. Food means eating out or take-out; Groceries means supermarket and grocery shopping.
- `total_php` (REAL): amount paid, VAT included.
- `vat_php` (REAL): VAT (12%) included in the total. NULL or 0 on non-VAT receipts.
- `vatable_sales_php` (REAL): part of the total that VAT applies to, before VAT.
- `vat_exempt_php` (REAL): VAT-exempt sales (e.g. senior citizen or PWD purchases).
- `discount_php` (REAL): all discounts on the receipt added up.
- `service_charge_php` (REAL): service charge (e.g. a restaurant's 10%). Tips not included.

## v_merchants

One row per merchant (grouped name), over all receipts in v_receipts.

- `merchant` (TEXT): same grouped name as `v_receipts.merchant`. Examples: "7-Eleven", "Meralco".
- `category` (TEXT): the merchant's most common category.
- `receipt_count` (INTEGER): number of receipts.
- `first_date` (TEXT): earliest receipt date, `YYYY-MM-DD`.
- `last_date` (TEXT): latest receipt date, `YYYY-MM-DD`.
- `total_php` (REAL): total spent there, all dates, rounded to centavos.
